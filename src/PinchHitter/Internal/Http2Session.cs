// <copyright file="Http2Session.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

using System.Buffers.Binary;
using System.Text;

/// <summary>
/// Processes the requests that a client sends over an HTTP/2 connection. Specified by RFC 9113.
/// </summary>
/// <remarks>
/// Requests are processed concurrently, and separately from the processing of received data, which must
/// continue so that the client can allow more of a response to be sent. This does not support
/// server push, prioritization, or WebSocket connections, none of which a client can require.
/// </remarks>
internal sealed class Http2Session
{
    private const int InitialWindowSizeSetting = 0x4;
    private const int DefaultWindowSize = 65535;
    private const long MaxWindowSize = int.MaxValue;

    // The value of headerBlockStreamId when no header block is being received.
    private const int NoStream = -1;

    private static readonly byte[] Preface = Encoding.ASCII.GetBytes("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n");

    private readonly Stream clientStream;
    private readonly HttpRequestProcessor httpProcessor;
    private readonly string connectionId;
    private readonly bool isSecure;
    private readonly Func<byte[], Task> onRequestReceived;
    private readonly Func<byte[], Task> onResponseSent;
    private readonly Func<string, Task> onLogMessage;
    private readonly SemaphoreSlim writeSemaphore = new(1, 1);
    private readonly HpackDecoder headerDecoder = new();
    private readonly List<byte> headerBlock = [];

    // Protects the open streams, request tasks, send windows, and send state change notification, which
    // are used in processing both received data and requests.
    private readonly object syncRoot = new();
    private readonly Dictionary<int, Http2Stream> openStreams = [];
    private readonly Dictionary<int, Task> requestTasks = [];
    private int headerBlockStreamId = NoStream;

    // Used only while holding the write semaphore.
    private bool isGoAwaySent;
    private bool headerBlockEndsStream = false;
    private int lastStreamId = 0;
    private long connectionSendWindow = DefaultWindowSize;
    private long initialStreamSendWindow = DefaultWindowSize;
    private TaskCompletionSource<bool> sendStateChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Initializes a new instance of the <see cref="Http2Session"/> class.
    /// </summary>
    /// <param name="clientStream">The Stream used to communicate with the client.</param>
    /// <param name="httpProcessor">An HttpRequestProcessor used to process HTTP requests.</param>
    /// <param name="connectionId">The ID of the client connection.</param>
    /// <param name="isSecure">A value indicating whether the connection is secured with SSL/TLS.</param>
    /// <param name="onRequestReceived">Called with each request, in the style of HTTP/1.1, before it is processed.</param>
    /// <param name="onResponseSent">Called with each response, in the style of HTTP/1.1, after it is sent.</param>
    /// <param name="onLogMessage">Called with each message to be logged.</param>
    internal Http2Session(Stream clientStream, HttpRequestProcessor httpProcessor, string connectionId, bool isSecure, Func<byte[], Task> onRequestReceived, Func<byte[], Task> onResponseSent, Func<string, Task> onLogMessage)
    {
        this.clientStream = clientStream;
        this.httpProcessor = httpProcessor;
        this.connectionId = connectionId;
        this.isSecure = isSecure;
        this.onRequestReceived = onRequestReceived;
        this.onResponseSent = onResponseSent;
        this.onLogMessage = onLogMessage;
    }

    /// <summary>
    /// Gets the length of the preface with which a client starts an HTTP/2 connection.
    /// </summary>
    internal static int PrefaceLength => Preface.Length;

    /// <summary>
    /// Gets a value indicating whether the data received so far on a connection matches the preface
    /// with which a client starts an HTTP/2 connection, or as much of it as could have been received.
    /// </summary>
    /// <param name="pending">The received data.</param>
    /// <returns><see langword="true"/> if the data matches; otherwise, <see langword="false"/>.</returns>
    internal static bool MatchesPreface(List<byte> pending) => pending.Take(PrefaceLength).SequenceEqual(Preface.Take(pending.Count));

    /// <summary>
    /// Asynchronously starts the connection.
    /// </summary>
    /// <returns>The task object representing the asynchronous operation.</returns>
    internal async Task StartAsync()
    {
        // The first frame sent must contain the settings of the server. The defaults are suitable.
        await this.SendFramesAsync(new Http2Frame(Http2FrameType.Settings, Http2FrameFlags.None, 0, [])).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously processes the frames in received data, removing them from it.
    /// </summary>
    /// <param name="pending">The received data.</param>
    /// <returns>
    /// A task whose result is <see langword="true"/> if the connection can continue, or
    /// <see langword="false"/> if it must be closed because of an error made by the client.
    /// </returns>
    internal async Task<bool> ProcessReceivedDataAsync(List<byte> pending)
    {
        try
        {
            while (Http2Frame.TakeFrom(pending) is Http2Frame frame)
            {
                await this.ProcessFrameAsync(frame).ConfigureAwait(false);
            }

            return true;
        }
        catch (Http2ConnectionException e)
        {
            await this.onLogMessage($"HTTP/2 connection error: {e.Message}").ConfigureAwait(false);
            byte[] payload = new byte[8];
            BinaryPrimitives.WriteInt32BigEndian(payload, this.lastStreamId);
            BinaryPrimitives.WriteInt32BigEndian(payload.AsSpan(4), (int)e.ErrorCode);
            await this.SendFramesAsync(new Http2Frame(Http2FrameType.GoAway, Http2FrameFlags.None, 0, payload)).ConfigureAwait(false);
            return false;
        }
    }

    /// <summary>
    /// Asynchronously abandons any responses that are still being sent, and waits for the processing of
    /// requests to complete. The stream used to communicate with the client must already be closed.
    /// </summary>
    /// <returns>The task object representing the asynchronous operation.</returns>
    internal async Task CompleteAsync()
    {
        this.CloseAllStreams();
        Task[] remainingTasks;
        lock (this.syncRoot)
        {
            remainingTasks = [.. this.requestTasks.Values];
        }

        await Task.WhenAll(remainingTasks).ConfigureAwait(false);
    }

    private static Http2ConnectionException CreateProtocolException(string message) => new(Http2ErrorCode.ProtocolError, message);

    private static void ValidatePayloadLength(Http2Frame frame, bool isValid)
    {
        if (!isValid)
        {
            throw new Http2ConnectionException(Http2ErrorCode.FrameSizeError, $"{frame.Type} frame has an invalid payload length of {frame.Payload.Length} bytes");
        }
    }

    private static void ValidateConnectionFrame(Http2Frame frame)
    {
        if (frame.StreamId != 0)
        {
            throw CreateProtocolException($"{frame.Type} frame belongs to a stream");
        }
    }

    private static void ValidateWindowSize(long size)
    {
        if (size > MaxWindowSize)
        {
            throw new Http2ConnectionException(Http2ErrorCode.FlowControlError, $"Window size of {size} bytes is too large");
        }
    }

    private void ValidateStreamFrame(Http2Frame frame)
    {
        if (frame.StreamId == 0 || frame.StreamId > this.lastStreamId)
        {
            throw CreateProtocolException($"{frame.Type} frame belongs to a stream that has not been opened");
        }
    }

    private async Task ProcessFrameAsync(Http2Frame frame)
    {
        // The frames of a header block must be contiguous.
        int continuedStreamId = frame.Type == Http2FrameType.Continuation ? frame.StreamId : NoStream;
        if (continuedStreamId != this.headerBlockStreamId)
        {
            throw CreateProtocolException($"{frame.Type} frame is out of sequence");
        }

        switch (frame.Type)
        {
            case Http2FrameType.Data:
                await this.ProcessDataFrameAsync(frame).ConfigureAwait(false);
                break;

            case Http2FrameType.Headers:
                // Streams initiated by a client have odd IDs.
                if (frame.StreamId % 2 == 0)
                {
                    throw CreateProtocolException($"Headers frame has an invalid stream ID of {frame.StreamId}");
                }

                this.headerBlockStreamId = frame.StreamId;
                this.headerBlockEndsStream = frame.HasFlag(Http2FrameFlags.EndStream);
                await this.ProcessHeaderBlockFragmentAsync(frame, frame.GetContent()).ConfigureAwait(false);
                break;

            case Http2FrameType.Continuation:
                await this.ProcessHeaderBlockFragmentAsync(frame, frame.Payload).ConfigureAwait(false);
                break;

            case Http2FrameType.ResetStream:
                this.ValidateStreamFrame(frame);
                ValidatePayloadLength(frame, frame.Payload.Length == 4);
                this.CloseStream(frame.StreamId);
                break;

            case Http2FrameType.Settings:
                await this.ProcessSettingsFrameAsync(frame).ConfigureAwait(false);
                break;

            case Http2FrameType.PushPromise:
                throw CreateProtocolException("Clients cannot push requests");

            case Http2FrameType.Ping:
                ValidateConnectionFrame(frame);
                ValidatePayloadLength(frame, frame.Payload.Length == 8);
                if (!frame.HasFlag(Http2FrameFlags.Acknowledge))
                {
                    await this.SendFramesAsync(new Http2Frame(Http2FrameType.Ping, Http2FrameFlags.Acknowledge, 0, frame.Payload)).ConfigureAwait(false);
                }

                break;

            case Http2FrameType.WindowUpdate:
                this.ProcessWindowUpdateFrame(frame);
                break;

            default:
                // Frames of an unknown type must be ignored. Those giving the priority of a stream, and
                // those announcing that the client will close the connection, need no action.
                break;
        }
    }

    private async Task ProcessDataFrameAsync(Http2Frame frame)
    {
        this.ValidateStreamFrame(frame);
        byte[] content = frame.GetContent();
        bool endsStream = frame.HasFlag(Http2FrameFlags.EndStream);
        Http2Stream? stream = this.FindStream(frame.StreamId);
        if (stream is not null)
        {
            if (stream.IsRequestComplete)
            {
                throw new Http2ConnectionException(Http2ErrorCode.StreamClosed, "Data frame follows the end of the request");
            }

            stream.RequestBody.AddRange(content);
        }

        // Allow the client to replace what it has sent, whether or not the stream is still open.
        // Padding counts towards what has been sent.
        if (frame.Payload.Length > 0)
        {
            List<Http2Frame> windowUpdates = [Http2Frame.FromInt32(Http2FrameType.WindowUpdate, 0, frame.Payload.Length)];
            if (stream is not null && !endsStream)
            {
                windowUpdates.Add(Http2Frame.FromInt32(Http2FrameType.WindowUpdate, frame.StreamId, frame.Payload.Length));
            }

            await this.SendFramesAsync([.. windowUpdates]).ConfigureAwait(false);
        }

        if (stream is not null && endsStream)
        {
            this.StartProcessingRequest(stream);
        }
    }

    private async Task ProcessHeaderBlockFragmentAsync(Http2Frame frame, byte[] fragment)
    {
        this.headerBlock.AddRange(fragment);
        if (!frame.HasFlag(Http2FrameFlags.EndHeaders))
        {
            return;
        }

        // The block must be decoded even if the headers are not used, because later blocks can depend on it.
        List<KeyValuePair<string, string>> headers = this.headerDecoder.Decode([.. this.headerBlock]);
        this.headerBlock.Clear();
        this.headerBlockStreamId = NoStream;

        Http2Stream? stream;
        if (frame.StreamId > this.lastStreamId)
        {
            this.lastStreamId = frame.StreamId;
            string? requestHead = Http2MessageConverter.CreateRequestHead(headers);
            if (requestHead is null)
            {
                await this.onLogMessage("HTTP/2 request has malformed headers").ConfigureAwait(false);
                await this.SendFramesAsync(Http2Frame.FromInt32(Http2FrameType.ResetStream, frame.StreamId, (int)Http2ErrorCode.ProtocolError)).ConfigureAwait(false);
                return;
            }

            stream = this.OpenStream(frame.StreamId, requestHead);
            if (!this.headerBlockEndsStream && headers.Any(header => header.Key == "expect" && header.Value.Equals("100-continue", StringComparison.OrdinalIgnoreCase)))
            {
                // The client is waiting to be told to send the body.
                byte[] block = HpackEncoder.Encode([new(":status", "100")]);
                await this.SendFramesAsync(new Http2Frame(Http2FrameType.Headers, Http2FrameFlags.EndHeaders, frame.StreamId, block)).ConfigureAwait(false);
            }
        }
        else
        {
            // These are trailers, which follow the body of the request. They are not used.
            stream = this.FindStream(frame.StreamId);
            if (stream is null)
            {
                return;
            }

            if (stream.IsRequestComplete)
            {
                throw new Http2ConnectionException(Http2ErrorCode.StreamClosed, "Headers frame follows the end of the request");
            }

            if (!this.headerBlockEndsStream)
            {
                throw CreateProtocolException("Trailers do not end the request");
            }
        }

        if (this.headerBlockEndsStream)
        {
            this.StartProcessingRequest(stream);
        }
    }

    private async Task ProcessSettingsFrameAsync(Http2Frame frame)
    {
        ValidateConnectionFrame(frame);
        ValidatePayloadLength(frame, frame.Payload.Length % 6 == 0);
        if (frame.HasFlag(Http2FrameFlags.Acknowledge))
        {
            return;
        }

        for (int offset = 0; offset < frame.Payload.Length; offset += 6)
        {
            // The other settings either do not apply to a server, or permit behavior that this one does not use.
            if (BinaryPrimitives.ReadUInt16BigEndian(frame.Payload.AsSpan(offset)) == InitialWindowSizeSetting)
            {
                this.SetInitialStreamSendWindow(BinaryPrimitives.ReadUInt32BigEndian(frame.Payload.AsSpan(offset + 2)));
            }
        }

        await this.SendFramesAsync(new Http2Frame(Http2FrameType.Settings, Http2FrameFlags.Acknowledge, 0, [])).ConfigureAwait(false);
    }

    private void SetInitialStreamSendWindow(long size)
    {
        lock (this.syncRoot)
        {
            // The change also applies to the streams that are already open.
            long change = size - this.initialStreamSendWindow;
            this.initialStreamSendWindow = size;
            ValidateWindowSize(size);
            foreach (Http2Stream stream in this.openStreams.Values)
            {
                stream.SendWindow += change;
                ValidateWindowSize(stream.SendWindow);
            }

            this.NotifySendStateChanged();
        }
    }

    private void ProcessWindowUpdateFrame(Http2Frame frame)
    {
        ValidatePayloadLength(frame, frame.Payload.Length == 4);
        int increment = frame.ReadInt32();
        if (increment == 0)
        {
            throw CreateProtocolException("Window increment is zero");
        }

        if (frame.StreamId == 0)
        {
            lock (this.syncRoot)
            {
                this.connectionSendWindow += increment;
                ValidateWindowSize(this.connectionSendWindow);
                this.NotifySendStateChanged();
            }

            return;
        }

        this.ValidateStreamFrame(frame);
        lock (this.syncRoot)
        {
            if (this.openStreams.TryGetValue(frame.StreamId, out Http2Stream? stream))
            {
                stream.SendWindow += increment;
                ValidateWindowSize(stream.SendWindow);
                this.NotifySendStateChanged();
            }
        }
    }

    private void StartProcessingRequest(Http2Stream stream)
    {
        stream.IsRequestComplete = true;
        lock (this.syncRoot)
        {
            // The task removes itself when complete, for which it must wait until the lock is released.
            this.requestTasks[stream.Id] = Task.Run(() => this.ProcessRequestAsync(stream));
        }
    }

    private async Task ProcessRequestAsync(Http2Stream stream)
    {
        try
        {
            byte[] rawRequest = [.. Encoding.UTF8.GetBytes(stream.RequestHead), .. stream.RequestBody];
            await this.onRequestReceived(rawRequest).ConfigureAwait(false);
            _ = HttpRequest.TryParse(rawRequest, this.isSecure, out HttpRequest request);
            HttpResponse response;
            try
            {
                response = await this.httpProcessor.ProcessRequestAsync(this.connectionId, request).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                // An error in a request handler has the same result as it does for HTTP/1.1.
                await this.onLogMessage($"HTTP/2 request failed: {e.Message}").ConfigureAwait(false);
                response = await new InternalServerErrorRequestHandler().HandleRequestAsync(this.connectionId, request).ConfigureAwait(false);
            }

            // The response to a HEAD request describes a body, but does not include it.
            byte[] body = request.Method == HttpRequestMethod.Head ? [] : response.BodyContentBytes.ToArray();
            bool isSent = await this.SendResponseAsync(stream, response, body).ConfigureAwait(false);

            // Whether the stream is still open does not matter here, as the client can close it, or the
            // whole connection, as soon as it has received the response.
            this.CloseStream(stream.Id);
            if (isSent)
            {
                await this.onResponseSent([.. Encoding.UTF8.GetBytes(Http2MessageConverter.CreateResponseHead(response)), .. body]).ConfigureAwait(false);
            }
        }
        catch (Exception e)
        {
            // This is most likely an error in an observer of an event. It affects only this request.
            await this.onLogMessage($"Closing HTTP/2 stream after an error: {e.Message}").ConfigureAwait(false);
            if (this.CloseStream(stream.Id))
            {
                await this.SendFramesAsync(Http2Frame.FromInt32(Http2FrameType.ResetStream, stream.Id, (int)Http2ErrorCode.InternalError)).ConfigureAwait(false);
            }
        }
        finally
        {
            lock (this.syncRoot)
            {
                this.requestTasks.Remove(stream.Id);
            }
        }
    }

    /// <summary>
    /// Asynchronously sends a response, abandoning it if the stream is closed first.
    /// </summary>
    /// <param name="stream">The stream of the response.</param>
    /// <param name="response">The response.</param>
    /// <param name="body">The body to send, which may differ from that of the response.</param>
    /// <returns>A task whose result is <see langword="true"/> if all of the response was sent; otherwise, <see langword="false"/>.</returns>
    private async Task<bool> SendResponseAsync(Http2Stream stream, HttpResponse response, byte[] body)
    {
        if (this.FindStream(stream.Id) is null)
        {
            return false;
        }

        // Headers too large for one frame continue in others.
        byte[] block = HpackEncoder.Encode(Http2MessageConverter.CreateResponseHeaders(response));
        List<Http2Frame> headerFrames = [];
        for (int offset = 0; offset < block.Length; offset += Http2Frame.MaxPayloadLength)
        {
            int length = Math.Min(block.Length - offset, Http2Frame.MaxPayloadLength);
            Http2FrameType type = offset == 0 ? Http2FrameType.Headers : Http2FrameType.Continuation;
            Http2FrameFlags flags = offset == 0 && body.Length == 0 ? Http2FrameFlags.EndStream : Http2FrameFlags.None;
            flags |= offset + length == block.Length ? Http2FrameFlags.EndHeaders : Http2FrameFlags.None;
            headerFrames.Add(new Http2Frame(type, flags, stream.Id, block.AsSpan(offset, length).ToArray()));
        }

        // A failure to send closes every stream, which also ends the loop below.
        bool isSent = await this.SendFramesAsync([.. headerFrames]).ConfigureAwait(false);
        int bytesSent = 0;
        while (bytesSent < body.Length)
        {
            int length = await this.ReserveSendWindowAsync(stream, body.Length - bytesSent).ConfigureAwait(false);
            if (length == 0)
            {
                return false;
            }

            byte[] payload = body.AsSpan(bytesSent, length).ToArray();
            bytesSent += length;
            Http2FrameFlags flags = bytesSent == body.Length ? Http2FrameFlags.EndStream : Http2FrameFlags.None;
            isSent &= await this.SendFramesAsync(new Http2Frame(Http2FrameType.Data, flags, stream.Id, payload)).ConfigureAwait(false);
        }

        return isSent;
    }

    /// <summary>
    /// Asynchronously waits until the client is ready to receive more of the body of a response.
    /// </summary>
    /// <param name="stream">The stream of the response.</param>
    /// <param name="requestedLength">The number of bytes remaining to be sent.</param>
    /// <returns>A task whose result is the number of bytes that can be sent now, or zero if the stream has been closed.</returns>
    private async Task<int> ReserveSendWindowAsync(Http2Stream stream, int requestedLength)
    {
        while (true)
        {
            Task stateChanged;
            lock (this.syncRoot)
            {
                if (!this.openStreams.ContainsKey(stream.Id))
                {
                    return 0;
                }

                long window = Math.Min(this.connectionSendWindow, stream.SendWindow);
                int length = (int)Math.Min(window, Math.Min(requestedLength, Http2Frame.MaxPayloadLength));
                if (length > 0)
                {
                    this.connectionSendWindow -= length;
                    stream.SendWindow -= length;
                    return length;
                }

                stateChanged = this.sendStateChanged.Task;
            }

            await this.onLogMessage($"HTTP/2 response is waiting for the client to accept more data on stream {stream.Id}").ConfigureAwait(false);
            await stateChanged.ConfigureAwait(false);
        }
    }

    private Http2Stream OpenStream(int streamId, string requestHead)
    {
        lock (this.syncRoot)
        {
            Http2Stream stream = new(streamId, requestHead, this.initialStreamSendWindow);
            this.openStreams[streamId] = stream;
            return stream;
        }
    }

    private Http2Stream? FindStream(int streamId)
    {
        lock (this.syncRoot)
        {
            this.openStreams.TryGetValue(streamId, out Http2Stream? stream);
            return stream;
        }
    }

    private bool CloseStream(int streamId)
    {
        lock (this.syncRoot)
        {
            bool wasOpen = this.openStreams.Remove(streamId);
            this.NotifySendStateChanged();
            return wasOpen;
        }
    }

    private void CloseAllStreams()
    {
        lock (this.syncRoot)
        {
            this.openStreams.Clear();
            this.NotifySendStateChanged();
        }
    }

    // Must be called while holding the lock.
    private void NotifySendStateChanged()
    {
        this.sendStateChanged.SetResult(true);
        this.sendStateChanged = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    /// <summary>
    /// Asynchronously sends frames together, so that no others can come between them.
    /// </summary>
    /// <param name="frames">The frames.</param>
    /// <returns>A task whose result is <see langword="true"/> if the frames were sent; otherwise, <see langword="false"/>.</returns>
    private async Task<bool> SendFramesAsync(params Http2Frame[] frames)
    {
        byte[] data = [.. frames.SelectMany(frame => frame.ToByteArray())];
        await this.writeSemaphore.WaitAsync().ConfigureAwait(false);
        try
        {
            if (this.isGoAwaySent)
            {
                this.CloseAllStreams();
                await this.onLogMessage("HTTP/2 response abandoned because the connection is closing").ConfigureAwait(false);
                return false;
            }

            // Nothing can follow this frame, because the connection is closed once it is sent. Requests
            // that are still being processed can try to send their responses in the meantime.
            this.isGoAwaySent = frames[0].Type == Http2FrameType.GoAway;
            await this.clientStream.WriteAsync(data, 0, data.Length).ConfigureAwait(false);
            await this.clientStream.FlushAsync().ConfigureAwait(false);
            return true;
        }
        catch (Exception)
        {
            // The connection is no longer usable, whatever the reason. Reading from it will also fail,
            // which ends the connection, so all there is to do here is to abandon any responses.
            this.CloseAllStreams();
            return false;
        }
        finally
        {
            this.writeSemaphore.Release();
        }
    }
}

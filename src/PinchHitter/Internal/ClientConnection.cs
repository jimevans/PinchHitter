// <copyright file="ClientConnection.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

using System.Net.WebSockets;
using System.Text;
using System.Threading.Tasks;

/// <summary>
/// Handles a client connection to the PinchHitter server.
/// </summary>
internal class ClientConnection
{
    private readonly object stateLock = new();
    private readonly CancellationTokenSource cancellationTokenSource = new();
    private readonly Stream clientStream;

    // Data can be sent at any time, including while the receive loop answers a WebSocket ping, but
    // the stream does not necessarily support more than one write at a time.
    private readonly SemaphoreSlim writeLock = new(1, 1);
    private readonly string connectionId = Guid.NewGuid().ToString();
    private readonly int bufferSize;
    private readonly HttpRequestProcessor httpProcessor;
    private readonly HttpProtocols protocols;
    private readonly bool isSecure;
    private readonly ServerObservableEventSource<ClientConnectionEventArgs> onStartingEvent = new();
    private readonly ServerObservableEventSource<ClientConnectionEventArgs> onStoppedEvent = new();
    private readonly ServerObservableEventSource<ClientConnectionDataReceivedEventArgs> onDataReceivedEvent = new();
    private readonly ServerObservableEventSource<ClientConnectionDataSentEventArgs> onDataSentEvent = new();
    private readonly ServerObservableEventSource<ClientConnectionLogMessageEventArgs> onLogMessageEvent = new();

    // Completed once the WebSocket handshake response has been sent and the connection marked open.
    // A disconnect requested while the handshake is still being completed waits on this.
    private readonly TaskCompletionSource<bool> webSocketOpenedTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);

    // Completed when the receive loop ends. Unlike receiveDataTask, this is valid while the loop is still
    // running synchronously inside StartReceivingAsync, before that task has been assigned.
    private readonly TaskCompletionSource<bool> receiveEndedTaskCompletionSource = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private WebSocketState state = WebSocketState.None;
    private Task receiveDataTask = Task.CompletedTask;
    private int ignoreCloseRequestFlag = 0;
    private Http2Session? http2Session;

    // Whether the client has been told to send the body of the request currently being received.
    private bool isContinueSent;

    // The data of a WebSocket message of which the last frame has not been received.
    private List<byte>? messageData;
    private WebSocketOpcodeType messageOpcode;
    private int messageByteCount;

    /// <summary>
    /// Initializes a new instance of the <see cref="ClientConnection"/> class.
    /// </summary>
    /// <param name="clientStream">The Stream used to communicate with the client.</param>
    /// <param name="httpProcessor">An HttpRequestProcessor used to process HTTP requests.</param>
    /// <param name="bufferSize">The size of the buffer used for socket communication.</param>
    /// <param name="protocols">The versions of the HTTP protocol that the client can use.</param>
    /// <param name="isSecure">A value indicating whether the connection is secured with SSL/TLS.</param>
    internal ClientConnection(Stream clientStream, HttpRequestProcessor httpProcessor, int bufferSize, HttpProtocols protocols, bool isSecure)
    {
        this.clientStream = clientStream;
        this.cancellationTokenSource.Token.Register(this.clientStream.Close);
        this.bufferSize = bufferSize;
        this.httpProcessor = httpProcessor;
        this.protocols = protocols;
        this.isSecure = isSecure;
    }

    /// <summary>
    /// Gets the event raised when the connection is starting and ready to receive data from the client.
    /// </summary>
    public ServerObservableEvent<ClientConnectionEventArgs> OnStarting => this.onStartingEvent;

    /// <summary>
    /// Gets the event raised when the connection is stopped and can no longer receive data from the client.
    /// </summary>
    public ServerObservableEvent<ClientConnectionEventArgs> OnStopped => this.onStoppedEvent;

    /// <summary>
    /// Gets the event raised when data is received from this client connection. For WebSocket connections,
    /// this event is only raised for text messages, once all of the frames of the message are received.
    /// </summary>
    public ServerObservableEvent<ClientConnectionDataReceivedEventArgs> OnDataReceived => this.onDataReceivedEvent;

    /// <summary>
    /// Gets the event raised when data is sent over this client connection. For WebSocket connections,
    /// this event can be raised with invalid strings for binary frames.
    /// </summary>
    public ServerObservableEvent<ClientConnectionDataSentEventArgs> OnDataSent => this.onDataSentEvent;

    /// <summary>
    /// Gets the event raised when messages should be logged from this client connection.
    /// </summary>
    public ServerObservableEvent<ClientConnectionLogMessageEventArgs> OnLogMessage => this.onLogMessageEvent;

    /// <summary>
    /// Gets the unique ID of this client connection.
    /// </summary>
    public string ConnectionId => this.connectionId;

    /// <summary>
    /// Gets or sets a value indicating whether this client connection should ignore WebSocket close
    /// requests. Allows the server to simulate malformed clients who do not correctly complete the
    /// WebSocket close handshake.
    /// </summary>
    public bool IgnoreCloseRequest
    {
        get => Interlocked.CompareExchange(ref this.ignoreCloseRequestFlag, 0, 0) == 1;
        set => Interlocked.Exchange(ref this.ignoreCloseRequestFlag, value ? 1 : 0);
    }

    private WebSocketState State
    {
        get
        {
            lock (this.stateLock)
            {
                return this.state;
            }
        }

        set
        {
            lock (this.stateLock)
            {
                this.state = value;
            }
        }
    }

    /// <summary>
    /// Starts receiving data on this client connection.
    /// </summary>
    /// <returns>The task object representing the asynchronous operation.</returns>
    public Task StartReceivingAsync()
    {
        this.receiveDataTask = this.ReceiveDataAsync();
        return Task.CompletedTask;
    }

    /// <summary>
    /// Stops receiving data on this client connection. Synchronizing with the
    /// completion of the receiving task is the responsibility of the consumer.
    /// </summary>
    /// <returns>The task object representing the asynchronous operation.</returns>
    public async Task StopReceivingAsync()
    {
        this.cancellationTokenSource.Cancel();
        await this.receiveDataTask.ConfigureAwait(false);
        this.cancellationTokenSource.Dispose();
    }

    /// <summary>
    /// Asynchronously forcibly disconnects the server without following the appropriate shutdown procedure.
    /// </summary>
    /// <returns>The task object representing the asynchronous operation.</returns>
    public async Task DisconnectAsync()
    {
        WebSocketState currentState = this.State;
        if (currentState == WebSocketState.Connecting)
        {
            // The handshake response may already have reached the client, which then regards the
            // connection as open, while this end has yet to mark it open. A Close frame cannot precede
            // the handshake response, and ignoring the request would lose it silently, so wait for the
            // handshake to complete. The connection can also end before it does, in which case the
            // receive task completes instead and there is nothing left to close.
            await Task.WhenAny(this.webSocketOpenedTaskCompletionSource.Task, this.receiveEndedTaskCompletionSource.Task).ConfigureAwait(false);
            currentState = this.State;
        }

        if (currentState == WebSocketState.None)
        {
            await this.StopReceivingAsync().ConfigureAwait(false);
        }

        if (currentState == WebSocketState.Open)
        {
            await this.SendCloseFrameAsync("Initiating close").ConfigureAwait(false);
            this.State = WebSocketState.CloseSent;
        }
    }

    /// <summary>
    /// Asynchronously sends data to the client requesting data from this server.
    /// </summary>
    /// <param name="data">A byte array representing the data to be sent. Must not be <see langword="null"/>.</param>
    /// <returns>The task object representing the asynchronous operation.</returns>
    /// <exception cref="PinchHitterException">Thrown when the client connection uses HTTP/2.</exception>
    /// <remarks>
    /// This method does not include a check for data being null; it is the responsibility of the caller
    /// to ensure that data is not null before calling this method.
    /// </remarks>
    public async Task SendDataAsync(byte[] data)
    {
        if (this.http2Session is not null)
        {
            throw new PinchHitterException($"Cannot send data directly to connection ID {this.connectionId}, because it uses HTTP/2");
        }

        await this.WriteAsync(data).ConfigureAwait(false);
        await this.NotifyDataSentAsync(data).ConfigureAwait(false);
    }

    private static bool TryGetWebSocketFrameLength(List<byte> pending, out int frameLength)
    {
        // The length is in the header of the frame, which is at least 2 bytes long.
        frameLength = 0;
        if (pending.Count < 2)
        {
            return false;
        }

        WebSocketFrameHeader header = WebSocketFrameHeader.Decode([.. pending]);
        if (!header.IsHeaderComplete)
        {
            return false;
        }

        // The total length includes that of the header, with the encoded payload length and mask key.
        long totalFrameLength = header.PayloadStartOffset + header.PayloadLength;
        if (pending.Count < totalFrameLength)
        {
            return false;
        }

        frameLength = Convert.ToInt32(totalFrameLength);
        return true;
    }

    private async Task WriteAsync(byte[] data)
    {
        await this.writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await this.clientStream.WriteAsync(data, 0, data.Length).ConfigureAwait(false);
            await this.clientStream.FlushAsync().ConfigureAwait(false);
        }
        finally
        {
            this.writeLock.Release();
        }
    }

    private async Task LogMessageAsync(string message)
    {
        await this.onLogMessageEvent.NotifyObserversAsync(new ClientConnectionLogMessageEventArgs(message)).ConfigureAwait(false);
    }

    private async Task NotifyDataReceivedAsync(int byteCount, string text)
    {
        await this.onDataReceivedEvent.NotifyObserversAsync(new ClientConnectionDataReceivedEventArgs(this.connectionId, byteCount, text)).ConfigureAwait(false);
    }

    private async Task NotifyHttp2RequestReceivedAsync(byte[] request)
    {
        await this.LogMessageAsync($"RECV {request.Length} bytes").ConfigureAwait(false);
        await this.NotifyDataReceivedAsync(request.Length, Encoding.UTF8.GetString(request)).ConfigureAwait(false);
    }

    private async Task NotifyDataSentAsync(byte[] data)
    {
        await this.LogMessageAsync($"SEND {data.Length} bytes").ConfigureAwait(false);
        string text = Encoding.UTF8.GetString(data);
        await this.onDataSentEvent.NotifyObserversAsync(new ClientConnectionDataSentEventArgs(this.connectionId, data.Length, text)).ConfigureAwait(false);
    }

    private async Task ReceiveDataAsync()
    {
        byte[] buffer = new byte[this.bufferSize];
        List<byte> pending = [];

        // A client using HTTP/2 always starts by sending a fixed preface, whether or not it also negotiated
        // the protocol while securing the connection, so that is all that is needed to recognize one.
        bool isProtocolKnown = this.protocols == HttpProtocols.Http1;
        try
        {
            await this.onStartingEvent.NotifyObserversAsync(new ClientConnectionEventArgs(this.connectionId)).ConfigureAwait(false);
            while (true)
            {
                // Blocks until at least one byte is received or the connection is closed.
                // The cancellation token will break out of the wait, throwing an
                // OperationCanceledException, if the connection is stopped while waiting.
                int bytesRead = await this.clientStream.ReadAsync(buffer, 0, buffer.Length, this.cancellationTokenSource.Token).ConfigureAwait(false);
                if (bytesRead == 0)
                {
                    // EOF — client closed the connection
                    break;
                }

                pending.AddRange(new ArraySegment<byte>(buffer, 0, bytesRead));

                if (!isProtocolKnown)
                {
                    bool matchesPreface = Http2Session.MatchesPreface(pending);
                    if (matchesPreface && pending.Count < Http2Session.PrefaceLength)
                    {
                        // Not enough has been received to tell.
                        continue;
                    }

                    isProtocolKnown = true;
                    if (matchesPreface)
                    {
                        pending.RemoveRange(0, Http2Session.PrefaceLength);
                        this.http2Session = new Http2Session(
                            this.clientStream,
                            this.httpProcessor,
                            this.connectionId,
                            this.isSecure,
                            this.NotifyHttp2RequestReceivedAsync,
                            this.NotifyDataSentAsync,
                            this.LogMessageAsync);
                        await this.http2Session.StartAsync().ConfigureAwait(false);
                    }
                    else if (this.protocols == HttpProtocols.Http2)
                    {
                        await this.LogMessageAsync("Closing connection from a client that is not using HTTP/2").ConfigureAwait(false);
                        break;
                    }
                }

                if (this.http2Session is not null)
                {
                    if (!await this.http2Session.ProcessReceivedDataAsync(pending).ConfigureAwait(false))
                    {
                        break;
                    }

                    continue;
                }

                // Process as many complete messages as the buffer contains.
                // A single ReadAsync may deliver more than one message (e.g. pipelined
                // HTTP requests, or back-to-back WebSocket frames).
                while (await this.TryProcessMessageAsync(pending).ConfigureAwait(false))
                {
                    if (this.State == WebSocketState.Closed)
                    {
                        break;
                    }
                }

                if (this.State == WebSocketState.Closed)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Operation canceled exceptions are part of the normal shutdown operations.
        }
        catch (IOException)
        {
            // IO exceptions can occur when the client disconnects unexpectedly.
            // They are unrecoverable, so we do not attempt to continue receiving.
        }
        catch (ObjectDisposedException) when (this.cancellationTokenSource.IsCancellationRequested)
        {
            // Stopping the connection closes the stream. If that happens while a message is
            // being processed, the next use of the stream finds it already disposed.
        }
        catch (Exception e)
        {
            // This is most likely an error in an observer of an event. The client could be left waiting
            // indefinitely if the connection remained open, so report the error and close it.
            await this.LogMessageAsync($"Closing connection after an error: {e.Message}").ConfigureAwait(false);
        }

        this.clientStream.Dispose();
        if (this.http2Session is not null)
        {
            await this.http2Session.CompleteAsync().ConfigureAwait(false);
        }

        this.receiveEndedTaskCompletionSource.TrySetResult(true);
        await this.onStoppedEvent.NotifyObserversAsync(new ClientConnectionEventArgs(this.connectionId)).ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously processes the first message in received data, removing it from the data.
    /// </summary>
    /// <param name="pending">The received data.</param>
    /// <returns>
    /// A task whose result is <see langword="true"/> if a message was processed, or
    /// <see langword="false"/> if the data does not contain a complete message.
    /// </returns>
    private async Task<bool> TryProcessMessageAsync(List<byte> pending)
    {
        if (this.State == WebSocketState.None)
        {
            Http1RequestData? requestData = Http1RequestData.TakeFrom(pending);
            if (requestData is null)
            {
                await this.SendContinueIfExpectedAsync(pending).ConfigureAwait(false);
                return false;
            }

            this.isContinueSent = false;

            await this.ProcessHttpRequestAsync(requestData).ConfigureAwait(false);
            return true;
        }

        if (!TryGetWebSocketFrameLength(pending, out int frameLength))
        {
            return false;
        }

        byte[] frameData = [.. pending.GetRange(0, frameLength)];
        pending.RemoveRange(0, frameLength);
        await this.ProcessWebSocketFrameAsync(frameData).ConfigureAwait(false);
        return true;
    }

    private async Task SendContinueIfExpectedAsync(List<byte> pending)
    {
        if (this.isContinueSent || !Http1RequestData.IsContinueExpected(pending))
        {
            return;
        }

        // Whether this is needed depends on how the data arrives, and it is not the response to the
        // request, so we purposefully only log it, without notifying of data being sent.
        this.isContinueSent = true;
        byte[] data = Encoding.UTF8.GetBytes("HTTP/1.1 100 Continue\r\n\r\n");
        await this.WriteAsync(data).ConfigureAwait(false);
        await this.LogMessageAsync($"SEND {data.Length} bytes").ConfigureAwait(false);
    }

    /// <summary>
    /// Asynchronously processes an HTTP request. If it is a request to upgrade the connection
    /// to use the WebSocket protocol, the connection is open when this completes.
    /// </summary>
    /// <param name="requestData">The data of the request.</param>
    /// <returns>The task object representing the asynchronous operation.</returns>
    private async Task ProcessHttpRequestAsync(Http1RequestData requestData)
    {
        await this.LogMessageAsync($"RECV {requestData.RawData.Length} bytes").ConfigureAwait(false);
        await this.NotifyDataReceivedAsync(requestData.RawData.Length, Encoding.UTF8.GetString(requestData.RawData)).ConfigureAwait(false);

        // Parsing fails if the data is not valid, which results in the appropriate response.
        _ = HttpRequest.TryParse(requestData.DecodedData, this.isSecure, out HttpRequest request);
        HttpResponse response;
        try
        {
            response = await this.httpProcessor.ProcessRequestAsync(this.connectionId, request).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            // An error in a request handler, of any kind, must not leave the client without a response.
            await this.LogMessageAsync($"HTTP/1.1 request failed: {e.Message}").ConfigureAwait(false);
            response = await new InternalServerErrorRequestHandler().HandleRequestAsync(this.connectionId, request).ConfigureAwait(false);
            await this.SendResponseAsync(request, response, requestData.IsValid).ConfigureAwait(false);
            return;
        }

        if (request.IsWebSocketHandshakeRequest)
        {
            this.State = WebSocketState.Connecting;
        }

        await this.SendResponseAsync(request, response, requestData.IsValid).ConfigureAwait(false);

        if (this.State == WebSocketState.Connecting)
        {
            this.State = WebSocketState.Open;
            this.webSocketOpenedTaskCompletionSource.TrySetResult(true);
        }
    }

    private async Task ProcessWebSocketFrameAsync(byte[] frameData)
    {
        await this.LogMessageAsync($"RECV {frameData.Length} bytes").ConfigureAwait(false);

        // Note: We never send pings, so there is nothing to do for pong frames.
        WebSocketFrame frame = WebSocketFrame.Decode(frameData);
        if (frame.Opcode is WebSocketOpcodeType.Text or WebSocketOpcodeType.Binary or WebSocketOpcodeType.Fragment)
        {
            await this.ProcessWebSocketDataFrameAsync(frame, frameData.Length).ConfigureAwait(false);
        }

        if (frame.Opcode == WebSocketOpcodeType.Ping)
        {
            // Clients decide when to send pings, so we purposefully only log the answer. Notifying of
            // data being sent would surprise observers that expect only the data they asked to send.
            byte[] pong = WebSocketFrame.Encode(frame.Data, WebSocketOpcodeType.Pong).Data;
            await this.WriteAsync(pong).ConfigureAwait(false);
            await this.LogMessageAsync($"SEND {pong.Length} bytes").ConfigureAwait(false);
        }

        if (frame.Opcode == WebSocketOpcodeType.Close)
        {
            if (!this.IgnoreCloseRequest && this.State != WebSocketState.CloseSent)
            {
                this.State = WebSocketState.CloseReceived;
                await this.SendCloseFrameAsync("Acknowledge close").ConfigureAwait(false);
            }

            this.State = WebSocketState.Closed;
        }
    }

    private async Task ProcessWebSocketDataFrameAsync(WebSocketFrame frame, int byteCount)
    {
        // The first frame of a message has the opcode for its type, and any others continue it.
        bool isFirstFrame = frame.Opcode != WebSocketOpcodeType.Fragment;
        if (isFirstFrame != (this.messageData is null))
        {
            await this.LogMessageAsync("Closing connection from a client that sent the frames of a WebSocket message out of order").ConfigureAwait(false);
            this.State = WebSocketState.Closed;
            return;
        }

        if (this.messageData is null)
        {
            this.messageData = [];
            this.messageOpcode = frame.Opcode;
            this.messageByteCount = 0;
        }

        this.messageData.AddRange(frame.Data);
        this.messageByteCount += byteCount;
        if (!frame.IsFinal)
        {
            return;
        }

        byte[] data = [.. this.messageData];
        this.messageData = null;

        // We purposefully do not notify of the receipt of binary messages. Text can only be
        // decoded once complete, because a character can be split between frames.
        if (this.messageOpcode == WebSocketOpcodeType.Text)
        {
            await this.NotifyDataReceivedAsync(this.messageByteCount, Encoding.UTF8.GetString(data)).ConfigureAwait(false);
        }
    }

    private async Task SendResponseAsync(HttpRequest request, HttpResponse response, bool canContinue)
    {
        // Either end can ask for the connection to be closed after the response. It must also be closed
        // after an invalid request, because there is no way to know where the next request starts.
        bool isClosing = !canContinue || request.IsConnectionCloseRequested || response.Headers.HasToken("Connection", "close");
        if (isClosing)
        {
            response.Headers["Connection"] = ["close"];
        }

        // The client does not expect a body in the response to a HEAD request, and would take it to be the start of the next response.
        await this.SendDataAsync(response.ToByteArray(request.Method != HttpRequestMethod.Head)).ConfigureAwait(false);
        if (isClosing)
        {
            this.State = WebSocketState.Closed;
        }
    }

    private async Task SendCloseFrameAsync(string message)
    {
        WebSocketFrame closeFrame = WebSocketFrame.Encode(Encoding.UTF8.GetBytes(message), WebSocketOpcodeType.Close);
        await this.SendDataAsync(closeFrame.Data).ConfigureAwait(false);
    }
}

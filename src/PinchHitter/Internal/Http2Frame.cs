// <copyright file="Http2Frame.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

using System.Buffers.Binary;

/// <summary>
/// Represents a frame, the basic unit of communication of the HTTP/2 protocol.
/// </summary>
internal sealed class Http2Frame
{
    /// <summary>
    /// The largest payload this server sends or accepts. This is the initial value, and the minimum
    /// allowed value, of the corresponding setting of both peers.
    /// </summary>
    internal const int MaxPayloadLength = 16384;

    private const int HeaderLength = 9;

    // The most significant bit of a stream ID, or of a window increment, is reserved and is ignored.
    private const int ReservedBitMask = 0x7FFFFFFF;

    /// <summary>
    /// Initializes a new instance of the <see cref="Http2Frame"/> class.
    /// </summary>
    /// <param name="type">The type of the frame.</param>
    /// <param name="flags">The flags of the frame.</param>
    /// <param name="streamId">The ID of the stream to which the frame belongs, or zero if it belongs to the connection.</param>
    /// <param name="payload">The payload of the frame.</param>
    internal Http2Frame(Http2FrameType type, Http2FrameFlags flags, int streamId, byte[] payload)
    {
        this.Type = type;
        this.Flags = flags;
        this.StreamId = streamId;
        this.Payload = payload;
    }

    /// <summary>
    /// Gets the type of the frame.
    /// </summary>
    internal Http2FrameType Type { get; }

    /// <summary>
    /// Gets the flags of the frame.
    /// </summary>
    internal Http2FrameFlags Flags { get; }

    /// <summary>
    /// Gets the ID of the stream to which the frame belongs, or zero if it belongs to the connection.
    /// </summary>
    internal int StreamId { get; }

    /// <summary>
    /// Gets the payload of the frame.
    /// </summary>
    internal byte[] Payload { get; }

    /// <summary>
    /// Creates a frame whose payload is a single integer.
    /// </summary>
    /// <param name="type">The type of the frame.</param>
    /// <param name="streamId">The ID of the stream to which the frame belongs, or zero if it belongs to the connection.</param>
    /// <param name="value">The payload of the frame.</param>
    /// <returns>The created frame.</returns>
    internal static Http2Frame FromInt32(Http2FrameType type, int streamId, int value)
    {
        byte[] payload = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(payload, value);
        return new Http2Frame(type, Http2FrameFlags.None, streamId, payload);
    }

    /// <summary>
    /// Removes the first frame from received data, if all of it has been received.
    /// </summary>
    /// <param name="pending">The received data.</param>
    /// <returns>The frame, or <see langword="null"/> if it is incomplete.</returns>
    /// <exception cref="Http2ConnectionException">Thrown when the frame is too large.</exception>
    internal static Http2Frame? TakeFrom(List<byte> pending)
    {
        if (pending.Count < HeaderLength)
        {
            return null;
        }

        int payloadLength = (pending[0] << 16) | (pending[1] << 8) | pending[2];
        if (payloadLength > MaxPayloadLength)
        {
            throw new Http2ConnectionException(Http2ErrorCode.FrameSizeError, $"Frame payload of {payloadLength} bytes is too large");
        }

        if (pending.Count < HeaderLength + payloadLength)
        {
            return null;
        }

        byte[] header = [.. pending.GetRange(0, HeaderLength)];
        int streamId = BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5)) & ReservedBitMask;
        Http2Frame frame = new((Http2FrameType)header[3], (Http2FrameFlags)header[4], streamId, [.. pending.GetRange(HeaderLength, payloadLength)]);
        pending.RemoveRange(0, HeaderLength + payloadLength);
        return frame;
    }

    /// <summary>
    /// Gets a value indicating whether the frame has a flag.
    /// </summary>
    /// <param name="flag">The flag.</param>
    /// <returns><see langword="true"/> if the frame has the flag; otherwise, <see langword="false"/>.</returns>
    internal bool HasFlag(Http2FrameFlags flag) => (this.Flags & flag) == flag;

    /// <summary>
    /// Reads the payload of the frame as a single integer.
    /// </summary>
    /// <returns>The integer.</returns>
    internal int ReadInt32() => BinaryPrimitives.ReadInt32BigEndian(this.Payload) & ReservedBitMask;

    /// <summary>
    /// Gets the payload of the frame without any padding or priority.
    /// </summary>
    /// <returns>The content of the frame.</returns>
    /// <exception cref="Http2ConnectionException">Thrown when the payload is too short for the padding or priority.</exception>
    internal byte[] GetContent()
    {
        int offset = 0;
        int paddingLength = 0;
        if (this.HasFlag(Http2FrameFlags.Padded))
        {
            paddingLength = this.Payload.FirstOrDefault();
            offset = 1;
        }

        if (this.Type == Http2FrameType.Headers && this.HasFlag(Http2FrameFlags.Priority))
        {
            offset += 5;
        }

        int contentLength = this.Payload.Length - offset - paddingLength;
        if (contentLength < 0)
        {
            throw new Http2ConnectionException(Http2ErrorCode.ProtocolError, "Frame payload is shorter than its padding and priority");
        }

        return this.Payload.AsSpan(offset, contentLength).ToArray();
    }

    /// <summary>
    /// Converts the frame to the bytes to be sent to the client.
    /// </summary>
    /// <returns>The bytes of the frame.</returns>
    internal byte[] ToByteArray()
    {
        byte[] data = new byte[HeaderLength + this.Payload.Length];
        data[0] = (byte)(this.Payload.Length >> 16);
        data[1] = (byte)(this.Payload.Length >> 8);
        data[2] = (byte)this.Payload.Length;
        data[3] = (byte)this.Type;
        data[4] = (byte)this.Flags;
        BinaryPrimitives.WriteInt32BigEndian(data.AsSpan(5), this.StreamId);
        this.Payload.CopyTo(data, HeaderLength);
        return data;
    }
}

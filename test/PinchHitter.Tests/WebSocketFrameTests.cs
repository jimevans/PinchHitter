// <copyright file="WebSocketFrameTests.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter;

using System.Buffers.Binary;
using System.Text;

public class WebSocketFrameTests
{
    [Fact]
    public void TestCanEncodeShortTextFrame()
    {
        // "hello" = 5 bytes, fits in single-byte length (≤125)
        WebSocketFrame frame = WebSocketFrame.Encode(Encoding.UTF8.GetBytes("hello"), WebSocketOpcodeType.Text);

        Assert.Multiple(
            () => Assert.Equal(WebSocketOpcodeType.Text, frame.Opcode),
            () => Assert.Equal(0x81, frame.Data[0]), // FIN + Text opcode
            () => Assert.Equal(0x05, frame.Data[1]), // payload length = 5
            () => Assert.Equal("hello", Encoding.UTF8.GetString(frame.Data, 2, 5)));
    }

    [Fact]
    public void TestCanEncodeMediumTextFrame()
    {
        // 126 bytes triggers the two-byte length encoding path (126–65535)
        string data = new('a', 126);
        WebSocketFrame frame = WebSocketFrame.Encode(Encoding.UTF8.GetBytes(data), WebSocketOpcodeType.Text);

        ushort encodedLength = BinaryPrimitives.ReadUInt16BigEndian(new ReadOnlySpan<byte>(frame.Data, 2, sizeof(ushort)));
        Assert.Multiple(
            () => Assert.Equal(WebSocketOpcodeType.Text, frame.Opcode),
            () => Assert.Equal(0x81, frame.Data[0]), // FIN + Text opcode
            () => Assert.Equal(0x7E, frame.Data[1]), // length indicator = 126
            () => Assert.Equal(126, encodedLength),
            () => Assert.Equal(data, Encoding.UTF8.GetString(frame.Data, 4, 126)));
    }

    [Fact]
    public void TestCanEncodeMediumLargeTextFrame()
    {
        // 40,000 bytes is in the two-byte length range (126–65535) and above the
        // signed-short boundary (32767), exercising the full unsigned 16-bit length path.
        string data = new('a', 40000);
        WebSocketFrame frame = WebSocketFrame.Encode(Encoding.UTF8.GetBytes(data), WebSocketOpcodeType.Text);

        ushort encodedLength = BinaryPrimitives.ReadUInt16BigEndian(new ReadOnlySpan<byte>(frame.Data, 2, sizeof(ushort)));
        Assert.Multiple(
            () => Assert.Equal(WebSocketOpcodeType.Text, frame.Opcode),
            () => Assert.Equal(0x81, frame.Data[0]), // FIN + Text opcode
            () => Assert.Equal(0x7E, frame.Data[1]), // length indicator = 126
            () => Assert.Equal(40000, encodedLength),
            () => Assert.Equal(data, Encoding.UTF8.GetString(frame.Data, 4, 40000)));
    }

    [Fact]
    public void TestCanEncodeLongTextFrame()
    {
        // 65536 bytes triggers the eight-byte length encoding path (>65535)
        string data = new('a', 65536);
        WebSocketFrame frame = WebSocketFrame.Encode(Encoding.UTF8.GetBytes(data), WebSocketOpcodeType.Text);

        long encodedLength = BinaryPrimitives.ReadInt64BigEndian(new ReadOnlySpan<byte>(frame.Data, 2, sizeof(long)));
        Assert.Multiple(
            () => Assert.Equal(WebSocketOpcodeType.Text, frame.Opcode),
            () => Assert.Equal(0x81, frame.Data[0]), // FIN + Text opcode
            () => Assert.Equal(0x7F, frame.Data[1]), // length indicator = 127
            () => Assert.Equal(65536, encodedLength),
            () => Assert.Equal(data, Encoding.UTF8.GetString(frame.Data, 10, 65536)));
    }

    [Fact]
    public void TestCanEncodeCloseFrame()
    {
        WebSocketFrame frame = WebSocketFrame.Encode(new byte[] { }, WebSocketOpcodeType.Close);

        Assert.Multiple(
            () => Assert.Equal(WebSocketOpcodeType.Close, frame.Opcode),
            () => Assert.Equal(new byte[] { 0x88, 0x00 }, frame.Data));
    }

    [Fact]
    public void TestCanEncodeCloseFrameFromByteArray()
    {
        byte[] payload = [0x01, 0x02, 0x03];
        WebSocketFrame frame = WebSocketFrame.Encode(payload, WebSocketOpcodeType.Close);

        Assert.Multiple(
            () => Assert.Equal(WebSocketOpcodeType.Close, frame.Opcode),
            () => Assert.Equal(new byte[] { 0x88, 0x00 }, frame.Data));
    }

    [Fact]
    public void TestCanEncodeShortBinaryFrame()
    {
        byte[] payload = [0x01, 0x02, 0x03, 0x04, 0x05];
        WebSocketFrame frame = WebSocketFrame.Encode(payload);

        Assert.Multiple(
            () => Assert.Equal(WebSocketOpcodeType.Binary, frame.Opcode),
            () => Assert.Equal(0x82, frame.Data[0]), // FIN + Binary opcode
            () => Assert.Equal(0x05, frame.Data[1]), // payload length = 5
            () => Assert.Equal(payload, frame.Data[2..7]));
    }

    [Fact]
    public void TestCanEncodeMediumBinaryFrame()
    {
        byte[] payload = new byte[126];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 256);
        }

        WebSocketFrame frame = WebSocketFrame.Encode(payload);

        ushort encodedLength = BinaryPrimitives.ReadUInt16BigEndian(new ReadOnlySpan<byte>(frame.Data, 2, sizeof(ushort)));
        byte[] decodedPayload = frame.Data[4..];
        Assert.Multiple(
            () => Assert.Equal(WebSocketOpcodeType.Binary, frame.Opcode),
            () => Assert.Equal(0x82, frame.Data[0]), // FIN + Binary opcode
            () => Assert.Equal(0x7E, frame.Data[1]), // length indicator = 126
            () => Assert.Equal(126, encodedLength),
            () => Assert.Equal(payload, decodedPayload));
    }

    [Fact]
    public void TestCanEncodeLongBinaryFrame()
    {
        byte[] payload = new byte[65536];
        for (int i = 0; i < payload.Length; i++)
        {
            payload[i] = (byte)(i % 256);
        }

        WebSocketFrame frame = WebSocketFrame.Encode(payload);

        long encodedLength = BinaryPrimitives.ReadInt64BigEndian(new ReadOnlySpan<byte>(frame.Data, 2, sizeof(long)));
        byte[] decodedPayload = frame.Data[10..];
        Assert.Multiple(
            () => Assert.Equal(WebSocketOpcodeType.Binary, frame.Opcode),
            () => Assert.Equal(0x82, frame.Data[0]), // FIN + Binary opcode
            () => Assert.Equal(0x7F, frame.Data[1]), // length indicator = 127
            () => Assert.Equal(65536, encodedLength),
            () => Assert.Equal(payload, decodedPayload));
    }

    [Fact]
    public void TestEncodeBinaryWithNullDataThrows()
    {
        Assert.Throws<ArgumentNullException>("data", () => WebSocketFrame.Encode((byte[])null!));
    }

    [Fact]
    public void TestEncodeBinaryWithInvalidOpcodeThrows()
    {
        byte[] payload = [0x01, 0x02, 0x03];
        Assert.Throws<ArgumentException>("opcode", () => WebSocketFrame.Encode(payload, WebSocketOpcodeType.Ping));
    }

    [Theory]
    [InlineData(0x01, WebSocketOpcodeType.Text, false)]
    [InlineData(0x00, WebSocketOpcodeType.Fragment, false)]
    [InlineData(0x80, WebSocketOpcodeType.Fragment, true)]
    [InlineData(0x81, WebSocketOpcodeType.Text, true)]
    public void TestCanDecodeFrameOfFragmentedMessage(byte firstByte, WebSocketOpcodeType opcode, bool isFinal)
    {
        byte[] buffer = BuildMaskedFrame(firstByte, Encoding.UTF8.GetBytes("hello"), [0x12, 0x34, 0x56, 0x78]);
        WebSocketFrame frame = WebSocketFrame.Decode(buffer);
        WebSocketFrameHeader header = WebSocketFrameHeader.Decode(buffer);
        Assert.Multiple(
            () => Assert.Equal(opcode, frame.Opcode),
            () => Assert.Equal(isFinal, frame.IsFinal),
            () => Assert.Equal("hello", Encoding.UTF8.GetString(frame.Data)),
            () => Assert.Equal(isFinal, header.IsFinal),
            () => Assert.Equal([firstByte, 5], header.ToByteArray()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(125)]
    public void TestCanEncodePongFrame(int length)
    {
        byte[] payload = [.. Enumerable.Repeat((byte)0x01, length)];
        WebSocketFrame frame = WebSocketFrame.Encode(payload, WebSocketOpcodeType.Pong);
        Assert.Equal(WebSocketOpcodeType.Pong, frame.Opcode);
        Assert.Equal([0x8A, (byte)length, .. payload], frame.Data);
    }

    [Fact]
    public void TestEncodePongFrameWithTooMuchDataThrows()
    {
        Assert.Throws<ArgumentException>("data", () => WebSocketFrame.Encode(new byte[126], WebSocketOpcodeType.Pong));
    }

    [Fact]
    public void TestEncodedFrameIsFinal()
    {
        Assert.True(WebSocketFrame.Encode([0x01]).IsFinal);
        Assert.True(WebSocketFrameHeader.Create(WebSocketOpcodeType.Text, 1).IsFinal);
    }

    [Fact]
    public void TestCanDecodeShortMaskedTextFrame()
    {
        // "hello" masked with [0x12, 0x34, 0x56, 0x78] — single-byte length path
        byte[] buffer = BuildMaskedFrame(0x81, Encoding.UTF8.GetBytes("hello"), [0x12, 0x34, 0x56, 0x78]);
        WebSocketFrame frame = WebSocketFrame.Decode(buffer);

        Assert.Multiple(
            () => Assert.Equal(WebSocketOpcodeType.Text, frame.Opcode),
            () => Assert.Equal("hello", Encoding.UTF8.GetString(frame.Data)));
    }

    [Fact]
    public void TestCanDecodeMediumMaskedTextFrame()
    {
        // 126 'a' bytes masked — two-byte length path (126–65535)
        byte[] buffer = BuildMaskedFrame(0x81, Encoding.UTF8.GetBytes(new string('a', 126)), [0x01, 0x02, 0x03, 0x04]);
        WebSocketFrame frame = WebSocketFrame.Decode(buffer);

        Assert.Multiple(
            () => Assert.Equal(WebSocketOpcodeType.Text, frame.Opcode),
            () => Assert.Equal(new string('a', 126), Encoding.UTF8.GetString(frame.Data)));
    }

    [Fact]
    public void TestCanDecodeMediumLargeMaskedTextFrame()
    {
        // 40,000 'a' bytes masked — two-byte length path, above the signed-short boundary (32767)
        byte[] buffer = BuildMaskedFrame(0x81, Encoding.UTF8.GetBytes(new string('a', 40000)), [0x01, 0x02, 0x03, 0x04]);
        WebSocketFrame frame = WebSocketFrame.Decode(buffer);

        Assert.Multiple(
            () => Assert.Equal(WebSocketOpcodeType.Text, frame.Opcode),
            () => Assert.Equal(new string('a', 40000), Encoding.UTF8.GetString(frame.Data)));
    }

    [Fact]
    public void TestCanDecodeLongMaskedTextFrame()
    {
        // 65536 'a' bytes masked — eight-byte length path (>65535)
        byte[] buffer = BuildMaskedFrame(0x81, Encoding.UTF8.GetBytes(new string('a', 65536)), [0x01, 0x02, 0x03, 0x04]);
        WebSocketFrame frame = WebSocketFrame.Decode(buffer);

        Assert.Multiple(
            () => Assert.Equal(WebSocketOpcodeType.Text, frame.Opcode),
            () => Assert.Equal(new string('a', 65536), Encoding.UTF8.GetString(frame.Data)));
    }

    [Fact]
    public void TestCanDecodeClosedConnectionFrame()
    {
        // Empty-payload close frame from client
        byte[] buffer = BuildMaskedFrame(0x88, [], [0x00, 0x00, 0x00, 0x00]);
        WebSocketFrame frame = WebSocketFrame.Decode(buffer);

        Assert.Equal(WebSocketOpcodeType.Close, frame.Opcode);
    }

    [Fact]
    public void TestInvalidFrameLengthThrows()
    {
        Assert.ThrowsAny<ArgumentException>(() => WebSocketFrame.Decode(new byte[] { }));
        Assert.ThrowsAny<ArgumentException>(() => WebSocketFrame.Decode(new byte[] { 0x81 }));
    }

    [Fact]
    public void TestDecodeTruncatedSingleByteLengthFrameThrows()
    {
        // "hello" = 5 bytes; full frame needs 2 (header) + 4 (mask) + 5 (payload) = 11 bytes.
        // Truncate to 10 bytes (missing 1 payload byte).
        byte[] fullFrame = BuildMaskedFrame(0x81, Encoding.UTF8.GetBytes("hello"), [0x12, 0x34, 0x56, 0x78]);
        byte[] truncated = fullFrame[..10];

        ArgumentException exception = Assert.ThrowsAny<ArgumentException>(() => WebSocketFrame.Decode(truncated));
        Assert.Contains("too short", exception.Message);
        Assert.Equal("buffer", exception.ParamName);
    }

    [Fact]
    public void TestDecodeTruncatedTwoByteLengthFrameThrows()
    {
        // 126-byte payload; full frame needs 4 (header) + 4 (mask) + 126 (payload) = 134 bytes.
        // Truncate to 133 bytes (missing 1 payload byte).
        byte[] fullFrame = BuildMaskedFrame(0x81, Encoding.UTF8.GetBytes(new string('a', 126)), [0x01, 0x02, 0x03, 0x04]);
        byte[] truncated = fullFrame[..133];

        ArgumentException exception = Assert.ThrowsAny<ArgumentException>(() => WebSocketFrame.Decode(truncated));
        Assert.Contains("too short", exception.Message);
        Assert.Equal("buffer", exception.ParamName);
    }

    [Fact]
    public void TestDecodeTruncatedEightByteLengthFrameThrows()
    {
        // 65536-byte payload; full frame needs 10 (header) + 4 (mask) + 65536 (payload) = 65550 bytes.
        // Truncate to 65549 bytes (missing 1 payload byte).
        byte[] fullFrame = BuildMaskedFrame(0x81, Encoding.UTF8.GetBytes(new string('a', 65536)), [0x01, 0x02, 0x03, 0x04]);
        byte[] truncated = fullFrame[..65549];

        ArgumentException exception = Assert.ThrowsAny<ArgumentException>(() => WebSocketFrame.Decode(truncated));
        Assert.Contains("too short", exception.Message);
        Assert.Equal("buffer", exception.ParamName);
    }

    [Fact]
    public void TestDecodeBufferTooShortForMaskThrows()
    {
        // Single-byte length path: need at least 6 bytes (2 header + 4 mask). Provide 5.
        byte[] buffer = new byte[] { 0x81, 0x80, 0x12, 0x34, 0x56 }; // opcode, length=0, partial mask

        ArgumentException exception = Assert.ThrowsAny<ArgumentException>(() => WebSocketFrame.Decode(buffer));
        Assert.Contains("too short", exception.Message);
        Assert.Equal("buffer", exception.ParamName);
    }

    [Fact]
    public void TestDecodeBufferWithIncompleteHeaderThrows()
    {
        // Single-byte length path: need at least 6 bytes (2 header + 4 mask). Provide 5.
        byte[] buffer = new byte[] { 0x81, 0xFE, 0x00 }; // opcode, length=126, invalid/incomplete header

        ArgumentException exception = Assert.ThrowsAny<ArgumentException>(() => WebSocketFrame.Decode(buffer));
        Assert.Contains("too short", exception.Message);
        Assert.Equal("buffer", exception.ParamName);
    }

    /// <summary>
    /// Builds a masked WebSocket frame in client-to-server wire format.
    /// The length encoding is chosen automatically based on payload size.
    /// </summary>
    internal static byte[] BuildMaskedFrame(byte firstByte, byte[] payload, byte[] mask)
    {
        List<byte> frame = [firstByte];

        byte[] masked = new byte[payload.Length];
        for (int i = 0; i < payload.Length; i++)
        {
            masked[i] = (byte)(payload[i] ^ mask[i % 4]);
        }

        if (payload.Length > 65535)
        {
            frame.Add(0xFF); // MASK=1, length indicator = 127
            byte[] lenBytes = new byte[sizeof(long)];
            BinaryPrimitives.WriteInt64BigEndian(lenBytes, (long)payload.Length);
            frame.AddRange(lenBytes);
        }
        else if (payload.Length >= 126)
        {
            frame.Add(0xFE); // MASK=1, length indicator = 126
            byte[] lenBytes = new byte[sizeof(ushort)];
            BinaryPrimitives.WriteUInt16BigEndian(lenBytes, (ushort)payload.Length);
            frame.AddRange(lenBytes);
        }
        else
        {
            frame.Add((byte)(0x80 | payload.Length)); // MASK=1, length in low 7 bits
        }

        frame.AddRange(mask);
        frame.AddRange(masked);
        return frame.ToArray();
    }
}

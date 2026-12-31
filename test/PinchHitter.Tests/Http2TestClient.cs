namespace PinchHitter;

using System.Buffers.Binary;
using System.Net.Sockets;
using System.Text;

/// <summary>
/// An HTTP/2 client that gives tests control over each frame, including invalid ones.
/// </summary>
internal sealed class Http2TestClient : IDisposable
{
    public const byte Data = 0x0;
    public const byte Headers = 0x1;
    public const byte Priority = 0x2;
    public const byte ResetStream = 0x3;
    public const byte Settings = 0x4;
    public const byte PushPromise = 0x5;
    public const byte Ping = 0x6;
    public const byte GoAway = 0x7;
    public const byte WindowUpdate = 0x8;
    public const byte Continuation = 0x9;

    public const byte Acknowledge = 0x1;
    public const byte EndStream = 0x1;
    public const byte EndHeaders = 0x4;
    public const byte Padded = 0x8;
    public const byte HasPriority = 0x20;

    private readonly TcpClient tcpClient = new();
    private NetworkStream? stream;

    private NetworkStream Stream => this.stream ?? throw new InvalidOperationException("Not connected");

    public static async Task<Http2TestClient> ConnectAsync(Server server, params byte[][] initialFrames)
    {
        Http2TestClient client = new();
        await client.tcpClient.ConnectAsync("127.0.0.1", server.Port, TestContext.Current.CancellationToken);
        client.stream = client.tcpClient.GetStream();
        await client.SendAsync([Encoding.ASCII.GetBytes("PRI * HTTP/2.0\r\n\r\nSM\r\n\r\n"), CreateFrame(Settings, 0, 0), .. initialFrames]);

        // The server must send its settings before anything else.
        TestFrame settings = await client.ReadFrameAsync();
        Assert.Equal((Settings, 0, 0), (settings.Type, settings.Flags, settings.StreamId));
        return client;
    }

    public static byte[] CreateFrame(byte type, byte flags, int streamId, params byte[] payload)
    {
        byte[] frame = new byte[9 + payload.Length];
        BinaryPrimitives.WriteInt32BigEndian(frame, payload.Length << 8);
        frame[3] = type;
        frame[4] = flags;
        BinaryPrimitives.WriteInt32BigEndian(frame.AsSpan(5), streamId);
        payload.CopyTo(frame, 9);
        return frame;
    }

    /// <summary>
    /// Creates a settings frame that sets the initial number of bytes the client accepts on each stream.
    /// </summary>
    public static byte[] CreateInitialWindowSizeFrame(uint size)
    {
        // The first setting, for the size of the header table, has no effect on the server.
        byte[] payload = [0, 1, 0, 0, 0, 0, 0, 4, 0, 0, 0, 0];
        BinaryPrimitives.WriteUInt32BigEndian(payload.AsSpan(8), size);
        return CreateFrame(Settings, 0, 0, payload);
    }

    public static byte[] CreateWindowUpdateFrame(int streamId, int increment) => CreateFrame(WindowUpdate, 0, streamId, ToBytes(increment));

    public static byte[] CreateRequestFrame(int streamId, string method, string path, bool endStream = true)
    {
        byte flags = (byte)(EndHeaders | (endStream ? EndStream : 0));
        return CreateFrame(Headers, flags, streamId, EncodeHeaders((":method", method), (":scheme", "http"), (":path", path), (":authority", "example.com")));
    }

    public static byte[] EncodeHeaders(params (string Name, string Value)[] headers)
    {
        List<byte> block = [];
        foreach ((string name, string value) in headers)
        {
            block.Add(0);
            block.Add(checked((byte)name.Length));
            block.AddRange(Encoding.UTF8.GetBytes(name));
            block.Add(checked((byte)value.Length));
            block.AddRange(Encoding.UTF8.GetBytes(value));
        }

        return [.. block];
    }

    public static byte[] ToBytes(int value)
    {
        byte[] data = new byte[4];
        BinaryPrimitives.WriteInt32BigEndian(data, value);
        return data;
    }

    public async Task SendAsync(params byte[][] frames)
    {
        await this.Stream.WriteAsync(frames.SelectMany(frame => frame).ToArray(), TestContext.Current.CancellationToken);
    }

    public async Task<TestFrame> ReadFrameAsync()
    {
        byte[] header = await this.ReadAsync(9);
        int length = BinaryPrimitives.ReadInt32BigEndian(header) >> 8;
        return new TestFrame(header[3], header[4], BinaryPrimitives.ReadInt32BigEndian(header.AsSpan(5)), await this.ReadAsync(length));
    }

    /// <summary>
    /// Reads until the server sends a frame of a type, discarding any others.
    /// </summary>
    public async Task<TestFrame> ReadFrameAsync(byte type)
    {
        TestFrame frame;
        do
        {
            frame = await this.ReadFrameAsync();
        }
        while (frame.Type != type);

        return frame;
    }

    /// <summary>
    /// Waits until the server has processed every frame sent so far.
    /// </summary>
    public async Task WaitUntilProcessedAsync()
    {
        await this.SendAsync(CreateFrame(Ping, 0, 0, 1, 2, 3, 4, 5, 6, 7, 8));
        TestFrame reply = await this.ReadFrameAsync(Ping);
        Assert.Equal(Acknowledge, reply.Flags);
        Assert.Equal([1, 2, 3, 4, 5, 6, 7, 8], reply.Payload);
    }

    public async Task WaitForCloseAsync()
    {
        int bytesRead = await this.Stream.ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask().WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(0, bytesRead);
    }

    public void Dispose() => this.tcpClient.Dispose();

    private async Task<byte[]> ReadAsync(int length)
    {
        byte[] data = new byte[length];
        await this.Stream.ReadExactlyAsync(data, TestContext.Current.CancellationToken).AsTask().WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        return data;
    }

    internal sealed record TestFrame(byte Type, byte Flags, int StreamId, byte[] Payload)
    {
        public string Text => Encoding.UTF8.GetString(this.Payload);

        public int ReadInt32(int offset = 0) => BinaryPrimitives.ReadInt32BigEndian(this.Payload.AsSpan(offset));
    }
}

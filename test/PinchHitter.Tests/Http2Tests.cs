namespace PinchHitter;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using static PinchHitter.Http2TestClient;

public class Http2Tests
{
    private const int ProtocolError = 0x1;
    private const int InternalError = 0x2;
    private const int FlowControlError = 0x3;
    private const int StreamClosed = 0x5;
    private const int FrameSizeError = 0x6;
    private const int CompressionError = 0x9;

    /// <summary>
    /// Gets sequences of frames, the last of which is an error, and the error code expected for each.
    /// </summary>
    public static TheoryData<string, byte[][], int> ConnectionErrors => new()
    {
        { "payload too large", [[0x00, 0x40, 0x01, Data, 0, 0, 0, 0, 1]], FrameSizeError },
        { "data on connection", [CreateFrame(Data, 0, 0)], ProtocolError },
        { "data on unopened stream", [CreateFrame(Data, 0, 1)], ProtocolError },
        { "data padding too long", [CreateRequestFrame(1, "POST", "/", false), CreateFrame(Data, Padded, 1, 2, 0)], ProtocolError },
        { "data padding missing", [CreateRequestFrame(1, "POST", "/", false), CreateFrame(Data, Padded, 1)], ProtocolError },
        { "headers on connection", [CreateFrame(Headers, EndHeaders, 0)], ProtocolError },
        { "headers on server stream", [CreateFrame(Headers, EndHeaders, 2)], ProtocolError },
        { "headers priority missing", [CreateFrame(Headers, EndHeaders | HasPriority, 1, 0, 0, 0, 0)], ProtocolError },
        { "headers interrupted", [CreateFrame(Headers, 0, 1), CreateFrame(Ping, 0, 0, new byte[8])], ProtocolError },
        { "continuation without headers", [CreateFrame(Continuation, EndHeaders, 1)], ProtocolError },
        { "continuation on other stream", [CreateFrame(Headers, 0, 1), CreateFrame(Continuation, EndHeaders, 3)], ProtocolError },
        { "trailers without end of stream", [CreateRequestFrame(1, "POST", "/", false), CreateFrame(Headers, EndHeaders, 1)], ProtocolError },
        { "reset of unopened stream", [CreateFrame(ResetStream, 0, 1, ToBytes(0))], ProtocolError },
        { "reset with wrong length", [CreateRequestFrame(1, "POST", "/", false), CreateFrame(ResetStream, 0, 1, 0)], FrameSizeError },
        { "settings on stream", [CreateFrame(Settings, 0, 1)], ProtocolError },
        { "settings with wrong length", [CreateFrame(Settings, 0, 0, 0)], FrameSizeError },
        { "settings initial window too large", [CreateInitialWindowSizeFrame(0x80000000)], FlowControlError },
        { "settings initial window overflows stream", [CreateRequestFrame(1, "POST", "/", false), CreateWindowUpdateFrame(1, int.MaxValue - 65535), CreateInitialWindowSizeFrame(65536)], FlowControlError },
        { "push promise", [CreateFrame(PushPromise, 0, 1)], ProtocolError },
        { "ping on stream", [CreateFrame(Ping, 0, 1, new byte[8])], ProtocolError },
        { "ping with wrong length", [CreateFrame(Ping, 0, 0, new byte[7])], FrameSizeError },
        { "window update with wrong length", [CreateFrame(WindowUpdate, 0, 0, 1)], FrameSizeError },
        { "window update of zero", [CreateWindowUpdateFrame(0, 0)], ProtocolError },
        { "window update on unopened stream", [CreateWindowUpdateFrame(1, 1)], ProtocolError },
        { "window update overflows connection", [CreateWindowUpdateFrame(0, int.MaxValue)], FlowControlError },
        { "window update overflows stream", [CreateRequestFrame(1, "POST", "/", false), CreateWindowUpdateFrame(1, int.MaxValue)], FlowControlError },
        { "header index of zero", [CreateHeadersFrame(0x80)], CompressionError },
        { "header index too large", [CreateHeadersFrame(0xBE)], CompressionError },
        { "header name missing", [CreateHeadersFrame(0x00)], CompressionError },
        { "header name truncated", [CreateHeadersFrame(0x00, 0x02, 0x61)], CompressionError },
        { "header integer truncated", [CreateHeadersFrame(0xFF)], CompressionError },
        { "header integer too large", [CreateHeadersFrame(0xFF, 0xFF, 0xFF, 0xFF, 0xFF, 0x00)], CompressionError },
        { "header table size too large", [CreateHeadersFrame(0x3F, 0xE2, 0x1F)], CompressionError },
        { "header compressed with zero padding", [CreateHeadersFrame(0x00, 0x81, 0x00)], CompressionError },
        { "header compressed with excessive padding", [CreateHeadersFrame(0x00, 0x81, 0xFF)], CompressionError },
        { "header compressed with end of string", [CreateHeadersFrame(0x00, 0x84, 0xFF, 0xFF, 0xFF, 0xFF)], CompressionError },
    };

    /// <summary>
    /// Gets lists of headers that are not valid in a request.
    /// </summary>
    public static TheoryData<string, string[]> MalformedHeaders => new()
    {
        { "missing method", [":path", "/"] },
        { "missing path", [":method", "GET"] },
        { "duplicate pseudo-header", [":method", "GET", ":method", "GET", ":path", "/"] },
        { "pseudo-header after regular header", [":method", "GET", "accept", "*/*", ":path", "/"] },
        { "pseudo-header after cookie", [":method", "GET", "cookie", "a=b", ":path", "/"] },
        { "connection header", [":method", "GET", ":path", "/", "connection", "Upgrade"] },
        { "uppercase name", [":method", "GET", ":path", "/", "Accept", "*/*"] },
        { "line break in name", [":method", "GET", ":path", "/", "a\r\nb", "c"] },
        { "line break in value", [":method", "GET", ":path", "/", "a", "b\r\nc: d"] },
    };

    [Fact]
    public void TestProtocolsDefaultToHttp1()
    {
        Server server = new();
        Assert.Equal(HttpProtocols.Http1, server.Protocols);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(4)]
    public void TestCannotSetInvalidProtocols(int protocols)
    {
        Server server = new();
        Assert.Throws<ArgumentOutOfRangeException>("value", () => server.Protocols = (HttpProtocols)protocols);
    }

    [Fact]
    public async Task TestCannotSetProtocolsOnStartedServer()
    {
        await using Server server = new();
        await server.StartAsync();
        Assert.Throws<InvalidOperationException>(() => server.Protocols = HttpProtocols.Http2);
    }

    [Theory]
    [InlineData(HttpProtocols.Http2)]
    [InlineData(HttpProtocols.Http1AndHttp2)]
    public async Task TestServerCanProcessHttp2Requests(HttpProtocols protocols)
    {
        await using Server server = await StartServerAsync(protocols);
        WebResourceRequestHandler handler = new("hello world");
        RequestHandlingEventArgs? handling = null;
        RequestHandledEventArgs? handled = null;
        handler.OnRequestHandling.AddObserver(e => { handling = e; });
        handler.OnRequestHandled.AddObserver(e => { handled = e; });
        server.RegisterHandler("/", handler);

        using HttpClient client = CreateHttp2Client();
        using HttpResponseMessage response = await client.GetAsync(GetUrl(server, "/"), TestContext.Current.CancellationToken);
        string content = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(HttpStatusCode.OK, response.StatusCode),
            () => Assert.Equal(HttpVersion.Version20, response.Version),
            () => Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType),
            () => Assert.Empty(response.Headers.Connection),
            () => Assert.Equal("hello world", content),
            () => Assert.Equal("HTTP/2", handling?.HttpVersion),
            () => Assert.Equal("HTTP/2", handled?.HttpVersion));
    }

    [Fact]
    public async Task TestServerAcceptingBothProtocolsCanProcessHttp1RequestsAndWebSockets()
    {
        await using Server server = await StartServerAsync(HttpProtocols.Http1AndHttp2);
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));

        using HttpClient client = new();
        using HttpResponseMessage response = await client.GetAsync(GetUrl(server, "/"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpVersion.Version11, response.Version);
        Assert.Equal("hello world", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        Assert.Equal(WebSocketState.Open, socket.State);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", TestContext.Current.CancellationToken);
    }

#if !LIBRARY_NETSTANDARD2_0
    [Theory]
    [InlineData(HttpProtocols.Http2)]
    [InlineData(HttpProtocols.Http1AndHttp2)]
    public async Task TestClientCanNegotiateHttp2OverTls(HttpProtocols protocols)
    {
        await using Server server = await StartSecureServerAsync(protocols);
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        using HttpClient client = CreateHttp2Client();
        using HttpResponseMessage response = await client.GetAsync($"https://localhost:{server.Port}/", TestContext.Current.CancellationToken);
        Assert.Equal(HttpVersion.Version20, response.Version);
        Assert.Equal("hello world", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestClientOfferingBothProtocolsOverTlsUsesHttp2()
    {
        await using Server server = await StartSecureServerAsync(HttpProtocols.Http1AndHttp2);
        using SslStream stream = await ConnectSecurelyAsync(server, SslApplicationProtocol.Http11, SslApplicationProtocol.Http2);
        Assert.Equal(SslApplicationProtocol.Http2, stream.NegotiatedApplicationProtocol);
    }
#else
    [Fact]
    public async Task TestClientOfferingBothProtocolsOverTlsUsesHttp1()
    {
        // The .NET Standard 2.0 version of the library does not negotiate the protocol.
        await using Server server = await StartSecureServerAsync(HttpProtocols.Http1AndHttp2);
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        using HttpClient client = CreateHttp2Client();
        client.DefaultVersionPolicy = HttpVersionPolicy.RequestVersionOrLower;
        using HttpResponseMessage response = await client.GetAsync($"https://localhost:{server.Port}/", TestContext.Current.CancellationToken);
        Assert.Equal(HttpVersion.Version11, response.Version);
        Assert.Equal("hello world", await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }
#endif

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
#if !LIBRARY_NETSTANDARD2_0
    [InlineData(true, true)]
#endif
    public async Task TestRequestUriMatchesUriUsedByClient(bool isSecure, bool isHttp2)
    {
        await using Server server = isSecure ? await StartSecureServerAsync(HttpProtocols.Http1AndHttp2) : await StartServerAsync(HttpProtocols.Http1AndHttp2);
        WebResourceRequestHandler handler = new("hello world");
        Uri? requestUri = null;
        handler.OnRequestHandling.AddObserver(e => { requestUri = e.Uri; });
        server.RegisterHandler("/path", handler);

        using HttpClient client = CreateHttp2Client();
        client.DefaultRequestVersion = isHttp2 ? HttpVersion.Version20 : HttpVersion.Version11;
        Uri uri = new($"{(isSecure ? "https" : "http")}://localhost:{server.Port}/path?q=1");
        using HttpResponseMessage response = await client.GetAsync(uri, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(client.DefaultRequestVersion, response.Version);
        Assert.Equal(uri, requestUri);
    }

    [Theory]
    [InlineData(HttpProtocols.Http1)]
    [InlineData(HttpProtocols.Http1AndHttp2)]
    public async Task TestClientCanNegotiateHttp1OverTls(HttpProtocols protocols)
    {
        // Browsers open WebSocket connections in the same way, by offering only HTTP/1.1.
        await using Server server = await StartSecureServerAsync(protocols);
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        using SslStream stream = await ConnectSecurelyAsync(server, SslApplicationProtocol.Http11);
        await stream.WriteAsync("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n"u8.ToArray(), TestContext.Current.CancellationToken);
        byte[] statusLine = new byte[15];
        await stream.ReadExactlyAsync(statusLine, TestContext.Current.CancellationToken).AsTask().WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Equal("HTTP/1.1 200 OK", Encoding.ASCII.GetString(statusLine));
    }

    [Fact]
    public async Task TestWebSocketCanConnectOverTlsToServerAcceptingBothProtocols()
    {
        await using Server server = await StartSecureServerAsync(HttpProtocols.Http1AndHttp2);
        using ClientWebSocket socket = new();
        socket.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        await socket.ConnectAsync(new Uri($"wss://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        Assert.Equal(WebSocketState.Open, socket.State);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TestServerAcceptingOnlyHttp2ClosesHttp1Connection()
    {
        await using Server server = await StartServerAsync(HttpProtocols.Http2);
        using TcpClient client = new();
        await client.ConnectAsync("127.0.0.1", server.Port, TestContext.Current.CancellationToken);
        await client.GetStream().WriteAsync("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n"u8.ToArray(), TestContext.Current.CancellationToken);
        int bytesRead = await client.GetStream().ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask().WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(0, bytesRead);
        Assert.Contains("Closing connection from a client that is not using HTTP/2", server.Log);
    }

    [Fact]
    public async Task TestServerCanProcessHttp2RequestArrivingInMultipleReads()
    {
        // The buffer is smaller than the preface, the frames, and even their headers.
        await using Server server = new() { Protocols = HttpProtocols.Http1AndHttp2, BufferSize = 5 };
        await server.StartAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        using HttpClient client = CreateHttp2Client();
        Assert.Equal("hello world", await client.GetStringAsync(GetUrl(server, "/"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestServerProcessesRequestsOnOneConnectionConcurrently()
    {
        await using Server server = await StartServerAsync();
        ConcurrentBag<string> connectionIds = [];
        server.OnClientConnected.AddObserver(e => connectionIds.Add(e.ConnectionId));

        // No request can complete until all of them have started.
        const int RequestCount = 5;
        int startedCount = 0;
        TaskCompletionSource allStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        WebResourceRequestHandler handler = new("hello world");
        handler.OnRequestHandling.AddObserver(async e =>
        {
            if (Interlocked.Increment(ref startedCount) == RequestCount)
            {
                allStarted.SetResult();
            }

            await allStarted.Task.WaitAsync(TestSignal.Timeout);
        });
        server.RegisterHandler("/", handler);

        using HttpClient client = CreateHttp2Client();
        string[] contents = await Task.WhenAll(Enumerable.Range(0, RequestCount).Select(_ => client.GetStringAsync(GetUrl(server, "/"), TestContext.Current.CancellationToken)));
        Assert.All(contents, content => Assert.Equal("hello world", content));
        Assert.Single(connectionIds);
    }

    [Fact]
    public async Task TestServerCanReceiveAndSendLargeBodies()
    {
        // These are larger than the amount that either peer initially accepts.
        string requestBody = new('q', 300_000);
        byte[] responseBody = [.. Enumerable.Range(0, 300_000).Select(i => (byte)i)];
        await using Server server = await StartServerAsync();
        WebResourceRequestHandler handler = new(responseBody);
        string? receivedBody = null;
        handler.OnRequestHandling.AddObserver(e => { receivedBody = e.Body; });
        server.RegisterHandler("/", HttpRequestMethod.Post, handler);

        using HttpClient client = CreateHttp2Client();
        using HttpResponseMessage response = await client.PostAsync(GetUrl(server, "/"), new StringContent(requestBody), TestContext.Current.CancellationToken);
        byte[] content = await response.Content.ReadAsByteArrayAsync(TestContext.Current.CancellationToken);
        Assert.Equal(requestBody, receivedBody?.TrimStart('\n'));
        Assert.Equal(responseBody, content);
    }

    [Fact]
    public async Task TestServerCanSendHeadersLargerThanOneFrame()
    {
        string location = "/" + new string('a', 40_000);
        await using Server server = await StartServerAsync();
        server.RegisterHandler("/", new RedirectRequestHandler(location));
        using HttpClient client = CreateHttp2Client();
        using HttpResponseMessage response = await client.GetAsync(GetUrl(server, "/"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
        Assert.Equal(location, response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task TestServerDoesNotSendBodyInResponseToHeadRequest()
    {
        await using Server server = await StartServerAsync();
        server.RegisterHandler("/", HttpRequestMethod.Head, new WebResourceRequestHandler("hello world"));
        using Http2TestClient client = await ConnectAsync(server, CreateRequestFrame(1, "HEAD", "/"));
        TestFrame headers = await client.ReadFrameAsync(Headers);
        Assert.Equal(EndStream | EndHeaders, headers.Flags);
        Assert.Contains("content-length\u000211", headers.Text);
    }

    [Theory]
    [InlineData("expect", "100-continue", true, "200")]
    [InlineData("expect", "other", false, "200")]
    [InlineData("accept", "100-continue", false, "200")]
    [InlineData("expect", "100-Continue", false, "100")]
    public async Task TestServerSendsContinueOnlyWhenClientIsWaiting(string name, string value, bool endStream, string expectedStatus)
    {
        await using Server server = await StartServerAsync();
        server.RegisterHandler("/", HttpRequestMethod.Post, new WebResourceRequestHandler("hello world"));
        byte[] block = EncodeHeaders((":method", "POST"), (":scheme", "http"), (":path", "/"), (":authority", "example.com"), (name, value));
        using Http2TestClient client = await ConnectAsync(server, CreateFrame(Headers, (byte)(EndHeaders | (endStream ? EndStream : 0)), 1, block));
        if (!endStream)
        {
            // Any frame telling the client to continue is sent before this is processed.
            await client.SendAsync(CreateFrame(Data, EndStream, 1, "body"u8.ToArray()));
        }

        TestFrame headers = await client.ReadFrameAsync(Headers);
        Assert.Equal(EndHeaders, headers.Flags);
        Assert.Contains($":status\u0003{expectedStatus}", headers.Text);
    }

    [Fact]
    public async Task TestServerRespondsToUnsupportedMethodWithBadRequest()
    {
        await using Server server = await StartServerAsync();
        using Http2TestClient client = await ConnectAsync(server, CreateRequestFrame(1, "BREW", "/"));
        TestFrame headers = await client.ReadFrameAsync(Headers);
        Assert.Contains(":status\u0003400", headers.Text);
    }

    [Fact]
    public async Task TestEventsRepresentHttp2MessagesInStyleOfHttp1()
    {
        await using Server server = await StartServerAsync();
        server.RegisterHandler("/path", HttpRequestMethod.Post, new WebResourceRequestHandler("hello world"));
        TaskCompletionSource<ServerDataReceivedEventArgs> received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<ServerDataSentEventArgs> sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnDataReceived.AddObserver(received.SetResult);
        server.OnDataSent.AddObserver(sent.SetResult);

        // The host is given twice, and the cookies are split between headers.
        byte[] block = EncodeHeaders((":method", "POST"), (":path", "/path?q=1"), (":authority", "example.com"), ("host", "other"), ("cookie", "a=1"), ("accept", "*/*"), ("cookie", "b=2"));
        using Http2TestClient client = await ConnectAsync(
            server,
            CreateFrame(Headers, EndHeaders, 1, block),
            CreateFrame(Data, 0, 1, "request "u8.ToArray()),
            CreateFrame(Data, EndStream, 1, "body"u8.ToArray()));
        ServerDataReceivedEventArgs receivedData = await received.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        ServerDataSentEventArgs sentData = await sent.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal("POST /path?q=1 HTTP/2\r\nhost: example.com\r\naccept: */*\r\ncookie: a=1; b=2\r\n\r\nrequest body", receivedData.Data),
            () => Assert.Equal(receivedData.Data.Length, receivedData.ByteCount),
            () => Assert.StartsWith("HTTP/2 200 OK\r\nServer: ", sentData.Data),
            () => Assert.EndsWith("\r\nContent-Length: 11\r\n\r\nhello world", sentData.Data),
            () => Assert.Equal(sentData.Data.Length, sentData.ByteCount),
            () => Assert.Contains($"RECV {receivedData.ByteCount} bytes", server.Log),
            () => Assert.Contains($"SEND {sentData.ByteCount} bytes", server.Log));
    }

    [Fact]
    public async Task TestServerCanDecompressHeaders()
    {
        // These are the examples from RFC 7541, appendix C.4. Each depends on those before it.
        List<string> requests = await SendHeaderBlocksAsync(
            "828684418CF1E3C2E5F23A6BA0AB90F4FF",
            "828684BE5886A8EB10649CBF",
            "828785BF408825A849E95BA97D7F8925A849E95BB8E8B4BF");
        Assert.Equal(
            [
                "GET / HTTP/2\r\nhost: www.example.com\r\n\r\n",
                "GET / HTTP/2\r\nhost: www.example.com\r\ncache-control: no-cache\r\n\r\n",
                "GET /index.html HTTP/2\r\nhost: www.example.com\r\ncustom-key: custom-value\r\n\r\n",
            ],
            requests);
    }

    [Fact]
    public async Task TestServerCanDecompressAllPrintableCharacters()
    {
        // The value is every printable ASCII character in order, using the code from RFC 7541, appendix B.
        string value = "53F8FE7FEBFF2AFC7FAFEBFBF9FF7F4B2EC002265A6DC75E7EE7DFFFC83FEFFCFFD4376F5FC187163C997367D1A756BD9B776FE1C797E73FDFFDFFFF0FFE7FF917FFD1C6490B2CD39BA75A29A8F5F6B109B7BF8F3EBDFFFEFF9FFEFFF7";
        List<string> requests = await SendHeaderBlocksAsync("8284" + "0001" + "78" + "DD" + value);
        string expected = string.Concat(Enumerable.Range(32, 95).Select(c => (char)c));
        Assert.Equal([$"GET / HTTP/2\r\nx: {expected}\r\n\r\n"], requests);
    }

    [Fact]
    public async Task TestServerEvictsHeadersFromTableWhenFull()
    {
        // Each entry has a one-byte name and value, so its size is 34, and the table is reduced to hold only two.
        // The value of the first is not valid UTF-8, which must not affect its size.
        List<string> requests = await SendHeaderBlocksAsync(
            "3F25" + "8284" + "400161" + "01FF" + "400162" + "0132",
            "8284" + "BE" + "BF",
            "8284" + "400163" + "0133",
            "8284" + "BE" + "BF");
        Assert.Equal(
            [
                "GET / HTTP/2\r\na: \uFFFD\r\nb: 2\r\n\r\n",
                "GET / HTTP/2\r\nb: 2\r\na: \uFFFD\r\n\r\n",
                "GET / HTTP/2\r\nc: 3\r\n\r\n",
                "GET / HTTP/2\r\nc: 3\r\nb: 2\r\n\r\n",
            ],
            requests);
    }

    [Fact]
    public async Task TestServerSendsNothingAfterConnectionError()
    {
        // The response to a request becomes ready once the server has reported the error, and the server does not
        // close the connection until it has either sent or abandoned that response.
        TaskCompletionSource requestStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource errorReported = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource responseSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ServerTests.ReadTrackingTestServer? server = null;
        server = new()
        {
            Protocols = HttpProtocols.Http1AndHttp2,
            OnWritten = (data) =>
            {
                (data[3] == GoAway ? errorReported : errorReported.Task.IsCompleted ? responseSent : null)?.TrySetResult();
                return Task.CompletedTask;
            },
            OnClosing = () => Task.WaitAny(responseSent.Task, WaitForLogAsync(server!, "HTTP/2 response abandoned because the connection is closing")),
        };
        await using ServerTests.ReadTrackingTestServer disposableServer = server;
        WebResourceRequestHandler handler = new("hello world");
        handler.OnRequestHandling.AddObserver(async (_) =>
        {
            requestStarted.SetResult();
            await errorReported.Task;
        });
        server.RegisterHandler("/", handler);
        await server.StartAsync();
        using Http2TestClient client = await ConnectAsync(server, CreateRequestFrame(1, "GET", "/"));
        await requestStarted.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);

        // The header block refers to a header that does not exist.
        await client.SendAsync(CreateFrame(Headers, EndHeaders | EndStream, 3, 0xBE));
        await AssertConnectionErrorAsync(client, CompressionError);
        Assert.False(responseSent.Task.IsCompleted);
    }

    [Fact]
    public async Task TestServerDoesNotAddHeaderLargerThanTable()
    {
        // The table is reduced to hold nothing, so the header is used but cannot be referred to later.
        await using Server server = await StartServerAsync();
        using Http2TestClient client = await ConnectAsync(server, CreateHeadersFrame(0x20, 0x82, 0x84, 0x40, 0x01, 0x61, 0x01, 0x31));
        TestFrame headers = await client.ReadFrameAsync(Headers);
        Assert.Contains(":status\u0003400", headers.Text);
        await client.SendAsync(CreateFrame(Headers, EndHeaders | EndStream, 3, 0xBE));
        await AssertConnectionErrorAsync(client, CompressionError);
    }

    [Fact]
    public async Task TestServerCanReceivePaddedAndContinuedHeaders()
    {
        await using Server server = await StartServerAsync();
        server.RegisterHandler("/", HttpRequestMethod.Post, new WebResourceRequestHandler("hello world"));
        ConcurrentQueue<string> requests = [];
        server.OnDataReceived.AddObserver(e => requests.Enqueue(e.Data));
        byte[] block = EncodeHeaders((":method", "POST"), (":path", "/"), ("host", "example.com"));
        byte[] trailers = EncodeHeaders(("trailer", "value"));

        // One byte of padding, and five bytes of priority. That flag means nothing for a data frame.
        using Http2TestClient client = await ConnectAsync(
            server,
            CreateFrame(Headers, Padded | HasPriority, 1, [1, 0, 0, 0, 0, 0, .. block[..5], 0]),
            CreateFrame(Continuation, 0, 1, block[5..10]),
            CreateFrame(Continuation, EndHeaders, 1, block[10..]),
            CreateFrame(Data, Padded | HasPriority, 1, [2, .. "body"u8, 0, 0]),
            CreateFrame(Headers, EndHeaders | EndStream, 1, trailers));

        // The server allows all of the data to be replaced, including the padding.
        TestFrame connectionUpdate = await client.ReadFrameAsync(WindowUpdate);
        TestFrame streamUpdate = await client.ReadFrameAsync(WindowUpdate);
        TestFrame response = await client.ReadFrameAsync(Data);
        Assert.Multiple(
            () => Assert.Equal((0, 7), (connectionUpdate.StreamId, connectionUpdate.ReadInt32())),
            () => Assert.Equal((1, 7), (streamUpdate.StreamId, streamUpdate.ReadInt32())),
            () => Assert.Equal("hello world", response.Text),
            () => Assert.Equal(["POST / HTTP/2\r\nhost: example.com\r\n\r\nbody"], requests));
    }

    [Fact]
    public async Task TestServerIgnoresFramesThatNeedNoAction()
    {
        await using Server server = await StartServerAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));

        // Using stream 3 closes stream 1, and frames for a closed stream are not errors.
        using Http2TestClient client = await ConnectAsync(
            server,
            CreateFrame(Settings, Acknowledge, 0),
            CreateFrame(Ping, Acknowledge, 0, new byte[8]),
            CreateFrame(Priority, 0, 1, new byte[5]),
            CreateFrame(0xFF, 0xFF, 1, 1, 2, 3),
            CreateFrame(GoAway, 0, 0, new byte[8]),
            CreateRequestFrame(3, "GET", "/"),
            CreateRequestFrame(1, "GET", "/"),
            CreateWindowUpdateFrame(1, 1),
            CreateFrame(ResetStream, 0, 1, ToBytes(0)),
            CreateFrame(Data, 0, 1),
            CreateFrame(Data, EndStream, 1, 1, 2, 3));
        TestFrame response = await client.ReadFrameAsync(Data);
        Assert.Equal((3, "hello world"), (response.StreamId, response.Text));
        await client.WaitUntilProcessedAsync();
        Assert.DoesNotContain(server.Log, message => message.Contains("error"));
    }

    [Fact]
    public async Task TestServerSendsNoMoreThanStreamAllows()
    {
        await using Server server = await StartServerAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        using Http2TestClient client = await ConnectAsync(server, CreateInitialWindowSizeFrame(5), CreateRequestFrame(1, "GET", "/"));
        TestFrame first = await client.ReadFrameAsync(Data);
        await WaitForLogAsync(server, "HTTP/2 response is waiting for the client to accept more data on stream 1");
        await client.SendAsync(CreateWindowUpdateFrame(1, 3));
        TestFrame second = await client.ReadFrameAsync(Data);

        // Changing the initial size also changes the size for existing streams.
        await client.SendAsync(CreateInitialWindowSizeFrame(100));
        TestFrame third = await client.ReadFrameAsync(Data);
        Assert.Multiple(
            () => Assert.Equal((0, "hello"), (first.Flags, first.Text)),
            () => Assert.Equal((0, " wo"), (second.Flags, second.Text)),
            () => Assert.Equal((EndStream, "rld"), (third.Flags, third.Text)));
    }

    [Fact]
    public async Task TestServerSendsNoMoreThanConnectionAllows()
    {
        await using Server server = await StartServerAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler(new byte[65536]));
        using Http2TestClient client = await ConnectAsync(server, CreateInitialWindowSizeFrame(100_000), CreateRequestFrame(1, "GET", "/"));
        int received = 0;
        while (received < 65535)
        {
            TestFrame frame = await client.ReadFrameAsync(Data);
            Assert.Equal(0, frame.Flags);
            received += frame.Payload.Length;
        }

        Assert.Equal(65535, received);
        await client.SendAsync(CreateWindowUpdateFrame(0, 10));
        TestFrame last = await client.ReadFrameAsync(Data);
        Assert.Equal((EndStream, 1), (last.Flags, last.Payload.Length));
    }

    [Fact]
    public async Task TestClientCanCancelResponseBeingSent()
    {
        await using Server server = await StartServerAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        ConcurrentQueue<string> responses = [];
        server.OnDataSent.AddObserver(e => responses.Enqueue(e.Data));
        using Http2TestClient client = await ConnectAsync(server, CreateInitialWindowSizeFrame(5), CreateRequestFrame(1, "GET", "/"));
        await WaitForLogAsync(server, "HTTP/2 response is waiting for the client to accept more data on stream 1");
        await client.SendAsync(CreateFrame(ResetStream, 0, 1, ToBytes(8)));

        // The connection remains usable.
        await client.SendAsync(CreateInitialWindowSizeFrame(100), CreateRequestFrame(3, "GET", "/"));
        TestFrame response;
        do
        {
            response = await client.ReadFrameAsync(Data);
        }
        while (response.StreamId != 3);

        // Stopping waits for the processing of both requests to complete.
        Assert.Equal("hello world", response.Text);
        await server.StopAsync();
        Assert.Single(responses);
    }

    [Fact]
    public async Task TestClientCanCancelRequestBeingProcessed()
    {
        await using Server server = await StartServerAsync();
        using HeldRequestHandler handler = new();
        server.RegisterHandler("/held", handler);
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        ConcurrentQueue<string> responses = [];
        server.OnDataSent.AddObserver(e => responses.Enqueue(e.Data));
        using Http2TestClient client = await ConnectAsync(server, CreateRequestFrame(1, "GET", "/held"));
        await handler.WaitForRequestAsync();
        await client.SendAsync(CreateFrame(ResetStream, 0, 1, ToBytes(8)));
        await client.WaitUntilProcessedAsync();
        handler.Release();

        // Nothing is sent for the canceled request, and the connection remains usable.
        await client.SendAsync(CreateRequestFrame(3, "GET", "/"));
        TestFrame headers = await client.ReadFrameAsync(Headers);
        TestFrame response = await client.ReadFrameAsync(Data);
        Assert.Equal((3, 3, "hello world"), (headers.StreamId, response.StreamId, response.Text));

        // Stopping waits for the processing of both requests to complete.
        await server.StopAsync();
        Assert.EndsWith("hello world", Assert.Single(responses));
    }

    [Fact]
    public async Task TestServerReportsResponseSentWhenClientClosesStreamAfterReceivingIt()
    {
        // The server does not learn that it has sent the response until after the client has closed the stream.
        TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ServerTests.ReadTrackingTestServer server = new()
        {
            Protocols = HttpProtocols.Http2,
            OnWritten = data => data[3] == Data ? released.Task.WaitAsync(TestSignal.Timeout) : Task.CompletedTask,
        };
        await server.StartAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        TaskCompletionSource<string> sent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnDataSent.AddObserver(e => sent.SetResult(e.Data));

        byte[] request = CreateRequestFrame(1, "GET", "/");
        byte[] reset = CreateFrame(ResetStream, 0, 1, ToBytes(0));
        using Http2TestClient client = await ConnectAsync(server, request);
        TestFrame response = await client.ReadFrameAsync(Data);
        Assert.Equal((EndStream, "hello world"), (response.Flags, response.Text));
        await client.SendAsync(reset);

        // The client also sent the preface and its settings.
        await server.WaitForReadAfterAsync(24 + 9 + request.Length + reset.Length);
        released.SetResult();
        Assert.EndsWith("hello world", await sent.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(Headers)]
    [InlineData(Data)]
    public async Task TestServerDoesNotReportResponseThatCannotBeSent(byte failingType)
    {
        TaskCompletionSource failed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using ServerTests.ReadTrackingTestServer server = new()
        {
            Protocols = HttpProtocols.Http2,
            OnWritten = data =>
            {
                if (data[3] == failingType)
                {
                    failed.SetResult();
                    throw new IOException("Simulated failure to send");
                }

                return Task.CompletedTask;
            },
        };
        await server.StartAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        ConcurrentQueue<string> responses = [];
        server.OnDataSent.AddObserver(e => responses.Enqueue(e.Data));
        using Http2TestClient client = await ConnectAsync(server, CreateRequestFrame(1, "GET", "/"));
        await failed.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);

        // Stopping waits for the processing of the request to complete.
        await server.StopAsync();
        Assert.Empty(responses);
    }

    [Fact]
    public async Task TestServerRespondsWithErrorWhenHttp2HandlerThrows()
    {
        await using Server server = await StartServerAsync();
        using HeldRequestHandler handler = new() { Exception = new InvalidOperationException("Simulated failure") };
        handler.Release();
        server.RegisterHandler("/fail", handler);
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        ConcurrentQueue<string> connectionIds = [];
        server.OnClientConnected.AddObserver(e => connectionIds.Enqueue(e.ConnectionId));

        using HttpClient client = CreateHttp2Client();
        using HttpResponseMessage failure = await client.GetAsync(GetUrl(server, "/fail"), TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.InternalServerError, failure.StatusCode);
        Assert.Contains("500 Internal Server Error", await failure.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
        Assert.Contains("HTTP/2 request failed: Simulated failure", server.Log);

        // The connection remains usable.
        Assert.Equal("hello world", await client.GetStringAsync(GetUrl(server, "/"), TestContext.Current.CancellationToken));
        Assert.Single(connectionIds);
    }

    [Fact]
    public async Task TestServerResetsStreamWhenObserverOfReceivedDataThrows()
    {
        await using Server server = await StartServerAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        server.OnDataReceived.AddObserver(e =>
        {
            if (e.Data.StartsWith("GET /fail "))
            {
                throw new InvalidOperationException("Simulated failure");
            }
        });
        using Http2TestClient client = await ConnectAsync(server, CreateRequestFrame(1, "GET", "/fail"));
        TestFrame reset = await client.ReadFrameAsync(ResetStream);
        Assert.Equal((1, InternalError), (reset.StreamId, reset.ReadInt32()));
        Assert.Contains("Closing HTTP/2 stream after an error: Simulated failure", server.Log);

        // Only the one request is affected.
        await client.SendAsync(CreateRequestFrame(3, "GET", "/"));
        TestFrame response = await client.ReadFrameAsync(Data);
        Assert.Equal((3, "hello world"), (response.StreamId, response.Text));
    }

    [Fact]
    public async Task TestServerDoesNotResetStreamWhenObserverOfSentDataThrows()
    {
        // The response has already been sent, so there is nothing to reset.
        await using Server server = await StartServerAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        server.OnDataSent.AddObserver((ServerDataSentEventArgs _) => throw new InvalidOperationException("Simulated failure"));
        using Http2TestClient client = await ConnectAsync(server, CreateRequestFrame(1, "GET", "/"));
        TestFrame response = await client.ReadFrameAsync(Data);
        Assert.Equal((EndStream, "hello world"), (response.Flags, response.Text));
        await WaitForLogAsync(server, "Closing HTTP/2 stream after an error: Simulated failure");
        await client.SendAsync(CreateFrame(Ping, 0, 0, new byte[8]));
        TestFrame next;
        do
        {
            next = await client.ReadFrameAsync();
            Assert.NotEqual(ResetStream, next.Type);
        }
        while (next.Type != Ping);
    }

    [Theory]
    [MemberData(nameof(MalformedHeaders))]
    public async Task TestServerResetsStreamForMalformedRequest(string description, string[] headers)
    {
        await using Server server = await StartServerAsync();
        byte[] block = EncodeHeaders([.. headers.Chunk(2).Select(pair => (pair[0], pair[1]))]);
        using Http2TestClient client = await ConnectAsync(server, CreateFrame(Headers, EndHeaders | EndStream, 1, block));
        TestFrame reset = await client.ReadFrameAsync(ResetStream);
        Assert.True((1, ProtocolError) == (reset.StreamId, reset.ReadInt32()), description);
        await client.WaitUntilProcessedAsync();
    }

    [Theory]
    [MemberData(nameof(ConnectionErrors))]
    public async Task TestServerClosesConnectionAfterProtocolViolation(string description, byte[][] frames, int errorCode)
    {
        await using Server server = await StartServerAsync();
        using Http2TestClient client = await ConnectAsync(server, frames);
        await AssertConnectionErrorAsync(client, errorCode, description);
    }

    [Theory]
    [InlineData(Data)]
    [InlineData(Headers)]
    public async Task TestServerClosesConnectionWhenFrameFollowsEndOfRequest(byte type)
    {
        await using Server server = await StartServerAsync();
        using HeldRequestHandler handler = new();
        server.RegisterHandler("/", handler);
        using Http2TestClient client = await ConnectAsync(server, CreateRequestFrame(1, "GET", "/"));
        await handler.WaitForRequestAsync();
        await client.SendAsync(CreateFrame(type, EndHeaders, 1));
        await AssertConnectionErrorAsync(client, StreamClosed);
    }

    [Fact]
    public async Task TestServerCanInitiateCloseForHttp2Connection()
    {
        await using Server server = await StartServerAsync();
        TaskCompletionSource<string> connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        SemaphoreSlim disconnected = new(0);
        server.OnClientConnected.AddObserver(e => connected.SetResult(e.ConnectionId));
        server.OnClientDisconnected.AddObserver(e => { disconnected.Release(); });
        using HeldRequestHandler handler = new();
        server.RegisterHandler("/", handler);
        ConcurrentQueue<string> responses = [];
        server.OnDataSent.AddObserver(e => responses.Enqueue(e.Data));

        using Http2TestClient client = await ConnectAsync(server, CreateRequestFrame(1, "GET", "/"));
        await handler.WaitForRequestAsync();
        await client.WaitUntilProcessedAsync();
        string connectionId = await connected.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);

        // The connection closes immediately, without announcing it, even though a request is being processed.
        Task disconnectTask = server.DisconnectAsync(connectionId);
        await client.WaitForCloseAsync();

        // The connection is not reported as closed until processing is complete, and the response is abandoned.
        Assert.Equal(0, disconnected.CurrentCount);
        handler.Release();
        await disconnectTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        await disconnected.WaitForSignalAsync();
        Assert.Empty(responses);
    }

    [Fact]
    public async Task TestCannotSendWebSocketDataToHttp2Connection()
    {
        await using Server server = await StartServerAsync();
        TaskCompletionSource<string> connected = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnClientConnected.AddObserver(e => connected.SetResult(e.ConnectionId));
        using Http2TestClient client = await ConnectAsync(server);
        string connectionId = await connected.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        PinchHitterException exception = await Assert.ThrowsAsync<PinchHitterException>(() => server.SendWebSocketDataAsync(connectionId, "data"));
        Assert.Contains("uses HTTP/2", exception.Message);
        await client.WaitUntilProcessedAsync();
    }

    private static async Task<Server> StartServerAsync(HttpProtocols protocols = HttpProtocols.Http2)
    {
        Server server = new() { Protocols = protocols };
        await server.StartAsync();
        return server;
    }

    private static async Task<Server> StartSecureServerAsync(HttpProtocols protocols)
    {
        Server server = new() { Protocols = protocols, Certificate = ServerTests.CreateTestCertificate() };
        await server.StartAsync();
        return server;
    }

    private static async Task<SslStream> ConnectSecurelyAsync(Server server, params SslApplicationProtocol[] protocols)
    {
        TcpClient client = new();
        await client.ConnectAsync("127.0.0.1", server.Port, TestContext.Current.CancellationToken);
        SslStream stream = new(client.GetStream(), leaveInnerStreamOpen: false);
        SslClientAuthenticationOptions options = new()
        {
            TargetHost = "localhost",
            ApplicationProtocols = [.. protocols],
            RemoteCertificateValidationCallback = (_, _, _, _) => true,
        };
        await stream.AuthenticateAsClientAsync(options, TestContext.Current.CancellationToken).WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        return stream;
    }

    private static string GetUrl(Server server, string path) => $"http://localhost:{server.Port}{path}";

    private static HttpClient CreateHttp2Client() => new(new HttpClientHandler()
    {
        AllowAutoRedirect = false,
        ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
    })
    {
        DefaultRequestVersion = HttpVersion.Version20,
        DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
    };

    private static byte[] CreateHeadersFrame(params byte[] block) => CreateFrame(Headers, EndHeaders | EndStream, 1, block);

    /// <summary>
    /// Sends requests in turn on one connection, and returns their representations as received by the server.
    /// </summary>
    private static async Task<List<string>> SendHeaderBlocksAsync(params string[] blocks)
    {
        await using Server server = await StartServerAsync();
        ConcurrentQueue<string> requests = [];
        server.OnDataReceived.AddObserver(e => requests.Enqueue(e.Data));
        using Http2TestClient client = await ConnectAsync(server);
        int streamId = 1;
        foreach (string block in blocks)
        {
            await client.SendAsync(CreateFrame(Headers, EndHeaders | EndStream, streamId, Convert.FromHexString(block)));
            await client.ReadFrameAsync(Headers);
            streamId += 2;
        }

        return [.. requests];
    }

    private static async Task AssertConnectionErrorAsync(Http2TestClient client, int errorCode, string description = "")
    {
        TestFrame goAway = await client.ReadFrameAsync(GoAway);
        Assert.True(errorCode == goAway.ReadInt32(4), $"Expected error {errorCode} but was {goAway.ReadInt32(4)} {description}");
        await client.WaitForCloseAsync();
    }

    private static async Task WaitForLogAsync(Server server, string message)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(TestSignal.Timeout);
        while (!server.Log.Contains(message))
        {
            await Task.Delay(TimeSpan.FromMilliseconds(5), timeout.Token);
        }
    }

    /// <summary>
    /// Holds each request until released. Disposing it releases any requests, so that the server can stop.
    /// </summary>
    private sealed class HeldRequestHandler() : HttpRequestHandler("held"u8.ToArray()), IDisposable
    {
        private readonly TaskCompletionSource received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Exception? Exception { get; init; }

        public Task WaitForRequestAsync() => this.received.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);

        public void Release() => this.released.TrySetResult();

        public void Dispose() => this.Release();

        protected override async Task<HttpResponse> ProcessRequestAsync(HttpRequest request)
        {
            this.received.TrySetResult();
            await this.released.Task;
            return this.Exception is null ? this.CreateHttpResponse(request.Id, HttpStatusCode.OK) : throw this.Exception;
        }
    }
}

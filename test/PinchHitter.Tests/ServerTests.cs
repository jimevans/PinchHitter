namespace PinchHitter;

using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

public class ServerTests
{
    [Fact]
    public async Task TestServerCanProcessHttpRequests()
    {
        await using Server server = new();
        await server.StartAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        using HttpClient client = new();
        HttpResponseMessage responseMessage = await client.GetAsync($"http://localhost:{server.Port}/", TestContext.Current.CancellationToken);
        string responseContent = await responseMessage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(HttpStatusCode.OK, responseMessage.StatusCode),
            () => Assert.Contains("hello world", responseContent));
    }

    [Fact]
    public async Task TestCanInterceptIncomingHttpRequests()
    {
        await using Server server = new();
        await server.StartAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));

        string receivedData = string.Empty;
        server.OnDataReceived.AddObserver((e) =>
        {
            receivedData = e.Data;
        });
        using HttpClient client = new();
        HttpResponseMessage responseMessage = await client.GetAsync($"http://localhost:{server.Port}/", TestContext.Current.CancellationToken);
        string responseContent = await responseMessage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.StartsWith("GET / HTTP/1.1", receivedData);
    }

    [Fact]
    public async Task TestCanInterceptIncomingHttpResponses()
    {
        await using Server server = new();
        await server.StartAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));

        TaskCompletionSource<ClientConnectionEventArgs> connectionTaskCompletionSource = new();
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionTaskCompletionSource.SetResult(e);
        });

        TaskCompletionSource<ServerDataSentEventArgs> dataSentTaskCompletionSource = new();
        server.OnDataSent.AddObserver((e) =>
        {
            dataSentTaskCompletionSource.SetResult(e);
        });

        using HttpClient client = new();
        HttpResponseMessage responseMessage = await client.GetAsync($"http://localhost:{server.Port}/", TestContext.Current.CancellationToken);
        ClientConnectionEventArgs connection = await connectionTaskCompletionSource.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        ServerDataSentEventArgs dataSent = await dataSentTaskCompletionSource.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        string responseContent = await responseMessage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal(connection.ConnectionId, dataSent.ConnectionId);
        Assert.StartsWith("HTTP/1.1 200 OK", dataSent.Data);
    }

    [Fact]
    public async Task TestServerCanInitiateCloseForHttpConnection()
    {
        await using Server server = new();
        await server.StartAsync();
        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        SemaphoreSlim disconnectionEvent = new(0);
        server.OnClientDisconnected.AddObserver((e) =>
        {
            if (e.ConnectionId == connectionId)
            {
                disconnectionEvent.Release();
            }
        });

        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        using HttpClient client = new();
        HttpResponseMessage responseMessage = await client.GetAsync($"http://localhost:{server.Port}/", TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        string responseContent = await responseMessage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);

        await server.DisconnectAsync(connectionId);
        await disconnectionEvent.WaitForSignalAsync();
        await Assert.ThrowsAnyAsync<PinchHitterException>(async () => await server.DisconnectAsync(connectionId));
    }

    [Fact]
    public async Task TestConnectionReceiveDataLoopHandlesOperationCanceledException()
    {
        // Add an observer that throws OperationCanceledException when data is received.
        // This deterministically exercises the catch (OperationCanceledException) path
        // in ClientConnection.ReceiveDataAsync for code coverage.
        await using Server server = new();
        await server.StartAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));

        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        SemaphoreSlim disconnectionEvent = new(0);
        server.OnClientDisconnected.AddObserver((e) =>
        {
            if (e.ConnectionId == connectionId)
            {
                disconnectionEvent.Release();
            }
        });

        server.OnDataReceived.AddObserver(_ => throw new OperationCanceledException());

        using HttpClient client = new();
        try
        {
            _ = await client.GetAsync($"http://localhost:{server.Port}/", TestContext.Current.CancellationToken);
        }
        catch (HttpRequestException)
        {
            // Expected: connection closed abruptly when observer threw.
        }

        await disconnectionEvent.WaitForSignalAsync();
    }

    [Theory]
    [InlineData(typeof(InvalidOperationException))]
    [InlineData(typeof(OperationCanceledException))]
    [InlineData(typeof(IOException))]
    [InlineData(typeof(ObjectDisposedException))]
    public async Task TestServerRespondsWithErrorWhenHandlerThrows(Type exceptionType)
    {
        Exception exception = (Exception)Activator.CreateInstance(exceptionType, "Simulated failure")!;
        await using Server server = new();
        await server.StartAsync();
        ConcurrentQueue<string> connectionIds = [];
        server.OnClientConnected.AddObserver((e) => connectionIds.Enqueue(e.ConnectionId));
        WebResourceRequestHandler failingHandler = new("never sent");
        failingHandler.OnRequestHandling.AddObserver((RequestHandlingEventArgs _) => throw exception);
        server.RegisterHandler("/fail", failingHandler);
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));

        using HttpClient client = new() { Timeout = TestSignal.Timeout };
        using HttpResponseMessage failure = await client.GetAsync($"http://localhost:{server.Port}/fail", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.InternalServerError, failure.StatusCode);
        Assert.Contains($"HTTP/1.1 request failed: {exception.Message}", server.Log);

        // The connection remains usable.
        Assert.Equal("hello world", await client.GetStringAsync($"http://localhost:{server.Port}/", TestContext.Current.CancellationToken));
        Assert.Single(connectionIds);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(1024)]
    public async Task TestServerCanProcessRequestsWithChunkedBodies(int bufferSize)
    {
        await using Server server = new() { BufferSize = bufferSize };
        await server.StartAsync();
        ConcurrentQueue<string> bodies = [];
        WebResourceRequestHandler handler = new("hello world");
        handler.OnRequestHandling.AddObserver((e) => bodies.Enqueue(e.Body));
        server.RegisterHandler("/", HttpRequestMethod.Post, handler);

        // The length of JSON content is not known in advance, so it is sent in chunks. The second request
        // shows that all of the first was recognized, as both use the same connection.
        using HttpClient client = new() { Timeout = TestSignal.Timeout };
        foreach (string value in new[] { "first", new string('x', 20_000) })
        {
            using HttpResponseMessage response = await client.PostAsJsonAsync($"http://localhost:{server.Port}/", value, TestContext.Current.CancellationToken);
            Assert.True(response.RequestMessage?.Headers.TransferEncodingChunked);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        Assert.Equal(["\"first\"", $"\"{new string('x', 20_000)}\""], bodies);
    }

    [Theory]
    [InlineData("Transfer-Encoding: chunked", "4\r\nbody\r\n0\r\n\r\n", "body")]
    [InlineData("transfer-encoding: gzip, Chunked", "4\r\nbody\r\n0\r\n\r\n", "body")]
    [InlineData("Transfer-Encoding: gzip\r\nTransfer-Encoding: chunked", "4\r\nbody\r\n0\r\n\r\n", "body")]
    [InlineData("Content-Length: 1\r\nTransfer-Encoding: chunked", "4\r\nbody\r\n0\r\n\r\n", "body")]
    [InlineData("Transfer-Encoding: chunked", "0\r\n\r\n", "")]
    [InlineData("Transfer-Encoding: chunked", "A;name=value\r\n0123456789\r\n1 \r\na\r\n00\r\nTrailer: value\r\nOther: value\r\n\r\n", "0123456789a")]
    [InlineData("Transfer-Encoding: chunked", "4\r\n0\r\n\r\r\n0\r\n\r\n", "0\n\r")]
    [InlineData("Content-Length: 4", "body", "body")]
    [InlineData("Content-Length: -1", "", "")]
    [InlineData("X-Name: \u00e9\u00e9\u00e9\r\nContent-Length: 4", "body", "body")]
    public async Task TestServerRecognizesEndOfRequest(string headers, string content, string expectedBody)
    {
        string request = $"POST / HTTP/1.1\r\nHost: example.com\r\n{headers}\r\n\r\n{content}";
        await using Server server = new();
        await server.StartAsync();
        ConcurrentQueue<string> bodies = [];
        WebResourceRequestHandler handler = new("hello world");
        handler.OnRequestHandling.AddObserver((e) => bodies.Enqueue(e.Body));
        server.RegisterHandler("/", HttpRequestMethod.Post, handler);
        server.RegisterHandler("/", new WebResourceRequestHandler("second response"));
        ConcurrentQueue<string> received = [];
        server.OnDataReceived.AddObserver((e) => received.Enqueue(e.Data));

        using TcpClient client = new();
        await client.ConnectAsync("127.0.0.1", server.Port, TestContext.Current.CancellationToken);
        string responses = await ExchangeAsync(client, $"{request}GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", "second response");
        Assert.Contains("hello world", responses);
        Assert.Equal([expectedBody], bodies);

        // The event provides the data as it was received.
        Assert.Equal([request, "GET / HTTP/1.1\r\nHost: example.com\r\n\r\n"], received);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task TestServerProvidesExactContentOfBinaryRequestBody(bool isHttp2, bool isChunked)
    {
        await using Server server = new() { Protocols = HttpProtocols.Http1AndHttp2 };
        await server.StartAsync();
        byte[]? received = null;
        WebResourceRequestHandler handler = new("hello world");
        handler.OnRequestHandling.AddObserver((e) => { received = e.BodyBytes.ToArray(); });
        server.RegisterHandler("/", HttpRequestMethod.Post, handler);

        // Includes line breaks, and data that is not valid text.
        byte[] content = [.. "\r\n\r\na\r\nb\n"u8, .. Enumerable.Range(0, 256).Select(i => (byte)i), .. "\r\n"u8];
        using HttpClient client = new() { Timeout = TestSignal.Timeout };
        using HttpRequestMessage request = new(HttpMethod.Post, $"http://localhost:{server.Port}/")
        {
            Content = new ByteArrayContent(content),
            Version = isHttp2 ? HttpVersion.Version20 : HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Headers.TransferEncodingChunked = isChunked;
        using HttpResponseMessage response = await client.SendAsync(request, TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(content, received);
    }

    [Theory]
    [InlineData("/", "close", "200 OK")]
    [InlineData("/", "TE, Close", "200 OK")]
    [InlineData("/missing", "close", "404 Not Found")]
    [InlineData("/failing", "close", "500 Internal Server Error")]
    [InlineData("/closing", "keep-alive", "200 OK")]
    public async Task TestServerClosesConnectionAfterResponseWhenRequested(string path, string connectionHeader, string expectedStatus)
    {
        await using Server server = new();
        await server.StartAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("</html>"));
        server.RegisterHandler("/closing", new ConnectionClosingRequestHandler());
        WebResourceRequestHandler failingHandler = new("</html>");
        failingHandler.OnRequestHandling.AddObserver((Action<RequestHandlingEventArgs>)(_ => throw new InvalidOperationException("Simulated failure")));
        server.RegisterHandler("/failing", failingHandler);
        using TcpClient client = new();
        await client.ConnectAsync("127.0.0.1", server.Port, TestContext.Current.CancellationToken);
        string response = await ExchangeAsync(client, $"GET {path} HTTP/1.1\r\nHost: example.com\r\nConnection: {connectionHeader}\r\n\r\n", "</html>");
        Assert.StartsWith($"HTTP/1.1 {expectedStatus}\r\n", response);
        Assert.Contains("\r\nConnection: close\r\n", response);
        int bytesRead = await client.GetStream().ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask().WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(0, bytesRead);
    }

    [Fact]
    public async Task TestRequestHandledEventReportsThatConnectionWillClose()
    {
        await using Server server = new();
        await server.StartAsync();
        WebResourceRequestHandler handler = new("hello world");
        string? connectionHeader = null;
        handler.OnRequestHandled.AddObserver((e) => { connectionHeader = Assert.Single(e.Headers["Connection"]); });
        server.RegisterHandler("/", handler);
        using HttpClient client = new() { Timeout = TestSignal.Timeout };
        client.DefaultRequestHeaders.ConnectionClose = true;
        Assert.Equal("hello world", await client.GetStringAsync($"http://localhost:{server.Port}/", TestContext.Current.CancellationToken));
        Assert.Equal("close", connectionHeader);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TestServerTellsWaitingClientToSendRequestBody(bool isHttp2)
    {
        await using Server server = new() { Protocols = HttpProtocols.Http1AndHttp2 };
        await server.StartAsync();
        ConcurrentQueue<string> bodies = [];
        WebResourceRequestHandler handler = new("hello world");
        handler.OnRequestHandling.AddObserver((e) => bodies.Enqueue(e.Body));
        server.RegisterHandler("/", HttpRequestMethod.Post, handler);
        ConcurrentQueue<string> sent = [];
        server.OnDataSent.AddObserver((e) => sent.Enqueue(e.Data));

        // By default, the client sends the body anyway after a time. This one waits until it is told to.
        using SocketsHttpHandler clientHandler = new() { Expect100ContinueTimeout = Timeout.InfiniteTimeSpan };
        using HttpClient client = new(clientHandler)
        {
            Timeout = TestSignal.Timeout,
            DefaultRequestVersion = isHttp2 ? HttpVersion.Version20 : HttpVersion.Version11,
            DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        client.DefaultRequestHeaders.ExpectContinue = true;

        // The client must be told for each request, and not only for the first on a connection.
        foreach (string body in new[] { "first", "second" })
        {
            using HttpResponseMessage response = await client.PostAsync($"http://localhost:{server.Port}/", new StringContent(body), TestContext.Current.CancellationToken);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        await server.StopAsync();
        Assert.Equal(["first", "second"], bodies);
        Assert.All(sent, data => Assert.Contains(" 200 OK\r\n", data));
    }

    [Theory]
    [InlineData("HTTP/1.1", "Expect: 100-Continue", "HTTP/1.1 100 Continue\r\n\r\nHTTP/1.1 200 OK\r\n")]
    [InlineData("HTTP/1.1", "Expect: other", "HTTP/1.1 200 OK\r\n")]
    [InlineData("HTTP/1.1", "Accept: */*", "HTTP/1.1 200 OK\r\n")]
    [InlineData("HTTP/1.0", "Expect: 100-continue", "HTTP/1.1 200 OK\r\n")]
    public async Task TestServerSendsContinueOnceAndOnlyWhenExpected(string version, string header, string expectedStart)
    {
        await using ReadTrackingTestServer server = new();
        await server.StartAsync();
        server.RegisterHandler("/", HttpRequestMethod.Post, new WebResourceRequestHandler("hello world"));
        using TcpClient client = new() { NoDelay = true };
        await client.ConnectAsync("127.0.0.1", server.Port, TestContext.Current.CancellationToken);

        // Each part is processed before the next is sent.
        string head = $"POST / {version}\r\nHost: example.com\r\nContent-Length: 4\r\n{header}\r\n\r\n";
        int sentLength = 0;
        foreach (string part in new[] { head[..20], head[20..], "bo" })
        {
            await client.GetStream().WriteAsync(Encoding.UTF8.GetBytes(part), TestContext.Current.CancellationToken);
            sentLength += part.Length;
            await server.WaitForReadAfterAsync(sentLength);
        }

        string response = await ExchangeAsync(client, "dy", "hello world");
        Assert.StartsWith(expectedStart, response);
    }

    [Fact]
    public async Task TestServerDoesNotSendContinueWhenBodyIsAlreadyReceived()
    {
        await using Server server = new();
        await server.StartAsync();
        server.RegisterHandler("/", HttpRequestMethod.Post, new WebResourceRequestHandler("hello world"));
        using TcpClient client = new();
        await client.ConnectAsync("127.0.0.1", server.Port, TestContext.Current.CancellationToken);
        string response = await ExchangeAsync(client, "POST / HTTP/1.1\r\nHost: example.com\r\nContent-Length: 4\r\nExpect: 100-continue\r\n\r\nbody", "hello world");
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", response);
    }

    [Fact]
    public async Task TestServerCanDecodeCharacterSplitBetweenChunks()
    {
        await using Server server = new();
        await server.StartAsync();
        string? body = null;
        WebResourceRequestHandler handler = new("hello world");
        handler.OnRequestHandling.AddObserver((e) => { body = e.Body; });
        server.RegisterHandler("/", HttpRequestMethod.Post, handler);
        using TcpClient client = new();
        await client.ConnectAsync("127.0.0.1", server.Port, TestContext.Current.CancellationToken);
        byte[] request = [.. "POST / HTTP/1.1\r\nHost: example.com\r\nTransfer-Encoding: chunked\r\n\r\n1\r\n"u8, 0xC3, .. "\r\n1\r\n"u8, 0xA9, .. "\r\n0\r\n\r\n"u8];
        await ExchangeAsync(client, request, "hello world");
        Assert.Equal("\u00e9", body);
    }

    [Fact]
    public async Task TestServerClosesConnectionWhenProcessingRequestWithoutRecognizableEndFails()
    {
        await using Server server = new(0, new FailingRequestProcessor());
        await server.StartAsync();
        using TcpClient client = new();
        await client.ConnectAsync("127.0.0.1", server.Port, TestContext.Current.CancellationToken);
        string response = await ExchangeAsync(client, "POST / HTTP/1.1\r\nHost: example.com\r\nTransfer-Encoding: gzip\r\n\r\nbody", "</html>");
        Assert.StartsWith("HTTP/1.1 500 Internal Server Error\r\n", response);
        int bytesRead = await client.GetStream().ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask().WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(0, bytesRead);
    }

    [Theory]
    [InlineData("chunked", "x\r\n")]
    [InlineData("chunked", "\r\n")]
    [InlineData("chunked", "-1\r\n")]
    [InlineData("chunked", "FFFFFFFF\r\n")]
    [InlineData("chunked", "4\r\nbody!!")]
    [InlineData("gzip", "body")]
    public async Task TestServerRejectsRequestWithoutRecognizableEnd(string transferEncoding, string content)
    {
        await using Server server = new();
        await server.StartAsync();
        server.RegisterHandler("/", HttpRequestMethod.Post, new WebResourceRequestHandler("hello world"));
        using TcpClient client = new();
        await client.ConnectAsync("127.0.0.1", server.Port, TestContext.Current.CancellationToken);
        string response = await ExchangeAsync(client, $"POST / HTTP/1.1\r\nHost: example.com\r\nTransfer-Encoding: {transferEncoding}\r\n\r\n{content}", "</html>");
        Assert.StartsWith("HTTP/1.1 400 Bad Request\r\n", response);
        Assert.Contains("\r\nConnection: close\r\n", response);
        int bytesRead = await client.GetStream().ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask().WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(0, bytesRead);
    }

    [Theory]
    [InlineData("/", "Host: example.com\r\n", "200 OK")]
    [InlineData("/missing", "Host: example.com\r\n", "404 Not Found")]
    [InlineData("/get", "Host: example.com\r\n", "405 Method Not Allowed")]
    [InlineData("/fail", "Host: example.com\r\n", "500 Internal Server Error")]
    [InlineData("/", "", "400 Bad Request")]
    public async Task TestServerDoesNotSendBodyInResponseToHeadRequest(string path, string headers, string expectedStatus)
    {
        await using Server server = new();
        await server.StartAsync();
        WebResourceRequestHandler failingHandler = new("never sent");
        failingHandler.OnRequestHandling.AddObserver((RequestHandlingEventArgs _) => throw new InvalidOperationException("Simulated failure"));
        server.RegisterHandler("/", HttpRequestMethod.Head, new WebResourceRequestHandler("hello world"));
        server.RegisterHandler("/fail", HttpRequestMethod.Head, failingHandler);
        server.RegisterHandler("/get", new WebResourceRequestHandler("second response"));
        ConcurrentQueue<string> sent = [];
        server.OnDataSent.AddObserver((e) => sent.Enqueue(e.Data));

        using TcpClient client = new();
        await client.ConnectAsync("127.0.0.1", server.Port, TestContext.Current.CancellationToken);
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(Encoding.UTF8.GetBytes($"HEAD {path} HTTP/1.1\r\n{headers}\r\nGET /get HTTP/1.1\r\nHost: example.com\r\n\r\n"), TestContext.Current.CancellationToken);
        StringBuilder received = new();
        byte[] buffer = new byte[1024];
        while (!received.ToString().EndsWith("second response"))
        {
            int bytesRead = await stream.ReadAsync(buffer, TestContext.Current.CancellationToken).AsTask().WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
            Assert.NotEqual(0, bytesRead);
            received.Append(Encoding.UTF8.GetString(buffer, 0, bytesRead));
        }

        // The second response must immediately follow the headers of the first, which still describe the body.
        string[] parts = received.ToString().Split("\r\n\r\n");
        Assert.Equal(3, parts.Length);
        Assert.StartsWith($"HTTP/1.1 {expectedStatus}\r\n", parts[0]);
        Assert.Matches("Content-Length: [1-9]", parts[0]);
        Assert.StartsWith("HTTP/1.1 200 OK\r\n", parts[1]);
        Assert.True(sent.TryPeek(out string? firstSent));
        Assert.Equal(parts[0] + "\r\n\r\n", firstSent);
    }

    [Fact]
    public async Task TestServerRejectsWebSocketConnectionWhenProcessorThrows()
    {
        await using Server server = new(0, new FailingRequestProcessor());
        await server.StartAsync();
        using ClientWebSocket socket = new();
        socket.Options.CollectHttpResponseDetails = true;
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken).WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken));
        Assert.Equal(HttpStatusCode.InternalServerError, socket.HttpStatusCode);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TestServerClosesConnectionWhenObserverThrows(bool isThrownOnConnection)
    {
        await using Server server = new();
        await server.StartAsync();
        SemaphoreSlim disconnectionEvent = new(0);
        server.OnClientDisconnected.AddObserver((e) => { disconnectionEvent.Release(); });
        if (isThrownOnConnection)
        {
            server.OnClientConnected.AddObserver((ClientConnectionEventArgs _) => throw new InvalidOperationException("Simulated failure"));
        }
        else
        {
            server.OnDataReceived.AddObserver((ServerDataReceivedEventArgs _) => throw new InvalidOperationException("Simulated failure"));
        }

        using HttpClient client = new() { Timeout = TestSignal.Timeout };
        await Assert.ThrowsAsync<HttpRequestException>(() => client.GetAsync($"http://localhost:{server.Port}/", TestContext.Current.CancellationToken));
        await disconnectionEvent.WaitForSignalAsync();
        Assert.Contains("Closing connection after an error: Simulated failure", server.Log);
    }

    [Fact]
    public async Task TestShutdownWithoutReceivingRequest()
    {
        await using Server server = new();
        await server.StartAsync();
        await server.StopAsync();
    }

    [Fact]
    public async Task TestCanStartAsync()
    {
        await using Server localServer = new();
        await localServer.StartAsync();
    }

    [Fact]
    public async Task TestCallingStartAsyncMultipleTimesThrows()
    {
        await using Server localServer = new();
        await localServer.StartAsync();
        await Assert.ThrowsAnyAsync<InvalidOperationException>(async () => await localServer.StartAsync());
    }

    [Fact]
    public async Task TestCanStartAsyncAfterStopAsync()
    {
        await using Server localServer = new();
        await localServer.StartAsync();
        await localServer.StopAsync();
        await localServer.StartAsync();
    }

    [Fact]
    public async Task TestCanStopAsync()
    {
        await using Server server = new();
        await server.StartAsync();
        await server.StopAsync();
    }

    [Fact]
    public async Task TestCanCallStopAsyncMultipleTimes()
    {
        await using Server server = new();
        await server.StartAsync();
        await server.StopAsync();
        await server.StopAsync();
    }

    [Fact]
    public async Task TestCanDisposeAsync()
    {
        await using Server server = new();
        await server.StartAsync();
        await server.DisposeAsync();
    }

    [Fact]
    public async Task TestCanDisposeRepeatedly()
    {
        await using Server server = new();
        await server.StartAsync();
        await server.DisposeAsync();
        await server.DisposeAsync();
   }

    [Fact]
    public async Task TestCannotExecuteMethodsAfterDispose()
    {
        await using Server server = new();
        await server.StartAsync();
        await server.DisposeAsync();
        await Assert.MultipleAsync(
            async () => await Assert.ThrowsAnyAsync<ObjectDisposedException>(async () => await server.StartAsync()),
            async () => await Assert.ThrowsAnyAsync<ObjectDisposedException>(async () => await server.StopAsync()),
            async () => await Assert.ThrowsAnyAsync<ObjectDisposedException>(async () => await server.SendWebSocketDataAsync("connectionId", "data")),
            async () => await Assert.ThrowsAnyAsync<ObjectDisposedException>(async () => await server.SendWebSocketDataAsync("connectionId", new byte[] { 0x01, 0x02 })),
            () => { Assert.ThrowsAny<ObjectDisposedException>(() => server.RegisterHandler("/url", new WebResourceRequestHandler("response"))); return Task.CompletedTask; },
            () => { Assert.ThrowsAny<ObjectDisposedException>(() => server.RegisterHandler("/url", HttpRequestMethod.Get, new WebResourceRequestHandler("response"))); return Task.CompletedTask; },
            () => { Assert.ThrowsAny<ObjectDisposedException>(() => server.IgnoreCloseConnectionRequest("connectionId", true)); return Task.CompletedTask; });
    }

    [Fact]
    public async Task TestStopAsyncWhenStoppingListenerThrowsObjectDisposedException()
    {
        await using SocketAcceptanceTestServer server = new();
        await server.StartAsync();
        server.ExceptionToThrowInAccept = new ObjectDisposedException(nameof(Server));
        await server.StopAsync();
    }

    [Fact]
    public async Task TestStopAsyncWhenStoppingListenerThrowsSocketException()
    {
        await using SocketAcceptanceTestServer server = new();
        await server.StartAsync();
        server.ExceptionToThrowInAccept = new SocketException();
        await server.StopAsync();
    }

    [Fact]
    public async Task TestStopAsyncWhenStoppingListenerThrowsOperationCanceledException()
    {
        await using SocketAcceptanceTestServer server = new();
        await server.StartAsync();
        server.ExceptionToThrowInAccept = new OperationCanceledException();
        await server.StopAsync();
    }

    [Fact]
    public async Task TestCanStopServerThatIsAboutToAcceptConnection()
    {
        await using HeldAcceptTestServer server = new();
        await server.StartAsync();

        // StopAsync has stopped the listener by the time it returns its task, and then waits for the accept loop.
        Task stopTask = server.StopAsync();
        server.ReleaseAccept();
        await stopTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TestStopAsyncAwaitsConnectionTeardown()
    {
        await using Server server = new();
        await server.StartAsync();

        // StopAsync() should not return until OnClientDisconnected has fired for every
        // active connection, requiring no additional Task.Delay or manual event waiting.
        SemaphoreSlim connectionEvent = new(0);
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionEvent.Release();
        });

        bool disconnectedEventFired = false;
        server.OnClientDisconnected.AddObserver((e) =>
        {
            disconnectedEventFired = true;
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();

        await server.StopAsync();

        Assert.True(disconnectedEventFired);
    }

    [Fact]
    public async Task TestServerClosesConnectionAcceptedAfterStop()
    {
        await using Server server = new();
        await server.StartAsync();

        // Use OnSocketAccepted to call Stop() before we check IsAcceptingConnections,
        // deterministically exercising the else branch in AcceptConnectionsAsync that
        // closes any socket accepted once isAcceptingConnections is false.
        Task stopTask;
        SemaphoreSlim connectionProcessed = new(0);
        server.OnSocketAccepted.AddObserver((e) =>
        {
            stopTask = server.StopAsync();
            connectionProcessed.Release();
        });
        using TcpClient tcpClient = new();
        await tcpClient.ConnectAsync(IPAddress.Loopback, server.Port, TestContext.Current.CancellationToken);
        await connectionProcessed.WaitForSignalAsync();

        NetworkStream stream = tcpClient.GetStream();
        byte[] buffer = new byte[1];
        int bytesRead = 0;
        try
        {
            bytesRead = await stream.ReadAsync(buffer.AsMemory(0, 1), TestContext.Current.CancellationToken).AsTask().WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        }
        catch (IOException)
        {
            // socket.Close() sends a TCP RST; an IOException is an acceptable close signal.
        }

        Assert.Equal(0, bytesRead);
    }

    [Fact]
    public async Task TestServerDoesNotSendBadRequestOnPeerDisconnect()
    {
        await using Server server = new();
        await server.StartAsync();

        // A client that connects and immediately closes the TCP connection causes
        // ReceiveDataInternal to return zero bytes. Before CQ-1 was fixed, this
        // triggered a spurious BadRequest response attempt on the closed socket.
        SemaphoreSlim disconnectedEvent = new(0);
        server.OnClientDisconnected.AddObserver((e) =>
        {
            disconnectedEvent.Release();
        });

        bool dataSent = false;
        server.OnDataSent.AddObserver((e) =>
        {
            dataSent = true;
        });

        TcpClient tcpClient = new();
        await tcpClient.ConnectAsync(IPAddress.Loopback, server.Port, TestContext.Current.CancellationToken);
        tcpClient.Close();

        await disconnectedEvent.WaitForSignalAsync();
        Assert.False(dataSent);
    }

    [Fact]
    public async Task TestServerCanRespondToWebSocketCloseRequest()
    {
        await using Server server = new();
        await server.StartAsync();

        ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TestServerCanSimulateIgnoringWebSocketCloseRequest()
    {
        await using Server server = new();
        await server.StartAsync();

        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();

        server.IgnoreCloseConnectionRequest(connectionId, true);
        WebSocketException exception = await Assert.ThrowsAnyAsync<WebSocketException>(async () => await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", TestContext.Current.CancellationToken));
        Assert.Equal(WebSocketError.ConnectionClosedPrematurely, exception.WebSocketErrorCode);
        Assert.Equal(WebSocketState.Aborted, socket.State);
    }

    [Fact]
    public async Task TestServerCanSimulateReenablingWebSocketCloseRequest()
    {
        await using Server server = new();
        await server.StartAsync();

        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();

        server.IgnoreCloseConnectionRequest(connectionId, true);
        server.IgnoreCloseConnectionRequest(connectionId, false);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", TestContext.Current.CancellationToken);
        Assert.Equal(WebSocketState.Closed, socket.State);
    }

    [Fact]
    public async Task TestServerCanInitiateWebSocketCloseRequest()
    {
        await using Server server = new();
        await server.StartAsync();

        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(1024, 1024);
        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();

        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken));
        await server.DisconnectAsync(connectionId);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(WebSocketMessageType.Close, result.MessageType),
            () => Assert.Equal(WebSocketState.CloseReceived, socket.State));
    }

    [Fact]
    public async Task TestServerCanCompleteWebSocketCloseHandshakeWhenInitiatingClose()
    {
        await using Server server = new();
        await server.StartAsync();

        // Verifies RFC 6455 §7.1.2: after the server initiates close (CloseSent state),
        // receiving the client's close acknowledgement must NOT trigger a second close frame.
        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(1024, 1024);
        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        int closeFramesSent = 0;
        server.OnDataSent.AddObserver((e) =>
        {
            // WebSocket close frames in this implementation are always exactly 2 bytes (0x88 0x00).
            // HTTP and WebSocket data frames are larger, so ByteCount == 2 is a reliable
            // indicator that a close frame was sent within this test.
            if (e.ByteCount == 2)
            {
                Interlocked.Increment(ref closeFramesSent);
            }
        });

        SemaphoreSlim disconnectedEvent = new(0);
        server.OnClientDisconnected.AddObserver((e) =>
        {
            disconnectedEvent.Release();
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();

        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken));
        await server.DisconnectAsync(connectionId);

        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(WebSocketMessageType.Close, result.MessageType);

        // Complete the close handshake from the client side.
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Acknowledging close", TestContext.Current.CancellationToken);

        await disconnectedEvent.WaitForSignalAsync();
        Assert.Multiple(
            () => Assert.Equal(WebSocketState.Closed, socket.State),
            () => Assert.Equal(1, closeFramesSent));
    }

    [Fact]
    public async Task TestServerDisconnectWaitsForWebSocketHandshakeToComplete()
    {
        // The client's ConnectAsync completes as soon as it reads the handshake response, but the
        // server marks the connection open only after notifying observers that the response was sent.
        // Holding that notification open leaves the connection in the Connecting state while the
        // client is already connected, which deterministically places DisconnectAsync in that window.
        await using Server server = new();
        await server.StartAsync();

        TaskCompletionSource<string> handshakeResponseSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseHandshake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnDataSent.AddObserver(async (e) =>
        {
            if (e.Data.StartsWith("HTTP/1.1 101", StringComparison.Ordinal))
            {
                handshakeResponseSent.SetResult(e.ConnectionId);
                await releaseHandshake.Task;
            }
        });

        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(1024, 1024);
        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        string connectionId = await handshakeResponseSent.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);

        // DisconnectAsync reads the connection state before its first await, so the connection is
        // known to be Connecting when this call returns its task.
        Task disconnectTask = server.DisconnectAsync(connectionId);
        releaseHandshake.SetResult(true);
        await disconnectTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);

        WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken).WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(WebSocketMessageType.Close, result.MessageType),
            () => Assert.Equal(WebSocketState.CloseReceived, socket.State));
    }

    [Fact]
    public async Task TestServerDisconnectCompletesWhenConnectionEndsDuringWebSocketHandshake()
    {
        // A connection can end before its handshake completes. A disconnect waiting for that handshake
        // must then complete rather than wait for a connection that will never open, and it has nothing
        // to close. Throwing IOException from the observer of the handshake response ends the receive
        // loop while the connection is still in the Connecting state.
        await using Server server = new();
        await server.StartAsync();

        TaskCompletionSource<string> handshakeResponseSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseHandshake = new(TaskCreationOptions.RunContinuationsAsynchronously);
        int dataSentAfterHandshakeResponse = 0;
        server.OnDataSent.AddObserver(async (e) =>
        {
            if (e.Data.StartsWith("HTTP/1.1 101", StringComparison.Ordinal))
            {
                handshakeResponseSent.SetResult(e.ConnectionId);
                await releaseHandshake.Task;
                throw new IOException("Simulated connection failure during WebSocket handshake");
            }

            Interlocked.Increment(ref dataSentAfterHandshakeResponse);
        });

        SemaphoreSlim disconnectedEvent = new(0);
        server.OnClientDisconnected.AddObserver((e) =>
        {
            disconnectedEvent.Release();
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        string connectionId = await handshakeResponseSent.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);

        Task disconnectTask = server.DisconnectAsync(connectionId);
        releaseHandshake.SetResult(true);
        await disconnectTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);

        await disconnectedEvent.WaitForSignalAsync();
        Assert.Equal(0, dataSentAfterHandshakeResponse);
    }

    [Fact]
    public async Task TestServerDisconnectDuringSynchronouslyProcessedWebSocketHandshakeSendsCloseFrame()
    {
        // When the handshake request is already buffered as the receive loop starts, the loop
        // processes the whole handshake synchronously inside the accept loop. Blocking the
        // client-connected notification until the request is written forces that, and disconnecting
        // from the handshake response notification lands in the Connecting window.
        await using Server server = new();
        await server.StartAsync();

        using ManualResetEventSlim requestWritten = new(false);
        server.OnClientConnected.AddObserver((e) =>
        {
            requestWritten.Wait(TestSignal.Timeout);
        });

        Task? disconnectTask = null;
        server.OnDataSent.AddObserver((e) =>
        {
            if (e.Data.StartsWith("HTTP/1.1 101", StringComparison.Ordinal))
            {
                disconnectTask = server.DisconnectAsync(e.ConnectionId);
            }
        });

        using TcpClient client = new() { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, server.Port, TestContext.Current.CancellationToken);
        NetworkStream stream = client.GetStream();
        byte[] upgradeRequest = Encoding.UTF8.GetBytes(
            "GET / HTTP/1.1\r\n" +
            "Host: localhost\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Sec-WebSocket-Version: 13\r\n\r\n");
        await stream.WriteAsync(upgradeRequest.AsMemory(), TestContext.Current.CancellationToken);
        await stream.FlushAsync(TestContext.Current.CancellationToken);
        requestWritten.Set();

        // Read the 101 response and the first byte of the frame that follows it.
        byte[] responseBuffer = new byte[1024];
        int totalRead = 0;
        int headerEnd = -1;
        using CancellationTokenSource cancellationTokenSource = new(TestSignal.Timeout);
        try
        {
            while (headerEnd < 0 || totalRead <= headerEnd + 4)
            {
                int bytesRead = await stream.ReadAsync(responseBuffer.AsMemory(totalRead), cancellationTokenSource.Token);
                if (bytesRead == 0)
                {
                    break;
                }

                totalRead += bytesRead;
                headerEnd = Encoding.UTF8.GetString(responseBuffer, 0, totalRead).IndexOf("\r\n\r\n", StringComparison.Ordinal);
            }
        }
        catch (OperationCanceledException)
        {
            // Asserted below: no frame followed the handshake response.
        }

        Assert.Multiple(
            () => Assert.NotNull(disconnectTask),
            () => Assert.True(headerEnd > 0),
            () => Assert.True(totalRead > headerEnd + 4));

        // 0x88 is FIN + Close.
        Assert.Equal(0x88, responseBuffer[headerEnd + 4]);
        await disconnectTask!.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TestServerCanReceiveWebSocketDataFromClient()
    {
        await using Server server = new();
        await server.StartAsync();

        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();

        SemaphoreSlim syncEvent = new(0);
        string? receivedData = null;
        string receivedDataConnectionId = string.Empty;
        server.OnDataReceived.AddObserver((e) =>
        {
            receivedDataConnectionId = e.ConnectionId;
            receivedData = e.Data;
            syncEvent.Release();
        });

        await socket.SendAsync(Encoding.UTF8.GetBytes("Received from client"), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);
        await syncEvent.WaitForSignalAsync();
        Assert.Multiple(
            () => Assert.Equal(connectionId, receivedDataConnectionId),
            () => Assert.NotNull(receivedData),
            () => Assert.Equal("Received from client", receivedData));
    }

    [Fact]
    public async Task TestServerCanReceiveFragmentedWebSocketMessages()
    {
        await using Server server = new();
        await server.StartAsync();
        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);

        ConcurrentQueue<(string Data, int ByteCount)> received = [];
        SemaphoreSlim receivedEvent = new(0);
        server.OnDataReceived.AddObserver((e) =>
        {
            received.Enqueue((e.Data, e.ByteCount));
            receivedEvent.Release();
        });

        // The two bytes of the last character are in different frames.
        await SendAsync("one "u8.ToArray(), WebSocketMessageType.Text, false);
        await SendAsync([.. "two "u8, 0xC3], WebSocketMessageType.Text, false);
        await SendAsync([0xA9], WebSocketMessageType.Text, true);
        await SendAsync([1, 2], WebSocketMessageType.Binary, false);
        await SendAsync([3], WebSocketMessageType.Binary, true);
        await SendAsync("three"u8.ToArray(), WebSocketMessageType.Text, true);
        await receivedEvent.WaitForSignalAsync();
        await receivedEvent.WaitForSignalAsync();

        // Each frame has a header of 6 bytes.
        Assert.Equal([("one two \u00e9", 28), ("three", 11)], received);

        Task SendAsync(byte[] data, WebSocketMessageType type, bool isEnd) => socket.SendAsync(data, type, isEnd, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task TestServerCanReceiveControlFrameWithinFragmentedWebSocketMessage()
    {
        await using Server server = new();
        await server.StartAsync();
        using TcpClient client = await ConnectRawWebSocketAsync(server);
        TaskCompletionSource<string> received = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnDataReceived.AddObserver((e) => { received.TrySetResult(e.Data); });
        await client.GetStream().WriteAsync(BuildFrames((0x01, "one "), (0x8A, "pong"), (0x80, "two")), TestContext.Current.CancellationToken);
        Assert.Equal("one two", await received.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task TestServerAnswersWebSocketPings()
    {
        await using Server server = new();
        await server.StartAsync();
        using TcpClient client = await ConnectRawWebSocketAsync(server);
        ConcurrentQueue<string> received = [];
        server.OnDataReceived.AddObserver((e) => received.Enqueue(e.Data));
        ConcurrentQueue<string> sent = [];
        server.OnDataSent.AddObserver((e) => sent.Enqueue(e.Data));

        // The first ping is between the frames of a message. A pong has the same payload as its ping.
        string longPayload = new('x', 125);
        await client.GetStream().WriteAsync(BuildFrames((0x01, "one "), (0x89, "ping"), (0x80, "two"), (0x89, ""), (0x89, longPayload)), TestContext.Current.CancellationToken);
        byte[] expected = [0x8A, 4, .. "ping"u8, 0x8A, 0, 0x8A, 125, .. Encoding.UTF8.GetBytes(longPayload)];
        byte[] actual = new byte[expected.Length];
        await client.GetStream().ReadExactlyAsync(actual, TestContext.Current.CancellationToken).AsTask().WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(expected, actual);

        // Stopping the server waits for it to finish processing, so any event has been raised.
        await server.StopAsync();
        Assert.Equal(["one two"], received);
        Assert.DoesNotContain(sent, data => data.Contains("ping") || data.Contains(longPayload));
    }

    [Fact]
    public async Task TestServerClosesConnectionWhenWebSocketPingIsTooLong()
    {
        await using Server server = new();
        await server.StartAsync();
        using TcpClient client = await ConnectRawWebSocketAsync(server);
        await client.GetStream().WriteAsync(BuildFrames((0x89, new string('x', 126))), TestContext.Current.CancellationToken);
        int bytesRead = await client.GetStream().ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask().WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(0, bytesRead);
    }

    [Fact]
    public async Task TestServerDoesNotWriteToConnectionConcurrently()
    {
        // Holds the first write that a test makes, so that a second is requested during it.
        TaskCompletionSource firstWriteStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource finishFirstWrite = new(TaskCreationOptions.RunContinuationsAsynchronously);
        ConcurrentQueue<string> writes = [];
        await using ReadTrackingTestServer server = new()
        {
            OnWritten = async (data) =>
            {
                string text = Encoding.UTF8.GetString(data);
                if (text.EndsWith("first"))
                {
                    firstWriteStarted.SetResult();
                    await finishFirstWrite.Task;
                    writes.Enqueue("first");
                }
                else if (text.EndsWith("second"))
                {
                    writes.Enqueue("second");
                }
            },
        };
        await server.StartAsync();
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) => { connectionId = e.ConnectionId; });
        using TcpClient client = await ConnectRawWebSocketAsync(server);

        Task first = server.SendWebSocketDataAsync(connectionId, "first");
        await firstWriteStarted.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Task second = server.SendWebSocketDataAsync(connectionId, "second");
        finishFirstWrite.SetResult();
        await Task.WhenAll(first, second).WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(["first", "second"], writes);
    }

    [Theory]
    [InlineData(0x81, 0x80)]
    [InlineData(0x01, 0x81)]
    [InlineData(0x01, 0x82)]
    public async Task TestServerClosesConnectionWhenWebSocketFramesAreOutOfOrder(byte firstFrame, byte secondFrame)
    {
        await using Server server = new();
        await server.StartAsync();
        using TcpClient client = await ConnectRawWebSocketAsync(server);
        await client.GetStream().WriteAsync(BuildFrames((firstFrame, "one"), (secondFrame, "two")), TestContext.Current.CancellationToken);
        int bytesRead = await client.GetStream().ReadAsync(new byte[1], TestContext.Current.CancellationToken).AsTask().WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(0, bytesRead);
    }

    [Fact]
    public async Task TestServerCanReceiveDataFromMultipleSimultaneousConnections()
    {
        await using Server server = new();
        await server.StartAsync();

        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        using ClientWebSocket socket1 = new();
        await socket1.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        string connectionId1 = connectionId;

        using ClientWebSocket socket2 = new();
        await socket2.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        string connectionId2 = connectionId;

        SemaphoreSlim receivedDataEvent = new(0);
        List<string> receivedData = new();
        server.OnDataReceived.AddObserver((e) =>
        {
            receivedData.Add($"{e.ConnectionId}: {e.Data}");
            receivedDataEvent.Release();
        });

        await socket1.SendAsync(Encoding.UTF8.GetBytes("Sent from client 1"), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);
        await receivedDataEvent.WaitForSignalAsync();

        await socket2.SendAsync(Encoding.UTF8.GetBytes("Sent from client 2"), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);
        await receivedDataEvent.WaitForSignalAsync();
        Assert.Equal(new List<string>() { $"{connectionId1}: Sent from client 1", $"{connectionId2}: Sent from client 2" }, receivedData);
    }

    [Fact]
    public async Task TestServerCanReceiveDataOnBufferBoundary()
    {
        await using Server server = new();
        await server.StartAsync();

        int dataLength = 2 * server.BufferSize;
        SemaphoreSlim syncEvent = new(0);
        string? receivedData = null;
        string data = new('a', dataLength);
        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        server.OnDataReceived.AddObserver((e) =>
        {
            receivedData = e.Data;
            syncEvent.Release();
        });
        await socket.SendAsync(Encoding.UTF8.GetBytes(data), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);
        await syncEvent.WaitForSignalAsync();
        Assert.Equal(data, receivedData);
    }

    [Fact]
    public async Task TestServerCanReceiveDataOnMediumLargeMessage()
    {
        await using Server server = new();
        await server.StartAsync();

        // 40,000 bytes falls in the two-byte WebSocket length range (126–65535) and
        // above the signed-short boundary (32767), exercising the unsigned 16-bit path.
        int dataLength = 40000;
        SemaphoreSlim syncEvent = new(0);
        string? receivedData = null;
        string data = new('a', dataLength);
        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        server.OnDataReceived.AddObserver((e) =>
        {
            receivedData = e.Data;
            syncEvent.Release();
        });
        await socket.SendAsync(Encoding.UTF8.GetBytes(data), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);
        await syncEvent.WaitForSignalAsync();
        Assert.Equal(data, receivedData);
    }

    [Fact]
    public async Task TestServerCanReceiveDataOnVeryLongMessage()
    {
        await using Server server = new();
        await server.StartAsync();

        int dataLength = 70000;
        SemaphoreSlim syncEvent = new(0);
        string? receivedData = null;
        string data = new('a', dataLength);
        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        server.OnDataReceived.AddObserver((e) =>
        {
            receivedData = e.Data;
            syncEvent.Release();
        });
        await socket.SendAsync(Encoding.UTF8.GetBytes(data), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);
        await syncEvent.WaitForSignalAsync();
        Assert.Equal(data, receivedData);
    }

    [Fact]
    public async Task TestServerCanSendWebSocketDataToClient()
    {
        await using Server server = new();
        await server.StartAsync();

        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(1024, 1024);
        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken));

        await server.SendWebSocketDataAsync(connectionId, "Sent to client");
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        string receivedData = Encoding.UTF8.GetString(buffer.Array!, 0, result.Count);

        Assert.Multiple(
            () => Assert.Equal(WebSocketMessageType.Text, result.MessageType),
            () => Assert.NotNull(receivedData),
            () => Assert.Equal("Sent to client", receivedData));
    }

    [Fact]
    public async Task TestServerCanSendWebSocketNullDataToClient()
    {
        await using Server server = new();
        await server.StartAsync();

        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(1024, 1024);
        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken));

        await server.SendWebSocketDataAsync(connectionId, (string)null!);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        string receivedData = Encoding.UTF8.GetString(buffer.Array!, 0, result.Count);

        Assert.Multiple(
            () => Assert.Equal(WebSocketMessageType.Text, result.MessageType),
            () => Assert.NotNull(receivedData),
            () => Assert.Equal("", receivedData));
    }

    [Fact]
    public async Task TestServerCanSendBinaryWebSocketDataToClient()
    {
        byte[] data = [0x00, 0x01, 0x02, 0xFF, 0xFE];
        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(1024, 1024);
        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        await using Server server = new();
        await server.StartAsync();
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken));

        await server.SendWebSocketDataAsync(connectionId, data);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        byte[] receivedData = buffer.Array!.AsSpan(0, result.Count).ToArray();

        Assert.Multiple(
            () => Assert.Equal(WebSocketMessageType.Binary, result.MessageType),
            () => Assert.Equal(data, receivedData));
    }

    [Fact]
    public async Task TestServerCanSendNullBinaryWebSocketDataToClient()
    {
        byte[] data = [0x00, 0x01, 0x02, 0xFF, 0xFE];
        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(1024, 1024);
        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        await using Server server = new();
        await server.StartAsync();
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken));

        await server.SendWebSocketDataAsync(connectionId, (byte[])null!);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        byte[] receivedData = buffer.Array!.AsSpan(0, result.Count).ToArray();

        Assert.Multiple(
            () => Assert.Equal(WebSocketMessageType.Binary, result.MessageType),
            () => Assert.Equal(Array.Empty<byte>(), receivedData));
    }

    [Fact]
    public async Task TestServerCanSendBinaryDataToMultipleSimultaneousConnections()
    {
        byte[] data1 = [0x01, 0x02, 0x03];
        byte[] data2 = [0x04, 0x05, 0x06];
        await using Server server = new();
        await server.StartAsync();

        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        ArraySegment<byte> buffer1 = WebSocket.CreateClientBuffer(1024, 1024);
        using ClientWebSocket socket1 = new();
        await socket1.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        string connectionId1 = connectionId;
        Task<WebSocketReceiveResult> receiveTask1 = Task.Run(() => socket1.ReceiveAsync(buffer1, TestContext.Current.CancellationToken));


        ArraySegment<byte> buffer2 = WebSocket.CreateClientBuffer(1024, 1024);
        using ClientWebSocket socket2 = new();
        await socket2.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        string connectionId2 = connectionId;
        Task<WebSocketReceiveResult> receiveTask2 = Task.Run(() => socket2.ReceiveAsync(buffer2, TestContext.Current.CancellationToken));

        await server.SendWebSocketDataAsync(connectionId1, data1);
        await server.SendWebSocketDataAsync(connectionId2, data2);
        WebSocketReceiveResult result1 = await receiveTask1.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        byte[] receivedData1 = buffer1.Array!.AsSpan(0, result1.Count).ToArray();
        WebSocketReceiveResult result2 = await receiveTask2.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        byte[] receivedData2 = buffer2.Array!.AsSpan(0, result2.Count).ToArray();

        Assert.Multiple(
            () => Assert.Equal(WebSocketMessageType.Binary, result1.MessageType),
            () => Assert.Equal(data1, receivedData1),
            () => Assert.Equal(WebSocketMessageType.Binary, result2.MessageType),
            () => Assert.Equal(data2, receivedData2));
    }

    [Fact]
    public async Task TestServerCanSendBinaryDataOnBufferBoundary()
    {
        await using Server server = new();
        await server.StartAsync();

        int dataLength = 2 * server.BufferSize;
        byte[] data = new byte[dataLength];
        for (int i = 0; i < dataLength; i++)
        {
            data[i] = (byte)(i % 256);
        }

        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(dataLength, dataLength);
        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken));

        await server.SendWebSocketDataAsync(connectionId, data);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        byte[] receivedData = buffer.Array!.AsSpan(0, result.Count).ToArray();

        Assert.Multiple(
            () => Assert.Equal(WebSocketMessageType.Binary, result.MessageType),
            () => Assert.Equal(data, receivedData));
    }

    [Fact]
    public async Task TestServerCanSendBinaryDataOnMediumLargeMessage()
    {
        await using Server server = new();
        await server.StartAsync();

        int dataLength = 40000;
        byte[] data = new byte[dataLength];
        for (int i = 0; i < dataLength; i++)
        {
            data[i] = (byte)(i % 256);
        }

        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(dataLength, dataLength);
        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken));

        await server.SendWebSocketDataAsync(connectionId, data);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        byte[] receivedData = buffer.Array!.AsSpan(0, result.Count).ToArray();

        Assert.Multiple(
            () => Assert.Equal(WebSocketMessageType.Binary, result.MessageType),
            () => Assert.Equal(data, receivedData));
    }

    [Fact]
    public async Task TestServerCanSendBinaryDataOnVeryLongMessage()
    {
        await using Server server = new();
        await server.StartAsync();

        int dataLength = 1048576;
        byte[] data = new byte[dataLength];
        for (int i = 0; i < dataLength; i++)
        {
            data[i] = (byte)(i % 256);
        }

        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(dataLength, dataLength);
        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken));

        await server.SendWebSocketDataAsync(connectionId, data);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        byte[] receivedData = buffer.Array!.AsSpan(0, result.Count).ToArray();

        Assert.Multiple(
            () => Assert.Equal(WebSocketMessageType.Binary, result.MessageType),
            () => Assert.Equal(data, receivedData));
    }

    [Fact]
    public async Task TestServerCanSendDataToMultipleSimultaneousConnections()
    {
        await using Server server = new();
        await server.StartAsync();

        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        ArraySegment<byte> buffer1 = WebSocket.CreateClientBuffer(1024, 1024);
        using ClientWebSocket socket1 = new();
        await socket1.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        string connectionId1 = connectionId;
        Task<WebSocketReceiveResult> receiveTask1 = Task.Run(() => socket1.ReceiveAsync(buffer1, TestContext.Current.CancellationToken));


        ArraySegment<byte> buffer2 = WebSocket.CreateClientBuffer(1024, 1024);
        using ClientWebSocket socket2 = new();
        await socket2.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        string connectionId2 = connectionId;
        Task<WebSocketReceiveResult> receiveTask2 = Task.Run(() => socket2.ReceiveAsync(buffer2, TestContext.Current.CancellationToken));

        await server.SendWebSocketDataAsync(connectionId1, "Sent to client 1");
        await server.SendWebSocketDataAsync(connectionId2, "Sent to client 2");
        WebSocketReceiveResult result1 = await receiveTask1.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        string receivedData1 = Encoding.UTF8.GetString(buffer1.Array!, 0, result1.Count);
        WebSocketReceiveResult result2 = await receiveTask2.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        string receivedData2 = Encoding.UTF8.GetString(buffer2.Array!, 0, result2.Count);

        Assert.Multiple(
            () => Assert.Equal(WebSocketMessageType.Text, result1.MessageType),
            () => Assert.NotNull(receivedData1),
            () => Assert.Equal("Sent to client 1", receivedData1),
            () => Assert.Equal(WebSocketMessageType.Text, result2.MessageType),
            () => Assert.NotNull(receivedData2),
            () => Assert.Equal("Sent to client 2", receivedData2));
    }

    [Fact]
    public async Task TestServerCanSendDataOnBufferBoundary()
    {
        await using Server server = new();
        await server.StartAsync();

        int dataLength = 2 * server.BufferSize;
        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(dataLength, dataLength);
        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken));

        string data = new('a', dataLength);
        await server.SendWebSocketDataAsync(connectionId, data);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        string receivedData = Encoding.UTF8.GetString(buffer.Array!, 0, result.Count);

        Assert.Multiple(
            () => Assert.Equal(WebSocketMessageType.Text, result.MessageType),
            () => Assert.NotNull(receivedData),
            () => Assert.Equal(data, receivedData));
    }

    [Fact]
    public async Task TestServerCanSendDataOnMediumLargeMessage()
    {
        await using Server server = new();
        await server.StartAsync();

        // 40,000 bytes falls in the two-byte WebSocket length range (126–65535) and
        // above the signed-short boundary (32767), exercising the unsigned 16-bit path.
        int dataLength = 40000;
        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(dataLength, dataLength);
        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken));

        string data = new('a', dataLength);
        await server.SendWebSocketDataAsync(connectionId, data);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        string receivedData = Encoding.UTF8.GetString(buffer.Array!, 0, result.Count);

        Assert.Multiple(
            () => Assert.Equal(WebSocketMessageType.Text, result.MessageType),
            () => Assert.NotNull(receivedData),
            () => Assert.Equal(data, receivedData));
    }

    [Fact]
    public async Task TestServerCanSendDataOnVeryLongMessage()
    {
        await using Server server = new();
        await server.StartAsync();

        // Sending 1 MB (1024 * 1024 bytes) of text so as to make the send operation not finish
        // synchronously. This number may need to change if the values require it.
        int dataLength = 1048576;
        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(dataLength, dataLength);
        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken));

        string data = new('a', dataLength);
        await server.SendWebSocketDataAsync(connectionId, data);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        string receivedData = Encoding.UTF8.GetString(buffer.Array!, 0, result.Count);

        Assert.Multiple(
            () => Assert.Equal(WebSocketMessageType.Text, result.MessageType),
            () => Assert.NotNull(receivedData),
            () => Assert.Equal(data, receivedData));
    }

    [Fact]
    public async Task TestSendingWebSocketDataForNullConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        await Assert.ThrowsAnyAsync<ArgumentNullException>(async () => await server.SendWebSocketDataAsync(null!, "Sent to client"));
    }

    [Fact]
    public async Task TestSendingWebSocketDataForEmptyConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await server.SendWebSocketDataAsync(string.Empty, "Sent to client"));
    }

    [Fact]
    public async Task TestSendingWebSocketDataForWhitespaceConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        await Assert.ThrowsAnyAsync<ArgumentException>(async () => await server.SendWebSocketDataAsync("   ", "Sent to client"));
    }

    [Fact]
    public async Task TestServerLogsIncomingAndOutgoingDataForHttpTraffic()
    {
        await using Server server = new();
        await server.StartAsync();

        List<string> expectedLog = new()
        {
            "Client connected",
        };
        SemaphoreSlim syncEvent = new(0);
        server.OnDataSent.AddObserver((e) =>
        {
            expectedLog.Add($"SEND {e.ByteCount} bytes");
            syncEvent.Release();
        });
        server.OnDataReceived.AddObserver((e) =>
        {
            expectedLog.Add($"RECV {e.ByteCount} bytes");
        });
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        using HttpClient client = new();
        HttpResponseMessage responseMessage = await client.GetAsync($"http://localhost:{server.Port}/", TestContext.Current.CancellationToken);
        await syncEvent.WaitForSignalAsync();
        string responseContent = await responseMessage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal(expectedLog, server.Log);
    }

    [Fact]
    public async Task TestServerRespondsToMethodsOtherThanGet()
    {
        await using Server server = new();
        await server.StartAsync();

        List<string> expectedLog = new()
        {
            "Client connected",
        };
        SemaphoreSlim syncEvent = new(0);
        server.OnDataSent.AddObserver((e) =>
        {
            expectedLog.Add($"SEND {e.ByteCount} bytes");
            syncEvent.Release();
        });
        server.OnDataReceived.AddObserver((e) =>
        {
            expectedLog.Add($"RECV {e.ByteCount} bytes");
        });
        server.RegisterHandler("/", HttpRequestMethod.Post, new WebResourceRequestHandler("hello world"));
        using HttpClient client = new();
        HttpResponseMessage responseMessage = await client.PostAsync($"http://localhost:{server.Port}/", null, TestContext.Current.CancellationToken);
        await syncEvent.WaitForSignalAsync();
        string responseContent = await responseMessage.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Equal("hello world", responseContent);
        Assert.Equal(expectedLog, server.Log);
    }

    [Fact]
    public async Task TestServerLogsIncomingAndOutgoingDataForWebSocketTraffic()
    {
        await using Server server = new();
        await server.StartAsync();

        // Expected log includes WebSocket upgrade handshake request.
        // Observers are added before connecting so that the handshake recv/send byte
        // counts are captured alongside the subsequent WebSocket frame byte counts.
        List<string> expectedLog = ["Client connected"];

        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        SemaphoreSlim dataReceivedEvent = new(0);
        string? receivedData = null;
        server.OnDataReceived.AddObserver((e) =>
        {
            expectedLog.Add($"RECV {e.ByteCount} bytes");
            receivedData = e.Data;
            dataReceivedEvent.Release();
        });
        server.OnDataSent.AddObserver((e) =>
        {
            expectedLog.Add($"SEND {e.ByteCount} bytes");
        });

        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();

        // Consume the signal for the handshake request, so that the next one is for the
        // WebSocket text frame.
        await dataReceivedEvent.WaitForSignalAsync();

        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(1024, 1024);
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, TestContext.Current.CancellationToken));

        await socket.SendAsync(Encoding.UTF8.GetBytes("Received from client"), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);
        await dataReceivedEvent.WaitForSignalAsync();
        await server.SendWebSocketDataAsync(connectionId, "Sent to client");
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        string sentData = Encoding.UTF8.GetString(buffer.Array!, 0, result.Count);
        Assert.Equal("Received from client", receivedData);
        Assert.Equal("Sent to client", sentData);
        Assert.Equal(expectedLog, server.Log);
    }

    [Fact]
    public async Task TestSettingIgnoreCloseRequestForInvalidConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.ThrowsAny<PinchHitterException>(() => server.IgnoreCloseConnectionRequest("invalidConnectionId", true));
    }

    [Fact]
    public async Task TestSettingIgnoreCloseRequestForNullConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.ThrowsAny<ArgumentNullException>(() => server.IgnoreCloseConnectionRequest(null!, true));
    }

    [Fact]
    public async Task TestSettingIgnoreCloseRequestForEmptyConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.ThrowsAny<ArgumentException>(() => server.IgnoreCloseConnectionRequest(string.Empty, true));
    }

    [Fact]
    public async Task TestSettingIgnoreCloseRequestForWhitespaceConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.ThrowsAny<ArgumentException>(() => server.IgnoreCloseConnectionRequest("   ", true));
    }

    [Fact]
    public async Task TestDisconnectingForInvalidConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        await Assert.ThrowsAnyAsync<PinchHitterException>(async () => await server.DisconnectAsync("invalidConnectionId"));
    }

    [Fact]
    public async Task TestSendingDataForInvalidConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        await Assert.MultipleAsync(
            async () => await Assert.ThrowsAnyAsync<PinchHitterException>(async () => await server.SendWebSocketDataAsync("invalidConnectionId", "Sent to client")),
            async () => await Assert.ThrowsAnyAsync<PinchHitterException>(async () => await server.SendWebSocketDataAsync("invalidConnectionId", new byte[] { 0x01, 0x02, 0x03 })));
    }

    [Fact]
    public async Task TestCannotSetReceiveBufferSizeOnStartedServer()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.ThrowsAny<InvalidOperationException>(() => server.BufferSize = 2048);
    }

    [Fact]
    public async Task TestCanSetReceiveBufferSize()
    {
        await using Server localServer = new()
        {
            BufferSize = 8192
        };
        Assert.Equal(8192, localServer.BufferSize);
    }

    [Fact]
    public async Task TestServerStartsOnSpecificPort()
    {
        // Find an available port by briefly binding to port 0, then release it before creating the
        // Server so the port number is known in advance. Another process can take the port in between,
        // which says nothing about the Server, so try again with another port when that happens.
        const int maxAttempts = 10;
        for (int attempt = 1; ; attempt++)
        {
            int specificPort;
            using (TcpListener portFinder = new(IPAddress.Loopback, 0))
            {
                portFinder.Start();
                specificPort = ((IPEndPoint)portFinder.LocalEndpoint).Port;
                portFinder.Stop();
            }

            await using Server server = new(specificPort);
            try
            {
                await server.StartAsync();
            }
            catch (SocketException e) when (e.SocketErrorCode == SocketError.AddressAlreadyInUse && attempt < maxAttempts)
            {
                continue;
            }

            Assert.Equal(specificPort, server.Port);
            break;
        }
    }

    [Fact]
    public async Task TestServerHandlesUnexpectedClientDisconnect()
    {
        await using Server server = new();
        await server.StartAsync();

        SemaphoreSlim connectionEvent = new(0);
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionEvent.Release();
        });

        SemaphoreSlim disconnectionEvent = new(0);
        server.OnClientDisconnected.AddObserver((e) =>
        {
            disconnectionEvent.Release();
        });

        using Socket socket = new(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        await socket.ConnectAsync(IPAddress.Loopback, server.Port, TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();

        // LingerOption(true, 0) causes Close() to send a TCP RST instead of the normal
        // FIN/FIN-ACK sequence. This causes the server's ReadAsync to throw IOException
        // rather than returning 0 bytes (which would be a clean EOF from a graceful close).
        socket.LingerState = new LingerOption(true, 0);
        socket.Close();

        await disconnectionEvent.WaitForSignalAsync();
    }

    [Fact]
    public async Task TestServerHandlesHttpRequestWithBodyArrivingInMultipleReads()
    {
        await using ReadTrackingTestServer server = new();
        await server.StartAsync();
        server.RegisterHandler("/", HttpRequestMethod.Post, new WebResourceRequestHandler("ok"));

        TaskCompletionSource<string> receivedData = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnDataReceived.AddObserver((e) =>
        {
            receivedData.TrySetResult(e.Data);
        });

        using TcpClient client = new() { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, server.Port, TestContext.Current.CancellationToken);
        NetworkStream stream = client.GetStream();

        // Send headers only. Content-Length declares a 5-byte body that is not yet sent.
        // Once the server reads again, it has found the message to be incomplete.
        byte[] headers = Encoding.UTF8.GetBytes("POST / HTTP/1.1\r\nHost: localhost\r\nContent-Length: 5\r\n\r\n");
        await stream.WriteAsync(headers.AsMemory(), TestContext.Current.CancellationToken);
        await stream.FlushAsync(TestContext.Current.CancellationToken);
        await server.WaitForReadAfterAsync(headers.Length);
        Assert.False(receivedData.Task.IsCompleted);

        // Send the body. TryGetCompleteMessageLength now returns true and the message is processed.
        byte[] body = Encoding.UTF8.GetBytes("hello");
        await stream.WriteAsync(body.AsMemory(), TestContext.Current.CancellationToken);
        await stream.FlushAsync(TestContext.Current.CancellationToken);

        string data = await receivedData.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.EndsWith("hello", data);
    }

    [Fact]
    public async Task TestServerHandlesWebSocketFrameArrivingInMultipleReads()
    {
        await using ReadTrackingTestServer server = new();
        await server.StartAsync();

        TaskCompletionSource<string> receivedData = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnDataReceived.AddObserver((e) =>
        {
            // The handshake request is also received data.
            if (!e.Data.StartsWith("GET ", StringComparison.Ordinal))
            {
                receivedData.TrySetResult(e.Data);
            }
        });

        using TcpClient client = new() { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, server.Port, TestContext.Current.CancellationToken);
        NetworkStream stream = client.GetStream();

        // Complete the WebSocket upgrade handshake manually.
        byte[] upgradeRequest = Encoding.UTF8.GetBytes(
            "GET / HTTP/1.1\r\n" +
            "Host: localhost\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Sec-WebSocket-Version: 13\r\n\r\n");
        await stream.WriteAsync(upgradeRequest.AsMemory(), TestContext.Current.CancellationToken);
        await stream.FlushAsync(TestContext.Current.CancellationToken);

        // Read until the complete 101 response has arrived (HTTP headers end with \r\n\r\n).
        // A loop is required because a single ReadAsync may not return the full response.
        byte[] responseBuffer = new byte[1024];
        int totalRead = 0;
        do
        {
            totalRead += await stream.ReadAsync(responseBuffer.AsMemory(totalRead), TestContext.Current.CancellationToken);
        }
        while (!Encoding.UTF8.GetString(responseBuffer, 0, totalRead).Contains("\r\n\r\n", StringComparison.Ordinal));

        // Build a complete client-to-server masked WebSocket text frame for "hello".
        // Layout: 0x81 (FIN+Text), 0x85 (MASK+len=5), 4-byte mask key, 5 masked payload bytes.
        byte[] maskKey = [0x37, 0xFA, 0x21, 0x3D];
        byte[] payload = Encoding.UTF8.GetBytes("hello");
        byte[] frame = new byte[2 + maskKey.Length + payload.Length];
        frame[0] = 0x81;
        frame[1] = (byte)(0x80 | payload.Length);
        maskKey.CopyTo(frame, 2);
        for (int i = 0; i < payload.Length; i++)
        {
            frame[6 + i] = (byte)(payload[i] ^ maskKey[i % 4]);
        }

        // Send only the first 2 bytes of the frame. Once the server reads again, it has found
        // the frame to be incomplete.
        await stream.WriteAsync(frame.AsMemory(0, 2), TestContext.Current.CancellationToken);
        await stream.FlushAsync(TestContext.Current.CancellationToken);
        await server.WaitForReadAfterAsync(upgradeRequest.Length + 2);
        Assert.False(receivedData.Task.IsCompleted);

        // Send the rest of the frame. TryGetCompleteMessageLength now returns true.
        await stream.WriteAsync(frame.AsMemory(2, frame.Length - 2), TestContext.Current.CancellationToken);
        await stream.FlushAsync(TestContext.Current.CancellationToken);

        string data = await receivedData.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        Assert.Equal("hello", data);
    }

    [Fact]
    public async Task TestServerWithCertificateCanProcessHttpsRequests()
    {
        X509Certificate2 certificate = CreateTestCertificate();
        await using Server server = new();
        server.Certificate = certificate;
        await server.StartAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));

        using HttpClientHandler handler = new()
        {
            ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
        };
        using HttpClient client = new(handler);
        HttpResponseMessage response = await client.GetAsync($"https://localhost:{server.Port}/", TestContext.Current.CancellationToken);
        string content = await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Multiple(
            () => Assert.Equal(HttpStatusCode.OK, response.StatusCode),
            () => Assert.Contains("hello world", content));
    }

    [Fact]
    public async Task TestServerWithCertificateCanHandleWebSocketOverSsl()
    {
        X509Certificate2 certificate = CreateTestCertificate();
        await using Server server = new();
        server.Certificate = certificate;
        await server.StartAsync();

        SemaphoreSlim connectionEvent = new(0);
        string connectionId = string.Empty;
        server.OnClientConnected.AddObserver((e) =>
        {
            connectionId = e.ConnectionId;
            connectionEvent.Release();
        });

        using ClientWebSocket socket = new();
        socket.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
        await socket.ConnectAsync(new Uri($"wss://localhost:{server.Port}"), TestContext.Current.CancellationToken);
        await connectionEvent.WaitForSignalAsync();

        SemaphoreSlim dataReceivedEvent = new(0);
        string? receivedData = null;
        server.OnDataReceived.AddObserver((e) =>
        {
            receivedData = e.Data;
            dataReceivedEvent.Release();
        });

        await socket.SendAsync(Encoding.UTF8.GetBytes("hello over SSL"), WebSocketMessageType.Text, true, TestContext.Current.CancellationToken);
        await dataReceivedEvent.WaitForSignalAsync();
        Assert.Equal("hello over SSL", receivedData);
    }

    [Fact]
    public async Task TestServerHandlesSslHandshakeException()
    {
        // Connects a plain TCP client (no TLS) to an SSL-enabled server, which causes
        // AuthenticateAsServerAsync to throw. This exercises the catch block inside the
        // base UpgradeSslStreamAsync implementation. The test waits for the server to
        // close the connection — a reliable signal that the failure was processed.
        X509Certificate2 certificate = CreateTestCertificate();
        await using Server server = new();
        server.Certificate = certificate;
        await server.StartAsync();

        using TcpClient tcpClient = new();
        await tcpClient.ConnectAsync(IPAddress.Loopback, server.Port, TestContext.Current.CancellationToken);
        NetworkStream stream = tcpClient.GetStream();
        byte[] data = Encoding.UTF8.GetBytes("GET / HTTP/1.1\r\n\r\n");
        await stream.WriteAsync(data.AsMemory(), TestContext.Current.CancellationToken);

        // After SSL fails the server disposes the stream, closing the connection.
        // Waiting for ReadAsync to return is a deterministic signal that the catch
        // block in UpgradeSslStreamAsync ran and the connection was cleaned up.
        byte[] buffer = new byte[1];
        int bytesRead = 0;
        try
        {
            bytesRead = await stream.ReadAsync(buffer.AsMemory(0, 1), TestContext.Current.CancellationToken).AsTask().WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        }
        catch (IOException)
        {
            // Closing the connection with unread data sends a TCP RST, which is an acceptable close signal.
        }

        Assert.Equal(0, bytesRead);
        await server.StopAsync();
    }

    [Fact]
    public async Task TestServerHandlesAuthenticationExceptionDuringSslHandshake()
    {
        // Uses a subclass that throws AuthenticationException directly from
        // UpgradeSslStreamAsync, deterministically covering the
        // catch (AuthenticationException) branch in AcceptConnectionsAsync.
        X509Certificate2 certificate = CreateTestCertificate();
        await using SslFailureTestServer server = new(new AuthenticationException("Simulated SSL authentication failure"));
        server.Certificate = certificate;
        await server.StartAsync();

        using TcpClient tcpClient = new();
        await tcpClient.ConnectAsync(IPAddress.Loopback, server.Port, TestContext.Current.CancellationToken);

        // The server accepts again only once it has handled the failure.
        await server.HandshakeFailureHandled.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        await server.StopAsync();
    }

    [Fact]
    public async Task TestServerHandlesIoExceptionDuringSslHandshake()
    {
        // Uses a subclass that throws IOException directly from UpgradeSslStreamAsync,
        // deterministically covering the catch (IOException) branch in AcceptConnectionsAsync.
        X509Certificate2 certificate = CreateTestCertificate();
        await using SslFailureTestServer server = new(new IOException("Simulated I/O failure during SSL handshake"));
        server.Certificate = certificate;
        await server.StartAsync();

        using TcpClient tcpClient = new();
        await tcpClient.ConnectAsync(IPAddress.Loopback, server.Port, TestContext.Current.CancellationToken);

        // The server accepts again only once it has handled the failure.
        await server.HandshakeFailureHandled.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        await server.StopAsync();
    }

    [Fact]
    public async Task TestServerRaisesDisconnectedEventWhenDisconnectedWhileCompletingResponse()
    {
        // Holding the notification that the response was sent keeps the receive loop from starting its
        // next read until the connection has been disconnected and its stream closed.
        await using Server server = new();
        await server.StartAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));

        TaskCompletionSource<string> responseSent = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource<bool> releaseResponse = new(TaskCreationOptions.RunContinuationsAsynchronously);
        server.OnDataSent.AddObserver(async (e) =>
        {
            responseSent.SetResult(e.ConnectionId);
            await releaseResponse.Task;
        });

        SemaphoreSlim disconnectedEvent = new(0);
        server.OnClientDisconnected.AddObserver((e) =>
        {
            disconnectedEvent.Release();
        });

        using HttpClient client = new();
        using HttpResponseMessage responseMessage = await client.GetAsync($"http://localhost:{server.Port}/", TestContext.Current.CancellationToken);
        string connectionId = await responseSent.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);

        // DisconnectAsync closes the stream before its first await.
        Task disconnectTask = server.DisconnectAsync(connectionId);
        releaseResponse.SetResult(true);
        await disconnectTask.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        await disconnectedEvent.WaitForSignalAsync();
    }

    [Fact]
    public async Task TestServerLogsClientConnectionBeforeProcessingData()
    {
        // Blocking the client-connected notification until the request is written makes the receive loop
        // process the whole request before control returns to the accept loop.
        await using Server server = new();
        await server.StartAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));

        using ManualResetEventSlim requestWritten = new(false);
        server.OnClientConnected.AddObserver((e) =>
        {
            requestWritten.Wait(TestSignal.Timeout);
        });

        IReadOnlyList<string> logWhenDataSent = [];
        SemaphoreSlim dataSentEvent = new(0);
        server.OnDataSent.AddObserver((e) =>
        {
            logWhenDataSent = server.Log;
            dataSentEvent.Release();
        });

        using TcpClient client = new() { NoDelay = true };
        await client.ConnectAsync(IPAddress.Loopback, server.Port, TestContext.Current.CancellationToken);
        byte[] request = Encoding.UTF8.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n");
        await client.GetStream().WriteAsync(request.AsMemory(), TestContext.Current.CancellationToken);
        requestWritten.Set();
        await dataSentEvent.WaitForSignalAsync();

        Assert.Equal(3, logWhenDataSent.Count);
        Assert.Equal("Client connected", logWhenDataSent[0]);
        Assert.StartsWith("RECV", logWhenDataSent[1]);
        Assert.StartsWith("SEND", logWhenDataSent[2]);
    }

    private static byte[] BuildFrames(params (byte FirstByte, string Payload)[] frames) =>
        [.. frames.SelectMany(frame => WebSocketFrameTests.BuildMaskedFrame(frame.FirstByte, Encoding.UTF8.GetBytes(frame.Payload), [0x12, 0x34, 0x56, 0x78]))];

    /// <summary>
    /// Connects a client for which a test provides the WebSocket frames, and completes the handshake.
    /// </summary>
    private static async Task<TcpClient> ConnectRawWebSocketAsync(Server server)
    {
        TcpClient client = new() { NoDelay = true };
        await client.ConnectAsync("127.0.0.1", server.Port, TestContext.Current.CancellationToken);
        string request = "GET / HTTP/1.1\r\nHost: localhost\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nSec-WebSocket-Version: 13\r\n\r\n";
        await ExchangeAsync(client, request, "\r\n\r\n");
        return client;
    }

    private static Task<string> ExchangeAsync(TcpClient client, string data, string expectedEnd) => ExchangeAsync(client, Encoding.UTF8.GetBytes(data), expectedEnd);

    /// <summary>
    /// Sends data to the server, and returns everything received up to and including the expected end.
    /// </summary>
    private static async Task<string> ExchangeAsync(TcpClient client, byte[] data, string expectedEnd)
    {
        NetworkStream stream = client.GetStream();
        await stream.WriteAsync(data, TestContext.Current.CancellationToken);
        StringBuilder received = new();
        byte[] buffer = new byte[1024];
        while (!received.ToString().EndsWith(expectedEnd))
        {
            int bytesRead = await stream.ReadAsync(buffer, TestContext.Current.CancellationToken).AsTask().WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
            Assert.NotEqual(0, bytesRead);
            received.Append(Encoding.UTF8.GetString(buffer, 0, bytesRead));
        }

        return received.ToString();
    }

    internal static X509Certificate2 CreateTestCertificate()
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 ephemeral = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));

        // Export to PFX and reimport so the private key is stored in a key container
        // rather than as an ephemeral key. This is required on Windows (Schannel) for
        // SslStream.AuthenticateAsServerAsync to succeed.
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), password: null);
    }

    private class ConnectionClosingRequestHandler() : WebResourceRequestHandler("</html>")
    {
        protected override async Task<HttpResponse> ProcessRequestAsync(HttpRequest request)
        {
            HttpResponse response = await base.ProcessRequestAsync(request);
            response.Headers["Connection"] = ["close"];
            return response;
        }
    }

    private class FailingRequestProcessor : HttpRequestProcessor
    {
        public override Task<HttpResponse> ProcessRequestAsync(string connectionId, HttpRequest request) => throw new InvalidOperationException("Simulated failure");
    }

    /// <summary>
    /// Fails the SSL handshake of every connection, and reports when the accept loop has handled a failure.
    /// </summary>
    private class SslFailureTestServer(Exception handshakeException) : Server
    {
        private readonly TaskCompletionSource handshakeFailureHandled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int failedHandshakeCount = 0;

        public Task HandshakeFailureHandled => this.handshakeFailureHandled.Task;

        protected override Task<Socket> AcceptSocketAsync()
        {
            if (this.failedHandshakeCount > 0)
            {
                this.handshakeFailureHandled.TrySetResult();
            }

            return base.AcceptSocketAsync();
        }

        protected override Task<Stream> UpgradeSslStreamAsync(Stream innerStream, X509Certificate2 certificate)
        {
            this.failedHandshakeCount++;
            innerStream.Dispose();
            throw handshakeException;
        }
    }

    /// <summary>
    /// Reports how much of the data sent by its one client the server has read and processed. It substitutes
    /// its own stream at the point where the server would secure the connection, leaving the data unencrypted.
    /// </summary>
    internal class ReadTrackingTestServer : Server
    {
        private readonly TaskCompletionSource<ReadTrackingStream> streamCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ReadTrackingTestServer()
        {
            this.Certificate = CreateTestCertificate();
        }

        /// <summary>
        /// Gets a function called with the data of each write, after it is sent to the client but before
        /// the server is told that it was. It can delay the server, or simulate a failure by throwing.
        /// </summary>
        public Func<byte[], Task> OnWritten { get; init; } = _ => Task.CompletedTask;

        /// <summary>
        /// Gets a function called when the server closes the connection. It can delay the server.
        /// </summary>
        public Action OnClosing { get; init; } = () => { };

        /// <summary>
        /// Waits until the server has processed the given number of bytes and asked for more.
        /// </summary>
        public async Task WaitForReadAfterAsync(int byteCount)
        {
            ReadTrackingStream stream = await this.streamCreated.Task.WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
            await stream.WaitForReadAfterAsync(byteCount).WaitAsync(TestSignal.Timeout, TestContext.Current.CancellationToken);
        }

        protected override Task<Stream> UpgradeSslStreamAsync(Stream innerStream, X509Certificate2 certificate)
        {
            ReadTrackingStream stream = new(innerStream, this.OnWritten, this.OnClosing);
            this.streamCreated.SetResult(stream);
            return Task.FromResult<Stream>(stream);
        }
    }

    private class ReadTrackingStream(Stream innerStream, Func<byte[], Task> onWritten, Action onClosing) : Stream
    {
        private readonly object waitLock = new();
        private readonly List<(int ByteCount, TaskCompletionSource Reached)> waits = [];
        private int processedByteCount = 0;
        private int totalBytesRead = 0;

        public override bool CanRead => innerStream.CanRead;

        public override bool CanSeek => false;

        public override bool CanWrite => innerStream.CanWrite;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public Task WaitForReadAfterAsync(int byteCount)
        {
            lock (this.waitLock)
            {
                if (this.processedByteCount >= byteCount)
                {
                    return Task.CompletedTask;
                }

                TaskCompletionSource reached = new(TaskCreationOptions.RunContinuationsAsynchronously);
                this.waits.Add((byteCount, reached));
                return reached.Task;
            }
        }

        public override async Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            // Asking for more data means that everything read so far has been processed.
            lock (this.waitLock)
            {
                this.processedByteCount = this.totalBytesRead;
                foreach ((int byteCount, TaskCompletionSource reached) in this.waits)
                {
                    if (this.processedByteCount >= byteCount)
                    {
                        reached.TrySetResult();
                    }
                }
            }

            int bytesRead = await innerStream.ReadAsync(buffer.AsMemory(offset, count), cancellationToken);
            this.totalBytesRead += bytesRead;
            return bytesRead;
        }

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
        {
            await innerStream.WriteAsync(buffer.AsMemory(offset, count), cancellationToken);
            await onWritten(buffer[offset..(offset + count)]);
        }

        public override void Write(byte[] buffer, int offset, int count) => innerStream.Write(buffer, offset, count);

        public override Task FlushAsync(CancellationToken cancellationToken) => innerStream.FlushAsync(cancellationToken);

        public override void Flush() => innerStream.Flush();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                onClosing();
                innerStream.Dispose();
            }

            base.Dispose(disposing);
        }
    }

    private class SocketAcceptanceTestServer : Server
    {
        public SocketAcceptanceTestServer()
            : base()
        {
        }

        public Exception? ExceptionToThrowInAccept { get; set; } = null;

        protected override async Task<Socket> AcceptSocketAsync()
        {
            try
            {
                return await base.AcceptSocketAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
            }

            if (this.ExceptionToThrowInAccept != null)
            {
                throw this.ExceptionToThrowInAccept;
            }

            throw new InvalidOperationException("No exception specified to throw in AcceptSocketAsync.");
        }
    }

    /// <summary>
    /// Holds the accept loop just before it calls the listener.
    /// </summary>
    private class HeldAcceptTestServer : Server
    {
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void ReleaseAccept()
        {
            this.released.TrySetResult();
        }

        protected override async Task<Socket> AcceptSocketAsync()
        {
            await this.released.Task;
            return await base.AcceptSocketAsync();
        }
    }
}

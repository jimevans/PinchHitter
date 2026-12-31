namespace PinchHitter;

using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Threading;

[TestFixture]
public class ServerTests
{
    [Test]
    public async Task TestServerCanProcessHttpRequests()
    {
        await using Server server = new();
        await server.StartAsync();
        server.RegisterHandler("/", new WebResourceRequestHandler("hello world"));
        using HttpClient client = new();
        HttpResponseMessage responseMessage = await client.GetAsync($"http://localhost:{server.Port}/");
        string responseContent = await responseMessage.Content.ReadAsStringAsync();
        Assert.Multiple(() =>
        {
            Assert.That(responseMessage.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(responseContent, Contains.Substring("hello world"));
        });
    }

    [Test]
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
        HttpResponseMessage responseMessage = await client.GetAsync($"http://localhost:{server.Port}/");
        string responseContent = await responseMessage.Content.ReadAsStringAsync();
        Assert.That(receivedData, Does.StartWith("GET / HTTP/1.1"));
    }

    [Test]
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
        HttpResponseMessage responseMessage = await client.GetAsync($"http://localhost:{server.Port}/");
        ClientConnectionEventArgs connection = await connectionTaskCompletionSource.Task.WaitAsync(TestSignal.Timeout);
        ServerDataSentEventArgs dataSent = await dataSentTaskCompletionSource.Task.WaitAsync(TestSignal.Timeout);
        string responseContent = await responseMessage.Content.ReadAsStringAsync();
        Assert.That(dataSent.ConnectionId, Is.EqualTo(connection.ConnectionId));
        Assert.That(dataSent.Data, Does.StartWith("HTTP/1.1 200 OK"));
    }

    [Test]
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
        HttpResponseMessage responseMessage = await client.GetAsync($"http://localhost:{server.Port}/");
        await connectionEvent.WaitForSignalAsync();
        string responseContent = await responseMessage.Content.ReadAsStringAsync();

        await server.DisconnectAsync(connectionId);
        await disconnectionEvent.WaitForSignalAsync();
        Assert.Multiple(() =>
        {
            Assert.That(async () => await server.DisconnectAsync(connectionId), Throws.InstanceOf<PinchHitterException>());
        });
    }

    [Test]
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
            _ = await client.GetAsync($"http://localhost:{server.Port}/");
        }
        catch (HttpRequestException)
        {
            // Expected: connection closed abruptly when observer threw.
        }

        await disconnectionEvent.WaitForSignalAsync();
    }

    [Test]
    public async Task TestShutdownWithoutReceivingRequest()
    {
        await using Server server = new();
        await server.StartAsync();
        Assert.That(async () => await server.StopAsync(), Throws.Nothing);
    }

    [Test]
    public async Task TestCanStartAsync()
    {
        await using Server localServer = new();
        Assert.That(async () => await localServer.StartAsync(), Throws.Nothing);
    }

    [Test]
    public async Task TestCallingStartAsyncMultipleTimesThrows()
    {
        await using Server localServer = new();
        Assert.That(async () => await localServer.StartAsync(), Throws.Nothing);
        Assert.That(async () => await localServer.StartAsync(), Throws.InstanceOf<InvalidOperationException>());
    }

    [Test]
    public async Task TestCanStartAsyncAfterStopAsync()
    {
        await using Server localServer = new();
        Assert.That(async () => await localServer.StartAsync(), Throws.Nothing);
        Assert.That(async () => await localServer.StopAsync(), Throws.Nothing);
        Assert.That(async () => await localServer.StartAsync(), Throws.Nothing);
    }

    [Test]
    public async Task TestCanStopAsync()
    {
        await using Server server = new();
        await server.StartAsync();
        Assert.That(async () => await server.StopAsync(), Throws.Nothing);
    }

    [Test]
    public async Task TestCanCallStopAsyncMultipleTimes()
    {
        await using Server server = new();
        await server.StartAsync();
        Assert.That(async () => await server.StopAsync(), Throws.Nothing);
        Assert.That(async () => await server.StopAsync(), Throws.Nothing);
    }

    [Test]
    public async Task TestCanDisposeAsync()
    {
        await using Server server = new();
        await server.StartAsync();
        Assert.That(async () => await server.DisposeAsync(), Throws.Nothing);
    }

    [Test]
    public async Task TestCanDisposeRepeatedly()
    {
        await using Server server = new();
        await server.StartAsync();
        Assert.That(async () => await server.DisposeAsync(), Throws.Nothing);
        Assert.That(async () => await server.DisposeAsync(), Throws.Nothing);
   }

    [Test]
    public async Task TestCannotExecuteMethodsAfterDispose()
    {
        await using Server server = new();
        await server.StartAsync();
        await server.DisposeAsync();
        Assert.Multiple(() =>
        {
            Assert.That(async () => await server.StartAsync(), Throws.InstanceOf<ObjectDisposedException>());
            Assert.That(async () => await server.StopAsync(), Throws.InstanceOf<ObjectDisposedException>());
            Assert.That(async () => await server.SendWebSocketDataAsync("connectionId", "data"), Throws.InstanceOf<ObjectDisposedException>());
            Assert.That(async () => await server.SendWebSocketDataAsync("connectionId", new byte[] { 0x01, 0x02 }), Throws.InstanceOf<ObjectDisposedException>());
            Assert.That(() => server.RegisterHandler("/url", new WebResourceRequestHandler("response")), Throws.InstanceOf<ObjectDisposedException>());
            Assert.That(() => server.RegisterHandler("/url", HttpRequestMethod.Get, new WebResourceRequestHandler("response")), Throws.InstanceOf<ObjectDisposedException>());
            Assert.That(() => server.IgnoreCloseConnectionRequest("connectionId", true), Throws.InstanceOf<ObjectDisposedException>());
        });
    }

    [Test]
    public async Task TestStopAsyncWhenStoppingListenerThrowsObjectDisposedException()
    {
        await using SocketAcceptanceTestServer server = new();
        await server.StartAsync();
        server.ExceptionToThrowInAccept = new ObjectDisposedException(nameof(Server));
        Assert.That(async () => await server.StopAsync(), Throws.Nothing);
    }

    [Test]
    public async Task TestStopAsyncWhenStoppingListenerThrowsSocketException()
    {
        await using SocketAcceptanceTestServer server = new();
        await server.StartAsync();
        server.ExceptionToThrowInAccept = new SocketException();
        Assert.That(async () => await server.StopAsync(), Throws.Nothing);
    }

    [Test]
    public async Task TestStopAsyncWhenStoppingListenerThrowsOperationCanceledException()
    {
        await using SocketAcceptanceTestServer server = new();
        await server.StartAsync();
        server.ExceptionToThrowInAccept = new OperationCanceledException();
        Assert.That(async () => await server.StopAsync(), Throws.Nothing);
    }

    [Test]
    public async Task TestCanStopServerThatIsAboutToAcceptConnection()
    {
        await using HeldAcceptTestServer server = new();
        await server.StartAsync();

        // StopAsync has stopped the listener by the time it returns its task, and then waits for the accept loop.
        Task stopTask = server.StopAsync();
        server.ReleaseAccept();
        await stopTask.WaitAsync(TestSignal.Timeout);
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();

        await server.StopAsync();

        Assert.That(disconnectedEventFired, Is.True);
    }

    [Test]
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
        await tcpClient.ConnectAsync(IPAddress.Loopback, server.Port);
        await connectionProcessed.WaitForSignalAsync();

        NetworkStream stream = tcpClient.GetStream();
        byte[] buffer = new byte[1];
        int bytesRead = 0;
        try
        {
            bytesRead = await stream.ReadAsync(buffer.AsMemory(0, 1)).AsTask().WaitAsync(TestSignal.Timeout);
        }
        catch (IOException)
        {
            // socket.Close() sends a TCP RST; an IOException is an acceptable close signal.
        }

        Assert.That(bytesRead, Is.Zero);
    }

    [Test]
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
        await tcpClient.ConnectAsync(IPAddress.Loopback, server.Port);
        tcpClient.Close();

        await disconnectedEvent.WaitForSignalAsync();
        Assert.Multiple(() =>
        {
            Assert.That(dataSent, Is.False);
        });
    }

    [Test]
    public async Task TestServerCanRespondToWebSocketCloseRequest()
    {
        await using Server server = new();
        await server.StartAsync();

        ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();

        server.IgnoreCloseConnectionRequest(connectionId, true);
        Assert.Multiple(() =>
        {
            Assert.That(async () => await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None), Throws.InstanceOf<WebSocketException>().With.Property("WebSocketErrorCode").EqualTo(WebSocketError.ConnectionClosedPrematurely));
            Assert.That(socket.State, Is.EqualTo(WebSocketState.Aborted));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();

        server.IgnoreCloseConnectionRequest(connectionId, true);
        server.IgnoreCloseConnectionRequest(connectionId, false);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
            Assert.That(socket.State, Is.EqualTo(WebSocketState.Closed));
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();

        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, CancellationToken.None));
        await server.DisconnectAsync(connectionId);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout);
        Assert.Multiple(() =>
        {
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Close));
            Assert.That(socket.State, Is.EqualTo(WebSocketState.CloseReceived));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();

        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, CancellationToken.None));
        await server.DisconnectAsync(connectionId);

        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout);
        Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Close));

        // Complete the close handshake from the client side.
        await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Acknowledging close", CancellationToken.None);

        await disconnectedEvent.WaitForSignalAsync();
        Assert.Multiple(() =>
        {
            Assert.That(socket.State, Is.EqualTo(WebSocketState.Closed));
            Assert.That(closeFramesSent, Is.EqualTo(1));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        string connectionId = await handshakeResponseSent.Task.WaitAsync(TestSignal.Timeout);

        // DisconnectAsync reads the connection state before its first await, so the connection is
        // known to be Connecting when this call returns its task.
        Task disconnectTask = server.DisconnectAsync(connectionId);
        releaseHandshake.SetResult(true);
        await disconnectTask.WaitAsync(TestSignal.Timeout);

        WebSocketReceiveResult result = await socket.ReceiveAsync(buffer, CancellationToken.None).WaitAsync(TestSignal.Timeout);
        Assert.Multiple(() =>
        {
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Close));
            Assert.That(socket.State, Is.EqualTo(WebSocketState.CloseReceived));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        string connectionId = await handshakeResponseSent.Task.WaitAsync(TestSignal.Timeout);

        Task disconnectTask = server.DisconnectAsync(connectionId);
        releaseHandshake.SetResult(true);
        await disconnectTask.WaitAsync(TestSignal.Timeout);

        await disconnectedEvent.WaitForSignalAsync();
        Assert.Multiple(() =>
        {
            Assert.That(dataSentAfterHandshakeResponse, Is.EqualTo(0));
        });
    }

    [Test]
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
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        NetworkStream stream = client.GetStream();
        byte[] upgradeRequest = Encoding.UTF8.GetBytes(
            "GET / HTTP/1.1\r\n" +
            "Host: localhost\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Sec-WebSocket-Version: 13\r\n\r\n");
        await stream.WriteAsync(upgradeRequest.AsMemory());
        await stream.FlushAsync();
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

        Assert.Multiple(() =>
        {
            Assert.That(disconnectTask, Is.Not.Null);
            Assert.That(headerEnd, Is.GreaterThan(0));
            Assert.That(totalRead, Is.GreaterThan(headerEnd + 4));
        });

        // 0x88 is FIN + Close.
        Assert.That(responseBuffer[headerEnd + 4], Is.EqualTo(0x88));
        await disconnectTask!.WaitAsync(TestSignal.Timeout);
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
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

        await socket.SendAsync(Encoding.UTF8.GetBytes("Received from client"), WebSocketMessageType.Text, true, CancellationToken.None);
        await syncEvent.WaitForSignalAsync();
        Assert.Multiple(() =>
        {
            Assert.That(receivedDataConnectionId, Is.EqualTo(connectionId));
            Assert.That(receivedData, Is.Not.Null);
            Assert.That(receivedData, Is.EqualTo("Received from client"));
        });
    }

    [Test]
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
        await socket1.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        string connectionId1 = connectionId;

        using ClientWebSocket socket2 = new();
        await socket2.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        string connectionId2 = connectionId;

        SemaphoreSlim receivedDataEvent = new(0);
        List<string> receivedData = new();
        server.OnDataReceived.AddObserver((e) =>
        {
            receivedData.Add($"{e.ConnectionId}: {e.Data}");
            receivedDataEvent.Release();
        });

        await socket1.SendAsync(Encoding.UTF8.GetBytes("Sent from client 1"), WebSocketMessageType.Text, true, CancellationToken.None);
        await receivedDataEvent.WaitForSignalAsync();

        await socket2.SendAsync(Encoding.UTF8.GetBytes("Sent from client 2"), WebSocketMessageType.Text, true, CancellationToken.None);
        await receivedDataEvent.WaitForSignalAsync();
        Assert.That(receivedData, Is.EquivalentTo(new List<string>() { $"{connectionId1}: Sent from client 1", $"{connectionId2}: Sent from client 2" }));
    }

    [Test]
    public async Task TestServerCanReceiveDataOnBufferBoundary()
    {
        await using Server server = new();
        await server.StartAsync();

        int dataLength = 2 * server.BufferSize;
        SemaphoreSlim syncEvent = new(0);
        string? receivedData = null;
        string data = new('a', dataLength);
        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        server.OnDataReceived.AddObserver((e) =>
        {
            receivedData = e.Data;
            syncEvent.Release();
        });
        await socket.SendAsync(Encoding.UTF8.GetBytes(data), WebSocketMessageType.Text, true, CancellationToken.None);
        await syncEvent.WaitForSignalAsync();
        Assert.Multiple(() =>
        {
            Assert.That(receivedData, Is.EqualTo(data));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        server.OnDataReceived.AddObserver((e) =>
        {
            receivedData = e.Data;
            syncEvent.Release();
        });
        await socket.SendAsync(Encoding.UTF8.GetBytes(data), WebSocketMessageType.Text, true, CancellationToken.None);
        await syncEvent.WaitForSignalAsync();
        Assert.Multiple(() =>
        {
            Assert.That(receivedData, Is.EqualTo(data));
        });
    }

    [Test]
    public async Task TestServerCanReceiveDataOnVeryLongMessage()
    {
        await using Server server = new();
        await server.StartAsync();

        int dataLength = 70000;
        SemaphoreSlim syncEvent = new(0);
        string? receivedData = null;
        string data = new('a', dataLength);
        using ClientWebSocket socket = new();
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        server.OnDataReceived.AddObserver((e) =>
        {
            receivedData = e.Data;
            syncEvent.Release();
        });
        await socket.SendAsync(Encoding.UTF8.GetBytes(data), WebSocketMessageType.Text, true, CancellationToken.None);
        await syncEvent.WaitForSignalAsync();
        Assert.Multiple(() =>
        {
            Assert.That(receivedData, Is.EqualTo(data));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, CancellationToken.None));

        await server.SendWebSocketDataAsync(connectionId, "Sent to client");
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout);
        string receivedData = Encoding.UTF8.GetString(buffer.Array!, 0, result.Count);

        Assert.Multiple(() =>
        {
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Text));
            Assert.That(receivedData, Is.Not.Null);
            Assert.That(receivedData, Is.EqualTo("Sent to client"));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, CancellationToken.None));

        await server.SendWebSocketDataAsync(connectionId, (string)null!);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout);
        string receivedData = Encoding.UTF8.GetString(buffer.Array!, 0, result.Count);

        Assert.Multiple(() =>
        {
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Text));
            Assert.That(receivedData, Is.Not.Null);
            Assert.That(receivedData, Is.EqualTo(""));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, CancellationToken.None));

        await server.SendWebSocketDataAsync(connectionId, data);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout);
        byte[] receivedData = buffer.Array!.AsSpan(0, result.Count).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Binary));
            Assert.That(receivedData, Is.EqualTo(data));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, CancellationToken.None));

        await server.SendWebSocketDataAsync(connectionId, (byte[])null!);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout);
        byte[] receivedData = buffer.Array!.AsSpan(0, result.Count).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Binary));
            Assert.That(receivedData, Is.EqualTo(Array.Empty<byte>()));
        });
    }

    [Test]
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
        await socket1.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        string connectionId1 = connectionId;
        Task<WebSocketReceiveResult> receiveTask1 = Task.Run(() => socket1.ReceiveAsync(buffer1, CancellationToken.None));


        ArraySegment<byte> buffer2 = WebSocket.CreateClientBuffer(1024, 1024);
        using ClientWebSocket socket2 = new();
        await socket2.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        string connectionId2 = connectionId;
        Task<WebSocketReceiveResult> receiveTask2 = Task.Run(() => socket2.ReceiveAsync(buffer2, CancellationToken.None));

        await server.SendWebSocketDataAsync(connectionId1, data1);
        await server.SendWebSocketDataAsync(connectionId2, data2);
        WebSocketReceiveResult result1 = await receiveTask1.WaitAsync(TestSignal.Timeout);
        byte[] receivedData1 = buffer1.Array!.AsSpan(0, result1.Count).ToArray();
        WebSocketReceiveResult result2 = await receiveTask2.WaitAsync(TestSignal.Timeout);
        byte[] receivedData2 = buffer2.Array!.AsSpan(0, result2.Count).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(result1.MessageType, Is.EqualTo(WebSocketMessageType.Binary));
            Assert.That(receivedData1, Is.EqualTo(data1));
            Assert.That(result2.MessageType, Is.EqualTo(WebSocketMessageType.Binary));
            Assert.That(receivedData2, Is.EqualTo(data2));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, CancellationToken.None));

        await server.SendWebSocketDataAsync(connectionId, data);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout);
        byte[] receivedData = buffer.Array!.AsSpan(0, result.Count).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Binary));
            Assert.That(receivedData, Is.EqualTo(data));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, CancellationToken.None));

        await server.SendWebSocketDataAsync(connectionId, data);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout);
        byte[] receivedData = buffer.Array!.AsSpan(0, result.Count).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Binary));
            Assert.That(receivedData, Is.EqualTo(data));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, CancellationToken.None));

        await server.SendWebSocketDataAsync(connectionId, data);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout);
        byte[] receivedData = buffer.Array!.AsSpan(0, result.Count).ToArray();

        Assert.Multiple(() =>
        {
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Binary));
            Assert.That(receivedData, Is.EqualTo(data));
        });
    }

    [Test]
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
        await socket1.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        string connectionId1 = connectionId;
        Task<WebSocketReceiveResult> receiveTask1 = Task.Run(() => socket1.ReceiveAsync(buffer1, CancellationToken.None));


        ArraySegment<byte> buffer2 = WebSocket.CreateClientBuffer(1024, 1024);
        using ClientWebSocket socket2 = new();
        await socket2.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        string connectionId2 = connectionId;
        Task<WebSocketReceiveResult> receiveTask2 = Task.Run(() => socket2.ReceiveAsync(buffer2, CancellationToken.None));

        await server.SendWebSocketDataAsync(connectionId1, "Sent to client 1");
        await server.SendWebSocketDataAsync(connectionId2, "Sent to client 2");
        WebSocketReceiveResult result1 = await receiveTask1.WaitAsync(TestSignal.Timeout);
        string receivedData1 = Encoding.UTF8.GetString(buffer1.Array!, 0, result1.Count);
        WebSocketReceiveResult result2 = await receiveTask2.WaitAsync(TestSignal.Timeout);
        string receivedData2 = Encoding.UTF8.GetString(buffer2.Array!, 0, result2.Count);

        Assert.Multiple(() =>
        {
            Assert.That(result1.MessageType, Is.EqualTo(WebSocketMessageType.Text));
            Assert.That(receivedData1, Is.Not.Null);
            Assert.That(receivedData1, Is.EqualTo("Sent to client 1"));
            Assert.That(result2.MessageType, Is.EqualTo(WebSocketMessageType.Text));
            Assert.That(receivedData2, Is.Not.Null);
            Assert.That(receivedData2, Is.EqualTo("Sent to client 2"));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, CancellationToken.None));

        string data = new('a', dataLength);
        await server.SendWebSocketDataAsync(connectionId, data);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout);
        string receivedData = Encoding.UTF8.GetString(buffer.Array!, 0, result.Count);

        Assert.Multiple(() =>
        {
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Text));
            Assert.That(receivedData, Is.Not.Null);
            Assert.That(receivedData, Is.EqualTo(data));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, CancellationToken.None));

        string data = new('a', dataLength);
        await server.SendWebSocketDataAsync(connectionId, data);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout);
        string receivedData = Encoding.UTF8.GetString(buffer.Array!, 0, result.Count);

        Assert.Multiple(() =>
        {
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Text));
            Assert.That(receivedData, Is.Not.Null);
            Assert.That(receivedData, Is.EqualTo(data));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, CancellationToken.None));

        string data = new('a', dataLength);
        await server.SendWebSocketDataAsync(connectionId, data);
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout);
        string receivedData = Encoding.UTF8.GetString(buffer.Array!, 0, result.Count);

        Assert.Multiple(() =>
        {
            Assert.That(result.MessageType, Is.EqualTo(WebSocketMessageType.Text));
            Assert.That(receivedData, Is.Not.Null);
            Assert.That(receivedData, Is.EqualTo(data));
        });
    }

    [Test]
    public async Task TestSendingWebSocketDataForNullConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.That(async () => await server.SendWebSocketDataAsync(null!, "Sent to client"), Throws.InstanceOf<ArgumentNullException>());
    }

    [Test]
    public async Task TestSendingWebSocketDataForEmptyConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.That(async () => await server.SendWebSocketDataAsync(string.Empty, "Sent to client"), Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public async Task TestSendingWebSocketDataForWhitespaceConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.That(async () => await server.SendWebSocketDataAsync("   ", "Sent to client"), Throws.InstanceOf<ArgumentException>());
    }

    [Test]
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
        HttpResponseMessage responseMessage = await client.GetAsync($"http://localhost:{server.Port}/");
        await syncEvent.WaitForSignalAsync();
        string responseContent = await responseMessage.Content.ReadAsStringAsync();
        Assert.That(server.Log, Is.EquivalentTo(expectedLog));
    }

    [Test]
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
        HttpResponseMessage responseMessage = await client.PostAsync($"http://localhost:{server.Port}/", null);
        await syncEvent.WaitForSignalAsync();
        string responseContent = await responseMessage.Content.ReadAsStringAsync();
        Assert.That(responseContent, Is.EqualTo("hello world"));
        Assert.That(server.Log, Is.EquivalentTo(expectedLog));
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();

        // Consume the signal for the handshake request, so that the next one is for the
        // WebSocket text frame.
        await dataReceivedEvent.WaitForSignalAsync();

        ArraySegment<byte> buffer = WebSocket.CreateClientBuffer(1024, 1024);
        Task<WebSocketReceiveResult> receiveTask = Task.Run(() => socket.ReceiveAsync(buffer, CancellationToken.None));

        await socket.SendAsync(Encoding.UTF8.GetBytes("Received from client"), WebSocketMessageType.Text, true, CancellationToken.None);
        await dataReceivedEvent.WaitForSignalAsync();
        await server.SendWebSocketDataAsync(connectionId, "Sent to client");
        WebSocketReceiveResult result = await receiveTask.WaitAsync(TestSignal.Timeout);
        string sentData = Encoding.UTF8.GetString(buffer.Array!, 0, result.Count);
        Assert.That(receivedData, Is.EqualTo("Received from client"));
        Assert.That(sentData, Is.EqualTo("Sent to client"));
        Assert.That(server.Log, Is.EquivalentTo(expectedLog));
    }

    [Test]
    public async Task TestSettingIgnoreCloseRequestForInvalidConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.That(() => server.IgnoreCloseConnectionRequest("invalidConnectionId", true), Throws.InstanceOf<PinchHitterException>());
    }

    [Test]
    public async Task TestSettingIgnoreCloseRequestForNullConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.That(() => server.IgnoreCloseConnectionRequest(null!, true), Throws.InstanceOf<ArgumentNullException>());
    }

    [Test]
    public async Task TestSettingIgnoreCloseRequestForEmptyConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.That(() => server.IgnoreCloseConnectionRequest(string.Empty, true), Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public async Task TestSettingIgnoreCloseRequestForWhitespaceConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.That(() => server.IgnoreCloseConnectionRequest("   ", true), Throws.InstanceOf<ArgumentException>());
    }

    [Test]
    public async Task TestDisconnectingForInvalidConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.That(async () => await server.DisconnectAsync("invalidConnectionId"), Throws.InstanceOf<PinchHitterException>());
    }

    [Test]
    public async Task TestSendingDataForInvalidConnectionIdThrows()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.Multiple(() =>
        {
            Assert.That(async () => await server.SendWebSocketDataAsync("invalidConnectionId", "Sent to client"), Throws.InstanceOf<PinchHitterException>());
            Assert.That(async () => await server.SendWebSocketDataAsync("invalidConnectionId", new byte[] { 0x01, 0x02, 0x03 }), Throws.InstanceOf<PinchHitterException>());
        });
    }

    [Test]
    public async Task TestCannotSetReceiveBufferSizeOnStartedServer()
    {
        await using Server server = new();
        await server.StartAsync();

        Assert.That(() => server.BufferSize = 2048, Throws.InstanceOf<InvalidOperationException>());
    }

    [Test]
    public async Task TestCanSetReceiveBufferSize()
    {
        await using Server localServer = new()
        {
            BufferSize = 8192
        };
        Assert.That(localServer.BufferSize, Is.EqualTo(8192));
    }

    [Test]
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

            Assert.That(server.Port, Is.EqualTo(specificPort));
            break;
        }
    }

    [Test]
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
        await socket.ConnectAsync(IPAddress.Loopback, server.Port);
        await connectionEvent.WaitForSignalAsync();

        // LingerOption(true, 0) causes Close() to send a TCP RST instead of the normal
        // FIN/FIN-ACK sequence. This causes the server's ReadAsync to throw IOException
        // rather than returning 0 bytes (which would be a clean EOF from a graceful close).
        socket.LingerState = new LingerOption(true, 0);
        socket.Close();

        await disconnectionEvent.WaitForSignalAsync();
    }

    [Test]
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
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        NetworkStream stream = client.GetStream();

        // Send headers only. Content-Length declares a 5-byte body that is not yet sent.
        // Once the server reads again, it has found the message to be incomplete.
        byte[] headers = Encoding.UTF8.GetBytes("POST / HTTP/1.1\r\nHost: localhost\r\nContent-Length: 5\r\n\r\n");
        await stream.WriteAsync(headers.AsMemory());
        await stream.FlushAsync();
        await server.WaitForReadAfterAsync(headers.Length);
        Assert.That(receivedData.Task.IsCompleted, Is.False);

        // Send the body. TryGetCompleteMessageLength now returns true and the message is processed.
        byte[] body = Encoding.UTF8.GetBytes("hello");
        await stream.WriteAsync(body.AsMemory());
        await stream.FlushAsync();

        string data = await receivedData.Task.WaitAsync(TestSignal.Timeout);
        Assert.That(data, Does.EndWith("hello"));
    }

    [Test]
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
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        NetworkStream stream = client.GetStream();

        // Complete the WebSocket upgrade handshake manually.
        byte[] upgradeRequest = Encoding.UTF8.GetBytes(
            "GET / HTTP/1.1\r\n" +
            "Host: localhost\r\n" +
            "Upgrade: websocket\r\n" +
            "Connection: Upgrade\r\n" +
            "Sec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\n" +
            "Sec-WebSocket-Version: 13\r\n\r\n");
        await stream.WriteAsync(upgradeRequest.AsMemory());
        await stream.FlushAsync();

        // Read until the complete 101 response has arrived (HTTP headers end with \r\n\r\n).
        // A loop is required because a single ReadAsync may not return the full response.
        byte[] responseBuffer = new byte[1024];
        int totalRead = 0;
        do
        {
            totalRead += await stream.ReadAsync(responseBuffer.AsMemory(totalRead));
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
        await stream.WriteAsync(frame.AsMemory(0, 2));
        await stream.FlushAsync();
        await server.WaitForReadAfterAsync(upgradeRequest.Length + 2);
        Assert.That(receivedData.Task.IsCompleted, Is.False);

        // Send the rest of the frame. TryGetCompleteMessageLength now returns true.
        await stream.WriteAsync(frame.AsMemory(2, frame.Length - 2));
        await stream.FlushAsync();

        string data = await receivedData.Task.WaitAsync(TestSignal.Timeout);
        Assert.That(data, Is.EqualTo("hello"));
    }

    [Test]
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
        HttpResponseMessage response = await client.GetAsync($"https://localhost:{server.Port}/");
        string content = await response.Content.ReadAsStringAsync();
        Assert.Multiple(() =>
        {
            Assert.That(response.StatusCode, Is.EqualTo(HttpStatusCode.OK));
            Assert.That(content, Contains.Substring("hello world"));
        });
    }

    [Test]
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
        await socket.ConnectAsync(new Uri($"wss://localhost:{server.Port}"), CancellationToken.None);
        await connectionEvent.WaitForSignalAsync();

        SemaphoreSlim dataReceivedEvent = new(0);
        string? receivedData = null;
        server.OnDataReceived.AddObserver((e) =>
        {
            receivedData = e.Data;
            dataReceivedEvent.Release();
        });

        await socket.SendAsync(Encoding.UTF8.GetBytes("hello over SSL"), WebSocketMessageType.Text, true, CancellationToken.None);
        await dataReceivedEvent.WaitForSignalAsync();
        Assert.Multiple(() =>
        {
            Assert.That(receivedData, Is.EqualTo("hello over SSL"));
        });
    }

    [Test]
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
        await tcpClient.ConnectAsync(IPAddress.Loopback, server.Port);
        NetworkStream stream = tcpClient.GetStream();
        byte[] data = Encoding.UTF8.GetBytes("GET / HTTP/1.1\r\n\r\n");
        await stream.WriteAsync(data.AsMemory());

        // After SSL fails the server disposes the stream, closing the connection.
        // Waiting for ReadAsync to return is a deterministic signal that the catch
        // block in UpgradeSslStreamAsync ran and the connection was cleaned up.
        byte[] buffer = new byte[1];
        int bytesRead = 0;
        try
        {
            bytesRead = await stream.ReadAsync(buffer.AsMemory(0, 1)).AsTask().WaitAsync(TestSignal.Timeout);
        }
        catch (IOException)
        {
            // Closing the connection with unread data sends a TCP RST, which is an acceptable close signal.
        }

        Assert.That(bytesRead, Is.Zero);
        Assert.That(async () => await server.StopAsync(), Throws.Nothing);
    }

    [Test]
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
        await tcpClient.ConnectAsync(IPAddress.Loopback, server.Port);

        // The server accepts again only once it has handled the failure.
        await server.HandshakeFailureHandled.WaitAsync(TestSignal.Timeout);
        Assert.That(async () => await server.StopAsync(), Throws.Nothing);
    }

    [Test]
    public async Task TestServerHandlesIoExceptionDuringSslHandshake()
    {
        // Uses a subclass that throws IOException directly from UpgradeSslStreamAsync,
        // deterministically covering the catch (IOException) branch in AcceptConnectionsAsync.
        X509Certificate2 certificate = CreateTestCertificate();
        await using SslFailureTestServer server = new(new IOException("Simulated I/O failure during SSL handshake"));
        server.Certificate = certificate;
        await server.StartAsync();

        using TcpClient tcpClient = new();
        await tcpClient.ConnectAsync(IPAddress.Loopback, server.Port);

        // The server accepts again only once it has handled the failure.
        await server.HandshakeFailureHandled.WaitAsync(TestSignal.Timeout);
        Assert.That(async () => await server.StopAsync(), Throws.Nothing);
    }

    [Test]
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
        using HttpResponseMessage responseMessage = await client.GetAsync($"http://localhost:{server.Port}/");
        string connectionId = await responseSent.Task.WaitAsync(TestSignal.Timeout);

        // DisconnectAsync closes the stream before its first await.
        Task disconnectTask = server.DisconnectAsync(connectionId);
        releaseResponse.SetResult(true);
        await disconnectTask.WaitAsync(TestSignal.Timeout);
        await disconnectedEvent.WaitForSignalAsync();
    }

    [Test]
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
        await client.ConnectAsync(IPAddress.Loopback, server.Port);
        byte[] request = Encoding.UTF8.GetBytes("GET / HTTP/1.1\r\nHost: localhost\r\n\r\n");
        await client.GetStream().WriteAsync(request.AsMemory());
        requestWritten.Set();
        await dataSentEvent.WaitForSignalAsync();

        Assert.That(logWhenDataSent, Has.Count.EqualTo(3));
        Assert.That(logWhenDataSent[0], Is.EqualTo("Client connected"));
        Assert.That(logWhenDataSent[1], Does.StartWith("RECV"));
        Assert.That(logWhenDataSent[2], Does.StartWith("SEND"));
    }

    private static X509Certificate2 CreateTestCertificate()
    {
        using RSA rsa = RSA.Create(2048);
        CertificateRequest request = new("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using X509Certificate2 ephemeral = request.CreateSelfSigned(DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));

        // Export to PFX and reimport so the private key is stored in a key container
        // rather than as an ephemeral key. This is required on Windows (Schannel) for
        // SslStream.AuthenticateAsServerAsync to succeed.
        return X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), password: null);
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
    private class ReadTrackingTestServer : Server
    {
        private readonly TaskCompletionSource<ReadTrackingStream> streamCreated = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public ReadTrackingTestServer()
        {
            this.Certificate = CreateTestCertificate();
        }

        /// <summary>
        /// Waits until the server has processed the given number of bytes and asked for more.
        /// </summary>
        public async Task WaitForReadAfterAsync(int byteCount)
        {
            ReadTrackingStream stream = await this.streamCreated.Task.WaitAsync(TestSignal.Timeout);
            await stream.WaitForReadAfterAsync(byteCount).WaitAsync(TestSignal.Timeout);
        }

        protected override Task<Stream> UpgradeSslStreamAsync(Stream innerStream, X509Certificate2 certificate)
        {
            ReadTrackingStream stream = new(innerStream);
            this.streamCreated.SetResult(stream);
            return Task.FromResult<Stream>(stream);
        }
    }

    private class ReadTrackingStream(Stream innerStream) : Stream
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

        public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => innerStream.WriteAsync(buffer, offset, count, cancellationToken);

        public override void Write(byte[] buffer, int offset, int count) => innerStream.Write(buffer, offset, count);

        public override Task FlushAsync(CancellationToken cancellationToken) => innerStream.FlushAsync(cancellationToken);

        public override void Flush() => innerStream.Flush();

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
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

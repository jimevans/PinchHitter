namespace PinchHitter;

using System.Net;
using System.Text;
using System.Threading.Tasks;

public class HttpRequestProcessorTests
{
    [Fact]
    public async Task TestProcessRequest()
    {
        HttpRequestProcessor processor = new();
        processor.RegisterHandler("/", new WebResourceRequestHandler("Hello world"));
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", out HttpRequest request);
        HttpResponse response = await processor.ProcessRequestAsync("connectionId", request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task TestProcessingRequestRaisesRequestHandlingEvent()
    {
        bool eventRaised = false;
        HttpRequestHandler handler = new WebResourceRequestHandler("Hello world");
        handler.OnRequestHandling.AddObserver((e) => {
            Assert.Multiple(
                () => Assert.Equal("connectionId", e.ConnectionId),
                () => Assert.NotEmpty(e.RequestId),
                () => Assert.Equal("HTTP/1.1", e.HttpVersion),
                () => Assert.Equal(HttpRequestMethod.Get, e.Method),
                () => Assert.Equal("http://example.com/", e.Uri!.ToString()),
                () => Assert.Single(e.Headers),
                () => Assert.Contains("Host", e.Headers),
                () => Assert.Empty(e.Body));
            eventRaised = true;
        });

        HttpRequestProcessor processor = new();
        processor.RegisterHandler("/", handler);
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", out HttpRequest request);
        HttpResponse response = await processor.ProcessRequestAsync("connectionId", request);
        Assert.True(eventRaised);
    }

    [Fact]
    public async Task TestProcessingRequestRaisesRequestHandledEvent()
    {
        bool eventRaised = false;
        HttpRequestHandler handler = new WebResourceRequestHandler("Hello world");
        handler.OnRequestHandled.AddObserver((e) => {
            Assert.Multiple(
                () => Assert.Equal("connectionId", e.ConnectionId),
                () => Assert.NotEmpty(e.RequestId),
                () => Assert.Equal("HTTP/1.1", e.HttpVersion),
                () => Assert.Equal(HttpStatusCode.OK, e.StatusCode),
                () => Assert.Equal("OK", e.ReasonPhrase),
                () => Assert.Equal(5, e.Headers.Count),
                () => Assert.Contains("Connection", e.Headers),
                () => Assert.Contains("Server", e.Headers),
                () => Assert.Contains("Date", e.Headers),
                () => Assert.Contains("Content-Type", e.Headers),
                () => Assert.Contains("Content-Length", e.Headers),
                () => Assert.Equal("Hello world", e.Body));
            eventRaised = true;
        });

        HttpRequestProcessor processor = new();
        processor.RegisterHandler("/", handler);
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", out HttpRequest request);
        HttpResponse response = await processor.ProcessRequestAsync("connectionId", request);
        Assert.True(eventRaised);
    }

    [Fact]
    public async Task TestProcessNotFoundRequest()
    {
        HttpRequestProcessor processor = new();
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", out HttpRequest request);
        HttpResponse response = await processor.ProcessRequestAsync("connectionId", request);
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task TestProcessRedirectRequest()
    {
        HttpRequestProcessor processor = new();
        processor.RegisterHandler("/", new RedirectRequestHandler("/index.html"));
        _  = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", out HttpRequest request);
        HttpResponse response = await processor.ProcessRequestAsync("connectionId", request);
        Assert.Multiple(
            () => Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode),
            () => Assert.Contains("Location", response.Headers),
            () => Assert.Single(response.Headers["Location"]),
            () => Assert.Equal("/index.html", response.Headers["Location"][0]));
    }

    [Fact]
    public async Task TestProcessInvalidMethodRequest()
    {
        HttpRequestProcessor processor = new();
        processor.RegisterHandler("/", HttpRequestMethod.Post, new WebResourceRequestHandler("hello"));
        processor.RegisterHandler("/", HttpRequestMethod.Delete, new WebResourceRequestHandler("world"));
        _  = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", out HttpRequest request);
        HttpResponse response = await processor.ProcessRequestAsync("connectionId", request);
        Assert.Multiple(
            () => Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode),
            () => Assert.Contains("Allow", response.Headers),
            () => Assert.Single(response.Headers["Allow"]),
            () => Assert.Equal("DELETE, POST", response.Headers["Allow"][0]));
    }

    [Fact]
    public async Task TestProcessRequestNeedingAuthentication()
    {
        AuthenticatedResourceRequestHandler resource = new("hello world");
        resource.AddAuthenticator(new BasicWebAuthenticator("userName", "P@ssw0rd!"));
        HttpRequestProcessor processor = new();
        processor.RegisterHandler("/", resource);
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", out HttpRequest request);
        HttpResponse response = await processor.ProcessRequestAsync("connectionId", request);
        Assert.Multiple(
            () => Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode),
            () => Assert.Contains("Www-Authenticate", response.Headers),
            () => Assert.Single(response.Headers["Www-Authenticate"]),
            () => Assert.Equal("Basic", response.Headers["Www-Authenticate"][0]));
    }

    [Fact]
    public async Task TestProcessRequestWithValidAuthorizationResponse()
    {
        string userName = "userName";
        string password = "P@ssw0rd!";
        string base64AuthHeaderValue = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:{password}"));

        AuthenticatedResourceRequestHandler resource = new("hello world");
        resource.AddAuthenticator(new BasicWebAuthenticator(userName, password));
        HttpRequestProcessor processor = new();
        processor.RegisterHandler("/", resource);
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", out HttpRequest request);
        request.Headers["Authorization"] = new List<string>() { $"Basic {base64AuthHeaderValue}" };
        HttpResponse response = await processor.ProcessRequestAsync("connectionId", request);
        Assert.Multiple(
            () => Assert.Equal(HttpStatusCode.OK, response.StatusCode),
            () => Assert.Equal("hello world", response.TextBodyContent),
            () => Assert.Equal(Encoding.UTF8.GetBytes("hello world"), response.BodyContentBytes.ToArray()));
    }

    [Fact]
    public async Task TestProcessRequestWithNonAuthorizingResponse()
    {
        string userName = "userName";
        string password = "P@ssw0rd!";
        string base64AuthHeaderValue = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:invalid{password}"));

        AuthenticatedResourceRequestHandler resource = new("hello world");
        resource.AddAuthenticator(new BasicWebAuthenticator(userName, password));
        HttpRequestProcessor processor = new();
        processor.RegisterHandler("/", resource);
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", out HttpRequest request);
        request.Headers["Authorization"] = new List<string>() { $"Basic {base64AuthHeaderValue}" };
        HttpResponse response = await processor.ProcessRequestAsync("connectionId", request);
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
    }

    [Fact]
    public async Task TestProcessRequestWithInvalidAuthorizationResponse()
    {
        string userName = "userName";
        string password = "P@ssw0rd!";
        string base64AuthHeaderValue = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:{password}"));

        AuthenticatedResourceRequestHandler resource = new("hello world");
        resource.AddAuthenticator(new BasicWebAuthenticator(userName, password));
        HttpRequestProcessor processor = new();
        processor.RegisterHandler("/", resource);
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", out HttpRequest request);
        request.Headers["Authorization"] = new List<string>();
        HttpResponse response = await processor.ProcessRequestAsync("connectionId", request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task TestProcessMalformedRequestResponse()
    {
        WebResourceRequestHandler resource = new("hello world");
        HttpRequestProcessor processor = new();
        processor.RegisterHandler("/", resource);
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\n\r\n", out HttpRequest request);
        HttpResponse response = await processor.ProcessRequestAsync("connectionId", request);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task TestProcessWebSocketUpgradeRequest()
    {
        HttpRequestProcessor processor = new();
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", out HttpRequest request);
        request.Headers["Connection"] = new List<string>() { "Upgrade" };
        request.Headers["Upgrade"] = new List<string>() { "websocket" };
        request.Headers["Sec-WebSocket-Key"] = new List<string>() { "AWebSocketSecurityKey" };
        HttpResponse response = await processor.ProcessRequestAsync("connectionId", request);
        Assert.Equal(HttpStatusCode.SwitchingProtocols, response.StatusCode);
    }

    [Fact]
    public void TestRegisterHandlerWithNullUrlThrows()
    {
        HttpRequestProcessor processor = new();
        Assert.Throws<ArgumentNullException>(() => processor.RegisterHandler(null!, HttpRequestMethod.Get, new WebResourceRequestHandler("hello")));
    }

    [Fact]
    public void TestRegisterHandlerWithEmptyUrlThrows()
    {
        HttpRequestProcessor processor = new();
        Assert.Throws<ArgumentException>(() => processor.RegisterHandler(string.Empty, HttpRequestMethod.Get, new WebResourceRequestHandler("hello")));
    }

    [Fact]
    public void TestRegisterHandlerWithWhitespaceUrlThrows()
    {
        HttpRequestProcessor processor = new();
        Assert.Throws<ArgumentException>(() => processor.RegisterHandler("   ", HttpRequestMethod.Get, new WebResourceRequestHandler("hello")));
    }

    [Fact]
    public void TestRegisterHandlerWithNullHandlerThrows()
    {
        HttpRequestProcessor processor = new();
        Assert.Throws<ArgumentNullException>(() => processor.RegisterHandler("/test", HttpRequestMethod.Get, null!));
    }
}

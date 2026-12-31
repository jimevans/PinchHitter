namespace PinchHitter;

using System.Text;

public class HttpRequestTests
{
    [Fact]
    public void TestCanParseHttpRequest()
    {
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\nUser-Agent:Test User Agent\r\n\r\nHello world", out HttpRequest request);
        Assert.Multiple(
            () => Assert.Equal("HTTP/1.1", request.HttpVersion),
            () => Assert.Equal(HttpRequestMethod.Get, request.Method),
            () => Assert.Equal("/", request.Uri!.AbsolutePath),
            () => Assert.Equal(2, request.Headers.Count),
            () => Assert.Contains("Host", request.Headers),
            () => Assert.Single(request.Headers["Host"]),
            () => Assert.Equal("example.com", request.Headers["Host"][0]),
            () => Assert.Contains("User-Agent", request.Headers),
            () => Assert.Single(request.Headers["User-Agent"]),
            () => Assert.Equal("Test User Agent", request.Headers["User-Agent"][0]),
            () => Assert.Equal("Hello world", request.Body),
            () => Assert.False(request.IsWebSocketHandshakeRequest));
    }

    [Fact]
    public void TestCanParseHttpRequestWithRepeatedHeaders()
    {
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\nCookie:name1;value1\r\nCookie:name2;value2\r\n\r\nHello world", out HttpRequest request);
        Assert.Multiple(
            () => Assert.Equal("HTTP/1.1", request.HttpVersion),
            () => Assert.Equal(HttpRequestMethod.Get, request.Method),
            () => Assert.Equal("/", request.Uri!.AbsolutePath),
            () => Assert.Equal(2, request.Headers.Count),
            () => Assert.Contains("Host", request.Headers),
            () => Assert.Single(request.Headers["Host"]),
            () => Assert.Equal("example.com", request.Headers["Host"][0]),
            () => Assert.Contains("Cookie", request.Headers),
            () => Assert.Equal(2, request.Headers["Cookie"].Count),
            () => Assert.Equal("name1;value1", request.Headers["Cookie"][0]),
            () => Assert.Equal("name2;value2", request.Headers["Cookie"][1]),
            () => Assert.Equal("Hello world", request.Body));
    }

    [Fact]
    public void TestCanParseHttpRequestWithCaseInsensitiveHeaders()
    {
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\nCookie:name1;value1\r\ncookie:name2;value2\r\n\r\nHello world", out HttpRequest request);
        Assert.Multiple(
            () => Assert.Equal("HTTP/1.1", request.HttpVersion),
            () => Assert.Equal(HttpRequestMethod.Get, request.Method),
            () => Assert.Equal("/", request.Uri!.AbsolutePath),
            () => Assert.Equal(2, request.Headers.Count),
            () => Assert.Contains("Host", request.Headers),
            () => Assert.Single(request.Headers["Host"]),
            () => Assert.Equal("example.com", request.Headers["Host"][0]),
            () => Assert.Contains("Cookie", request.Headers),
            () => Assert.Equal(2, request.Headers["Cookie"].Count),
            () => Assert.Equal("name1;value1", request.Headers["Cookie"][0]),
            () => Assert.Equal("name2;value2", request.Headers["Cookie"][1]),
            () => Assert.Equal("Hello world", request.Body));
    }

    [Fact]
    public void TestCanParseHttpRequestWithMultipleBodySegments()
    {
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\nHello world\r\nAnd good day", out HttpRequest request);
        Assert.Multiple(
            () => Assert.Equal("HTTP/1.1", request.HttpVersion),
            () => Assert.Equal(HttpRequestMethod.Get, request.Method),
            () => Assert.Equal("/", request.Uri!.AbsolutePath),
            () => Assert.Equal("Hello world\nAnd good day", request.Body));
    }

    [Theory]
    [InlineData("\r\n\r\nHello\r\nworld\n\u00e9\r\n", "Hello\nworld\n\u00e9\n", "Hello\r\nworld\n\u00e9\r\n")]
    [InlineData("\r\n\r\n\r\n\r\nHello", "Hello", "\r\n\r\nHello")]
    [InlineData("\r\n\r\n", "", "")]
    [InlineData("", "", "")]
    public void TestBodyNormalizesLineBreaksAndBodyBytesDoesNot(string requestEnd, string expectedBody, string expectedContent)
    {
        bool parsed = HttpRequest.TryParse($"GET / HTTP/1.1\r\nHost: example.com{requestEnd}", out HttpRequest request);
        Assert.True(parsed);
        Assert.Equal(expectedBody, request.Body);
        Assert.Equal(Encoding.UTF8.GetBytes(expectedContent), request.BodyBytes.ToArray());
    }

    [Fact]
    public void TestCanDetectWebSocketHandshakeRequest()
    {
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nConnection:Upgrade\r\nUpgrade:websocket\r\nSec-WebSocket-Key:AWebSocketKey\r\n\r\nHello world", out HttpRequest request);
        Assert.True(request.IsWebSocketHandshakeRequest);
    }

    [Theory]
    [InlineData("Connection: keep-alive, Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Key: key", true)]
    [InlineData("Connection: keep-alive\r\nConnection: Upgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Key: key", true)]
    [InlineData("connection: UPGRADE\r\nupgrade: h2c,WebSocket\r\nsec-websocket-key: key", true)]
    [InlineData("Connection: keep-alive\r\nUpgrade: websocket\r\nSec-WebSocket-Key: key", false)]
    [InlineData("Connection: NotUpgrade\r\nUpgrade: websocket\r\nSec-WebSocket-Key: key", false)]
    [InlineData("Connection: Upgrade\r\nUpgrade: h2c\r\nSec-WebSocket-Key: key", false)]
    [InlineData("Connection: Upgrade\r\nSec-WebSocket-Key: key", false)]
    [InlineData("Connection: Upgrade\r\nUpgrade: websocket", false)]
    public void TestDetectsWebSocketHandshakeRequestFromHeaderTokens(string headers, bool isHandshake)
    {
        bool parsed = HttpRequest.TryParse($"GET / HTTP/1.1\r\nHost: example.com\r\n{headers}\r\n\r\n", out HttpRequest request);
        Assert.True(parsed);
        Assert.Equal(isHandshake, request.IsWebSocketHandshakeRequest);
    }

    [Fact]
    public void TestNoHostHeaderFailsToParse()
    {
        bool parsed = HttpRequest.TryParse("GET / HTTP/1.1\r\n\r\nHello world\r\nAnd good day", out HttpRequest _);
        Assert.False(parsed);
    }

    [Fact]
    public void TestMultipleHostHeadersFailsToParse()
    {
        bool parsed = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\nHost: busted.example.com\r\n\r\nHello world\r\nAnd good day", out HttpRequest _);
        Assert.False(parsed);
    }

    [Fact]
    public void TestMalformedInitialLineFailsToParse()
    {
        bool parsed = HttpRequest.TryParse("GET HTTP/1.1\r\nHost: example.com\r\n\r\nHello world\r\nAnd good day", out HttpRequest _);
        Assert.False(parsed);
    }

    [Fact]
    public void TestInvalidMethodNameFailsToParse()
    {
        bool parsed = HttpRequest.TryParse("INVALID / HTTP/1.1\r\nHost: example.com\r\n\r\nHello world\r\nAnd good day", out HttpRequest _);
        Assert.False(parsed);
    }

    [Fact]
    public void TestInvalidUrlFailsToParse()
    {
        bool parsed = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: \r\n\r\nHello world\r\nAnd good day", out HttpRequest _);
        Assert.False(parsed);
    }

    [Fact]
    public void TestInitialLineOnlyFailsToParse()
    {
        bool parsed = HttpRequest.TryParse("GET / HTTP/1.1", out HttpRequest _);
        Assert.False(parsed);
    }

    [Fact]
    public void TestInvalidHeaderFailsToParse()
    {
        bool parsed = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost example.com\r\n\r\nHello world\r\nAnd good day", out HttpRequest _);
        Assert.False(parsed);
    }
}

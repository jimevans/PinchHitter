namespace PinchHitter;

using System.Net;
using System.Text;
using System.Threading.Tasks;

public class WebResourceRequestHandlerTests
{
    [Fact]
    public async Task TestHandlerReturnsOKResponse()
    {
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\nUser-Agent:Test User Agent\r\n\r\n", out HttpRequest request);
        WebResourceRequestHandler handler = new("content");
        HttpResponse response = await handler.HandleRequestAsync("connectionId", request);
        Assert.Multiple(
            () => Assert.Equal(Encoding.UTF8.GetBytes("content"), handler.Data.ToArray()),
            () => Assert.Equal("text/html;charset=utf-8", handler.MimeType),
            () => Assert.Equal(HttpStatusCode.OK, response.StatusCode),
            () => Assert.Equal("content", response.TextBodyContent),
            () => Assert.Equal(Encoding.UTF8.GetBytes("content"), response.BodyContentBytes.ToArray()));
    }

    [Fact]
    public async Task TestHandlerResponseContainsCorrectlyFormattedDateHeader()
    {
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", out HttpRequest request);
        WebResourceRequestHandler handler = new("content");
        HttpResponse response = await handler.HandleRequestAsync("connectionId", request);
        Assert.Multiple(
            () => Assert.Contains("Date", response.Headers),
            () => Assert.Single(response.Headers["Date"]),
            () => Assert.Matches(@"^\w{3}, \d{2} \w{3} \d{4} \d{2}:\d{2}:\d{2} GMT$", response.Headers["Date"][0]));
    }

    [Fact]
    public async Task TestHandlerResponseContainsLibraryVersionInServerHeader()
    {
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", out HttpRequest request);
        WebResourceRequestHandler handler = new("content");
        HttpResponse response = await handler.HandleRequestAsync("connectionId", request);
        Version version = typeof(Server).Assembly.GetName().Version!;
        Assert.Equal([$"PinchHitter/{version.Major}.{version.Minor}.{version.Build}"], response.Headers["Server"]);
    }
}

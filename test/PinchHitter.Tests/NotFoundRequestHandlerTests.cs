namespace PinchHitter;

using System.Net;
using System.Text;
using System.Threading.Tasks;

public class NotFoundRequestHandlerTests
{
    [Fact]
    public async Task TestHandlerReturnsNotFoundResponse()
    {
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\nUser-Agent:Test User Agent\r\n\r\n", out HttpRequest request);
        NotFoundRequestHandler handler = new("Not Found");
        HttpResponse response = await handler.HandleRequestAsync("connectionId", request);
        Assert.Multiple(
            () => Assert.Equal(HttpStatusCode.NotFound, response.StatusCode),
            () => Assert.Equal("Not Found", response.TextBodyContent),
            () => Assert.Equal(Encoding.UTF8.GetBytes("Not Found"), response.BodyContentBytes.ToArray()));
    }
}

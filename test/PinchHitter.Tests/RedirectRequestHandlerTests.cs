namespace PinchHitter;

using System.Net;
using System.Threading.Tasks;

public class RedirectRequestHandlerTests
{
    [Fact]
    public async Task TestHandlerReturnsNotFoundResponse()
    {
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\nUser-Agent:Test User Agent\r\n\r\n", out HttpRequest request);
        RedirectRequestHandler handler = new("/redirected");
        HttpResponse response = await handler.HandleRequestAsync("connectionId", request);
        Assert.Multiple(
            () => Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode),
            () => Assert.Contains("Location", response.Headers),
            () => Assert.Single(response.Headers["Location"]),
            () => Assert.Equal("/redirected", response.Headers["Location"][0]),
            () => Assert.Empty(response.BodyContentBytes.ToArray()));
    }

}

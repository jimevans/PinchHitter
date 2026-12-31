namespace PinchHitter;

using System.Net;
using System.Text;
using System.Threading.Tasks;

public class BadRequestHandlerTests
{
    [Fact]
    public async Task TestHandlerReturnsBadRequestResponse()
    {
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\nUser-Agent:Test User Agent\r\n\r\n", out HttpRequest request);
        BadRequestHandler handler = new("Bad Request");
        HttpResponse response = await handler.HandleRequestAsync("connectionId", request);
        Assert.Multiple(
            () => Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode),
            () => Assert.Equal("Bad Request", response.TextBodyContent),
            () => Assert.Equal(Encoding.UTF8.GetBytes("Bad Request"), response.BodyContentBytes.ToArray()));
    }
}

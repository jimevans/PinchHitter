namespace PinchHitter;

using System.Net;
using System.Text;
using System.Threading.Tasks;

public class MethodNotAllowedRequestHandlerTests
{
    [Fact]
    public async Task TestHandlerReturnsMethodNotAllowedResponse()
    {
        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\nUser-Agent:Test User Agent\r\n\r\n", out HttpRequest request);
        MethodNotAllowedRequestHandler handler = new("Method Not Allowed", [HttpRequestMethod.Post, HttpRequestMethod.Delete]);
        HttpResponse response = await handler.HandleRequestAsync("connectionId", request);
        Assert.Multiple(
            () => Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode),
            () => Assert.Equal("Method Not Allowed", response.TextBodyContent),
            () => Assert.Equal(Encoding.UTF8.GetBytes("Method Not Allowed"), response.BodyContentBytes.ToArray()),
            () => Assert.Contains("Allow", response.Headers),
            () => Assert.Single(response.Headers["Allow"]),
            () => Assert.Equal("DELETE, POST", response.Headers["Allow"][0]));
    }

    [Fact]
    public void TestHandlerWithoutValidMethodListThrows()
    {
        ArgumentNullException exception = Assert.ThrowsAny<ArgumentNullException>(() => { MethodNotAllowedRequestHandler handler = new("Method Not Allowed", null!); });
        Assert.Contains("Request handler requires list of valid methods.", exception.Message);
    }

    [Fact]
    public void TestHandlerWithEmptyMethodListThrows()
    {
        ArgumentException exception = Assert.ThrowsAny<ArgumentException>(() => { MethodNotAllowedRequestHandler handler = new("Method Not Allowed", new List<HttpRequestMethod>()); });
        Assert.Contains("List of HttpMethod values must contain at least one entry.", exception.Message);
    }
}

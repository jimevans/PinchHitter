namespace PinchHitter;

using System.Net;
using System.Text;

public class HttpResponseTests
{
    [Fact]
    public void TestCanCreateResponse()
    {
        HttpResponse response = new("requestId");
        response.Headers["Custom-Header"] = new List<string>() { "Custom Header Value" };
        response.TextBodyContent = "hello world";
        Assert.Multiple(
            () => Assert.Equal(HttpStatusCode.OK, response.StatusCode),
            () => Assert.Equal("OK", response.ReasonPhrase),
            () => Assert.Equal("HTTP/1.1", response.HttpVersion),
            () => Assert.Single(response.Headers),
            () => Assert.Contains("Custom-Header", response.Headers),
            () => Assert.NotEmpty(response.BodyContentBytes.ToArray()),
            () => Assert.Equal(66, response.ToByteArray().Length));
    }

    [Fact]
    public void TestResponseWithUnsupportedStatusCode()
    {
        HttpResponse response = new("requestId")
        {
            StatusCode = HttpStatusCode.Unused
        };
        string responseTextContent = Encoding.UTF8.GetString(response.ToByteArray());
        string[] responseLines = responseTextContent.Split("\r\n");
        Assert.Multiple(
            () => Assert.Null(response.ReasonPhrase),
            () => Assert.NotEmpty(responseLines),
            () => Assert.Equal("HTTP/1.1 306", responseLines[0]));
    }

    [Fact]
    public void TestSetResponseBodyContentWithNullValueThrows()
    {
        HttpResponse response = new("requestId")
        {
            StatusCode = HttpStatusCode.OK
        };
        Assert.ThrowsAny<ArgumentNullException>(() => response.SetBodyContent(null!));
    }

    [Fact]
    public void TestRequestHandledEventArgsUseVersionOfResponse()
    {
        HttpResponse response = new("requestId")
        {
            HttpVersion = "HTTP/1.0",
        };
        RequestHandledEventArgs eventArgs = new("connectionId", response);
        Assert.Equal("HTTP/1.0", eventArgs.HttpVersion);
    }
}

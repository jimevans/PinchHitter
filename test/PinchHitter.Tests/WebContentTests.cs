namespace PinchHitter;

public class WebContentTests
{
    [Fact]
    public void TestWebContentCreatesHtmlDocument()
    {
        string content = WebContent.AsHtmlDocument("hello world", "header value");
        Assert.Equal("<!DOCTYPE html><html><head>header value</head><body>hello world</body></html>", content);
    }

    [Fact]
    public void TestWebContentCreatesHtmlDocumentWhenHeadContentOmitted()
    {
        string content = WebContent.AsHtmlDocument("hello world");
        Assert.Equal("<!DOCTYPE html><html><head></head><body>hello world</body></html>", content);
    }
}

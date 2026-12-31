namespace PinchHitter;

public class PinchHitterExceptionTests
{
    [Fact]
    public void TestCanCreateException()
    {
        PinchHitterException exception = new("Test message");
        Assert.Equal("Test message", exception.Message);
    }

    [Fact]
    public void TestCanCreateExceptionWithInnerException()
    {
        InvalidOperationException innerException = new("Inner exception message");
        PinchHitterException  exception = new("Test message", innerException);
        Assert.Equal("Test message", exception.Message);
        Assert.Equal(innerException, exception.InnerException);
    }
}

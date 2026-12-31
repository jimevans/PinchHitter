namespace PinchHitter;

using System.Text;

public class BasicWebAuthenticatorTests
{
    [Fact]
    public void TestCanAuthenticate()
    {
        string userName = "user";
        string password = "P@ssw0rd!";
        string base64EncodedString = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:{password}"));

        BasicWebAuthenticator authenticator = new(userName, password);
        Assert.True(authenticator.IsAuthenticated($"Basic {base64EncodedString}"));
    }

    [Fact]
    public void TestInvalidValueDoesNotAuthenticate()
    {
        string userName = "user";
        string password = "P@ssw0rd!";
        string base64EncodedString = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:incorrectPassword"));

        BasicWebAuthenticator authenticator = new(userName, password);
        Assert.False(authenticator.IsAuthenticated($"Basic {base64EncodedString}"));
    }

    [Fact]
    public void TestInvalidHeaderFormatDoesNotAuthenticate()
    {
        string userName = "user";
        string password = "P@ssw0rd!";
        string base64EncodedString = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{userName}:{password}"));

        BasicWebAuthenticator authenticator = new(userName, password);
        Assert.False(authenticator.IsAuthenticated($"{base64EncodedString}"));
    }
}

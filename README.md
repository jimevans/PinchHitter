# PinchHitter
A basic in-memory web server designed for testing .NET applications

![Unit tests](https://github.com/jimevans/PinchHitter/actions/workflows/dotnet.yml/badge.svg)
[![Coverage Status](https://coveralls.io/repos/github/jimevans/PinchHitter/badge.svg?branch=main&kill_cache=1)](https://coveralls.io/github/jimevans/PinchHitter?branch=main)

This repository contains a class library implementing an in-memory simple web server
capable of serving HTTP content as well as acting as a server for WebSocket traffic.
The project uses a`System.Net.Sockets.TcpListener` to avoid the necessity of registering
URL prefixes on Windows, which using `System.Net.Sockets.HttpListener` requires, and which
needs administrative access. It is provided as an alternative to 
[Kestrel](https://learn.microsoft.com/en-us/aspnet/core/fundamentals/servers/?view=aspnetcore-6.0),
as Kestral is tuned for use with ASP.NET Core, and including it into a test project
brings in many additional dependencies, even when the project being tested is not an
ASP.NET project.

This project is not intended to be a fully-featured, production-ready web server. It does
not support many of the features of a modern web server.

## Getting Started
To use the server, you can instantiate it and call the `StartAsync()` method. You can have the
server instance return HTML traffic to a browser.

```csharp
using PinchHitter;

// Start a new server to listen on a random port.
await using Server server = new();
await server.StartAsync();

// Register some content to be returned when a URL is browsed.
server.RegisterHandler("/index.html", new WebResourceRequestHandler(WebContent.AsHtmlDocument(
    "<h1>Welcome to the PinchHitter web server</h1><p>You can browse using localhost</p>")));

// Browse to the registered URL, and retrieve the content. You can also
// use a browser to browse to the same URL, and the content will be
// rendered there as a standard web page.
using HttpClient client = new();
HttpResponseMessage responseMessage = await client.GetAsync(
    $"http://localhost:{server.Port}/index.html");
string responseContent = await responseMessage.Content.ReadAsStringAsync();
Console.WriteLine(responseContent);

// Stop the server from listening to incoming requests.
await server.StopAsync();
```

### Responding to Different HTTP Methods
Request handlers are registered for each HTTP method individually, so that a test controls exactly what the server
responds to. A handler registered without specifying a method responds only to `GET`. A request that uses a method
with no handler for its URL receives a `405 Method Not Allowed` response.

This includes `HEAD`. Unlike many web servers, PinchHitter does not respond to `HEAD` requests just because there is a
handler for `GET`. To respond to both, register the same handler for each. The server omits the body from the response
to a `HEAD` request automatically.

```csharp
WebResourceRequestHandler handler = new("Hello");
server.RegisterHandler("/hello", HttpRequestMethod.Get, handler);
server.RegisterHandler("/hello", HttpRequestMethod.Head, handler);
```

### Reading Request Bodies
To check what a client sent, observe the `OnRequestHandling` event of a request handler. Its arguments provide the body
of the request in two forms:
* `Body` is text, decoded as UTF-8 with its line breaks normalized. Each `\r\n` becomes `\n`, and any at the start of
the body are omitted, so that tests can compare text without regard to how the client ends its lines.
* `BodyBytes` is the exact content that the client sent. Use it for binary data, or when line breaks matter.

```csharp
WebResourceRequestHandler handler = new("Received");
handler.OnRequestHandling.AddObserver(e =>
{
    string text = e.Body;
    byte[] content = e.BodyBytes.ToArray();
});
server.RegisterHandler("/upload", HttpRequestMethod.Post, handler);
```

The `HttpRequest` passed to a custom request handler has the same properties.

### WebSocket Connections
The PinchHitter server also supports the WebSocket protocol to allow you to mock activity for testing
purposes.

```csharp
using System.Net.WebSockets;
using System.Text;
using PinchHitter;

// Start a new server to listen on a random port.
await using Server server = new();
await server.StartAsync();

// Set up an event handler for when clients connect to
// this server.
ManualResetEvent connectionEvent = new(false);
string connectionId = string.Empty;
server.OnClientConnected.AddObserver(e =>
{
    connectionId = e.ConnectionId;
    connectionEvent.Set();
});

// Connect to the server with a ClientWebSocket instance.
// The PinchHitter server handles the HTTP-to-WebSocket
// connection upgrade handshake automatically.
using ClientWebSocket client = new();
await client.ConnectAsync(
    new Uri($"ws://localhost:{server.Port}"), CancellationToken.None);
connectionEvent.WaitOne(TimeSpan.FromSeconds(1));

// Set up an event handler to monitor when the server
// receives data from an attached client. Note that
// we can check the connection ID to validate which
// connected client is sending the data.
ManualResetEvent serverReceiveSyncEvent = new(false);
string? dataReceivedFromClient = null;
server.OnDataReceived.AddObserver((e) =>
{
    if (e.ConnectionId == connectionId)
    {
        dataReceivedFromClient = e.Data;
        serverReceiveSyncEvent.Set();
    }
});

// Send the data to the server asynchronously, and wait
// for the server to have received the data.
string dataToSend = "Hello from a WebSocket client";
byte[] sendBuffer = Encoding.UTF8.GetBytes(dataToSend);
await client.SendAsync(
    sendBuffer, WebSocketMessageType.Text, true, CancellationToken.None);
serverReceiveSyncEvent.WaitOne(TimeSpan.FromSeconds(1));
Console.WriteLine($"Data received from client: {dataReceivedFromClient}");

// The WebSocket connection is full duplex, and data can
// be sent in either direction. Set up an asynchronous task
// to receive data from the server.
ArraySegment<byte> receiveBuffer = WebSocket.CreateClientBuffer(1024, 1024);
Task<WebSocketReceiveResult> clientReceiveTask = 
    Task.Run(() => client.ReceiveAsync(receiveBuffer, CancellationToken.None));

// Send data from the server to the client, and wait for
// the client receive task to complete.
await server.SendWebSocketDataAsync(connectionId, "Hello back from the PinchHitter server");
await clientReceiveTask;
WebSocketReceiveResult result = clientReceiveTask.Result;
string dataSentToClient =
    Encoding.UTF8.GetString(receiveBuffer.Array!, 0, result.Count);
Console.WriteLine($"Data sent to client: {dataSentToClient}");

// Stop the server from listening to WebSocket data.
await server.StopAsync();
```

## SSL/TLS Support
The PinchHitter server supports HTTPS and WSS (WebSocket Secure) connections by setting the
`Certificate` property with an `X509Certificate2` before starting the server. When a certificate
is set, all incoming connections are automatically upgraded to SSL/TLS.

```csharp
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using PinchHitter;

// Create or load a certificate. The example below creates a self-signed certificate,
// which is useful for testing but should not be used in production.
using RSA rsa = RSA.Create(2048);
CertificateRequest certRequest = new("CN=localhost", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
using X509Certificate2 ephemeral = certRequest.CreateSelfSigned(
    DateTimeOffset.Now.AddDays(-1), DateTimeOffset.Now.AddYears(1));
X509Certificate2 certificate = X509CertificateLoader.LoadPkcs12(
    ephemeral.Export(X509ContentType.Pfx), password: null);

// Assign the certificate before starting the server.
await using Server server = new();
server.Certificate = certificate;
await server.StartAsync();

server.RegisterHandler("/index.html", new WebResourceRequestHandler(WebContent.AsHtmlDocument(
    "<h1>Hello over HTTPS</h1>")));

// Use https:// when making requests to an SSL-enabled server.
// When using a self-signed certificate you must bypass certificate validation.
using HttpClientHandler handler = new()
{
    ServerCertificateCustomValidationCallback = (_, _, _, _) => true,
};
using HttpClient client = new(handler);
HttpResponseMessage response = await client.GetAsync($"https://localhost:{server.Port}/index.html");

await server.StopAsync();
```

WebSocket connections over SSL use the `wss://` scheme:

```csharp
using ClientWebSocket socket = new();
socket.Options.RemoteCertificateValidationCallback = (_, _, _, _) => true;
await socket.ConnectAsync(new Uri($"wss://localhost:{server.Port}"), CancellationToken.None);
```

The `UpgradeSslStreamAsync` method is `protected virtual` and can be overridden in a subclass if
custom SSL stream setup is required. If the SSL handshake fails (for example, because a plain HTTP
client connects to an HTTPS server), the server logs the failure and closes the connection without
terminating.

## HTTP/2 Support
The PinchHitter server accepts only HTTP/1.1 connections by default. To also accept HTTP/2 connections, set the
`Protocols` property before starting the server. Request handlers work in the same way for both protocols.

```csharp
using System.Net;
using PinchHitter;

await using Server server = new();
server.Protocols = HttpProtocols.Http1AndHttp2;
await server.StartAsync();

server.RegisterHandler("/index.html", new WebResourceRequestHandler(WebContent.AsHtmlDocument(
    "<h1>Hello over HTTP/2</h1>")));

using HttpClient client = new()
{
    DefaultRequestVersion = HttpVersion.Version20,
    DefaultVersionPolicy = HttpVersionPolicy.RequestVersionExact,
};
string content = await client.GetStringAsync($"http://localhost:{server.Port}/index.html");

await server.StopAsync();
```

There are some differences to be aware of when using HTTP/2:
* Browsers only use HTTP/2 over SSL/TLS, so the `Certificate` property must also be set. This requires a test
project that runs on a version of .NET listed in the [support policy](#support-policy). With the .NET Standard 2.0
version of the library, including on .NET Framework, clients can only use HTTP/2 without SSL/TLS.
* WebSocket connections use HTTP/1.1, so they are not available if `Protocols` is set to `HttpProtocols.Http2`. Use
`HttpProtocols.Http1AndHttp2` for a page that opens a WebSocket connection to the server.
* HTTP/2 is a binary protocol, so the `OnDataReceived` and `OnDataSent` events do not provide the data that was
actually transferred. They are raised once for each request and response, with an equivalent in the style of HTTP/1.1.
* The requests on a single connection are processed concurrently, so event observers can be called concurrently.

## Release Notes
The [changelog](https://github.com/jimevans/PinchHitter/blob/main/CHANGELOG.md) describes the changes in each release.

## Development
### Support Policy
The library is built to support .NET Standard 2.0. This should allow the widest usage of the library across
the largest number of framework versions, including .NET Framework, .NET Core, and .NET 5 and higher. The library
also builds assemblies targeting each version of .NET that is in support under Microsoft's
[.NET support policy](https://dotnet.microsoft.com/platform/support/policy/dotnet-core). At present, that includes
.NET 10 (current LTS) and .NET 11 (current STS). Targets are added when Microsoft releases a new version of .NET, and
removed when a version goes out of support.

### Building and Testing
Building the repository requires the .NET 11 SDK. Running all of the tests also requires the .NET 10 runtime.

To build the library, after cloning the repository, execute the following in a terminal window
in the root of your clone:

    dotnet build

To run the project unit tests, execute the following in a terminal window:

    dotnet test

There are four projects in this repository:
* src/PinchHitter/PinchHitter.csproj - The main library source code
* src/PinchHitter.Client/PinchHitter.Client.csproj - A console application used as a "playground"
for practice using the library. Changes to this project are not canonical at this time, and this
project should not be viewed as having desirable coding practices.
* test/PinchHitter.Tests/PinchHitter.Tests.csproj - The unit tests for the main library, which run against its
.NET 10 and .NET 11 builds
* test/PinchHitter.NetStandard.Tests/PinchHitter.NetStandard.Tests.csproj - Runs the same unit tests against the
.NET Standard 2.0 build of the main library. It contains no tests of its own.

[Visual Studio Code](https://code.visualstudio.com/) is the preferred IDE for development of this library.
It can be used across multiple operating systems, and there should be nothing platform-specific in the
library or its unit tests that would require platform-specific code. For working with C# code, we recommend
using the [C# for Visual Studio Code plugin](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csharp).

The project uses [xUnit.net](https://xunit.net/) for its unit tests, which run on the
[Microsoft Testing Platform](https://learn.microsoft.com/dotnet/core/testing/microsoft-testing-platform-intro).

The project has enabled Roslyn analyzers to help with code quality, and uses the
[StyleCop analyzers](https://www.nuget.org/packages/StyleCop.Analyzers) along with
a `.editorconfig` file to enforce a consistent code style.
PRs should contain no warnings from any of the analyzers. Use of warning suppression in the source code
is mostly prohibited, and will only be allowed on a very strictly reviewed case-by-case basis.

The project uses [GitHub Actions](https://github.com/jimevans/PinchHitter/actions) for continuous
integration (CI). Code coverage statistics are generated and gathered by
[Coverlet](https://www.nuget.org/packages/coverlet.MTP/), and uploaded to
[coveralls.io](https://coveralls.io/github/jimevans/PinchHitter?branch=main). The CI build fails unless the
tests cover 100% of the lines, branches, and methods of every build of the library.

Some useful plugins in your Visual Studio Code environment for this project are:
* [C# Dev Kit](https://marketplace.visualstudio.com/items?itemName=ms-dotnettools.csdevkit):
This plugin allows one to execute any or all of the unit tests from within the IDE. To collect code coverage
data locally, run the `dotnet: test with coverage` task, using the `Tasks: Run Task` entry in the Command Palette.
* [Coverage Gutters](https://marketplace.visualstudio.com/items?itemName=ryanluker.vscode-coverage-gutters):
This plugin allows visualization of code coverage directly within the IDE.

## A Word About the Project Name
I am a fan of the American sport of [baseball](https://en.wikipedia.org/wiki/Baseball).
My experience with the game is related to my family, and comes to me from my late grandfather.
He played the game at a semi-professional level in the 1940s, and he and I bonded over it when
I was a child. Because of my love for the game, I've taken to naming individual projects I've
created after various terms in the game. A "pinch hitter" is a player who bats in place of a
teammate, substituting for them. Similar to association football (known as "soccer" in the
United States), the replaced player may not return to the game. The name of this project has
no significance other than it is a term from a sport I enjoy watching and discussing.

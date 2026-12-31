// <copyright file="WebSocketHandshakeRequestHandlerTests.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter;

using System.Net;
using System.Threading.Tasks;

public class WebSocketHandshakeRequestHandlerTests
{
    [Fact]
    public async Task TestHandlerReturnsExpectedHandshakeResponse()
    {
        // Use the RFC 6455 Section 1.3 canonical key/accept pair to verify the
        // handler applies the correct algorithm: Base64(SHA1(key + RFC_GUID)).
        const string websocketKey = "dGhlIHNhbXBsZSBub25jZQ==";
        const string expectedAcceptValue = "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=";

        _ = HttpRequest.TryParse("GET / HTTP/1.1\r\nHost: example.com\r\n\r\n", out HttpRequest request);
        request.Headers["Connection"] = new List<string>() { "Upgrade" };
        request.Headers["Upgrade"] = new List<string>() { "websocket" };
        request.Headers["Sec-WebSocket-Key"] = new List<string>() { websocketKey };

        WebSocketHandshakeRequestHandler handler = new();
        HttpResponse response = await handler.HandleRequestAsync("connectionId", request);

        Assert.Multiple(
            () => Assert.Equal(HttpStatusCode.SwitchingProtocols, response.StatusCode),
            () => Assert.Contains("Connection", response.Headers),
            () => Assert.Equal("Upgrade", response.Headers["Connection"][0]),
            () => Assert.Contains("Upgrade", response.Headers),
            () => Assert.Equal("websocket", response.Headers["Upgrade"][0]),
            () => Assert.Contains("Sec-WebSocket-Accept", response.Headers),
            () => Assert.Equal(expectedAcceptValue, response.Headers["Sec-WebSocket-Accept"][0]));
    }
}

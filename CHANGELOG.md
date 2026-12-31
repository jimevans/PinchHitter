# Changelog
This file describes the changes in each release of PinchHitter that affect its users, with the most recent release first. It starts with version 1.0.0, and does not cover earlier releases.

<!--
The release workflow uses the section for a version as the notes of its GitHub release, and fails if there is not one.
The heading must be "## " followed by the version. Do not wrap lines within a paragraph or list item, because GitHub
releases retain the line breaks.
-->

## 1.0.0

This is the first stable release of PinchHitter. It adds HTTP/2, targets .NET 10 and .NET 11 directly, and handles more of what real HTTP and WebSocket clients send.

There are no breaking API changes since 0.0.22, but some behavior has changed. If you are upgrading, please read "Behavior changes".

### New

#### HTTP/2
The server can now accept HTTP/2 connections, with or without TLS. This is off by default:

```csharp
server.Protocols = HttpProtocols.Http1AndHttp2;
```

- Request handlers work the same way for both protocols.
- Browsers only use HTTP/2 over TLS, so also set `Certificate` to use it with them.
- WebSocket connections use HTTP/1.1. If clients open them, use `Http1AndHttp2`, not `Http2`.
- The .NET Standard 2.0 version of the library, which .NET Framework uses, supports HTTP/2 only without TLS. Browsers use HTTP/1.1 with it.
- For HTTP/2, `OnDataReceived` and `OnDataSent` provide an HTTP/1.1-style equivalent of each request and response. They can be called concurrently for a single connection.

#### Exact request bodies
`HttpRequest` and `RequestHandlingEventArgs` have a new `BodyBytes` property with the exact content the client sent. Use it for binary data, or when line breaks matter. `Body` is unchanged: it is text, with each `\r\n` converted to `\n`.

#### Target frameworks
The package now targets .NET 10 and .NET 11 as well as .NET Standard 2.0. It has no dependencies on .NET 10 and .NET 11. The README describes the support policy.

#### WebSocket frames
`WebSocketFrame` and `WebSocketFrameHeader` have a new `IsFinal` property, and `WebSocketFrame.Encode` can create `Pong` frames.

### Behavior changes

- **A request handler that throws** now results in a `500 Internal Server Error`, and the error is written to `Server.Log`. Previously, the client could wait indefinitely or lose the connection.
- **A server event observer that throws**, such as one for `OnDataReceived`, now closes the connection and logs the error. Previously, the client could wait indefinitely.
- **`HttpRequest.Uri`** now starts with `https://` for requests received over TLS.
- **`HttpRequest.Method`** is now set even if the rest of the request is invalid.
- **`Connection: close`**, in a request or in a handler's response, now closes the connection after the response.
- **Responses to `HEAD` requests** no longer include a body, which could corrupt the next response on the connection. As before, the server only responds to `HEAD` if you register a handler for it. The README now explains this.
- **Invalid data** now closes the connection. This applies to requests whose length cannot be determined, which first receive a `400 Bad Request`, and to WebSocket messages with frames out of order.
- **The `Server` response header** now contains the version of the library, such as `PinchHitter/1.0.0`.

### Fixes

#### HTTP
- Request bodies sent in chunks are now received. `HttpClient` sends them this way when it does not know the length in advance, as with `PostAsJsonAsync`. Previously, `Body` was empty.
- Requests with an `Expect: 100-continue` header are answered immediately, so `HttpClient` no longer waits a second before sending the body.
- Requests with non-ASCII characters in their headers no longer stall.

#### WebSockets
- Text messages sent in several frames are now received in full, and raise `OnDataReceived` once. Previously, only the first frame was reported.
- The server now answers pings, so clients with a keep-alive timeout stay connected.
- Handshakes are now recognized with any valid form of the `Connection` and `Upgrade` headers, such as `Connection: keep-alive, Upgrade`.

#### Connections
- `OnClientDisconnected` is now raised, and `DisconnectAsync` no longer throws, when a connection is stopped while it is processing a message.
- A client connecting is now always logged before any data from that client.

#### Package
- The NuGet package now includes the README.

// <copyright file="HttpProtocols.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter;

/// <summary>
/// The versions of the HTTP protocol that a server accepts from its clients.
/// </summary>
[Flags]
public enum HttpProtocols
{
    /// <summary>
    /// Accept HTTP/1.1 connections, including those upgraded to use the WebSocket protocol.
    /// </summary>
    Http1 = 1,

    /// <summary>
    /// Accept HTTP/2 connections. WebSocket connections require HTTP/1.1, so a server that
    /// accepts only HTTP/2 connections does not support them.
    /// </summary>
    Http2 = 2,

    /// <summary>
    /// Accept both HTTP/1.1 and HTTP/2 connections, with the client choosing between them.
    /// </summary>
    Http1AndHttp2 = Http1 | Http2,
}

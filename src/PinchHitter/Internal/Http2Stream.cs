// <copyright file="Http2Stream.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

/// <summary>
/// Represents a stream of an HTTP/2 connection, which carries a single request and its response.
/// </summary>
/// <param name="id">The ID of the stream.</param>
/// <param name="requestHead">The start of the request in the style of HTTP/1.1, up to and including the blank line before the body.</param>
/// <param name="sendWindow">The number of bytes of response body that the client is initially ready to receive.</param>
internal sealed class Http2Stream(int id, string requestHead, long sendWindow)
{
    /// <summary>
    /// Gets the ID of the stream.
    /// </summary>
    internal int Id { get; } = id;

    /// <summary>
    /// Gets the start of the request in the style of HTTP/1.1, up to and including the blank line before the body.
    /// </summary>
    internal string RequestHead { get; } = requestHead;

    /// <summary>
    /// Gets the part of the body of the request received so far.
    /// </summary>
    internal List<byte> RequestBody { get; } = [];

    /// <summary>
    /// Gets or sets a value indicating whether all of the request has been received.
    /// </summary>
    internal bool IsRequestComplete { get; set; }

    /// <summary>
    /// Gets or sets the number of bytes of response body that the client is ready to receive. This
    /// is negative if the client has reduced the window after data was sent.
    /// </summary>
    internal long SendWindow { get; set; } = sendWindow;
}

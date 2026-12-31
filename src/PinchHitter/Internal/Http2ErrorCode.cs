// <copyright file="Http2ErrorCode.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

/// <summary>
/// The error codes used by this server to explain why it is ending an HTTP/2 stream or connection.
/// Specified by RFC 9113, section 7.
/// </summary>
internal enum Http2ErrorCode
{
    /// <summary>
    /// The peer violated the protocol.
    /// </summary>
    ProtocolError = 0x1,

    /// <summary>
    /// The server failed to process a request.
    /// </summary>
    InternalError = 0x2,

    /// <summary>
    /// The peer caused a flow-control window to exceed its maximum size.
    /// </summary>
    FlowControlError = 0x3,

    /// <summary>
    /// The peer sent a frame for a stream on which it had finished sending.
    /// </summary>
    StreamClosed = 0x5,

    /// <summary>
    /// The peer sent a frame with an invalid size.
    /// </summary>
    FrameSizeError = 0x6,

    /// <summary>
    /// The peer sent a header block that could not be decompressed.
    /// </summary>
    CompressionError = 0x9,
}

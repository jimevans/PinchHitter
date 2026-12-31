// <copyright file="Http2FrameType.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

/// <summary>
/// The types of HTTP/2 frame. Specified by RFC 9113, section 6.
/// </summary>
internal enum Http2FrameType : byte
{
    /// <summary>
    /// Carries the body of a request or response.
    /// </summary>
    Data = 0x0,

    /// <summary>
    /// Carries the headers or trailers of a request or response.
    /// </summary>
    Headers = 0x1,

    /// <summary>
    /// Ends a single stream abnormally.
    /// </summary>
    ResetStream = 0x3,

    /// <summary>
    /// Carries the configuration of the sender.
    /// </summary>
    Settings = 0x4,

    /// <summary>
    /// Announces a request initiated by the server.
    /// </summary>
    PushPromise = 0x5,

    /// <summary>
    /// Checks that the connection is alive.
    /// </summary>
    Ping = 0x6,

    /// <summary>
    /// Announces that the connection is ending.
    /// </summary>
    GoAway = 0x7,

    /// <summary>
    /// Allows the receiver to send more data.
    /// </summary>
    WindowUpdate = 0x8,

    /// <summary>
    /// Continues a header block too large for a single frame.
    /// </summary>
    Continuation = 0x9,
}

// <copyright file="Http2FrameFlags.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

/// <summary>
/// The flags of HTTP/2 frames. Specified by RFC 9113, section 6.
/// </summary>
[Flags]
internal enum Http2FrameFlags : byte
{
    /// <summary>
    /// The frame has no flags.
    /// </summary>
    None = 0x0,

    /// <summary>
    /// The frame acknowledges a settings or ping frame. Shares its value with <see cref="EndStream"/>.
    /// </summary>
    Acknowledge = 0x1,

    /// <summary>
    /// The frame is the last of the request or response.
    /// </summary>
    EndStream = 0x1,

    /// <summary>
    /// The frame is the last of the header block.
    /// </summary>
    EndHeaders = 0x4,

    /// <summary>
    /// The content of the frame is padded.
    /// </summary>
    Padded = 0x8,

    /// <summary>
    /// The frame includes the priority of the stream.
    /// </summary>
    Priority = 0x20,
}

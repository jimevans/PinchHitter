// <copyright file="Http2ConnectionException.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

/// <summary>
/// The exception thrown when the client makes an error from which an HTTP/2 connection cannot recover.
/// </summary>
internal sealed class Http2ConnectionException : Exception
{
    /// <summary>
    /// Initializes a new instance of the <see cref="Http2ConnectionException"/> class.
    /// </summary>
    /// <param name="errorCode">The code describing the error to the client.</param>
    /// <param name="message">The message describing the error.</param>
    internal Http2ConnectionException(Http2ErrorCode errorCode, string message)
        : base(message)
    {
        this.ErrorCode = errorCode;
    }

    /// <summary>
    /// Gets the code describing the error to the client.
    /// </summary>
    internal Http2ErrorCode ErrorCode { get; }
}

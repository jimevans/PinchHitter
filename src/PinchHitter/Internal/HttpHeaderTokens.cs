// <copyright file="HttpHeaderTokens.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

/// <summary>
/// Finds tokens in the values of HTTP headers that contain lists of them, such as Connection.
/// </summary>
internal static class HttpHeaderTokens
{
    /// <summary>
    /// Gets a value indicating whether a header contains a token. The tokens can be in one comma-separated
    /// value, or in the values of repeated headers, and their case is not significant.
    /// </summary>
    /// <param name="headers">The headers.</param>
    /// <param name="name">The name of the header.</param>
    /// <param name="token">The token to find.</param>
    /// <returns><see langword="true"/> if the header contains the token; otherwise, <see langword="false"/>.</returns>
    internal static bool HasToken(this Dictionary<string, List<string>> headers, string name, string token)
    {
        return headers.TryGetValue(name, out List<string>? values) &&
            values.SelectMany(value => value.Split(',')).Any(item => item.Trim().Equals(token, StringComparison.OrdinalIgnoreCase));
    }
}

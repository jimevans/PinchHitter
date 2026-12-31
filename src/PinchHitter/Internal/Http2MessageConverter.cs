// <copyright file="Http2MessageConverter.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

using System.Text;

/// <summary>
/// Converts between the headers of HTTP/2 messages and their equivalent in the style of HTTP/1.1.
/// </summary>
internal static class Http2MessageConverter
{
    /// <summary>
    /// The name of the protocol, as it appears in the first line of a message.
    /// </summary>
    internal const string HttpVersion = "HTTP/2";

    private static readonly char[] InvalidCharacters = ['\r', '\n', '\0'];

    // Headers that describe an HTTP/1.1 connection, and which HTTP/2 forbids. Specified by RFC 9113, section 8.2.2.
    private static readonly HashSet<string> ConnectionHeaders = new(StringComparer.OrdinalIgnoreCase)
    {
        "Connection",
        "Keep-Alive",
        "Proxy-Connection",
        "Transfer-Encoding",
        "Upgrade",
    };

    /// <summary>
    /// Creates the start of an HTTP/1.1-style request, up to and including the blank line before the body.
    /// </summary>
    /// <param name="headers">The headers of the HTTP/2 request.</param>
    /// <returns>The start of the request, or <see langword="null"/> if the headers are malformed.</returns>
    internal static string? CreateRequestHead(List<KeyValuePair<string, string>> headers)
    {
        Dictionary<string, string> pseudoHeaders = [];
        List<KeyValuePair<string, string>> regularHeaders = [];
        List<string> cookies = [];
        foreach (KeyValuePair<string, string> header in headers)
        {
            if (header.Key.Any(char.IsUpper) || (header.Key + header.Value).IndexOfAny(InvalidCharacters) >= 0 || ConnectionHeaders.Contains(header.Key))
            {
                return null;
            }

            if (header.Key.StartsWith(":", StringComparison.Ordinal))
            {
                // Pseudo-headers must be unique, and must precede regular headers.
                if (pseudoHeaders.ContainsKey(header.Key) || regularHeaders.Count + cookies.Count > 0)
                {
                    return null;
                }

                pseudoHeaders[header.Key] = header.Value;
            }
            else if (header.Key == "cookie")
            {
                // Clients can split cookies between headers to improve compression, and they must be
                // recombined before being used elsewhere. Specified by RFC 9113, section 8.2.3.
                cookies.Add(header.Value);
            }
            else
            {
                regularHeaders.Add(header);
            }
        }

        if (!pseudoHeaders.TryGetValue(":method", out string? method) || !pseudoHeaders.TryGetValue(":path", out string? path))
        {
            return null;
        }

        if (pseudoHeaders.TryGetValue(":authority", out string? authority))
        {
            regularHeaders.RemoveAll(header => header.Key == "host");
            regularHeaders.Insert(0, new("host", authority));
        }

        if (cookies.Count > 0)
        {
            regularHeaders.Add(new("cookie", string.Join("; ", cookies)));
        }

        return CreateHead($"{method} {path} {HttpVersion}", regularHeaders);
    }

    /// <summary>
    /// Creates the start of an HTTP/1.1-style response, up to and including the blank line before the body.
    /// </summary>
    /// <param name="response">The response.</param>
    /// <returns>The start of the response.</returns>
    internal static string CreateResponseHead(HttpResponse response)
    {
        return CreateHead($"{HttpVersion} {(int)response.StatusCode} {response.ReasonPhrase}".TrimEnd(), GetResponseHeaders(response));
    }

    /// <summary>
    /// Creates the headers of an HTTP/2 response.
    /// </summary>
    /// <param name="response">The response.</param>
    /// <returns>The headers of the HTTP/2 response.</returns>
    internal static IEnumerable<KeyValuePair<string, string>> CreateResponseHeaders(HttpResponse response)
    {
        KeyValuePair<string, string> status = new(":status", ((int)response.StatusCode).ToString());
        return new[] { status }.Concat(GetResponseHeaders(response).Select(header => new KeyValuePair<string, string>(header.Key.ToLowerInvariant(), header.Value)));
    }

    private static IEnumerable<KeyValuePair<string, string>> GetResponseHeaders(HttpResponse response)
    {
        return response.Headers
            .Where(header => !ConnectionHeaders.Contains(header.Key))
            .SelectMany(header => header.Value.Select(value => new KeyValuePair<string, string>(header.Key, value)));
    }

    private static string CreateHead(string firstLine, IEnumerable<KeyValuePair<string, string>> headers)
    {
        StringBuilder builder = new();
        builder.Append(firstLine).Append("\r\n");
        foreach (KeyValuePair<string, string> header in headers)
        {
            builder.Append(header.Key).Append(": ").Append(header.Value).Append("\r\n");
        }

        return builder.Append("\r\n").ToString();
    }
}

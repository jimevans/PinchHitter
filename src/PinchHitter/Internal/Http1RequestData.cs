// <copyright file="Http1RequestData.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

using System.Globalization;
using System.Text;

/// <summary>
/// Represents the data of a single HTTP/1.1 request, separated from any that follows it on a connection.
/// </summary>
internal sealed class Http1RequestData
{
    private const string LineEnd = "\r\n";
    private const string HeadEnd = "\r\n\r\n";

    private Http1RequestData(byte[] rawData, byte[] decodedData, bool isValid)
    {
        this.RawData = rawData;
        this.DecodedData = decodedData;
        this.IsValid = isValid;
    }

    /// <summary>
    /// Gets the data as it was received.
    /// </summary>
    internal byte[] RawData { get; }

    /// <summary>
    /// Gets the data with a body sent in chunks replaced by the content of those chunks.
    /// </summary>
    internal byte[] DecodedData { get; }

    /// <summary>
    /// Gets a value indicating whether the length of the request could be determined. If not, there
    /// is no way to know where the next request starts, so the connection cannot continue to be used.
    /// </summary>
    internal bool IsValid { get; }

    /// <summary>
    /// Removes the first request from received data, if all of it has been received.
    /// </summary>
    /// <param name="pending">The received data.</param>
    /// <returns>The data of the request, or <see langword="null"/> if it is incomplete.</returns>
    internal static Http1RequestData? TakeFrom(List<byte> pending)
    {
        int headEnd = IndexOf(pending, HeadEnd, 0);
        if (headEnd < 0)
        {
            return null;
        }

        int bodyStart = headEnd + HeadEnd.Length;
        string[] lines = GetLines(pending, headEnd);

        // The transfer encoding takes precedence over any content length.
        string transferEncoding = string.Join(",", GetHeaderValues(lines, "Transfer-Encoding"));
        if (transferEncoding.Length > 0)
        {
            // The length can only be determined if the last encoding applied is chunked.
            bool isChunked = transferEncoding.Split(',').Last().Trim().Equals("chunked", StringComparison.OrdinalIgnoreCase);
            return isChunked ? TakeChunked(pending, bodyStart) : TakeInvalid(pending);
        }

        _ = int.TryParse(GetHeaderValues(lines, "Content-Length").FirstOrDefault(), out int contentLength);
        int bodyLength = Math.Max(contentLength, 0);
        if (pending.Count - bodyStart < bodyLength)
        {
            return null;
        }

        byte[] data = Take(pending, bodyStart + bodyLength);
        return new Http1RequestData(data, data, true);
    }

    /// <summary>
    /// Gets a value indicating whether the client is waiting to be told to send the body of the first
    /// request in received data, when that request is incomplete.
    /// </summary>
    /// <param name="pending">The received data.</param>
    /// <returns><see langword="true"/> if the client is waiting; otherwise, <see langword="false"/>.</returns>
    internal static bool IsContinueExpected(List<byte> pending)
    {
        int headEnd = IndexOf(pending, HeadEnd, 0);
        if (headEnd < 0)
        {
            return false;
        }

        // A client using HTTP/1.0 would take this to be the response to the request.
        string[] lines = GetLines(pending, headEnd);
        return lines[0].EndsWith("HTTP/1.1", StringComparison.Ordinal) &&
            GetHeaderValues(lines, "Expect").Contains("100-continue", StringComparer.OrdinalIgnoreCase);
    }

    private static string[] GetLines(List<byte> pending, int headEnd)
    {
        return Encoding.UTF8.GetString([.. pending.GetRange(0, headEnd)]).Split([LineEnd], StringSplitOptions.None);
    }

    private static Http1RequestData? TakeChunked(List<byte> pending, int bodyStart)
    {
        List<byte> decodedData = pending.GetRange(0, bodyStart);
        int position = bodyStart;
        int lineEnd;
        while (true)
        {
            // Each chunk starts with its size in hexadecimal, and optional extensions, which are not used.
            lineEnd = IndexOf(pending, LineEnd, position);
            if (lineEnd < 0)
            {
                return null;
            }

            string size = Encoding.ASCII.GetString([.. pending.GetRange(position, lineEnd - position)]).Split(';')[0].Trim();
            if (!int.TryParse(size, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out int chunkLength) || chunkLength < 0)
            {
                return TakeInvalid(pending);
            }

            position = lineEnd + LineEnd.Length;
            if (chunkLength == 0)
            {
                break;
            }

            if (pending.Count - position - LineEnd.Length < chunkLength)
            {
                return null;
            }

            decodedData.AddRange(pending.GetRange(position, chunkLength));
            position += chunkLength;
            if (!IsAt(pending, LineEnd, position))
            {
                return TakeInvalid(pending);
            }

            position += LineEnd.Length;
        }

        // The last chunk is followed by optional trailers, which are not used, and a blank line.
        int lineStart;
        do
        {
            lineStart = position;
            lineEnd = IndexOf(pending, LineEnd, lineStart);
            if (lineEnd < 0)
            {
                return null;
            }

            position = lineEnd + LineEnd.Length;
        }
        while (lineEnd > lineStart);

        return new Http1RequestData(Take(pending, position), [.. decodedData], true);
    }

    private static Http1RequestData TakeInvalid(List<byte> pending) => new(Take(pending, pending.Count), [], false);

    private static byte[] Take(List<byte> pending, int length)
    {
        byte[] data = [.. pending.GetRange(0, length)];
        pending.RemoveRange(0, length);
        return data;
    }

    private static IEnumerable<string> GetHeaderValues(string[] lines, string name)
    {
        string prefix = name + ":";
        return lines.Where(line => line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).Select(line => line.Substring(prefix.Length).Trim());
    }

    private static int IndexOf(List<byte> data, string text, int start)
    {
        for (int index = start; index <= data.Count - text.Length; index++)
        {
            if (IsAt(data, text, index))
            {
                return index;
            }
        }

        return -1;
    }

    private static bool IsAt(List<byte> data, string text, int index)
    {
        for (int offset = 0; offset < text.Length; offset++)
        {
            if (data[index + offset] != text[offset])
            {
                return false;
            }
        }

        return true;
    }
}

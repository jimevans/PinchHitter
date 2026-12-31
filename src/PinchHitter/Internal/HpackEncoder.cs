// <copyright file="HpackEncoder.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

using System.Text;

/// <summary>
/// Encodes the header blocks of an HTTP/2 connection. Specified by RFC 7541.
/// </summary>
/// <remarks>
/// This sends every header as a literal, without compressing it. That is valid, needs no state, and
/// costs nothing that matters to a test server.
/// </remarks>
internal static class HpackEncoder
{
    private const byte LiteralWithoutIndexing = 0x00;
    private const int MaxLengthPrefix = 0x7F;

    /// <summary>
    /// Encodes a header block.
    /// </summary>
    /// <param name="headers">The names and values of the headers.</param>
    /// <returns>The header block.</returns>
    internal static byte[] Encode(IEnumerable<KeyValuePair<string, string>> headers)
    {
        List<byte> block = [];
        foreach (KeyValuePair<string, string> header in headers)
        {
            block.Add(LiteralWithoutIndexing);
            AddString(block, header.Key);
            AddString(block, header.Value);
        }

        return [.. block];
    }

    private static void AddString(List<byte> block, string value)
    {
        byte[] data = Encoding.UTF8.GetBytes(value);
        if (data.Length < MaxLengthPrefix)
        {
            block.Add((byte)data.Length);
        }
        else
        {
            block.Add(MaxLengthPrefix);
            int remaining = data.Length - MaxLengthPrefix;
            while (remaining > 0x7F)
            {
                block.Add((byte)((remaining & 0x7F) | 0x80));
                remaining >>= 7;
            }

            block.Add((byte)remaining);
        }

        block.AddRange(data);
    }
}

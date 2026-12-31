// <copyright file="HpackHuffmanDecoder.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

/// <summary>
/// Decodes strings compressed with the Huffman code of HPACK. Specified by RFC 7541, appendix B.
/// </summary>
internal static class HpackHuffmanDecoder
{
    private const int MaxCodeLength = 30;
    private const int EndOfStringSymbol = 256;

    // The length in bits of the code of each symbol. The code is canonical, meaning that codes are
    // assigned in order of their length and then of their symbol, so the lengths define it completely.
    private static readonly byte[] CodeLengths =
    [
        13, 23, 28, 28, 28, 28, 28, 28, 28, 24, 30, 28, 28, 30, 28, 28,
        28, 28, 28, 28, 28, 28, 30, 28, 28, 28, 28, 28, 28, 28, 28, 28,
        6, 10, 10, 12, 13, 6, 8, 11, 10, 10, 8, 11, 8, 6, 6, 6,
        5, 5, 5, 6, 6, 6, 6, 6, 6, 6, 7, 8, 15, 6, 12, 10,
        13, 6, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7, 7,
        7, 7, 7, 7, 7, 7, 7, 7, 8, 7, 8, 13, 19, 13, 14, 6,
        15, 5, 6, 5, 6, 5, 6, 6, 6, 5, 7, 7, 6, 6, 6, 5,
        6, 7, 6, 5, 5, 6, 7, 7, 7, 7, 7, 15, 11, 14, 13, 28,
        20, 22, 20, 20, 22, 22, 22, 23, 22, 23, 23, 23, 23, 23, 24, 23,
        24, 24, 22, 23, 24, 23, 23, 23, 23, 21, 22, 23, 22, 23, 23, 24,
        22, 21, 20, 22, 22, 23, 23, 21, 23, 22, 22, 24, 21, 22, 23, 23,
        21, 21, 22, 21, 23, 22, 23, 23, 20, 22, 22, 22, 23, 22, 22, 23,
        26, 26, 20, 19, 22, 23, 22, 25, 26, 26, 26, 27, 27, 26, 24, 25,
        19, 21, 26, 27, 27, 26, 27, 24, 21, 21, 26, 26, 28, 27, 27, 27,
        20, 24, 20, 21, 22, 21, 21, 23, 22, 22, 25, 25, 24, 24, 26, 23,
        26, 27, 26, 26, 27, 27, 27, 27, 27, 28, 27, 27, 27, 27, 27, 26,
        30,
    ];

    // The symbols in the order in which their codes are assigned.
    private static readonly int[] Symbols = [.. Enumerable.Range(0, CodeLengths.Length).OrderBy(symbol => CodeLengths[symbol])];

    // The number of codes of each length.
    private static readonly int[] CodeCounts = [.. Enumerable.Range(0, MaxCodeLength + 1).Select(length => CodeLengths.Count(codeLength => codeLength == length))];

    /// <summary>
    /// Decodes a string.
    /// </summary>
    /// <param name="data">The compressed string.</param>
    /// <returns>The bytes of the string.</returns>
    /// <exception cref="Http2ConnectionException">Thrown when the string is not correctly compressed.</exception>
    internal static byte[] Decode(ReadOnlySpan<byte> data)
    {
        List<byte> decoded = [];

        // The bits read since the last complete symbol, and how many of them there are.
        int code = 0;
        int length = 0;

        // The first code of the current length, and the position of its symbol in the list of symbols.
        int firstCode = 0;
        int firstSymbolIndex = 0;
        foreach (byte value in data)
        {
            for (int bit = 7; bit >= 0; bit--)
            {
                firstCode = (firstCode + CodeCounts[length]) << 1;
                firstSymbolIndex += CodeCounts[length];
                code = (code << 1) | ((value >> bit) & 1);
                length++;
                if (code - firstCode >= CodeCounts[length])
                {
                    continue;
                }

                int symbol = Symbols[firstSymbolIndex + code - firstCode];
                if (symbol == EndOfStringSymbol)
                {
                    throw new Http2ConnectionException(Http2ErrorCode.CompressionError, "Compressed string contains the end-of-string symbol");
                }

                decoded.Add((byte)symbol);
                code = 0;
                length = 0;
                firstCode = 0;
                firstSymbolIndex = 0;
            }
        }

        // The string is padded to a whole number of bytes with the start of the end-of-string symbol, which is all ones.
        if (length > 7 || code != (1 << length) - 1)
        {
            throw new Http2ConnectionException(Http2ErrorCode.CompressionError, "Compressed string is incorrectly padded");
        }

        return [.. decoded];
    }
}

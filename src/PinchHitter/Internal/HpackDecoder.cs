// <copyright file="HpackDecoder.cs" company="PinchHitter Committers">
// Copyright (c) PinchHitter Committers. All rights reserved.
// Licensed under the MIT license. See LICENSE file in the project root for full license information.
// </copyright>

namespace PinchHitter.Internal;

using System.Text;

/// <summary>
/// Decompresses the header blocks of an HTTP/2 connection. Specified by RFC 7541.
/// </summary>
/// <remarks>
/// Decompressing a header block can depend on the blocks before it, so a connection must use a single
/// instance to decompress every block that it receives, in order.
/// </remarks>
internal sealed class HpackDecoder
{
    // The initial value of the corresponding setting, which this server does not change.
    private const int MaxAllowedDynamicTableSize = 4096;

    // The amount added to the length of an entry in calculating its size.
    private const int EntryOverhead = 32;

    private static readonly HpackEntry[] StaticTable =
    [
        new(":authority", string.Empty),
        new(":method", "GET"),
        new(":method", "POST"),
        new(":path", "/"),
        new(":path", "/index.html"),
        new(":scheme", "http"),
        new(":scheme", "https"),
        new(":status", "200"),
        new(":status", "204"),
        new(":status", "206"),
        new(":status", "304"),
        new(":status", "400"),
        new(":status", "404"),
        new(":status", "500"),
        new("accept-charset", string.Empty),
        new("accept-encoding", "gzip, deflate"),
        new("accept-language", string.Empty),
        new("accept-ranges", string.Empty),
        new("accept", string.Empty),
        new("access-control-allow-origin", string.Empty),
        new("age", string.Empty),
        new("allow", string.Empty),
        new("authorization", string.Empty),
        new("cache-control", string.Empty),
        new("content-disposition", string.Empty),
        new("content-encoding", string.Empty),
        new("content-language", string.Empty),
        new("content-length", string.Empty),
        new("content-location", string.Empty),
        new("content-range", string.Empty),
        new("content-type", string.Empty),
        new("cookie", string.Empty),
        new("date", string.Empty),
        new("etag", string.Empty),
        new("expect", string.Empty),
        new("expires", string.Empty),
        new("from", string.Empty),
        new("host", string.Empty),
        new("if-match", string.Empty),
        new("if-modified-since", string.Empty),
        new("if-none-match", string.Empty),
        new("if-range", string.Empty),
        new("if-unmodified-since", string.Empty),
        new("last-modified", string.Empty),
        new("link", string.Empty),
        new("location", string.Empty),
        new("max-forwards", string.Empty),
        new("proxy-authenticate", string.Empty),
        new("proxy-authorization", string.Empty),
        new("range", string.Empty),
        new("referer", string.Empty),
        new("refresh", string.Empty),
        new("retry-after", string.Empty),
        new("server", string.Empty),
        new("set-cookie", string.Empty),
        new("strict-transport-security", string.Empty),
        new("transfer-encoding", string.Empty),
        new("user-agent", string.Empty),
        new("vary", string.Empty),
        new("via", string.Empty),
        new("www-authenticate", string.Empty),
    ];

    // The most recently added entry is first.
    private readonly List<HpackEntry> dynamicTable = [];
    private int dynamicTableSize = 0;
    private int maxDynamicTableSize = MaxAllowedDynamicTableSize;
    private byte[] block = [];
    private int position = 0;

    /// <summary>
    /// Decompresses a header block.
    /// </summary>
    /// <param name="headerBlock">The header block.</param>
    /// <returns>The names and values of the headers, in the order in which they were sent.</returns>
    /// <exception cref="Http2ConnectionException">Thrown when the header block is invalid.</exception>
    internal List<KeyValuePair<string, string>> Decode(byte[] headerBlock)
    {
        this.block = headerBlock;
        this.position = 0;
        List<KeyValuePair<string, string>> headers = [];
        while (this.position < this.block.Length)
        {
            byte representation = this.block[this.position];
            if ((representation & 0x80) != 0)
            {
                // Indexed header field
                HpackEntry entry = this.GetEntry(this.ReadInteger(7));
                headers.Add(new(entry.Name, entry.Value));
            }
            else if ((representation & 0x40) != 0)
            {
                // Literal header field with incremental indexing
                HpackEntry entry = this.ReadLiteral(6);
                this.AddEntry(entry);
                headers.Add(new(entry.Name, entry.Value));
            }
            else if ((representation & 0x20) != 0)
            {
                // Dynamic table size update
                int newSize = this.ReadInteger(5);
                if (newSize > MaxAllowedDynamicTableSize)
                {
                    throw CreateException($"Dynamic table size of {newSize} is too large");
                }

                this.maxDynamicTableSize = newSize;
                this.EvictEntries(newSize);
            }
            else
            {
                // Literal header field without indexing, or never indexed
                HpackEntry entry = this.ReadLiteral(4);
                headers.Add(new(entry.Name, entry.Value));
            }
        }

        return headers;
    }

    private static Http2ConnectionException CreateException(string message) => new(Http2ErrorCode.CompressionError, message);

    private HpackEntry GetEntry(int index)
    {
        // Indexes start from one, and those of the dynamic table follow those of the static table.
        if (index < 1 || index > StaticTable.Length + this.dynamicTable.Count)
        {
            throw CreateException($"There is no header with index {index}");
        }

        return index <= StaticTable.Length ? StaticTable[index - 1] : this.dynamicTable[index - StaticTable.Length - 1];
    }

    private void AddEntry(HpackEntry entry)
    {
        // An entry larger than the table empties the table, and is not added. This is not an error.
        int size = entry.Size;
        this.EvictEntries(this.maxDynamicTableSize - size);
        if (size <= this.maxDynamicTableSize)
        {
            this.dynamicTable.Insert(0, entry);
            this.dynamicTableSize += size;
        }
    }

    private void EvictEntries(int targetSize)
    {
        while (this.dynamicTable.Count > 0 && this.dynamicTableSize > targetSize)
        {
            int last = this.dynamicTable.Count - 1;
            this.dynamicTableSize -= this.dynamicTable[last].Size;
            this.dynamicTable.RemoveAt(last);
        }
    }

    private HpackEntry ReadLiteral(int indexPrefixLength)
    {
        int nameIndex = this.ReadInteger(indexPrefixLength);
        int nameLength;
        string name;
        if (nameIndex == 0)
        {
            name = this.ReadString(out nameLength);
        }
        else
        {
            HpackEntry entry = this.GetEntry(nameIndex);
            name = entry.Name;
            nameLength = entry.NameLength;
        }

        string value = this.ReadString(out int valueLength);
        return new HpackEntry(name, nameLength, value, valueLength);
    }

    private string ReadString(out int decodedLength)
    {
        bool isCompressed = (this.PeekByte() & 0x80) != 0;
        int length = this.ReadInteger(7);
        if (length > this.block.Length - this.position)
        {
            throw CreateException("Header block ends within a string");
        }

        byte[] data = this.block.AsSpan(this.position, length).ToArray();
        this.position += length;
        byte[] decoded = isCompressed ? HpackHuffmanDecoder.Decode(data) : data;
        decodedLength = decoded.Length;
        return Encoding.UTF8.GetString(decoded);
    }

    private int ReadInteger(int prefixLength)
    {
        int maxPrefix = (1 << prefixLength) - 1;
        int value = this.ReadByte() & maxPrefix;
        if (value < maxPrefix)
        {
            return value;
        }

        // The rest of the value follows, seven bits to a byte, with the least significant first. The
        // most significant bit of each byte indicates whether there are more. Allowing at most four
        // bytes permits any reasonable value without the risk of an overflow.
        for (int shift = 0; shift <= 21; shift += 7)
        {
            byte next = this.ReadByte();
            value += (next & 0x7F) << shift;
            if ((next & 0x80) == 0)
            {
                return value;
            }
        }

        throw CreateException("Integer is too large");
    }

    private byte ReadByte()
    {
        byte value = this.PeekByte();
        this.position++;
        return value;
    }

    private byte PeekByte()
    {
        if (this.position >= this.block.Length)
        {
            throw CreateException("Header block is incomplete");
        }

        return this.block[this.position];
    }

    // Both peers must calculate the same size for an entry, so its lengths are those of the bytes received,
    // which cannot be calculated from the strings if the bytes are not valid UTF-8.
    private readonly struct HpackEntry(string name, int nameLength, string value, int valueLength)
    {
        public HpackEntry(string name, string value)
            : this(name, name.Length, value, value.Length)
        {
        }

        public string Name { get; } = name;

        public int NameLength { get; } = nameLength;

        public string Value { get; } = value;

        public int Size { get; } = nameLength + valueLength + EntryOverhead;
    }
}

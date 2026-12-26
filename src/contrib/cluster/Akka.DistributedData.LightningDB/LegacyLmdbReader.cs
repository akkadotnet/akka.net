// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using static System.Buffers.Binary.BinaryPrimitives;

namespace Akka.DistributedData.LightningDB;

/// <summary>Visits the committed ddata database in an offline, little-endian 64-bit LMDB 0.9 file.</summary>
internal sealed class LegacyLmdbReader
{
    /// <summary>Both spans are valid only until the callback returns.</summary>
    internal delegate void Visit(ReadOnlySpan<byte> key, ReadOnlySpan<byte> value);

    /// <summary>
    /// Streams ordered rows and returns the verified record count. Use only on a quiescent copy.
    /// Stage all writes privately. A validation failure may occur after callbacks have run.
    /// </summary>
    internal static long Scan(string dataFile, long mapSize, Visit visit)
    {
        ArgumentNullException.ThrowIfNull(visit);
        using var file = new FileStream(dataFile, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess);
        return new LegacyLmdbReader(file, mapSize).Read(visit);
    }

    // LMDB_0.9.29 and LMDB_0.9.35, mdb.c: MDB_page, MDB_meta, MDB_db and MDB_node.
    private const int PageHeader = 16;
    private const int NodeHeader = 8;
    private const int DatabaseSize = 48;
    private const int MetaSize = 152;
    private const int PageSize = 4096;
    private readonly long _mapSize;
    private const ushort Branch = 1, Leaf = 2, Overflow = 4, Meta = 8;
    private const ushort BigData = 1, SubData = 2;
    private readonly FileStream _file;
    private readonly ulong _lastPage;
    private readonly byte[] _snapshot;
    private readonly byte[] _firstMeta;
    private readonly byte[] _secondMeta;
    private readonly ushort[] _offsets;
    private readonly HashSet<ulong> _visited = new();
    private readonly byte[] _previous = new byte[511];
    private int _previousLength;
    private byte[] _overflow = [];
    private ulong _branches;
    private ulong _leaves;
    private ulong _overflowPages;
    private long _rows;

    // Only called after the native environment open reports a possible format mismatch.
    internal static void ValidateFormat(string path)
    {
        using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.RandomAccess);
        Span<byte> first = stackalloc byte[MetaSize];
        Span<byte> second = stackalloc byte[MetaSize];
        ReadSnapshot(file, first, second);
    }

    private LegacyLmdbReader(FileStream file, long mapSize)
    {
        _file = file;
        _mapSize = mapSize;
        _firstMeta = new byte[MetaSize];
        _secondMeta = new byte[MetaSize];
        _snapshot = ReadSnapshot(file, _firstMeta, _secondMeta) ? _firstMeta : _secondMeta;
        _lastPage = U64(_snapshot, 136);
        _offsets = new ushort[PageSize / (NodeHeader + 2)];
    }

    // In 64-bit LMDB 0.9, the page size is stored in the free DB's pad field.
    // Commits alternate metadata pages. Never silently recover a stale generation.
    private static bool ReadSnapshot(FileStream file, Span<byte> first, Span<byte> second)
    {
        Require(file.Length >= 3 * PageSize && file.Length % PageSize == 0, "Truncated or unsupported LMDB file.");
        ReadMeta(file, first, 0);
        ReadMeta(file, second, 1);
        var a = U64(first, 144);
        var b = U64(second, 144);
        Require((a & 1) == 0 && (b & 1) == 1 && Math.Max(a, b) - Math.Min(a, b) == 1,
            "Expected consecutive LMDB metadata generations.");
        var lastPage = U64(a > b ? first : second, 136);
        Require(lastPage >= 2 && lastPage < (ulong)(file.Length / PageSize), "Invalid committed file extent.");
        return a > b;
    }

    private static void ReadMeta(FileStream file, Span<byte> meta, int number)
    {
        file.Position = number * PageSize;
        file.ReadExactly(meta);
        Require(U64(meta, 0) == (ulong)number && U16(meta, 10) == Meta &&
                U32(meta, 16) == 0xbeefc0de && U32(meta, 20) == 1 && U32(meta, 40) == PageSize,
            "Expected 64-bit little-endian LMDB 0.9 with 4096-byte pages.");
    }

    private long Read(Visit visit)
    {
        // Akka owns this environment. Reject another database rather than silently dropping it.
        var main = _snapshot.AsSpan(88, DatabaseSize);
        Require(U16(main, 4) == 0 && U16(main, 6) == 1 && U64(main, 8) == 0 &&
                U64(main, 16) == 1 && U64(main, 24) == 0 && U64(main, 32) == 1,
            "Expected exactly one named database.");
        var catalog = new byte[PageSize];
        ReadPage(U64(main, 40), Leaf, catalog);
        Require(ValidateNodes(catalog) == 1, "Invalid database catalog.");
        var node = Node(catalog, 0);
        Require(U16(node, 4) == SubData && U32(node, 0) == DatabaseSize && Key(node).SequenceEqual("ddata"u8),
            "Expected named database ddata.");
        var db = Slice(node, NodeHeader + 5, DatabaseSize);
        var depth = U16(db, 6);
        var root = U64(db, 40);
        Require(U16(db, 4) == 0 && depth <= 32, "Unsupported database flags or depth.");
        if (depth == 0)
            Require(root == ulong.MaxValue, "Invalid empty root.");
        else
            Walk(root, depth, new byte[depth][], visit, []);

        Require(_branches == U64(db, 8) && _leaves == U64(db, 16) &&
                _overflowPages == U64(db, 24) && (ulong)_rows == U64(db, 32),
            "Observed tree statistics differ from the ddata descriptor.");
        Span<byte> meta = stackalloc byte[MetaSize];
        ReadMeta(_file, meta, 0);
        Require(meta.SequenceEqual(_firstMeta), "Source changed during scan.");
        ReadMeta(_file, meta, 1);
        Require(meta.SequenceEqual(_secondMeta), "Source changed during scan.");
        return _rows;
    }

    private void Walk(ulong number, int level, byte[][] buffers, Visit visit, ReadOnlySpan<byte> lowerBound)
    {
        var page = buffers[level - 1] ??= new byte[PageSize];
        ReadPage(number, level == 1 ? Leaf : Branch, page);
        var count = ValidateNodes(page);
        if (level > 1)
        {
            Require(count >= 2, "Branch has too few children.");
            _branches++;
            for (var i = 0; i < count; i++)
            {
                var node = Node(page, i);
                var key = Key(node);
                Require(i == 0 ? key.IsEmpty : !key.IsEmpty && key.SequenceCompareTo(_previous.AsSpan(0, _previousLength)) > 0,
                    "Invalid branch separator.");
                var child = U32(node, 0) | ((ulong)U16(node, 4) << 32);
                Walk(child, level - 1, buffers, visit, i == 0 ? lowerBound : key);
            }
            return;
        }

        _leaves++;
        for (var i = 0; i < count; i++)
        {
            var node = Node(page, i);
            var key = Key(node);
            if (i == 0)
                Require(key.SequenceCompareTo(lowerBound) >= 0, "Key precedes its branch separator.");
            Require(key.Length > 0 && key.SequenceCompareTo(_previous.AsSpan(0, _previousLength)) > 0,
                "Duplicate, empty or unordered key.");
            key.CopyTo(_previous);
            _previousLength = key.Length;
            var length = U32(node, 0);
            Require(length <= Array.MaxLength && length <= _mapSize, "Value exceeds the supported array or map size.");
            var start = NodeHeader + key.Length;
            var value = U16(node, 4) switch
            {
                0 => Slice(node, start, (int)length),
                BigData => ReadOverflow(U64(Slice(node, start, 8), 0), (int)length),
                _ => throw new InvalidDataException("Unsupported leaf flags.")
            };
            visit(key, value);
            _rows++;
        }
    }

    private ReadOnlySpan<byte> ReadOverflow(ulong number, int length)
    {
        Span<byte> header = stackalloc byte[PageHeader];
        ReadPage(number, Overflow, header);
        var pages = U32(header, 12);
        // Replacing a value within a write transaction may retain a larger dirty extent.
        Require(pages >= 1 && pages <= _lastPage - number + 1 &&
                pages >= (PageHeader + (long)length + PageSize - 1) / PageSize, "Invalid overflow extent.");
        Require((long)pages * PageSize <= _mapSize, "Overflow extent exceeds map size.");
        Require(_visited.Count + (long)pages - 1 <= _mapSize / PageSize, "Live pages exceed map size.");
        for (uint i = 1; i < pages; i++)
            Require(_visited.Add(number + i), "Overlapping overflow pages.");
        _overflowPages += pages;
        if (_overflow.Length < length)
            _overflow = new byte[length];
        _file.ReadExactly(_overflow.AsSpan(0, length));
        return _overflow.AsSpan(0, length);
    }

    private void ReadPage(ulong number, ushort flags, Span<byte> buffer)
    {
        Require(number >= 2 && number <= _lastPage && _visited.Add(number), "Invalid or repeated page reference.");
        Require(_visited.Count <= _mapSize / PageSize, "Live pages exceed map size.");
        _file.Position = (long)number * PageSize;
        _file.ReadExactly(buffer);
        Require(U64(buffer, 0) == number && U16(buffer, 10) == flags, "Unexpected page number or type.");
    }

    private int ValidateNodes(ReadOnlySpan<byte> page)
    {
        int lower = U16(page, 12), upper = U16(page, 14);
        Require(lower > PageHeader && lower <= upper && upper <= page.Length && ((lower | upper) & 1) == 0,
            "Invalid page bounds.");
        // Slots are in key order. Check physical bounds separately so a corrupt value
        // length cannot consume the next record while still fitting within its page.
        var count = (lower - PageHeader) / 2;
        Require(count <= _offsets.Length, "Too many slots.");
        var offsets = _offsets.AsSpan(0, count);
        for (var i = 0; i < count; i++)
            offsets[i] = U16(page, PageHeader + 2 * i);
        offsets.Sort();
        var branch = U16(page, 10) == Branch;
        foreach (var offset in offsets)
        {
            Require(offset == upper && offset <= page.Length - NodeHeader, "Invalid node pointer.");
            var node = page[offset..];
            var dataSize = branch ? 0U : U16(node, 4) == BigData ? 8U : U32(node, 0);
            Require(dataSize <= page.Length, "Invalid inline size.");
            upper += (NodeHeader + U16(node, 6) + (int)dataSize + 1) & ~1;
        }
        Require(upper == page.Length, "Invalid packed node area.");
        return count;
    }

    private static ReadOnlySpan<byte> Node(ReadOnlySpan<byte> page, int index)
    {
        var offset = U16(page, PageHeader + 2 * index);
        return page[offset..];
    }

    private static ReadOnlySpan<byte> Key(ReadOnlySpan<byte> node)
    {
        var size = U16(node, 6);
        Require(size <= 511, "Unsupported key size.");
        return Slice(node, NodeHeader, size);
    }

    private static ReadOnlySpan<byte> Slice(ReadOnlySpan<byte> node, int offset, int length)
    {
        Require(offset <= node.Length - length, "Truncated node.");
        return node.Slice(offset, length);
    }

    private static ushort U16(ReadOnlySpan<byte> data, int offset) => ReadUInt16LittleEndian(data[offset..]);
    private static uint U32(ReadOnlySpan<byte> data, int offset) => ReadUInt32LittleEndian(data[offset..]);
    private static ulong U64(ReadOnlySpan<byte> data, int offset) => ReadUInt64LittleEndian(data[offset..]);

    private static void Require(bool valid, string message)
    {
        if (!valid)
            throw new InvalidDataException(message);
    }
}

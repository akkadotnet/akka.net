//-----------------------------------------------------------------------
// <copyright file="BlobBuffer.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2025 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace Akka.Persistence.Embedded.Internal
{
    /// <summary>
    /// Holds the BLOBs of one read in arrays rented from <see cref="ArrayPool{T}.Shared"/>. Disposing it returns the arrays,
    /// so deserialize every BLOB first.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Returning the arrays is safe because <see cref="Akka.Serialization.SerializerV2.Deserialize(ReadOnlySequence{byte}, string)"/>
    /// only borrows its input, and a V1 serializer gets its own copy from <see cref="Akka.Serialization.SerializerV1Adapter"/>.
    /// </para>
    /// <para>
    /// The BLOBs of a batch share arrays instead of renting one each: a replay batch has up to 1000 rows, more than the
    /// pool keeps per size on a machine with few cores. An instance that is dropped without being disposed only costs the
    /// pool its arrays. A BLOB over <see cref="MaxPooledBlobSize"/> gets an array of its own: a rented one can be twice
    /// its size, and the pool would hold on to it.
    /// </para>
    /// <para>
    /// Only reads are pooled. Writes keep an exact-size <c>byte[]</c>, because that is the only type Microsoft.Data.Sqlite
    /// (10.0.12) binds as a BLOB: a rented array would have to be copied into one anyway.
    /// </para>
    /// </remarks>
    internal sealed class BlobBuffer : IDisposable
    {
        private const int FirstArraySize = 4 * 1024;
        private const int MaxSharedArraySize = 64 * 1024;
        private const int MaxPooledBlobSize = 1024 * 1024;

        private readonly List<byte[]> _arrays = new();
        private int _used;

        /// <summary>
        /// Copies a BLOB column of the reader's current row. NULL gives an empty result. The memory is valid until
        /// <see cref="Dispose"/>.
        /// </summary>
        public ReadOnlyMemory<byte> Read(SqliteDataReader reader, int ordinal)
        {
            // GetValue allocates an array per BLOB, and so do GetBytes and GetStream unless the row id is selected too
            var type = raw.sqlite3_column_type(reader.Handle, ordinal);
            if (type is not (raw.SQLITE_BLOB or raw.SQLITE_NULL))
                throw new InvalidCastException($"Column [{reader.GetName(ordinal)}] holds a value that is not a BLOB (SQLite type {type}).");

            var blob = raw.sqlite3_column_blob(reader.Handle, ordinal);
            if (blob.IsEmpty)
                return ReadOnlyMemory<byte>.Empty;

            if (blob.Length > MaxPooledBlobSize)
                return blob.ToArray();

            if (_arrays.Count == 0 || _arrays[^1].Length - _used < blob.Length)
            {
                var size = _arrays.Count == 0 ? FirstArraySize : Math.Min(_arrays[^1].Length * 2L, MaxSharedArraySize);
                _arrays.Add(ArrayPool<byte>.Shared.Rent((int)Math.Max(size, blob.Length)));
                _used = 0;
            }

            var copy = _arrays[^1].AsMemory(_used, blob.Length);
            blob.CopyTo(copy.Span);
            _used += blob.Length;
            return copy;
        }

        public void Dispose()
        {
            foreach (var array in _arrays)
                ArrayPool<byte>.Shared.Return(array);

            // a second Dispose must not return an array twice
            _arrays.Clear();
        }
    }
}

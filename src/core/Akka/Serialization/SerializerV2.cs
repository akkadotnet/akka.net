//-----------------------------------------------------------------------
// <copyright file="SerializerV2.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Text;
using Akka.Actor;

namespace Akka.Serialization
{
    /// <summary>
    /// A serializer that writes directly into caller-owned buffers and reads from sequence-backed input.
    /// </summary>
    /// <remarks>
    /// <see cref="SerializerV2"/> derives from <see cref="SerializerWithStringManifest"/> so that code written
    /// against the 1.5 contract - for example a persistence plugin that stores
    /// <c>serializer is SerializerWithStringManifest s ? s.Manifest(payload) : ...</c> - stores the manifest this
    /// serializer returns from <see cref="Manifest(object)"/> rather than a CLR type name it cannot read back.
    /// </remarks>
    public abstract class SerializerV2 : SerializerWithStringManifest
    {
        /// <summary>
        /// Returned by <see cref="SizeHint"/> when the serialized size cannot be cheaply predicted.
        /// </summary>
        public const int UnknownSize = -1;

        /// <summary>
        /// Initializes a new instance of the <see cref="SerializerV2" /> class.
        /// </summary>
        /// <param name="system">The actor system to associate with this serializer.</param>
        protected SerializerV2(ExtendedActorSystem system) : base(system)
        {
        }

        /// <summary>
        /// Returns the manifest used by this serializer for <paramref name="obj"/>. New V2 serializers should
        /// emit non-empty manifests; legacy serializer-id ports may preserve empty manifests.
        /// </summary>
        public abstract override string Manifest(object obj);

        /// <summary>
        /// Returns the exact serialized size in bytes, or <see cref="UnknownSize"/> when the exact size cannot be cheaply computed.
        /// </summary>
        public virtual int SizeHint(object obj) => UnknownSize;

        /// <summary>
        /// Serializes <paramref name="obj"/> into <paramref name="writer"/>.
        /// </summary>
        /// <returns>The number of payload bytes written.</returns>
        public abstract int Serialize(object obj, IBufferWriter<byte> writer);

        /// <summary>
        /// Deserializes <paramref name="bytes"/> using a serializer manifest.
        /// </summary>
        public abstract object Deserialize(ReadOnlySequence<byte> bytes, string manifest);

        /// <summary>
        /// Deserializes a sequence-backed payload using a UTF-8 manifest. An empty sequence means an empty manifest.
        /// </summary>
        /// <remarks>
        /// The manifest is borrowed for this call only and must not be retained. Override to match bytes
        /// directly; the default decodes UTF-8 using replacement fallback and calls the string overload.
        /// </remarks>
        public virtual object Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest)
        {
            return Deserialize(bytes, Encoding.UTF8.GetString(in manifest));
        }

        /// <summary>
        /// Largest backing buffer a thread keeps parked between <see cref="ToBinary"/> calls. A writer that
        /// grew past this serializing one big message is returned to the pool instead of being retained, so a
        /// single large payload cannot pin a large buffer to a thread for the life of the process. 64 KB
        /// covers typical actor messages; anything larger is rare enough that re-renting is cheap by comparison.
        /// </summary>
        private const int MaxRetainedBufferLength = 64 * 1024;

        // One reusable writer per thread. The slot is emptied while a call is using the writer, so a nested
        // ToBinary on the same thread (a serializer embedding another serializer's output) finds the slot empty
        // and builds its own writer rather than corrupting the outer one's bytes.
        [ThreadStatic]
        private static PooledPayloadWriter? _threadWriter;

        /// <summary>
        /// Serializes the given object into a byte array for compatibility boundaries.
        /// </summary>
        /// <remarks>
        /// In steady state the only allocation is the returned array: the bytes are written into a per-thread
        /// pooled writer and then copied out exactly sized.
        /// </remarks>
        public override byte[] ToBinary(object obj)
        {
            var writer = _threadWriter;
            _threadWriter = null;
            writer ??= new PooledPayloadWriter();

            try
            {
                Serialize(obj, writer);

                var written = writer.WrittenSpan;
                if (written.Length == 0)
                    return Array.Empty<byte>();

                var result = GC.AllocateUninitializedArray<byte>(written.Length);
                written.CopyTo(result);
                return result;
            }
            finally
            {
                // Runs on success and on throw, so a failed call never leaks partial bytes into the next one.
                var bufferLength = writer.BufferLength;
                if (bufferLength == 0 || bufferLength > MaxRetainedBufferLength || _threadWriter is not null)
                {
                    // Spent (a serializer detached or disposed it, where Reset would throw and mask the
                    // original exception), oversized, or a nested call already parked its writer: give this
                    // one back to the pool. Dispose is a no-op on a spent writer.
                    writer.Dispose();
                }
                else
                {
                    writer.Reset();
                    _threadWriter = writer;
                }
            }
        }

        /// <summary>
        /// Deserializes a byte array using a serializer manifest.
        /// </summary>
        public override object FromBinary(byte[] bytes, string manifest)
        {
            return Deserialize(new ReadOnlySequence<byte>(bytes), manifest);
        }
    }
}

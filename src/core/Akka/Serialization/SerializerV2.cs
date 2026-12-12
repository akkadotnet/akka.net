//-----------------------------------------------------------------------
// <copyright file="SerializerV2.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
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
        /// <remarks>
        /// Buffers handed out by <paramref name="writer"/> may hold stale bytes, so every byte advanced past must be written.
        /// If serialization throws, the destination may contain part of the message. Discard the destination
        /// or roll it back to its previous position before reusing it.
        /// </remarks>
        /// <returns>The number of payload bytes written.</returns>
        public abstract int Serialize(object obj, IBufferWriter<byte> writer);

        /// <summary>
        /// Deserializes <paramref name="bytes"/> using a serializer manifest.
        /// </summary>
        /// <remarks>
        /// The payload is borrowed for this call only. Copy any bytes the result needs to retain.
        /// </remarks>
        public abstract object Deserialize(ReadOnlySequence<byte> bytes, string manifest);

        /// <summary>
        /// Deserializes a sequence-backed payload using a UTF-8 manifest. An empty sequence means an empty manifest.
        /// </summary>
        /// <remarks>
        /// The payload and manifest are borrowed for this call only. Copy any bytes the result needs to retain.
        /// Override to match the manifest bytes directly; the default decodes UTF-8 using replacement fallback
        /// and calls the string overload.
        /// </remarks>
        public virtual object Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest)
        {
            return Deserialize(bytes, Encoding.UTF8.GetString(in manifest));
        }

        /// <summary>
        /// Serializes the given object into a byte array for compatibility boundaries.
        /// </summary>
        /// <remarks>
        /// Writes into a pooled buffer and copies out an exact-size array.
        /// </remarks>
        public override byte[] ToBinary(object obj)
        {
            using var writer = new PooledPayloadWriter();
            Serialize(obj, writer);
            return writer.WrittenSpan.ToArray();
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

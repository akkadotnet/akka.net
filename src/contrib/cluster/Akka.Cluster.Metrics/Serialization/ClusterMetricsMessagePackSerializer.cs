//-----------------------------------------------------------------------
// <copyright file="ClusterMetricsMessagePackSerializer.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Buffers;
using Akka.Actor;
using Akka.Serialization;

namespace Akka.Cluster.Metrics.Serialization
{
    /// <summary>
    /// INTERNAL API. The V2 twin of <see cref="ClusterMetricsMessageSerializer"/> (id 10 + 40), with the same manifests.
    /// Gossip goes through the generated <see cref="ClusterMetricsGossipSerializer"/>. Pools and selectors are
    /// deploy-time only, so they keep the legacy manifests and layout and are read back the same way. A nested
    /// selector's serializer id follows the switch, like the pool's own: 10 when it is off, 50 when it is on.
    /// </summary>
    internal sealed class ClusterMetricsMessagePackSerializer : SerializerV2
    {
        internal const int SerializerId = 50;

        private const string GossipManifest = "a";

        private readonly ClusterMetricsGossipSerializer _gossip;
        private readonly ClusterMetricsMessageSerializer _legacy;

        public ClusterMetricsMessagePackSerializer(ExtendedActorSystem system, ClusterMetricsMessageSerializer legacy) : base(system)
        {
            _gossip = new ClusterMetricsGossipSerializer(system);
            _legacy = legacy;
        }

        public override int Identifier => SerializerId;

        public override string Manifest(object obj) => _legacy.Manifest(obj);

        public override int Serialize(object obj, IBufferWriter<byte> writer)
        {
            if (obj is MetricsGossipEnvelope)
                return _gossip.Serialize(obj, writer);

            var bytes = _legacy.ToBinary(obj);
            writer.Write(bytes);
            return bytes.Length;
        }

        public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest) =>
            manifest == GossipManifest ? _gossip.Deserialize(bytes, manifest) : _legacy.FromBinary(bytes.ToArray(), manifest);
    }
}

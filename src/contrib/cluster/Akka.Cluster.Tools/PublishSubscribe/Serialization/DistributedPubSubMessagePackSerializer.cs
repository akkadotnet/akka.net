//-----------------------------------------------------------------------
// <copyright file="DistributedPubSubMessagePackSerializer.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Cluster.Serialization;
using Akka.Cluster.Tools.PublishSubscribe.Internal;
using Akka.Serialization;
using Akka.Serialization.V2;

namespace Akka.Cluster.Tools.PublishSubscribe.Serialization
{
    /// <summary>
    /// INTERNAL API. The messages the legacy <see cref="DistributedPubSubMessageSerializer"/> writes. <see cref="PublishWithAck"/>
    /// implements <see cref="IDistributedPubSubMessage"/> but is local only and has no wire format, so the V2 protocol is this
    /// narrower interface.
    /// </summary>
    internal interface IDistributedPubSubWireMessage
    {
    }

    /// <summary>
    /// INTERNAL API. DistributedPubSub id 49, the generated V2 companion to id 9, with the same manifests. Every message carries
    /// its own attributes; a user payload is an envelope payload written by the payload's own serializer.
    /// </summary>
    [AkkaSerializer<IDistributedPubSubWireMessage>("akka-pubsub-v2", SerializerId)]
    [AkkaSerializerFormatter<IImmutableDictionary<Address, long>, ScopedAddressLongMapFormatter>]
    [AkkaSerializerFormatter<ScopedAddresses, ScopedAddressesFormatter>]
    internal sealed partial class DistributedPubSubMessagePackSerializer : AkkaSerializer
    {
        internal const int SerializerId = 49;

        public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
    }

    // The address table and the bucket bodies share indexes in canonical owner order.
    [AkkaSerializable]
    internal readonly record struct DeltaBuckets(
        [property: AkkaField(1)] ScopedAddresses Owners,
        [property: AkkaField(2)] BucketData[] Values)
    {
        internal static DeltaBuckets Create(IImmutableList<Bucket> buckets)
        {
            var owners = new Address[buckets.Count];
            var values = new BucketData[buckets.Count];
            var index = 0;
            foreach (var bucket in buckets.OrderBy(bucket => bucket.Owner, ScopedAddress.Ordering))
            {
                owners[index] = bucket.Owner;
                values[index] = new BucketData(bucket.Version, bucket.Content);
                index++;
            }

            return new DeltaBuckets(new ScopedAddresses(owners), values);
        }

        internal IImmutableList<Bucket> ToBuckets()
        {
            var owners = Owners.Entries ?? [];
            var values = Values ?? [];
            if (owners.Length != values.Length)
                throw new SerializationException("PubSub delta owners and bucket bodies must have equal counts.");

            var buckets = ImmutableList.CreateBuilder<Bucket>();
            for (var index = 0; index < owners.Length; index++)
                buckets.Add(new Bucket(owners[index], values[index].Version, values[index].Content));

            return buckets.ToImmutable();
        }
    }

    [AkkaSerializable]
    internal readonly record struct BucketData(
        [property: AkkaField(1)] long Version,
        [property: AkkaField(2)] IImmutableDictionary<string, ValueHolder> Content);
}

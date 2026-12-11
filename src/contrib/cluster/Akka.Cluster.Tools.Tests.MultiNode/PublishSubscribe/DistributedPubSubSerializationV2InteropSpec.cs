//-----------------------------------------------------------------------
// <copyright file="DistributedPubSubSerializationV2InteropSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.TestKit;
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.Cluster.Tools.PublishSubscribe.Internal;
using Akka.Cluster.Tools.Tests.PublishSubscribe;
using Akka.Configuration;
using Akka.Event;
using Akka.MultiNode.TestAdapter;
using Akka.Remote.TestKit;
using FluentAssertions;

namespace Akka.Cluster.Tools.Tests.MultiNode.PublishSubscribe;

public sealed class DistributedPubSubSerializationV2InteropConfig : MultiNodeConfig
{
    public RoleName Legacy { get; }
    public RoleName V2 { get; }

    public DistributedPubSubSerializationV2InteropConfig()
    {
        Legacy = Role("legacy");
        V2 = Role("v2");
        CommonConfig = ConfigurationFactory.ParseString("""
            akka.loglevel = INFO
            akka.cluster.pub-sub.gossip-interval = 500ms
            akka.coordinated-shutdown.terminate-actor-system = off
            """).WithFallback(DistributedPubSub.DefaultConfig()).WithFallback(MultiNodeClusterSpec.ClusterConfig());
        NodeConfig(new[] { Legacy }, new[] { ConfigurationFactory.ParseString("akka.actor.serialization-v2 = off") });
        NodeConfig(new[] { V2 }, new[] { ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on") });
    }
}

/// <summary>
/// Registry gossip (Status and Delta), group delivery (SendToOneSubscriber), and Publish, Send and SendToAll told to the
/// other node's mediator, between a node that writes legacy id 9 and one that writes V2 id 49.
/// Transport selection also supports AKKA_MNTR_TRANSPORT=artery.
/// </summary>
public sealed class DistributedPubSubSerializationV2InteropSpec : MultiNodeClusterSpec
{
    private readonly DistributedPubSubSerializationV2InteropConfig _config;

    public DistributedPubSubSerializationV2InteropSpec() : this(new DistributedPubSubSerializationV2InteropConfig())
    {
    }

    private DistributedPubSubSerializationV2InteropSpec(DistributedPubSubSerializationV2InteropConfig config)
        : base(config, typeof(DistributedPubSubSerializationV2InteropSpec))
    {
        _config = config;
    }

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private IActorRef Mediator => DistributedPubSub.Get(Sys).Mediator;

    /// <summary>Forwards everything it receives, with this node's role, to the test actor.</summary>
    private sealed class Relay : ReceiveActor
    {
        public Relay(string role, IActorRef testActor) => ReceiveAny(message => testActor.Tell($"{role}:{message}"));
    }

    [MultiNodeFact(DisplayName = "Should_DeliverAcrossNodes_When_PubSubWritersDiffer")]
    public async Task Should_DeliverAcrossNodes_When_PubSubWritersDiffer()
    {
        var writerId = Myself.Equals(_config.V2) ? 49 : 9;
        foreach (var item in PubSubWireCases.Create((ExtendedActorSystem)Sys))
            Sys.Serialization.FindSerializerFor(item.Message).Identifier.Should().Be(writerId, item.Name);
        Log.Info("PubSub interop: role [{0}], writer [{1}]", Myself.Name, writerId);

        await AwaitClusterUpAsync(_config.Legacy, _config.V2);
        await EnterBarrierAsync("cluster-up");

        // Each node registers a topic subscriber, a group subscriber and a Put destination; the registry reaches the other
        // node only through Status and Delta.
        var role = Myself.Name;
        var relay = Sys.ActorOf(Props.Create(() => new Relay(role, TestActor)), "relay");
        Mediator.Tell(new Subscribe("orders", relay));
        await ExpectMsgAsync<SubscribeAck>(Timeout);
        Mediator.Tell(new Subscribe("orders", relay, "group-" + role));
        await ExpectMsgAsync<SubscribeAck>(Timeout);
        Mediator.Tell(new Put(relay));
        // Per node: the topic actor, the group actor and the Put destination.
        await AwaitAssertAsync(async () =>
        {
            Mediator.Tell(Count.Instance);
            (await ExpectMsgAsync<int>(TimeSpan.FromSeconds(3))).Should().Be(6);
        }, TimeSpan.FromSeconds(30));
        await EnterBarrierAsync("registry-replicated");

        // A group publish crosses the wire as SendToOneSubscriber.
        var other = Myself.Equals(_config.V2) ? _config.Legacy : _config.V2;
        Mediator.Tell(new Publish("orders", "group-from-" + role, sendOneMessageToEachGroup: true));
        await ExpectMsgAllOfAsync(Timeout, new[] { $"{role}:group-from-{role}", $"{role}:group-from-{other.Name}" }).ToListAsync();
        await EnterBarrierAsync("group-delivered");

        // Publish, Send and SendToAll themselves cross the wire when told to the other node's mediator. That mediator's
        // Send prefers its own node; its SendToAll skips its own node, so it comes back here.
        var remoteMediator = Sys.ActorSelection(new RootActorPath(GetAddress(other)) / "system" / "distributedPubSubMediator");
        remoteMediator.Tell(new Publish("orders", "publish-from-" + role));
        remoteMediator.Tell(new Send("/user/relay", "send-from-" + role, localAffinity: true));
        remoteMediator.Tell(new SendToAll("/user/relay", "all-from-" + role, excludeSelf: true));
        await ExpectMsgAllOfAsync(Timeout, new[]
        {
            $"{role}:publish-from-{other.Name}", $"{role}:publish-from-{role}",
            $"{role}:send-from-{other.Name}", $"{role}:all-from-{role}"
        }).ToListAsync();
        await ExpectNoMsgAsync(TimeSpan.FromMilliseconds(500));
        await EnterBarrierAsync("payload-messages-delivered");
    }
}

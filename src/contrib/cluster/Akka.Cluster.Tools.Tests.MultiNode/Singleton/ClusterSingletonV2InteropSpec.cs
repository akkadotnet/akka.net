// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.TestKit;
using Akka.Cluster.Tools.Singleton;
using Akka.Configuration;
using Akka.MultiNode.TestAdapter;
using Akka.Remote.TestKit;
using FluentAssertions;

namespace Akka.Cluster.Tools.Tests.MultiNode.Singleton;

public sealed class ClusterSingletonV2InteropConfig : MultiNodeConfig
{
    public RoleName Legacy { get; }
    public RoleName V2 { get; }

    public ClusterSingletonV2InteropConfig()
    {
        Legacy = Role("legacy");
        V2 = Role("v2");
        CommonConfig = ConfigurationFactory.ParseString("akka.loglevel = INFO")
            .WithFallback(ClusterSingleton.DefaultConfig())
            .WithFallback(MultiNodeClusterSpec.ClusterConfigWithFailureDetectorPuppet());
        NodeConfig(new[] { Legacy }, new[] { ConfigurationFactory.ParseString("akka.actor.serialization-v2 = off") });
        NodeConfig(new[] { V2 }, new[] { ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on") });
    }
}

/// <summary>
/// Sends every singleton hand-over message across the real transport between a node that writes
/// legacy id 14 and a node that writes V2 id 54, and checks each arrives as the original Instance.
/// </summary>
public sealed class ClusterSingletonV2InteropSpec : MultiNodeClusterSpec
{
    private readonly ClusterSingletonV2InteropConfig _config;

    public ClusterSingletonV2InteropSpec() : this(new ClusterSingletonV2InteropConfig())
    {
    }

    private ClusterSingletonV2InteropSpec(ClusterSingletonV2InteropConfig config)
        : base(config, typeof(ClusterSingletonV2InteropSpec))
    {
        _config = config;
    }

    private sealed class Sink : ReceiveActor
    {
        public Sink(IActorRef target) => ReceiveAny(message => target.Tell(message));
    }

    [MultiNodeFact(DisplayName = "Should_DeliverOriginalInstances_When_SingletonWritersDiffer")]
    public async Task Should_DeliverOriginalInstances_When_SingletonWritersDiffer()
    {
        var messages = new object[]
            { HandOverToMe.Instance, HandOverInProgress.Instance, HandOverDone.Instance, TakeOverFromMe.Instance };
        var writerId = Myself.Equals(_config.V2) ? 54 : 14;
        foreach (var message in messages)
            Sys.Serialization.FindSerializerFor(message).Identifier.Should().Be(writerId);

        Sys.ActorOf(Props.Create(() => new Sink(TestActor)), "sink");

        RunOn(() => Cluster.Join(Cluster.SelfAddress), _config.Legacy);
        await RunOnAsync(() => AwaitMembersUpAsync(1), _config.Legacy);
        await EnterBarrierAsync("seed-up");
        RunOn(() => Cluster.Join(GetAddress(_config.Legacy)), _config.V2);
        await AwaitMembersUpAsync(2);
        await EnterBarrierAsync("cluster-up");

        var peer = Myself.Equals(_config.V2) ? _config.Legacy : _config.V2;
        var selection = Sys.ActorSelection(Node(peer) / "user" / "sink");
        foreach (var message in messages)
            selection.Tell(message);

        foreach (var message in messages)
            (await ExpectMsgAsync<object>(TimeSpan.FromSeconds(10))).Should().BeSameAs(message);
        await EnterBarrierAsync("done");
    }
}

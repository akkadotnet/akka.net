//-----------------------------------------------------------------------
// <copyright file="ReplicatorSerializationV2InteropSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.TestKit;
using Akka.Configuration;
using Akka.MultiNode.TestAdapter;
using Akka.Remote.TestKit;
using FluentAssertions;

namespace Akka.DistributedData.Tests.MultiNode;

public sealed class ReplicatorSerializationV2InteropConfig : MultiNodeConfig
{
    public RoleName Legacy { get; }
    public RoleName V2 { get; }
    public bool Supervised { get; }

    public ReplicatorSerializationV2InteropConfig(bool supervised)
    {
        Supervised = supervised;
        Legacy = Role("legacy");
        V2 = Role("v2");
        CommonConfig = ConfigurationFactory.ParseString($"""
            akka.loglevel = INFO
            akka.cluster.distributed-data.gossip-interval = 500ms
            akka.cluster.distributed-data.recreate-on-failure = {(supervised ? "on" : "off")}
            """).WithFallback(DistributedData.DefaultConfig()).WithFallback(MultiNodeClusterSpec.ClusterConfig());
        NodeConfig(new[] { Legacy }, new[] { ConfigurationFactory.ParseString("akka.actor.serialization-v2 = off") });
        NodeConfig(new[] { V2 }, new[] { ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on") });
    }
}

/// <summary>
/// The default replicator runs under /user with Serialization V2 off and under /system with it on. Both kinds of node
/// must keep replicating to each other while the switch is rolled out or rolled back.
/// </summary>
public abstract class ReplicatorSerializationV2InteropSpecBase : MultiNodeClusterSpec
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly ReplicatorSerializationV2InteropConfig _config;

    protected ReplicatorSerializationV2InteropSpecBase(ReplicatorSerializationV2InteropConfig config, Type type)
        : base(config, type)
    {
        _config = config;
    }

    [MultiNodeFact(DisplayName = "Should_ReplicateBothWays_When_SerializationV2DiffersBetweenNodes")]
    public async Task Should_ReplicateBothWays_When_SerializationV2DiffersBetweenNodes()
    {
        var replicator = DistributedData.Get(Sys).Replicator;
        var guardian = Myself.Equals(_config.V2) ? "system" : "user";
        replicator.Path.ToStringWithoutAddress().Should()
            .Be($"/{guardian}/ddataReplicator{(_config.Supervised ? "Supervisor" : "")}");

        await AwaitClusterUpAsync(_config.Legacy, _config.V2);
        await AwaitAssertAsync(async () =>
        {
            replicator.Tell(Dsl.GetReplicaCount);
            (await ExpectMsgAsync<ReplicaCount>(TimeSpan.FromSeconds(3))).N.Should().Be(2);
        }, TimeSpan.FromSeconds(20));
        await EnterBarrierAsync("replicators-ready");

        var cluster = Akka.Cluster.Cluster.Get(Sys);
        var other = Myself.Equals(_config.V2) ? _config.Legacy : _config.V2;

        // Local writes reach the other node on their own: registers through gossip, counters through deltas too.
        var ownRegister = new LWWRegisterKey<string>("register-" + Myself.Name);
        var otherRegister = new LWWRegisterKey<string>("register-" + other.Name);
        var localCounter = new GCounterKey("local-counter");
        replicator.Tell(Dsl.Update(ownRegister, new LWWRegister<string>(cluster.SelfUniqueAddress, Myself.Name), WriteLocal.Instance, r => r));
        await ExpectMsgAsync<UpdateSuccess>(Timeout);
        replicator.Tell(Dsl.Update(localCounter, GCounter.Empty, WriteLocal.Instance, c => c.Increment(cluster)));
        await ExpectMsgAsync<UpdateSuccess>(Timeout);
        await AwaitAssertAsync(async () =>
        {
            replicator.Tell(Dsl.Get(otherRegister, ReadLocal.Instance));
            (await ExpectMsgAsync<GetSuccess>(TimeSpan.FromSeconds(3))).Get(otherRegister).Value.Should().Be(other.Name);
            replicator.Tell(Dsl.Get(localCounter, ReadLocal.Instance));
            (await ExpectMsgAsync<GetSuccess>(TimeSpan.FromSeconds(3))).Get(localCounter).Value.Should().Be(2UL);
        }, TimeSpan.FromSeconds(20));
        await EnterBarrierAsync("local-writes-replicated");

        // These need an answer from the other node.
        var sharedCounter = new GCounterKey("shared-counter");
        replicator.Tell(Dsl.Update(sharedCounter, GCounter.Empty, new WriteAll(Timeout), c => c.Increment(cluster)));
        await ExpectMsgAsync<UpdateSuccess>(Timeout + Timeout);
        await EnterBarrierAsync("write-all-acknowledged");

        replicator.Tell(Dsl.Get(sharedCounter, new ReadAll(Timeout)));
        (await ExpectMsgAsync<GetSuccess>(Timeout + Timeout)).Get(sharedCounter).Value.Should().Be(2UL);
        await EnterBarrierAsync("read-all-answered");
    }
}

public sealed class ReplicatorSerializationV2InteropSpec : ReplicatorSerializationV2InteropSpecBase
{
    public ReplicatorSerializationV2InteropSpec()
        : base(new ReplicatorSerializationV2InteropConfig(supervised: false), typeof(ReplicatorSerializationV2InteropSpec))
    {
    }
}

public sealed class SupervisedReplicatorSerializationV2InteropSpec : ReplicatorSerializationV2InteropSpecBase
{
    public SupervisedReplicatorSerializationV2InteropSpec()
        : base(new ReplicatorSerializationV2InteropConfig(supervised: true), typeof(SupervisedReplicatorSerializationV2InteropSpec))
    {
    }
}

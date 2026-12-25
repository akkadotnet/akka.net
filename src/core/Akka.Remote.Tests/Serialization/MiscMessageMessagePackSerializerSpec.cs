// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Dispatch;
using Akka.Remote.Routing;
using Akka.Remote.Serialization;
using Akka.Routing;
using Akka.Serialization;
using Akka.TestKit;
using Xunit;
using AkkaSerialization = Akka.Serialization.Serialization;

namespace Akka.Remote.Tests.Serialization;

[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class MiscMessageMessagePackSerializerSpec : V2PortSpec
{
    private static readonly Config PortConfig = ConfigurationFactory.ParseString("""
        akka.actor.provider = remote
        akka.remote.dot-netty.tcp.port = 0
        """);
    private readonly V2PortCase[] _cases;

    public MiscMessageMessagePackSerializerSpec(ITestOutputHelper output) : base(output, PortConfig)
    {
        var system = (ExtendedActorSystem)Sys;
        _cases = [.. BuildCases(system), .. RichFailures(system)];
    }

    protected override Serializer CreateLegacy(ExtendedActorSystem system) => new MiscMessageSerializer(system);
    protected override SerializerV2 CreateV2(ExtendedActorSystem system) => new MiscMessageMessagePackSerializer(system);
    protected override IReadOnlyList<V2PortCase> Cases => _cases;
    protected override bool UseCompactGoldenSnapshots => true;

    protected override IReadOnlyList<V2PortCase> GetGoldenCases(bool legacy)
    {
        V2PortCase[] cases = [.. _cases, new(CreateEmptyDispatcherConfig(), "FC", "from-config-empty-dispatcher")];

        // No default binding selects ID 16 for LocalScope, so ID 56 does not carry it.
        return legacy
            ? [.. cases, new(LocalScope.Instance, "LS", "local-scope")]
            : [.. cases, new(CreateVirtualNodeCountPool(), "ROCHP", "virtual-node-count")];
    }

    internal static V2PortCase[] BuildCases(ExtendedActorSystem system)
    {
        var actor = system.Provider.ResolveActorRef(
            $"{RARP.For(system).Provider.DefaultAddress.Protocol}://fixture@127.0.0.1:2552/user/child#123");
        var resizer = new DefaultResizer(2, 10, 3, 0.4, 0.2, 0.1, 17);
        var node = new Address("akka.tcp", "other-system", "127.0.0.1", 2552);
        return
        [
            Sample(new Identify("hello"), "ID", "identify-string"),
            Sample(new Identify(int.MinValue), "ID", "identify-int"),
            Sample(new Identify(long.MaxValue), "ID", "identify-long"),
            Sample(new Identify(null!), "ID", "identify-null"),
            Sample(new Identify(new byte[] { 0, 1, 127, 255 }), "ID", "identify-bytes"),
            Sample(new ActorIdentity("id", actor), "AID", "actor-identity"),
            Sample(new ActorIdentity(null!, actor), "AID", "actor-identity-null-correlation"),
            Sample(new ActorIdentity("id", null!), "AID", "actor-identity-null-subject"),
            Sample(actor, "AR", "actor-ref"),
            Sample(ActorRefs.Nobody, "AR", "nobody"),
            Sample(PoisonPill.Instance, "PP", "poison-pill"),
            Sample(Kill.Instance, "K", "kill"),
            Sample(IntentionalRestart.Instance, "IR", "intentional-restart"),
            Sample(RemoteWatcher.Heartbeat.Instance, "RWHB", "heartbeat"),
            Sample(new RemoteWatcher.HeartbeatRsp(long.MinValue), "RWHR", "heartbeat-negative-uid"),
            Sample(new RemoteWatcher.HeartbeatRsp(long.MaxValue), "RWHR", "heartbeat-positive-uid"),
            Sample(new RemoteScope(node), "RS", "remote-scope"),
            Sample(new RemoteScope(new Address("akka", "ipv6-system", "::1", null)), "RS", "remote-scope-null-port"),
            Sample(Config.Empty, "CF", "config-empty"),
            Sample(ConfigurationFactory.ParseString("nested { value = 42, text = hello }"), "CF", "config"),
            Sample(FromConfig.Instance, "FC", "from-config-singleton"),
            Sample(new FromConfig(), "FC", "from-config-default-instance"),
            Sample(FromConfig.Instance.WithResizer(resizer).WithDispatcher("custom-dispatcher"), "FC", "from-config-resizer"),
            Sample(resizer, "DR", "default-resizer"),
            Sample(new RoundRobinPool(3), "RORRP", "round-robin"),
            Sample(new RoundRobinPool(5, resizer, Pool.DefaultSupervisorStrategy, "custom-dispatcher", true), "RORRP", "round-robin-options"),
            Sample(new BroadcastPool(3), "ROBP", "broadcast"),
            Sample(new BroadcastPool(5, resizer, Pool.DefaultSupervisorStrategy, "custom-dispatcher", true), "ROBP", "broadcast-options"),
            Sample(new RandomPool(3), "RORP", "random"),
            Sample(new RandomPool(5, resizer, Pool.DefaultSupervisorStrategy, "custom-dispatcher", true), "RORP", "random-options"),
            Sample(new ScatterGatherFirstCompletedPool(3, TimeSpan.FromTicks(12345678)), "ROSGP", "scatter-gather"),
            Sample(new ScatterGatherFirstCompletedPool(5, resizer, TimeSpan.FromTicks(12345678), Pool.DefaultSupervisorStrategy,
                "custom-dispatcher", true), "ROSGP", "scatter-gather-options"),
            Sample(new TailChoppingPool(3, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(17)), "ROTCP", "tail-chopping"),
            Sample(new TailChoppingPool(5, resizer, Pool.DefaultSupervisorStrategy, "custom-dispatcher", TimeSpan.FromSeconds(2),
                TimeSpan.FromMilliseconds(17), true), "ROTCP", "tail-chopping-options"),
            Sample(new ConsistentHashingPool(3), "ROCHP", "consistent-hashing"),
            Sample(new ConsistentHashingPool(5, resizer, Pool.DefaultSupervisorStrategy, "custom-dispatcher", true), "ROCHP", "consistent-hashing-options"),
            Sample(new RemoteRouterConfig(new RoundRobinPool(5), [node,
                new Address("akka", "second-system", "::1", null)]), "RORRC", "remote-router"),
            Sample(new Status.Failure(null!), "STF", "failure-null"),
            Sample(new Status.Failure(null!, "state"), "STF", "failure-null-cause-state"),
            Sample(new Status.Success(null!), "STS", "success-null"),
            Sample(new Status.Success("state"), "STS", "success-string"),
            Sample(new Status.Success(new byte[] { 0, 1, 127, 255 }), "STS", "success-bytes")
        ];
    }

    private static V2PortCase Sample(object message, string manifest, string name)
        => new(message, manifest, name) { AssertEquivalent = AssertMessage };

    internal static void AssertMessage(object expected, object actual)
    {
        Assert.Equal(expected.GetType(), actual.GetType());
        switch (expected)
        {
            case Identify v:
                AssertPayload(v.MessageId, ((Identify)actual).MessageId);
                break;
            case ActorIdentity v:
                AssertPayload(v.MessageId, ((ActorIdentity)actual).MessageId);
                Assert.Equal(v.Subject, ((ActorIdentity)actual).Subject);
                break;
            case IActorRef v:
                Assert.Equal(v, actual);
                break;
            case RemoteWatcher.HeartbeatRsp v:
                Assert.Equal(v.AddressUid, ((RemoteWatcher.HeartbeatRsp)actual).AddressUid);
                break;
            case RemoteScope v:
                Assert.Equal(v.Address, ((RemoteScope)actual).Address);
                break;
            case Config v:
                Assert.Equal(v.IsEmpty, ((Config)actual).IsEmpty);
                if (!v.IsEmpty) Assert.Equal(v.Root.ToString(), ((Config)actual).Root.ToString());
                break;
            case DefaultResizer v:
                AssertResizer(v, (Resizer)actual);
                break;
            case RemoteRouterConfig v:
                AssertPool(v, (Pool)actual);
                var router = (RemoteRouterConfig)actual;
                AssertPool(v.Local, router.Local);
                Assert.Equal(v.Nodes, router.Nodes);
                break;
            case Pool v:
                AssertPool(v, (Pool)actual);
                if (v is FromConfig)
                    Assert.Equal(ReferenceEquals(v, FromConfig.Instance), ReferenceEquals(actual, FromConfig.Instance));
                break;
            case Status.Failure v:
                AssertException(v.Cause, ((Status.Failure)actual).Cause);
                AssertPayload(v.State, ((Status.Failure)actual).State);
                break;
            case Status.Success v:
                AssertPayload(v.Status, ((Status.Success)actual).Status);
                break;
            case PoisonPill or Kill or IntentionalRestart or RemoteWatcher.Heartbeat:
                Assert.Same(expected, actual);
                break;
            default:
                throw new ArgumentException($"Missing assertion family [{expected.GetType()}].");
        }
    }

    private static void AssertPool(Pool expected, Pool actual)
    {
        Assert.Equal(expected.GetType(), actual.GetType());
        Assert.Equal(expected.NrOfInstances, actual.NrOfInstances);
        Assert.Equal(expected.RouterDispatcher, actual.RouterDispatcher);
        Assert.Equal(expected.UsePoolDispatcher, actual.UsePoolDispatcher);
        Assert.Same(Pool.DefaultSupervisorStrategy, actual.SupervisorStrategy);
        AssertResizer(expected.Resizer, actual.Resizer);
        if (expected is ScatterGatherFirstCompletedPool scatter)
            Assert.Equal(scatter.Within, ((ScatterGatherFirstCompletedPool)actual).Within);
        if (expected is TailChoppingPool tail)
        {
            Assert.Equal(tail.Within, ((TailChoppingPool)actual).Within);
            Assert.Equal(tail.Interval, ((TailChoppingPool)actual).Interval);
        }
        if (expected is ConsistentHashingPool hashing)
            Assert.Equal(hashing.VirtualNodesFactor, ((ConsistentHashingPool)actual).VirtualNodesFactor);
    }

    private static void AssertResizer(Resizer? expected, Resizer? actual)
    {
        if (expected is null) { Assert.Null(actual); return; }
        var e = Assert.IsType<DefaultResizer>(expected);
        var a = Assert.IsType<DefaultResizer>(actual);
        Assert.Equal((e.LowerBound, e.UpperBound, e.PressureThreshold, e.RampupRate, e.BackoffThreshold, e.BackoffRate, e.MessagesPerResize),
            (a.LowerBound, a.UpperBound, a.PressureThreshold, a.RampupRate, a.BackoffThreshold, a.BackoffRate, a.MessagesPerResize));
    }

    private static void AssertPayload(object? expected, object? actual)
    {
        if (expected is byte[] bytes) Assert.Equal(bytes, Assert.IsType<byte[]>(actual));
        else Assert.Equal(expected, actual);
    }

    [Fact(DisplayName = "Should_CarryLocalScopeOnlyWithTheLegacyId_When_NothingBindsIt")]
    public void Should_CarryLocalScopeOnlyWithTheLegacyId_When_NothingBindsIt()
    {
        var legacy = CreateLegacy((ExtendedActorSystem)Sys);
        Assert.Same(LocalScope.Instance,
            Sys.Serialization.Deserialize(legacy.ToBinary(LocalScope.Instance), legacy.Identifier, "LS"));
        Assert.Throws<ArgumentException>(() => CreateV2((ExtendedActorSystem)Sys).Manifest(LocalScope.Instance));
    }

    private static V2PortCase[] RichFailures(ExtendedActorSystem system)
    {
        var actor = system.Provider.ResolveActorRef(
            $"{RARP.For(system).Provider.DefaultAddress.Protocol}://fixture@127.0.0.1:2552/user/child#123");
        var simple = new ApplicationException("application", new InvalidOperationException("inner"))
        {
            Source = "fixture-source", HelpLink = "https://example.com/help"
        };
        simple.Data["state"] = 42;
        var rich = new ActorInitializationException(actor, "initialization", new TimeoutException("inner"))
        {
            Source = "fixture-source", HelpLink = "https://example.com/initialization"
        };
        rich.Data["rich"] = "retained";
        return
        [
            Sample(new Status.Failure(simple, "state"), "STF", "failure-original-state"),
            Sample(new Status.Failure(rich, new byte[] { 0, 1, 127, 255 }), "STF", "failure-rich-actor")
        ];
    }

    private static void AssertException(Exception? expected, Exception? actual)
    {
        if (expected is null)
        {
            Assert.Null(actual);
            return;
        }

        Assert.NotNull(actual);
        if (expected is ActorInitializationException)
            Assert.IsType<ActorInitializationException>(actual);
        else
            Assert.StartsWith(expected.GetType().FullName + ",", Assert.IsType<RemoteException>(actual).OriginalTypeName);
        Assert.Equal(expected.Message, actual.Message);
        Assert.Equal(expected.StackTrace, actual.StackTrace);
        Assert.Equal(expected.Source, actual.Source);
        AssertException(expected.InnerException, actual.InnerException);
    }

    private object[] UnsupportedMessages(object unknown, Resizer resizer)
    {
        var node = new Address("akka.tcp", "fixture", "127.0.0.1", 2552);
        return
        [
            new Identify(unknown), new ActorIdentity(unknown, TestActor), new Status.Success(unknown),
            new Status.Failure(new InvalidOperationException("known"), unknown),
            FromConfig.Instance.WithResizer(resizer),
            new RoundRobinPool(3, resizer), new BroadcastPool(3, resizer, Pool.DefaultSupervisorStrategy, Dispatchers.DefaultDispatcherId),
            new RandomPool(3, resizer, Pool.DefaultSupervisorStrategy, Dispatchers.DefaultDispatcherId),
            new ScatterGatherFirstCompletedPool(3, resizer, TimeSpan.FromSeconds(1), Pool.DefaultSupervisorStrategy, Dispatchers.DefaultDispatcherId),
            new TailChoppingPool(3, resizer, Pool.DefaultSupervisorStrategy, Dispatchers.DefaultDispatcherId, TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(10)),
            new ConsistentHashingPool(3, resizer, Pool.DefaultSupervisorStrategy, Dispatchers.DefaultDispatcherId),
            new RemoteRouterConfig(new RoundRobinPool(3, resizer), [node])
        ];
    }

    [Fact(DisplayName = "Should_RejectTheMessage_When_AnyEnvelopeFamilyHasUnsupportedState")]
    public async Task Should_RejectTheMessage_When_AnyEnvelopeFamilyHasUnsupportedState()
    {
        var messages = UnsupportedMessages(new UnsupportedPayload(), new UnsupportedResizer());
        var hadSwitch = AppContext.TryGetSwitch("Akka.DynamicTypeLoading", out var previous);
        AppContext.SetSwitch("Akka.DynamicTypeLoading", false);
        try
        {
            // The feature is a startup switch. A fresh registry excludes JSON, like native
            // execution; an already-created JIT system retains its explicitly cached serializers.
            var fresh = ActorSystem.Create("misc-unsupported-state");
            try
            {
                var serializer = CreateV2((ExtendedActorSystem)fresh);
                Assert.Equal(12, messages.Length);
                foreach (var message in messages)
                {
                    var output = new ArrayBufferWriter<byte>();
                    Assert.Throws<System.Runtime.Serialization.SerializationException>(() => serializer.Serialize(message, output));
                }
            }
            finally
            {
                await fresh.Terminate();
            }
        }
        finally
        {
            AppContext.SetSwitch("Akka.DynamicTypeLoading", !hadSwitch || previous);
        }
    }

    private static ConsistentHashingPool CreateVirtualNodeCountPool()
        => new(3, null!, Pool.DefaultSupervisorStrategy, Dispatchers.DefaultDispatcherId, virtualNodesFactor: 17);

    [Fact(DisplayName = "Should_CarryTheVirtualNodeCount_When_ConsistentHashingPoolUsesV2")]
    public void Should_CarryTheVirtualNodeCount_When_ConsistentHashingPoolUsesV2()
    {
        var sample = CreateVirtualNodeCountPool();
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var bytes = serializer.ToBinary(sample);
        AssertPool(sample, Assert.IsType<ConsistentHashingPool>(serializer.FromBinary(bytes, "ROCHP")));

        var legacy = CreateLegacy((ExtendedActorSystem)Sys);
        Assert.Equal(0, Assert.IsType<ConsistentHashingPool>(legacy.FromBinary(legacy.ToBinary(sample), "ROCHP")).VirtualNodesFactor);
    }

    [Theory(DisplayName = "Should_RejectUnknownManifest_When_ReadingTheGeneratedFormat")]
    [InlineData("")]
    [InlineData("unknown")]
    [InlineData("ID2")]
    public void Should_RejectUnknownManifest_When_ReadingTheGeneratedFormat(string manifest)
    {
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        Assert.Throws<System.Runtime.Serialization.SerializationException>(() => serializer.FromBinary(serializer.ToBinary(new Identify("hello")), manifest));
    }

    private sealed class UnsupportedPayload;
    private sealed class UnsupportedResizer : Resizer
    {
        public override bool IsTimeForResize(long messageCounter) => false;
        public override int Resize(IEnumerable<Routee> currentRoutees) => 0;
    }

    [Fact(DisplayName = "Should_PreserveActorReferenceSentinels_When_TransportInformationIsSet")]
    public void Should_PreserveActorReferenceSentinels_When_TransportInformationIsSet()
    {
        var system = (ExtendedActorSystem)Sys;
        var legacy = CreateLegacy(system);
        var modern = CreateV2(system);
        foreach (var subject in new IActorRef?[] { null, ActorRefs.Nobody, Sys.DeadLetters, TestActor })
        {
            // Remoting sets the transport information around every write, which gives a plain path the sender's address.
            var bytes = AkkaSerialization.WithTransport(system, () => modern.ToBinary(new ActorIdentity("sentinel", subject!)));
            var identity = Assert.IsType<ActorIdentity>(Sys.Serialization.Deserialize(bytes, modern.Identifier, "AID"));
            Assert.Equal(subject, identity.Subject);
        }
        foreach (var actor in new[] { ActorRefs.Nobody, Sys.DeadLetters, TestActor })
        {
            foreach (var serializer in new Serializer[] { legacy, modern })
            {
                var bytes = AkkaSerialization.WithTransport(system, () => serializer.ToBinary(actor));
                Assert.Equal(actor, Sys.Serialization.Deserialize(bytes, serializer.Identifier, "AR"));
            }
        }
    }

    private sealed class CustomResizer() : DefaultResizer(1, 5);
    private sealed class CustomFromConfig : FromConfig;
    private sealed class CustomRemoteScope() : RemoteScope(new Address("akka.tcp", "fixture", "127.0.0.1", 2552));

    [Theory(DisplayName = "Should_RejectTheMessage_When_ASubclassHasNoSerializerOfItsOwn")]
    [InlineData(typeof(CustomResizer), typeof(DefaultResizer))]
    [InlineData(typeof(CustomFromConfig), typeof(FromConfig))]
    [InlineData(typeof(CustomRemoteScope), typeof(RemoteScope))]
    public void Should_RejectTheMessage_When_ASubclassHasNoSerializerOfItsOwn(Type subclass, Type written)
    {
        var message = Activator.CreateInstance(subclass)!;
        var output = new ArrayBufferWriter<byte>();
        var error = Assert.Throws<System.Runtime.Serialization.SerializationException>(
            () => CreateV2((ExtendedActorSystem)Sys).Serialize(message, output));
        Assert.StartsWith($"Runtime type [{subclass}] cannot be written as [{written}].", error.Message);
        Assert.Equal(0, output.WrittenCount);
    }

    private static FromConfig CreateEmptyDispatcherConfig() => new(null!, Pool.DefaultSupervisorStrategy, "");

    [Theory(DisplayName = "Should_ReturnTheLegacySingleton_When_FreshFromConfigHasAnEmptyDispatcher")]
    [InlineData(false)]
    [InlineData(true)]
    public void Should_ReturnTheLegacySingleton_When_FreshFromConfigHasAnEmptyDispatcher(bool native)
    {
        var input = CreateEmptyDispatcherConfig();
        Assert.NotSame(FromConfig.Instance, input);
        Assert.Empty(CreateLegacy((ExtendedActorSystem)Sys).ToBinary(input));
        var serializer = native ? (Serializer)CreateV2((ExtendedActorSystem)Sys) : CreateLegacy((ExtendedActorSystem)Sys);
        var bytes = serializer.ToBinary(input);
        var actual = Sys.Serialization.Deserialize(bytes, serializer.Identifier, "FC");
        Assert.Same(FromConfig.Instance, actual);
        AssertPool(FromConfig.Instance, Assert.IsType<FromConfig>(actual));
    }
}

// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Dispatch.SysMsg;
using Akka.Remote.Serialization;
using Akka.Serialization;
using Akka.TestKit;
using Akka.Util;
using MessagePack;
using SerializerFoundation;
using Xunit;

namespace Akka.Remote.Tests.Serialization;

[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class SystemMessageMessagePackSerializerSpec : V2PortSpec
{
    internal static readonly Config PortConfig = ConfigurationFactory.ParseString("""
        akka.actor.provider = remote
        akka.remote.dot-netty.tcp.port = 0
        """);

    private readonly V2PortCase[] _cases;

    public SystemMessageMessagePackSerializerSpec(ITestOutputHelper output) : base(output, PortConfig)
    {
        _cases = CreateCases((ExtendedActorSystem)Sys);
    }

    protected override Serializer CreateLegacy(ExtendedActorSystem system) => new SystemMessageSerializer(system);
    protected override SerializerV2 CreateV2(ExtendedActorSystem system) => new SystemMessageMessagePackSerializer(system);

    [Theory(DisplayName = "Should_CreateIndependentControls_When_TheSameBytesAreReadTwice")]
    [InlineData(false)]
    [InlineData(true)]
    public void Should_CreateIndependentControls_When_TheSameBytesAreReadTwice(bool terminate)
    {
        // Arrange
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        SystemMessage message = terminate ? new Terminate() : new Suspend();
        var manifest = serializer.Manifest(message);
        var bytes = serializer.ToBinary(message);

        // Act
        var first = serializer.FromBinary(bytes, manifest);
        var second = serializer.FromBinary(bytes, manifest);

        // Assert: system messages carry mutable mailbox links and cannot be shared.
        Assert.NotSame(first, second);
    }

    protected override IReadOnlyList<V2PortCase> Cases => _cases;
    protected override bool UseCompactGoldenSnapshots => true;

    [Fact(DisplayName = "Should_ReadEveryManifest_When_ThePayloadAndUtf8ManifestAreSegmented")]
    public void Should_ReadEveryManifest_When_ThePayloadAndUtf8ManifestAreSegmented()
    {
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        foreach (var sample in _cases)
        {
            var payload = Split(serializer.ToBinary(sample.Message));
            var manifest = Split(Encoding.UTF8.GetBytes(sample.V2Manifest!));
            AssertMessage(sample.Message, serializer.Deserialize(payload, manifest));
            AssertMessage(sample.Message, Sys.Serialization.Deserialize(payload, 62, manifest));
        }
    }

    internal static V2PortCase[] CreateCases(ExtendedActorSystem system)
    {
        var child = (IInternalActorRef)system.Provider.ResolveActorRef("akka.tcp://fixture@127.0.0.1:2552/user/child#123");
        var watcher = (IInternalActorRef)system.Provider.ResolveActorRef("akka.tcp://fixture@127.0.0.1:2552/user/watcher#456");
        return
        [
            Sample(new Create(), "create-null"),
            Sample(new Create(new ActorInitializationException(child, "initialization")), "create-failed"),
            Sample(new Recreate(null!), "recreate-null"),
            Sample(new Recreate(new InvalidOperationException("restart", new TimeoutException("inner"))), "recreate"),
            Sample(new Suspend(), "suspend"),
            Sample(new Resume(null!), "resume-null"),
            Sample(new Resume(new InvalidOperationException("resume")), "resume"),
            Sample(new Terminate(), "terminate"),
            Sample(new Supervise(child, false), "supervise-sync"),
            Sample(new Supervise(child, true), "supervise-async"),
            Sample(new Watch(child, watcher), "watch"),
            Sample(new Unwatch(child, watcher), "unwatch"),
            Sample(new Failed(child, new InvalidOperationException("failed"), long.MinValue), "failed-negative-uid"),
            Sample(new Failed(child, null!, long.MaxValue), "failed-null-positive-uid"),
            Sample(new DeathWatchNotification(child, false, false), "deathwatch-ff"),
            Sample(new DeathWatchNotification(child, false, true), "deathwatch-ft"),
            Sample(new DeathWatchNotification(child, true, false), "deathwatch-tf"),
            Sample(new DeathWatchNotification(child, true, true), "deathwatch-tt")
        ];
    }

    private static V2PortCase Sample(SystemMessage message, string name) => new(message,
        $"Akka.Dispatch.SysMsg.{message.GetType().Name}, Akka", name)
    {
        V2Manifest = message switch
        {
            Create => "a",
            Recreate => "b",
            Suspend => "c",
            Resume => "d",
            Terminate => "e",
            Supervise => "f",
            Akka.Dispatch.SysMsg.Watch => "g",
            Akka.Dispatch.SysMsg.Unwatch => "h",
            Failed => "i",
            DeathWatchNotification => "j",
            _ => throw new ArgumentException($"Unknown sample type {message.GetType()}.")
        },
        AssertEquivalent = AssertMessage
    };

    private static void AssertMessage(object expected, object actual)
    {
        Assert.Equal(expected.GetType(), actual.GetType());
        switch (expected)
        {
            case Create value:
                AssertException(value.Failure, ((Create)actual).Failure);
                break;
            case Recreate value:
                AssertException(value.Cause, ((Recreate)actual).Cause);
                break;
            case Resume value:
                AssertException(value.CausedByFailure, ((Resume)actual).CausedByFailure);
                break;
            case Supervise value:
                var supervise = (Supervise)actual;
                Assert.Equal(value.Child, supervise.Child);
                Assert.Equal(value.Async, supervise.Async);
                break;
            case Watch value:
                var watch = (Watch)actual;
                Assert.Equal(value.Watchee, watch.Watchee);
                Assert.Equal(value.Watcher, watch.Watcher);
                break;
            case Unwatch value:
                var unwatch = (Unwatch)actual;
                Assert.Equal(value.Watchee, unwatch.Watchee);
                Assert.Equal(value.Watcher, unwatch.Watcher);
                break;
            case Failed value:
                var failed = (Failed)actual;
                Assert.Equal(value.Child, failed.Child);
                Assert.Equal(value.Uid, failed.Uid);
                AssertException(value.Cause, failed.Cause);
                break;
            case DeathWatchNotification value:
                var notification = (DeathWatchNotification)actual;
                Assert.Equal(value.Actor, notification.Actor);
                Assert.Equal(value.ExistenceConfirmed, notification.ExistenceConfirmed);
                Assert.Equal(value.AddressTerminated, notification.AddressTerminated);
                break;
            case Suspend or Terminate:
                break;
            default:
                throw new ArgumentException($"Unknown assertion type {expected.GetType()}.");
        }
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
            Assert.Null(Assert.IsType<ActorInitializationException>(actual).Actor);
        else
            Assert.Equal(expected.GetType().TypeQualifiedName(), Assert.IsType<RemoteException>(actual).OriginalTypeName);

        Assert.Equal(expected.Message, actual.Message);
        Assert.Equal(expected.Source, actual.Source);
        AssertException(expected.InnerException, actual.InnerException);
    }

    [Fact(DisplayName = "Should_ExchangeBothFormats_When_GlobalSwitchAndExplicitLegacyPinDiffer")]
    public async Task Should_ExchangeBothFormats_When_GlobalSwitchAndExplicitLegacyPinDiffer()
    {
        var enabled = ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on").WithFallback(PortConfig);
        var pinned = MixedBindingPair.BindTo("akka-system-msg", typeof(SystemMessage)).WithFallback(enabled);
        await using var pair = MixedBindingPair.Create("system-messages-mixed", enabled, pinned);

        pair.AssertRoundTripsBothWays(Cases, 62, 22);
    }

    [Fact(DisplayName = "Should_PreserveRemoteExceptionDetails_When_AnUnknownTypeIsForwarded")]
    public void Should_PreserveRemoteExceptionDetails_When_AnUnknownTypeIsForwarded()
    {
        var cause = new RemoteException("Remote.UnknownException, Application", "outer", new TimeoutException("inner"))
        {
            Source = "test source",
            HelpLink = "test link"
        };
        cause.Data["custom"] = "ignored";
        ExceptionDispatchInfo.SetRemoteStackTrace(cause, "   at Remote.Frame()");
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var message = new Recreate(cause);

        var restored = (Recreate)serializer.FromBinary(serializer.ToBinary(message), serializer.Manifest(message));

        var actual = Assert.IsType<RemoteException>(restored.Cause);
        Assert.Equal(cause.OriginalTypeName, actual.OriginalTypeName);
        Assert.Equal(cause.Message, actual.Message);
        Assert.Equal(cause.Source, actual.Source);
        Assert.Contains("Remote.Frame()", actual.StackTrace);
        Assert.Null(actual.HelpLink);
        Assert.Empty(actual.Data);

        var inner = Assert.IsType<RemoteException>(actual.InnerException);
        Assert.StartsWith("System.TimeoutException,", inner.OriginalTypeName, StringComparison.Ordinal);
        Assert.Equal("inner", inner.Message);
    }

    [Fact(DisplayName = "Should_TruncateDeepExceptionChainsOnWrite_And_RejectThemOnRead")]
    public void Should_TruncateDeepExceptionChainsOnWrite_And_RejectThemOnRead()
    {
        const int maxDepth = 100;
        Exception cause = new Exception("level 0");
        for (var index = 1; index <= maxDepth; index++)
            cause = new Exception($"level {index}", cause);
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var message = new Recreate(cause);
        var manifest = serializer.Manifest(message);

        // the write keeps the outermost 100 exceptions and drops the rest
        var restored = (Recreate)serializer.FromBinary(serializer.ToBinary(message), manifest);

        var messages = new List<string>();
        for (var current = restored.Cause; current is not null; current = current.InnerException)
            messages.Add(current.Message);
        Assert.Equal(Enumerable.Range(1, maxDepth).Reverse().Select(index => $"level {index}"), messages);

        // a peer that sends 101 levels anyway is rejected
        var output = new ArrayBufferWriter<byte>();
        var writer = new BufferWriterWriteBuffer(output);
        writer.WriteMapHeader(1);
        writer.WriteInt32(1);
        for (var index = 0; index <= maxDepth; index++)
        {
            writer.WriteArrayHeader(5);
            writer.WriteString("Unknown, Remote");
            writer.WriteNil();
            writer.WriteNil();
            writer.WriteNil();
        }
        writer.WriteNil();
        writer.Flush();

        Assert.Throws<SerializationException>(() => serializer.FromBinary(output.WrittenSpan.ToArray(), manifest));
    }

    [Fact(DisplayName = "Should_RejectDerivedWatchBeforeCallerOutput_When_ItHasNoProtocolManifest")]
    public void Should_RejectDerivedWatchBeforeCallerOutput_When_ItHasNoProtocolManifest()
    {
        var message = new DerivedWatch((IInternalActorRef)TestActor, (IInternalActorRef)TestActor);
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var output = new ArrayBufferWriter<byte>();
        Assert.Throws<ArgumentException>(() => serializer.Manifest(message));
        Assert.Throws<ArgumentException>(() => serializer.Serialize(message, output));
        Assert.Equal(0, output.WrittenCount);
    }

    [Fact(DisplayName = "Should_MatchLegacyActorReferenceSentinels_When_ReadingEachMessageFamily")]
    public void Should_MatchLegacyActorReferenceSentinels_When_ReadingEachMessageFamily()
    {
        var legacy = CreateLegacy((ExtendedActorSystem)Sys);
        var native = CreateV2((ExtendedActorSystem)Sys);
        IActorRef?[] actors = [null, ActorRefs.Nobody, Sys.DeadLetters];
        foreach (var actor in actors)
        {
            object[] messages =
            [
                new Supervise(actor!, true), new Watch((IInternalActorRef)actor!, (IInternalActorRef)actor!),
                new Unwatch((IInternalActorRef)actor!, (IInternalActorRef)actor!), new Failed(actor!, null!, -1),
                new DeathWatchNotification(actor!, true, false)
            ];
            foreach (var message in messages)
            {
                var manifest = Akka.Serialization.Serialization.ManifestFor(legacy, message);
                var expected = legacy.FromBinary(legacy.ToBinary(message), manifest);
                AssertMessage(expected, native.FromBinary(native.ToBinary(message), native.Manifest(message)));
            }
        }
    }

    private static ReadOnlySequence<byte> Split(byte[] bytes)
    {
        var left = new Segment(bytes.AsMemory(0, bytes.Length / 2));
        var right = left.Append(bytes.AsMemory(bytes.Length / 2));
        return new ReadOnlySequence<byte>(left, 0, right, right.Memory.Length);
    }

    private sealed class Segment : ReadOnlySequenceSegment<byte>
    {
        public Segment(ReadOnlyMemory<byte> memory) => Memory = memory;

        public Segment Append(ReadOnlyMemory<byte> memory)
        {
            var next = new Segment(memory) { RunningIndex = RunningIndex + Memory.Length };
            Next = next;
            return next;
        }
    }

    private sealed class DerivedWatch(IInternalActorRef watchee, IInternalActorRef watcher) : Watch(watchee, watcher);
}

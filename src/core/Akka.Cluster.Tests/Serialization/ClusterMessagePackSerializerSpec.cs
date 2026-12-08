// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Routing;
using Akka.Cluster.Serialization;
using Akka.Configuration;
using Akka.Routing;
using Akka.Serialization;
using Akka.Serialization.V2;
using Akka.TestKit;
using Akka.Util;
using FluentAssertions;
using Xunit;

namespace Akka.Cluster.Tests.Serialization;

[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class ClusterMessagePackSerializerSpec : ClusterV2PortSpec
{
    public ClusterMessagePackSerializerSpec(ITestOutputHelper output) : base(output, false)
    {
    }

    protected override IReadOnlyList<V2PortCase> Cases { get; } = ClusterWireCases.Create()
        .Select(item => new V2PortCase(item.Message, item.Manifest, item.Name)
        {
            AssertEquivalent = item.Message is GossipEnvelope or InternalClusterAction.Welcome ? AssertGossipMessage : null
        }).ToArray();

    [Fact(DisplayName = "Should_WriteRolesInOrdinalOrder_When_JoinHasManyRoles")]
    public void Should_WriteRolesInOrdinalOrder_When_JoinHasManyRoles()
    {
        // Arrange
        var roles = new[] { "zeta", "alpha", "Mu", "kappa", "beta", "omega", "delta", "Eta", "gamma", "theta" };
        var join = new InternalClusterAction.Join(ClusterWireCases.First, roles.ToImmutableHashSet(), AppVersion.Create("1.2.3"));
        var serializer = CreateV2((ExtendedActorSystem)Sys);

        // Act
        var bytes = serializer.ToBinary(join);

        // Assert: decode the wire order itself. The join map is 1 node, 2 roles, 3 app version.
        var reader = new MessagePack.MessagePackReader(bytes);
        reader.ReadMapHeader().Should().Be(3);
        reader.ReadInt32().Should().Be(1);
        reader.Skip();
        reader.ReadInt32().Should().Be(2);
        var written = new List<string>();
        for (var remaining = reader.ReadArrayHeader(); remaining > 0; remaining--)
            written.Add(reader.ReadString()!);
        written.Should().Equal(roles.OrderBy(role => role, StringComparer.Ordinal));
    }

    [Theory(DisplayName = "Should_ThrowSerializationException_When_NilRoleOrRouterPoolBytesAreInvalid")]
    [InlineData("join-nil-role")]
    [InlineData("pool-garbage")]
    public void Should_ThrowSerializationException_When_NilRoleOrRouterPoolBytesAreInvalid(string kind)
    {
        // Arrange
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var manifest = kind == "pool-garbage" ? ClusterMessageSerializer.ClusterRouterPoolManifest : ClusterMessageSerializer.JoinManifest;
        var bytes = kind switch
        {
            "pool-garbage" => Pack((ref MessagePack.MessagePackWriter w) => w.Write(new byte[] { 0xff, 0xff, 0xff, 0xff })),
            _ => Pack((ref MessagePack.MessagePackWriter w) =>
            {
                w.WriteMapHeader(3);
                w.Write(1);
                w.WriteMapHeader(2);
                w.Write(1);
                w.WriteArrayHeader(4);
                w.Write("akka"); w.Write("cluster"); w.Write("h"); w.Write(1);
                w.Write(2);
                w.Write(1L);
                w.Write(2);
                w.WriteArrayHeader(1);
                w.WriteNil();
                w.Write(3);
                w.Write("1.0.0");
            })
        };
        // Act and assert
        var error = Record.Exception(() => serializer.FromBinary(bytes, manifest));
        error.Should().BeOfType<SerializationException>();
    }

    [Theory(DisplayName = "Should_ThrowSerializationException_When_JoinAppVersionIsInvalid")]
    [InlineData("1.2.3.4")] // AppVersion.Create: ArgumentOutOfRangeException (too many segments)
    [InlineData("1.x.3")] // FormatException
    [InlineData("99999999999.0.0")] // OverflowException
    public void Should_ThrowSerializationException_When_JoinAppVersionIsInvalid(string appVersion)
    {
        // Arrange: a join whose only fault is its app version text
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var bytes = Pack((ref MessagePack.MessagePackWriter w) =>
        {
            w.WriteMapHeader(3);
            w.Write(1);
            w.WriteMapHeader(2);
            w.Write(1);
            w.WriteArrayHeader(4);
            w.Write("akka"); w.Write("cluster"); w.Write("h"); w.Write(1);
            w.Write(2);
            w.Write(1L);
            w.Write(2);
            w.WriteArrayHeader(0);
            w.Write(3);
            w.Write(appVersion);
        });

        // Act
        var error = Record.Exception(() => serializer.FromBinary(bytes, ClusterMessageSerializer.JoinManifest));

        // Assert
        error.Should().BeOfType<SerializationException>().Which.Message.Should().Contain("Invalid app version");
    }

    private delegate void WriteBody(ref MessagePack.MessagePackWriter writer);

    private static byte[] Pack(WriteBody body)
    {
        var buffer = new System.Buffers.ArrayBufferWriter<byte>();
        var writer = new MessagePack.MessagePackWriter(buffer);
        body(ref writer);
        writer.Flush();
        return buffer.WrittenSpan.ToArray();
    }

    [Fact(DisplayName = "Should_PreserveUnknownStatuses_When_TheLegacyReaderWouldAcceptThem")]
    public void Should_PreserveUnknownStatuses_When_TheLegacyReaderWouldAcceptThem()
    {
        var gossip = ClusterWireCases.CreateGossip();
        var members = gossip.Members.Select(member => Member.Create(member.UniqueAddress, member.UpNumber, (MemberStatus)999, member.Roles, member.AppVersion));
        var unknown = new Gossip(members.ToImmutableSortedSet(Member.Ordering), gossip.Overview, gossip.Version, gossip.Tombstones);
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        var restored = (InternalClusterAction.Welcome)serializer.FromBinary(serializer.ToBinary(new InternalClusterAction.Welcome(ClusterWireCases.First, unknown)), ClusterMessageSerializer.WelcomeManifest);
        AssertGossip(unknown, restored.Gossip);
    }

    [Fact(DisplayName = "Should_ReadBothFormats_When_GlobalToggleAndUserPinsDiffer")]
    public async Task Should_ReadBothFormats_When_GlobalToggleAndUserPinsDiffer()
    {
        var enabled = ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on").WithFallback(Settings(false));
        foreach (var legacyConfig in new[] { Settings(false),
                     MixedBindingPair.BindTo("akka-cluster", typeof(IClusterMessage), typeof(ClusterRouterPool)).WithFallback(enabled) })
        {
            await using var pair = MixedBindingPair.CreateWithSameSystemName("cluster-mixed", enabled, legacyConfig);
            InitializeLogger(pair.V2Node);
            InitializeLogger(pair.LegacyNode);
            pair.AssertRoundTripsBothWays(Cases, 45, 5);
        }
    }

    [Fact(DisplayName = "Should_RejectPre1419Manifests_When_V2ReadsHeartbeats")]
    public void Should_RejectPre1419Manifests_When_V2ReadsHeartbeats()
    {
        var serializer = CreateV2((ExtendedActorSystem)Sys);
        foreach (var manifest in new[] { ClusterMessageSerializer.HeartBeatManifestPre1419, ClusterMessageSerializer.HeartBeatRspManifestPre1419 })
            Assert.Throws<SerializationException>(() => serializer.FromBinary([], manifest));
    }

    [Fact(DisplayName = "Should_NormalizeAbsentPorts_When_AnAddressUsesZeroOrNull")]
    public void Should_NormalizeAbsentPorts_When_AnAddressUsesZeroOrNull()
    {
        foreach (var port in new int?[] { 0, null })
        foreach (var serializer in new[] { CreateLegacy((ExtendedActorSystem)Sys), CreateV2((ExtendedActorSystem)Sys) })
        {
            var message = new ClusterUserAction.Leave(new Address("akka", "cluster", "node", port));
            var restored = (ClusterUserAction.Leave)serializer.FromBinary(serializer.ToBinary(message), serializer.Manifest(message));
            restored.Address.Protocol.Should().Be("akka");
            restored.Address.System.Should().Be("cluster");
            restored.Address.Host.Should().Be("node");
            restored.Address.Port.Should().BeNull();
        }
    }

    private static void AssertGossipMessage(object expected, object actual)
    {
        if (expected is GossipEnvelope envelope)
        {
            var restored = (GossipEnvelope)actual;
            restored.From.Should().Be(envelope.From);
            restored.To.Should().Be(envelope.To);
            restored.Deadline.Should().BeNull();
            AssertGossip(envelope.Gossip, restored.Gossip);
        }
        else
        {
            var welcome = (InternalClusterAction.Welcome)expected;
            var restored = (InternalClusterAction.Welcome)actual;
            restored.From.Should().Be(welcome.From);
            AssertGossip(welcome.Gossip, restored.Gossip);
        }
    }

    internal static void AssertGossip(Gossip expected, Gossip actual)
    {
        actual.Members.Count.Should().Be(expected.Members.Count);
        foreach (var member in expected.Members)
        {
            var restored = actual.Members.Single(other => other.UniqueAddress.Equals(member.UniqueAddress));
            restored.UniqueAddress.Uid.Should().Be(member.UniqueAddress.Uid);
            restored.UpNumber.Should().Be(member.UpNumber);
            restored.Status.Should().Be(member.Status);
            restored.Roles.Should().BeEquivalentTo(member.Roles);
            restored.AppVersion.Version.Should().Be(member.AppVersion.Version);
        }
        actual.Overview.Seen.Should().BeEquivalentTo(expected.Overview.Seen);
        actual.Overview.Reachability.Versions.Should().BeEquivalentTo(expected.Overview.Reachability.Versions);
        actual.Overview.Reachability.Records.Select(record => (record.Observer, record.Subject, record.Status, record.Version))
            .Should().BeEquivalentTo(expected.Overview.Reachability.Records.Select(record => (record.Observer, record.Subject, record.Status, record.Version)));
        actual.Version.Versions.Should().Equal(expected.Version.Versions);
        actual.Tombstones.Should().BeEquivalentTo(expected.Tombstones);
    }

}

public abstract class ClusterV2PortSpec : V2PortSpec
{
    protected ClusterV2PortSpec(ITestOutputHelper output, bool legacyHeartbeat,
        [System.Runtime.CompilerServices.CallerFilePath] string sourceFile = "") : base(output, Settings(legacyHeartbeat), sourceFile)
    {
    }
    protected override Serializer CreateLegacy(ExtendedActorSystem system) => new ClusterMessageSerializer(system);
    protected override SerializerV2 CreateV2(ExtendedActorSystem system) => new ClusterMessagePackSerializer(system);
    protected static Config Settings(bool legacyHeartbeat) => ConfigurationFactory.ParseString($$"""
        akka.actor.provider = cluster
        akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
        akka.remote.dot-netty.tcp.port = 0
        akka.cluster.use-legacy-heartbeat-message = {{(legacyHeartbeat ? "on" : "off")}}
        """);
}

//-----------------------------------------------------------------------
// <copyright file="DistributedDataSerializersSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2025 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster;
using Akka.Configuration;
using Akka.DistributedData.Internal;
using Akka.DistributedData.Serialization;
using Akka.Serialization;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.DistributedData.Tests.Serialization
{
    /// <summary>
    /// AppContext switches are process-wide, so a spec that flips <c>Akka.DynamicTypeLoading</c> never runs beside another.
    /// </summary>
    [CollectionDefinition(Name, DisableParallelization = true)]
    public sealed class DynamicTypeLoadingCollection
    {
        public const string Name = "Akka.DynamicTypeLoading";
    }

    /// <summary>
    /// Checks how <see cref="DistributedDataSerializers"/> behaves in a running system. What the table contains is approved in
    /// Akka.API.Tests (<c>SerializerTableSpec</c>). The shared checks live in <see cref="ModuleSerializerSpecs"/>.
    /// </summary>
    [Collection(DynamicTypeLoadingCollection.Name)]
    public class DistributedDataSerializersSpec : AkkaSpec
    {
        public DistributedDataSerializersSpec(ITestOutputHelper output) : base(DistributedData.DefaultConfig(), output)
        {
        }

        private ImmutableHashSet<SerializerDetails> Table => new DistributedDataSerializers().Create((ExtendedActorSystem)Sys);

        [Fact(DisplayName = "Serialization should resolve every DistributedData table entry on a plain system, with dynamic type loading on and off")]
        public async Task Should_resolve_the_table_When_a_plain_system_has_no_DistributedData_rows()
        {
            // core's module map names Akka.DistributedData, and DistributedDataSerializers is what it loads for it
            ModuleSerializerTable.Default.ForAssembly("Akka.DistributedData").Should().NotBeNull();

            await ModuleSerializerSpecs.AssertPlainSystemResolvesTable("ddata-plain", Table, (s, id) => s.GetSerializerById(id));
        }

        [Fact(DisplayName = "DistributedDataSerializers should build without throwing on a system that never loaded its reference.conf")]
        public async Task Should_build_without_throwing_When_its_config_is_absent()
            => await ModuleSerializerSpecs.AssertBuildsWithoutModuleConfig("ddata-no-config", s => new DistributedDataSerializers().Create(s));

        [Fact(DisplayName = "Serialization should resolve reference.conf rows spelled as Akka.Hosting writes them when dynamic type loading is off")]
        public async Task Should_resolve_assembly_qualified_names_When_dynamic_type_loading_is_disabled()
            => await ModuleSerializerSpecs.AssertHostingSpellingResolves("ddata-aqn", Table, Sys);

        /// <remarks>
        /// With the rows present, the config is one an application copied from 1.5; without them, it is the
        /// shipped one. Either way the application's own row beats the module default.
        /// </remarks>
        [Theory(DisplayName = "Serialization should let application.conf override a built-in DistributedData binding when dynamic type loading is off")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Should_honor_an_application_override_When_it_rebinds_a_DistributedData_type(bool withCopiedRows)
        {
            var overrides = ConfigurationFactory.ParseString(
                @"akka.actor.serialization-bindings { ""Akka.DistributedData.IReplicatorMessage, Akka.DistributedData"" = bytes }");

            await ModuleSerializerSpecs.WithSystem("ddata-override", overrides, withCopiedRows ? ModuleSerializerSpecs.RowsOf(Table) : null, system =>
            {
                var serialization = ModuleSerializerSpecs.BuildDefault(system, dynamicTypeLoading: false);

                serialization.FindSerializerForType(typeof(Subscribe)).Should().BeOfType<ByteArraySerializer>();
                serialization.FindSerializerForType(typeof(GSet<string>)).Should().BeOfType<ReplicatedDataSerializer>();
            });
        }

        [Fact(DisplayName = "Serialization should let application.conf replace a built-in DistributedData alias when dynamic type loading is off")]
        public async Task Should_honor_an_alias_override_When_it_replaces_a_DistributedData_alias()
            => await ModuleSerializerSpecs.AssertAliasOverrideWins("ddata-alias-override", "akka-replicated-data",
                typeof(GSet<string>));

        [Fact(DisplayName = "Serialization should build every DistributedData serializer under its usual id, without a warning, when dynamic type loading is off")]
        public async Task Should_keep_the_DistributedData_serializer_ids_When_dynamic_type_loading_is_disabled()
        {
            var serialization = await ModuleSerializerSpecs.AssertBuildsWithoutWarning(Sys, EventFilter);

            serialization.GetSerializerById(11).Should().BeOfType<ReplicatedDataSerializer>();
            serialization.GetSerializerById(12).Should().BeOfType<ReplicatorMessageSerializer>();

            serialization.FindSerializerForType(typeof(GSet<string>)).Should().BeOfType<ReplicatedDataSerializer>();
            serialization.FindSerializerForType(typeof(Subscribe)).Should().BeOfType<ReplicatorMessageSerializer>();
        }

        [Theory(DisplayName = "Should_read_both_DData_formats_when_nodes_use_opposing_bindings")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Should_read_both_DData_formats_When_nodes_use_opposing_bindings(bool pinLegacy)
        {
            var v2 = ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on");
            var legacy = pinLegacy
                ? MixedBindingPair.BindTo("akka-data-replication", typeof(IReplicatorMessage))
                    .WithFallback(MixedBindingPair.BindTo("akka-replicated-data", typeof(IReplicatedDataSerialization)))
                    .WithFallback(v2)
                : ConfigurationFactory.ParseString("akka.actor.serialization-v2 = off");

            await using var pair = MixedBindingPair.CreateWithSameSystemName("ddata-v2-mixed", v2, legacy);
            var provider = ((ExtendedActorSystem)pair.V2Node).Provider;
            var address = new UniqueAddress(new Address(provider.DefaultAddress.Protocol,
                pair.V2Node.Name, "127.0.0.1", 2552), 17);
            var counter = new GCounter(ImmutableDictionary<UniqueAddress, ulong>.Empty.Add(address, 11));

            pair.AssertRoundTripsBothWays(
                [new V2PortCase(counter, "F", "GCounter")], 51, 11);
            pair.AssertRoundTripsBothWays(
                [new V2PortCase(new DataEnvelope(counter), "H", "DataEnvelopeWithGCounter")], 52, 12);
        }

        [Theory(DisplayName = "Should_replicate_quorum_writes_both_ways_when_cluster_nodes_use_opposing_bindings")]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Should_replicate_quorum_writes_both_ways_When_cluster_nodes_use_opposing_bindings(bool artery)
        {
            var common = ConfigurationFactory.ParseString($$"""
                akka.actor.provider = cluster
                akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
                akka.remote.dot-netty.tcp.port = 0
                akka.remote.artery.enabled = {{(artery ? "on" : "off")}}
                akka.remote.artery.canonical.hostname = "127.0.0.1"
                akka.remote.artery.canonical.port = 0
                """).WithFallback(DistributedData.DefaultConfig());
            var v2 = ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on").WithFallback(common);
            var legacy = ConfigurationFactory.ParseString("akka.actor.serialization-v2 = off").WithFallback(common);

            await using var pair = MixedBindingPair.CreateWithSameSystemName("ddata-v2-cluster", v2, legacy);
            var v2Cluster = Cluster.Cluster.Get(pair.V2Node);
            var legacyCluster = Cluster.Cluster.Get(pair.LegacyNode);
            var v2Replicator = DistributedData.Get(pair.V2Node).Replicator;
            var legacyReplicator = DistributedData.Get(pair.LegacyNode).Replicator;

            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            await v2Cluster.JoinAsync(v2Cluster.SelfAddress, deadline.Token);
            await legacyCluster.JoinAsync(v2Cluster.SelfAddress, deadline.Token);
            await AwaitAssertAsync(() =>
            {
                v2Cluster.State.Members.Count(member => member.Status == MemberStatus.Up).Should().Be(2);
                legacyCluster.State.Members.Count(member => member.Status == MemberStatus.Up).Should().Be(2);
            }, TimeSpan.FromSeconds(10));

            var key = new GCounterKey("mixed-wire-counter");
            var writeAll = new WriteAll(TimeSpan.FromSeconds(6));

            await v2Replicator.Ask<UpdateSuccess>(
                Dsl.Update(key, GCounter.Empty, writeAll, counter => counter.Increment(v2Cluster, 3)), deadline.Token);
            var fromV2 = await legacyReplicator.Ask<GetSuccess>(Dsl.Get(key, ReadLocal.Instance), deadline.Token);
            fromV2.Get(key).Value.Should().Be(3UL);

            await legacyReplicator.Ask<UpdateSuccess>(
                Dsl.Update(key, GCounter.Empty, writeAll, counter => counter.Increment(legacyCluster, 5)), deadline.Token);
            var fromLegacy = await v2Replicator.Ask<GetSuccess>(Dsl.Get(key, ReadLocal.Instance), deadline.Token);
            fromLegacy.Get(key).Value.Should().Be(8UL);
        }

        /// <remarks>
        /// Akka.DistributedData is deployed with this test project, so its module default registers on startup -
        /// a plain system resolves both ids without ever starting the Replicator extension or loading
        /// DistributedData's own reference.conf rows.
        /// </remarks>
        [Fact(DisplayName = "Serialization should resolve DistributedData serializers by id on a plain system with no Replicator started")]
        public async Task Should_resolve_DistributedData_serializers_When_a_plain_system_has_no_extension_started()
        {
            var system = ActorSystem.Create("ddata-no-extension");
            InitializeLogger(system);
            try
            {
                var serialization = ((ExtendedActorSystem)system).Serialization;
                serialization.GetSerializerById(11).Should().BeOfType<ReplicatedDataSerializer>();
                serialization.GetSerializerById(12).Should().BeOfType<ReplicatorMessageSerializer>();
                serialization.GetSerializerById(51).Should().BeOfType<ReplicatedDataMessagePackSerializer>();
                serialization.GetSerializerById(52).Should().BeOfType<ReplicatorMessagePackSerializer>();
            }
            finally
            {
                await system.Terminate();
            }
        }
    }
}

//-----------------------------------------------------------------------
// <copyright file="BuiltInCodecScenarios.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2025 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Buffers;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.AOT.Shared;
using Akka.Cluster.Metrics.Serialization;
using Akka.Cluster.Tools.Client;
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.Configuration;
using Akka.Delivery;
using Akka.Event;
using Akka.Remote.Routing;
using Akka.Routing;
using Akka.Serialization;

namespace Akka.Hosting.AOT.App;

internal static class BuiltInCodecScenarios
{
    private sealed record Fixture(string Name, string Manifest, int LegacyId, string LegacyHex, int V2Id, string V2Hex,
        string? V2Manifest = null);

    private static readonly Fixture[] Fixtures =
    [
        // Same records as the representative Leave, Publish, HandOverToMe and SequencedOnNextString port snapshots.
        new("System suspend", "Akka.Dispatch.SysMsg.Suspend, Akka", 22, "", 62, "80", "c"),
        new("Cluster leave", "Akka.Cluster.ClusterUserAction+Leave, Akka.Cluster", 5,
            "0A07636C757374657212056E6F64653118F8132208616B6B612E746370", 45,
            "810194A8616B6B612E746370A7636C7573746572A56E6F646531CD09F8"),
        new("PubSub publish", "E", 9,
            "0A066F72646572731A300A0568656C6C6F10111A2553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C69622001",
            49,
            "8301A66F72646572730383011102D92553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C696203C40568656C6C6F04C3"),
        new("Metrics gossip", "a", 10,
            "0A180A076D65747269637312046E6F646518F8132204616B6B61122B0A180A076D65747269637312046E6F646518F8132204616B6B6112036370751A0A107B1A0612040803102A1801",
            50,
            "830194A4616B6B61A76D657472696373A46E6F6465CD09F802820191A36370750291830194A4616B6B61A76D657472696373A46E6F6465CD09F8027B0491820100022A03C3"),
        new("Cluster Client heartbeat", "C", 15, "", 55, "80"),
        new("Cluster Client contacts", "A", 15,
            "0A3A616B6B612E7463703A2F2F636C69656E742D70726F6F66403132372E302E302E313A323535322F73797374656D2F726563657074696F6E697374",
            55,
            "810191D93A616B6B612E7463703A2F2F636C69656E742D70726F6F66403132372E302E302E313A323535322F73797374656D2F726563657074696F6E697374"),
        new("Cluster Client send", "AA", 15,
            "0A0C2F757365722F776F726B657210011A320A077061796C6F616410111A2553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C6962",
            55,
            "8301AC2F757365722F776F726B65720283011102D92553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C696203C4077061796C6F616403C3"),
        new("Singleton handover", "A", 14, "", 54, "80"),
        new("Reliable Delivery state", "h", 36,
            "080410021A09080212017118BFC407226C0803120171180120C0C4072A320A077061796C6F616410111A2553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C69623001380142270A2553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C69622A270A2553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C6962", 76,
            "8501040202039183010202A17103CE0001E23F049187010302A17103C304CE0001E2400583011102D92553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C696203C4077061796C6F616406C007D92553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C696205D92553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C6962"),
        new("Remote watcher heartbeat", "RWHB", 16, "", 56, "80"),
        new("Remote identify", "ID", 16, "0A2E0A040000008010111A2453797374656D2E496E7433322C2053797374656D2E507269766174652E436F72654C6962", 56, "810183011102D92453797374656D2E496E7433322C2053797374656D2E507269766174652E436F72654C696203C40400000080"),
        new("Remote status failure", "STF", 16, "0AAB010A3353797374656D2E4170706C69636174696F6E457863657074696F6E2C2053797374656D2E507269766174652E436F72654C6962120B6170706C69636174696F6E220E666978747572652D736F757263652A4D0A3853797374656D2E496E76616C69644F7065726174696F6E457863657074696F6E2C2053797374656D2E507269766174652E436F72654C69621205696E6E65722A003A086D73636F726C69623A086D73636F726C696212300A05737461746510111A2553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C6962", 56, "9295D93353797374656D2E4170706C69636174696F6E457863657074696F6E2C2053797374656D2E507269766174652E436F72654C6962AB6170706C69636174696F6EAE666978747572652D736F75726365C095D93853797374656D2E496E76616C69644F7065726174696F6E457863657074696F6E2C2053797374656D2E507269766174652E436F72654C6962A5696E6E6572C0C0C083011102D92553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C696203C4057374617465"),
        new("Stream element", "A", 30,
            "081112300A0568656C6C6F10111A2553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C6962", 70,
            "8201110283011102D92553797374656D2E537472696E672C2053797374656D2E507269766174652E436F72654C696203C40568656C6C6F"),
    ];

    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(10);

    public static async Task RunAsync()
    {
        Require(AppContext.TryGetSwitch("Akka.DynamicTypeLoading", out var enabled) && !enabled,
            "Built-in codec checks require Akka.DynamicTypeLoading=false.");

        await VerifyDaemonDeploymentGuardAsync();
        await VerifyBindingsAsync("default", "", expectedV2: false);
        await VerifyBindingsAsync("v2", "akka.actor.serialization-v2 = on", expectedV2: true);
        await VerifyBindingsAsync("pinned", """
            akka.actor.serialization-v2 = on
            akka.actor.serialization-bindings {
                "Akka.Cluster.Tools.Client.IClusterClientMessage, Akka.Cluster.Tools" = akka-cluster-client
                "Akka.Cluster.Tools.Client.IClusterClientProtocolMessage, Akka.Cluster.Tools" = akka-cluster-client
                "Akka.Cluster.Tools.PublishSubscribe.IDistributedPubSubMessage, Akka.Cluster.Tools" = akka-pubsub
                "Akka.Delivery.Internal.IDeliverySerializable, Akka" = reliable-delivery
                "Akka.Dispatch.SysMsg.SystemMessage, Akka" = akka-system-msg
            }
            """, expectedV2: true, pinLegacy: true);
    }

    private static async Task VerifyBindingsAsync(string name, string config, bool expectedV2, bool pinLegacy = false)
    {
        var watchdog = new LogWatchdogFilter();
        var setup = ActorSystemSetup.Create(BootstrapSetup.Create().WithConfig(ConfigurationFactory.ParseString(config)
                .WithFallback(ConfigurationFactory.ParseString("akka.cluster.client.use-legacy-serialization = off"))),
            new LogFilterSetup([watchdog]), CrdtTypeWitnessScenarios.SerializerSetup);
        var system = ActorSystem.Create("codecs-" + name, setup);
        try
        {
            Require(system.Settings.Config.GetBoolean("akka.actor.serialization-v2") == expectedV2, $"{name}: unexpected V2 switch.");
            ClusterClientSettings.Create(system);
            DeliverySerialization.Register<string>(system);
            foreach (var fixture in Fixtures)
            {
                var expectedId = expectedV2 && !(pinLegacy && fixture.LegacyId is 9 or 15 or 22 or 36) ? fixture.V2Id : fixture.LegacyId;
                VerifyFixture(system, fixture, expectedId);
            }

            VerifyMiscRouter(system, expectedV2 ? 56 : 16);
            SystemMessageScenarios.Verify(system, expectedV2 && !pinLegacy);
            VerifyBareStreamRefGuard(system);
            if (expectedV2)
                CrdtTypeWitnessScenarios.Verify(system);
        }
        finally
        {
            await system.Terminate().WaitAsync(StopTimeout);
        }

        watchdog.ThrowIfAnyProblems(name, "codec checks");
        Console.WriteLine($"[built-in-codecs] {name} OK");
    }

    private static void VerifyFixture(ActorSystem system, Fixture fixture, int expectedWriterId)
    {
        var serialization = system.Serialization;
        var legacyBytes = Convert.FromHexString(fixture.LegacyHex);
        var v2Bytes = Convert.FromHexString(fixture.V2Hex);
        var expectedBytes = expectedWriterId == fixture.V2Id ? v2Bytes : legacyBytes;
        var legacyMessage = serialization.Deserialize(legacyBytes, fixture.LegacyId, fixture.Manifest);
        var v2Manifest = fixture.V2Manifest ?? fixture.Manifest;
        var v2Message = serialization.Deserialize(new ReadOnlySequence<byte>(v2Bytes), fixture.V2Id, v2Manifest);
        var expectedManifest = expectedWriterId == fixture.V2Id ? v2Manifest : fixture.Manifest;

        foreach (var message in new[] { legacyMessage, v2Message })
        {
            if (fixture.LegacyId == 36)
            {
                Require(message is DurableProducerQueue.State<string> state
                        && state.CurrentSeqNr == 4 && state.HighestConfirmedSeqNr == 2
                        && state.Unconfirmed.Count == 1 && state.Unconfirmed[0].Message.Message == "payload",
                    "Reliable Delivery recovered unexpected producer-queue state.");
            }

            var writer = serialization.FindSerializerFor(message);
            Require(writer.Identifier == expectedWriterId && Serialization.Serialization.ManifestFor(writer, message) == expectedManifest,
                $"{fixture.Name}: expected writer {expectedWriterId}/{expectedManifest}, got {writer.Identifier}.");

            if (expectedWriterId == fixture.V2Id)
            {
                if (writer is not SerializerV2 nativeWriter)
                    throw new InvalidOperationException($"{fixture.Name}: V2 binding did not select a native buffer writer.");

                var buffer = new ArrayBufferWriter<byte>();
                var written = nativeWriter.Serialize(message, buffer);
                Require(written == buffer.WrittenCount && buffer.WrittenSpan.SequenceEqual(expectedBytes),
                    $"{fixture.Name}: V2 writer changed the wire bytes.");
            }
            else if (fixture.LegacyId == 16 && fixture.Manifest == "STF")
            {
                // The Protobuf reader retains the portable exception state. Rewriting that
                // state omits CLR-specific metadata from the captured original exception.
                VerifyMiscFailure(serialization.Deserialize(writer.ToBinary(message), expectedWriterId, fixture.Manifest));
            }
            else
            {
                Require(writer.ToBinary(message).AsSpan().SequenceEqual(expectedBytes),
                    $"{fixture.Name}: legacy writer changed the wire bytes.");
            }
        }

        if (fixture.LegacyId == 16 && fixture.Manifest == "STF")
        {
            VerifyMiscFailure(legacyMessage);
            VerifyMiscFailure(v2Message);
        }

        if (fixture.LegacyId == 10)
        {
            foreach (var message in new[] { legacyMessage, v2Message })
            {
                var gossip = (MetricsGossipEnvelope)message;
                var node = gossip.Gossip.Nodes.Single();
                var metric = node.Metrics.Single();
                Require(gossip.Reply && node.Timestamp == 123 && metric.Name == "cpu" && metric.Value.LongValue == 42,
                    $"{fixture.Name}: reconstructed metric changed.");
            }
        }

        if (fixture.LegacyId == 15 && fixture.Manifest == "AA")
        {
            var expected = new ClusterClient.Send("/user/worker", "payload", localAffinity: true);
            Require(expected.Equals(legacyMessage) && expected.Equals(v2Message), $"{fixture.Name}: send fields changed.");
        }

        if (fixture.LegacyId == 9)
        {
            var expected = new Publish("orders", "hello", sendOneMessageToEachGroup: true);
            Require(expected.Equals(legacyMessage) && expected.Equals(v2Message), $"{fixture.Name}: nested payload changed.");
        }
    }

    private static async Task VerifyDaemonDeploymentGuardAsync()
    {
        // A remote deployment rejection emits an error. Keep this expected event outside the
        // watchdog systems, which check for unexpected warnings during bootstrap.
        var system = ActorSystem.Create("daemon-guard", ConfigurationFactory.ParseString("akka.loglevel = OFF"));
        try
        {
            foreach (var (id, manifest, bytes) in new[]
                     {
                         (3, "", Convert.FromHexString("0A6A121140104A02434660FFFFFFFFFFFFFFFFFF011A55416B6B612E52656D6F74652E54657374732E53657269616C697A6174696F6E2E4461656D6F6E4D73674372656174655632537065632B466978747572654163746F722C20416B6B612E52656D6F74652E5465737473121140104A02434660FFFFFFFFFFFFFFFFFF011A0E2F72656D6F74652F66726F7A656E2200")),
                         (43, "a", Convert.FromHexString("84018301D955416B6B612E52656D6F74652E54657374732E53657269616C697A6174696F6E2E4461656D6F6E4D73674372656174655632537065632B466978747572654163746F722C20416B6B612E52656D6F74652E5465737473028701A00283011002A2434603C40003C004C005A006FF07A00390028701A00283011002A2434603C40003C004C005A006FF07A003AE2F72656D6F74652F66726F7A656E04A0"))
                     })
            {
                try
                {
                    system.Serialization.Deserialize(new ReadOnlySequence<byte>(bytes), id, manifest);
                }
                catch (SerializationException ex) when (ex.Message.Contains("Akka.DynamicTypeLoading", StringComparison.Ordinal))
                {
                    continue;
                }

                throw new InvalidOperationException($"Daemon serializer {id} bypassed the dynamic-loading guard.");
            }
        }
        finally
        {
            await system.Terminate().WaitAsync(StopTimeout);
        }

        Console.WriteLine("[built-in-codecs] remote deployment guard OK");
    }

    private static void VerifyMiscFailure(object message)
    {
        Require(message is Status.Failure
            {
                State: "state",
                Cause: Akka.Remote.RemoteException
                {
                    Message: "application", Source: "fixture-source",
                    InnerException: Akka.Remote.RemoteException { Message: "inner" }
                }
            }, "Remote status failure lost its portable exception state.");
    }

    private static void VerifyMiscRouter(ActorSystem system, int expectedId)
    {
        var nodes = new[]
        {
            new Address("akka.tcp", "first", "127.0.0.1", 2552),
            new Address("akka.tcp", "second", "::1")
        };
        var resizer = new DefaultResizer(2, 10, 3, 0.4, 0.2, 0.1, 17);
        var pool = new RoundRobinPool(5, resizer, Pool.DefaultSupervisorStrategy, "custom-dispatcher", true);
        var message = new RemoteRouterConfig(pool, nodes);
        var serialization = system.Serialization;
        var writer = serialization.FindSerializerFor(message);
        Require(writer.Identifier == expectedId, $"Remote router expected writer {expectedId}, got {writer.Identifier}.");

        var decoded = (RemoteRouterConfig)serialization.Deserialize(
            new ReadOnlySequence<byte>(writer.ToBinary(message)), expectedId, "RORRC");
        var surrogate = (RemoteRouterConfig.RemoteRouterConfigSurrogate)decoded.ToSurrogate(system);
        Require(surrogate.Nodes.SequenceEqual(nodes) &&
                surrogate.Local is RoundRobinPool
                {
                    NrOfInstances: 5, RouterDispatcher: "custom-dispatcher", UsePoolDispatcher: true,
                    Resizer: DefaultResizer decodedResizer
                } && decodedResizer.Equals(resizer),
            "Remote router pool, resizer or destination list changed.");
    }

    private static void VerifyBareStreamRefGuard(ActorSystem system)
    {
        // Legacy SourceRef/SinkRef record for System.Int32, with an empty origin. The parser
        // reaches generic type reconstruction before resolving the actor path.
        var bytes = Convert.FromHexString("0A0012260A2453797374656D2E496E7433322C2053797374656D2E507269766174652E436F72654C6962");
        foreach (var manifest in new[] { "E", "F" })
        {
            try
            {
                system.Serialization.Deserialize(bytes, 30, manifest);
            }
            catch (SerializationException ex) when (ex.Message.Contains("Akka.DynamicTypeLoading", StringComparison.Ordinal))
            {
                continue;
            }

            throw new InvalidOperationException($"Bare stream ref {manifest} bypassed the dynamic-loading guard.");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

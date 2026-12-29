//-----------------------------------------------------------------------
// <copyright file="ArteryRemoteMetricsSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Dispatch.SysMsg;
using Akka.Event;
using Akka.Remote.Artery;
using Akka.TestKit;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// <c>akka.remote.log-frame-size-exceeding</c> on the Artery transport, end to end: the sending system logs the
    /// largest size of each message type, whichever outbound stream carries it.
    /// </summary>
    public class ArteryRemoteMetricsSpec : AkkaSpec
    {
        private const string First = "Payload size for";
        private const string NewMaximum = "New maximum payload size for";

        private static readonly Regex Report = new(@"^(?<kind>.+) \[(?<type>.+)\] is \[(?<bytes>\d+)\] bytes$");

        private readonly List<ActorSystem> _systems = new();
        private readonly ActorSystem _receiver;
        private readonly TestProbe _reports;

        public ArteryRemoteMetricsSpec(ITestOutputHelper output) : base(ArteryConfig("10000b"), output)
        {
            _receiver = Start("ArteryRemoteMetricsReceiver", ArteryConfig("off"));
            _receiver.ActorOf(Props.Create(() => new ArteryTestSystems.Echo()), "echo");
            _receiver.ActorOf(Props.Create(() => new ArteryTestSystems.Echo()), "large");
            _reports = ReportsOf(Sys);
        }

        private static Config ArteryConfig(string logFrameSizeExceeding, int outboundLanes = 1) => ConfigurationFactory.ParseString($$"""
            akka.loglevel = INFO
            akka.actor.provider = "Akka.Remote.RemoteActorRefProvider, Akka.Remote"
            akka.remote.log-frame-size-exceeding = {{logFrameSizeExceeding}}
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = 0
            akka.remote.artery.large-message-destinations = ["/user/large"]
            akka.remote.artery.advanced.outbound-lanes = {{outboundLanes}}
            """);

        private ActorSystem Start(string name, Config config)
        {
            var system = ActorSystem.Create(name, config);
            _systems.Add(system);
            return system;
        }

        protected override void AfterTermination()
        {
            foreach (var system in _systems)
                Shutdown(system);
        }

        /// <summary>A probe that receives only what <paramref name="system"/> logs about payload sizes.</summary>
        private TestProbe ReportsOf(ActorSystem system)
        {
            var probe = CreateTestProbe(system);
            probe.IgnoreMessages<Info>(info => info.LogClass != typeof(RemoteMetricsOn));
            system.EventStream.Subscribe(probe, typeof(Info));
            return probe;
        }

        private static async Task<(string Kind, string Type, int Bytes)> NextReportAsync(TestProbe reports)
        {
            var info = await reports.ExpectMsgAsync<Info>(10.Seconds());
            var match = Report.Match(info.Message.ToString()!);
            match.Success.Should().BeTrue($"[{info.Message}] should be a payload size");
            return (match.Groups["kind"].Value, match.Groups["type"].Value, int.Parse(match.Groups["bytes"].Value));
        }

        /// <summary>The next report must be of this kind and type. The frame is a little larger than its payload.</summary>
        private static async Task ExpectReportAsync(TestProbe reports, string kind, Type type, int payloadBytes)
        {
            var report = await NextReportAsync(reports);
            report.Kind.Should().Be(kind);
            report.Type.Should().Be(type.FullName);
            report.Bytes.Should().BeInRange(payloadBytes + 1, payloadBytes + 1000);
        }

        private ActorSelection Select(ActorSystem from, string name) =>
            from.ActorSelection(new RootActorPath(ArteryTestSystems.AddressOf(_receiver)) / "user" / name);

        private Task<IActorRef> ResolveAsync(ActorSystem from, string name) => Select(from, name).ResolveOne(10.Seconds());

        [Fact(DisplayName = "A message type is logged when it first reaches the size limit, and again only when it grows by more than 10%")]
        public async Task Should_LogEachNewMaximumOnce_When_MessagesReachTheLimit()
        {
            var echo = await ResolveAsync(Sys, "echo");

            // One recipient, so these frames are encoded in this order. The string shows that the list ends there.
            foreach (var size in new[] { 100, 20_000, 20_000, 21_000, 30_000, 20_000 })
                echo.Tell(new byte[size], ActorRefs.NoSender);
            echo.Tell(new string('x', 20_000), ActorRefs.NoSender);

            await ExpectReportAsync(_reports, First, typeof(byte[]), 20_000);
            await ExpectReportAsync(_reports, NewMaximum, typeof(byte[]), 30_000);
            await ExpectReportAsync(_reports, First, typeof(string), 20_000);
        }

        [Fact(DisplayName = "A message sent through an actor selection is logged under its own type")]
        public async Task Should_LogTheWrappedType_When_SentThroughASelection()
        {
            Select(Sys, "echo").Tell(new byte[20_000], ActorRefs.NoSender);

            await ExpectReportAsync(_reports, First, typeof(byte[]), 20_000);
        }

        [Fact(DisplayName = "A message on the large-message stream is logged")]
        public async Task Should_LogPayloadSize_When_SentOnTheLargeStream()
        {
            (await ResolveAsync(Sys, "large")).Tell(new byte[20_000], ActorRefs.NoSender);

            await ExpectReportAsync(_reports, First, typeof(byte[]), 20_000);
            var association = ArteryTestSystems.TransportOf(Sys).Registry.AssociationFor(ArteryTestSystems.AddressOf(_receiver));
            await AwaitAssertAsync(() => association.IsLargeOutboundMaterialized.Should().BeTrue());
        }

        [Fact(DisplayName = "A system message on the control stream is logged under its own type, not as the envelope that carries it")]
        public async Task Should_LogTheWrappedType_When_SystemMessageIsSent()
        {
            // Every message is over this limit, so other types are logged first.
            var sender = Start("ArteryRemoteMetricsControl", ArteryConfig("1b"));
            var reports = ReportsOf(sender);
            await CreateTestProbe(sender).WatchAsync(await ResolveAsync(sender, "echo"));

            var types = new List<string>();
            do
                types.Add((await NextReportAsync(reports)).Type);
            while (types[^1] != typeof(Watch).FullName);

            types.Should().NotContain(typeof(SystemMessageEnvelope).FullName);
        }

        [Fact(DisplayName = "Outbound lanes that encode at the same time log a message type once between them")]
        public async Task Should_LogOnce_When_SeveralLanesSendTheSameType()
        {
            const int count = 20;
            var sender = Start("ArteryRemoteMetricsLanes", ArteryConfig("10000b", outboundLanes: 4));
            var reports = ReportsOf(sender);
            var replies = CreateTestProbe(sender);
            var targets = new List<IActorRef>();
            for (var i = 0; i < count; i++)
            {
                _receiver.ActorOf(Props.Create(() => new ArteryTestSystems.Echo()), $"lane-echo-{i}");
                targets.Add(await ResolveAsync(sender, $"lane-echo-{i}"));
            }

            foreach (var target in targets)
                target.Tell(new byte[20_000], replies.Ref);
            (await replies.ReceiveNAsync(count, 10.Seconds()).ToListAsync()).Should().HaveCount(count);
            targets[0].Tell(new string('x', 20_000), ActorRefs.NoSender);

            await ExpectReportAsync(reports, First, typeof(byte[]), 20_000);
            await ExpectReportAsync(reports, First, typeof(string), 20_000);
        }

        [Fact(DisplayName = "Only the system that has the setting on logs payload sizes")]
        public async Task Should_LogNothing_When_SettingIsOff()
        {
            var silent = Start("ArteryRemoteMetricsOff", ArteryConfig("off"));
            var silentReports = ReportsOf(silent);

            foreach (var sender in new[] { silent, Sys })
            {
                var reply = CreateTestProbe(sender);
                (await ResolveAsync(sender, "echo")).Tell(new byte[20_000], reply.Ref);
                await reply.ExpectMsgAsync<byte[]>(10.Seconds());
            }

            // The size is logged while the message is encoded, so before its reply.
            await ExpectReportAsync(_reports, First, typeof(byte[]), 20_000);
            await silentReports.ExpectNoMsgAsync(100.Milliseconds());
        }
    }
}

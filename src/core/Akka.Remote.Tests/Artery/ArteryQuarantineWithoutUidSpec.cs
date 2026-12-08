//-----------------------------------------------------------------------
// <copyright file="ArteryQuarantineWithoutUidSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// <c>Quarantine(address, uid: null)</c> over Artery. RemoteWatcher makes this call when it never got
    /// the uid from a heartbeat reply. The transport quarantines the incarnation it has a completed
    /// handshake with. With no completed handshake there is nothing to quarantine, and the request is
    /// ignored as in Pekko's artery.
    /// </summary>
    public sealed class ArteryQuarantineWithoutUidSpec : AkkaSpec
    {
        private static readonly TimeSpan Timeout = 10.Seconds();

        private static readonly Config ArteryConfig = ConfigurationFactory.ParseString("""
            akka.actor.provider = "Akka.Remote.RemoteActorRefProvider, Akka.Remote"
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = 0
            """);

        public ArteryQuarantineWithoutUidSpec(ITestOutputHelper output) : base(ArteryConfig, output)
        {
        }

        private sealed class Echo : ReceiveActor
        {
            public Echo() => ReceiveAny(msg => Sender.Tell(msg));
        }

        [Fact(DisplayName = "Should_QuarantineTheAssociatedIncarnation_When_UidIsNotGiven")]
        public async Task Should_QuarantineTheAssociatedIncarnation_When_UidIsNotGiven()
        {
            var peer = ActorSystem.Create("Peer", ArteryConfig);
            try
            {
                var peerAddress = RARP.For(peer).Provider.DefaultAddress;
                peer.ActorOf(Props.Create(() => new Echo()), "echo");

                // A round trip completes the handshake in both directions.
                var echo = await Sys.ActorSelection($"{peerAddress}/user/echo").ResolveOne(Timeout);
                (await echo.Ask<string>("ping", Timeout)).Should().Be("ping");

                var quarantined = CreateTestProbe();
                Sys.EventStream.Subscribe(quarantined.Ref, typeof(QuarantinedEvent));
                var peerQuarantined = CreateTestProbe(peer);
                peer.EventStream.Subscribe(peerQuarantined.Ref, typeof(ThisActorSystemQuarantinedEvent));

                RARP.For(Sys).Provider.Quarantine(peerAddress, null);

                var local = await quarantined.ExpectMsgAsync<QuarantinedEvent>(Timeout);
                local.Address.Should().Be(peerAddress);
                local.Uid.Should().Be(AddressUidExtension.Uid(peer));

                // The peer is told, as for a quarantine with an explicit uid.
                var notified = await peerQuarantined.ExpectMsgAsync<ThisActorSystemQuarantinedEvent>(Timeout);
                notified.RemoteAddress.Should().Be(RARP.For(Sys).Provider.DefaultAddress);
            }
            finally
            {
                await peer.Terminate().AwaitWithTimeout(Timeout);
            }
        }

        [Fact(DisplayName = "Should_IgnoreQuarantine_When_UidIsNotGivenAndNoHandshakeHasCompleted")]
        public async Task Should_IgnoreQuarantine_When_UidIsNotGivenAndNoHandshakeHasCompleted()
        {
            var quarantined = CreateTestProbe();
            Sys.EventStream.Subscribe(quarantined.Ref, typeof(QuarantinedEvent));
            var neverAssociated = new Address("akka", "Nobody", "127.0.0.1", 41999);

            await EventFilter.Warning(contains: "ignored").ExpectOneAsync(() =>
            {
                RARP.For(Sys).Provider.Quarantine(neverAssociated, null);
                return Task.CompletedTask;
            });

            await quarantined.ExpectNoMsgAsync(500.Milliseconds());
        }
    }
}

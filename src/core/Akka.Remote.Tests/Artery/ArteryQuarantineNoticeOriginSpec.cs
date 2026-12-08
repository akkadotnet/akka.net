//-----------------------------------------------------------------------
// <copyright file="ArteryQuarantineNoticeOriginSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Remote.Artery;
using Akka.TestKit;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// An <see cref="ArteryQuarantined"/> notice is acted on only when its <see cref="ArteryQuarantined.From"/>
    /// names the system that sent it: the envelope's origin uid and the address that uid handshook with.
    /// Otherwise one node could make this system publish <see cref="ThisActorSystemQuarantinedEvent"/>
    /// on behalf of another member, and the split brain resolver downs a node that a member quarantined.
    /// </summary>
    public sealed class ArteryQuarantineNoticeOriginSpec : AkkaSpec
    {
        private static readonly Config ArteryConfig = ConfigurationFactory.ParseString("""
            akka.actor.provider = "Akka.Remote.RemoteActorRefProvider, Akka.Remote"
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = 0
            """);

        private static readonly UniqueAddress Sender = new(new Address("akka", "Sender", "127.0.0.1", 41001), 1001L);
        private static readonly UniqueAddress OtherMember = new(new Address("akka", "Member", "127.0.0.1", 41002), 1002L);

        public ArteryQuarantineNoticeOriginSpec(ITestOutputHelper output) : base(ArteryConfig, output)
        {
        }

        private ArteryRemoting Transport => (ArteryRemoting)((RemoteActorRefProvider)((ExtendedActorSystem)Sys).Provider).Transport;

        private long LocalUid => AddressUidExtension.Uid(Sys);

        /// <summary>Hands a notice to the transport as the control stream does after the inbound checks.</summary>
        private void Receive(long originUid, ArteryQuarantined notice) =>
            ((IControlMessageSubscriber)Transport).ControlMessageReceived(originUid, notice);

        private async Task<TestProbe> SubscribeToQuarantinedEvents()
        {
            var probe = CreateTestProbe();
            Sys.EventStream.Subscribe(probe.Ref, typeof(ThisActorSystemQuarantinedEvent));
            await Task.Yield();
            return probe;
        }

        [Fact(DisplayName = "Should_PublishThisActorSystemQuarantined_When_NoticeComesFromTheSystemItNames")]
        public async Task Should_PublishThisActorSystemQuarantined_When_NoticeComesFromTheSystemItNames()
        {
            Transport.Registry.CompleteHandshake(Sender.Address, Sender);
            var probe = await SubscribeToQuarantinedEvents();

            Receive(Sender.Uid, new ArteryQuarantined(Sender, LocalUid));

            var published = await probe.ExpectMsgAsync<ThisActorSystemQuarantinedEvent>(5.Seconds());
            published.RemoteAddress.Should().Be(Sender.Address);
        }

        [Fact(DisplayName = "Should_IgnoreQuarantineNotice_When_FromNamesAnotherSystemThanTheOrigin")]
        public async Task Should_IgnoreQuarantineNotice_When_FromNamesAnotherSystemThanTheOrigin()
        {
            Transport.Registry.CompleteHandshake(Sender.Address, Sender);
            Transport.Registry.CompleteHandshake(OtherMember.Address, OtherMember);
            var probe = await SubscribeToQuarantinedEvents();

            // The sender claims the notice is from another member it knows about.
            await EventFilter.Warning(contains: "Ignoring a quarantine notice").ExpectOneAsync(() =>
            {
                Receive(Sender.Uid, new ArteryQuarantined(OtherMember, LocalUid));
                return Task.CompletedTask;
            });

            await probe.ExpectNoMsgAsync(500.Milliseconds());
        }

        [Fact(DisplayName = "Should_IgnoreQuarantineNotice_When_FromAddressDiffersFromTheOriginsHandshake")]
        public async Task Should_IgnoreQuarantineNotice_When_FromAddressDiffersFromTheOriginsHandshake()
        {
            Transport.Registry.CompleteHandshake(Sender.Address, Sender);
            var probe = await SubscribeToQuarantinedEvents();

            // The right uid, but another member's address.
            await EventFilter.Warning(contains: "Ignoring a quarantine notice").ExpectOneAsync(() =>
            {
                Receive(Sender.Uid, new ArteryQuarantined(new UniqueAddress(OtherMember.Address, Sender.Uid), LocalUid));
                return Task.CompletedTask;
            });

            await probe.ExpectNoMsgAsync(500.Milliseconds());
        }
    }
}

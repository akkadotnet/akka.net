//-----------------------------------------------------------------------
// <copyright file="ArteryIdleAssociationSpec.cs" company="Akka.NET Project">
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
using Akka.TestKit.Extensions;
using FluentAssertions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    public sealed class ArteryIdleAssociationSpec : AkkaSpec
    {
        private static Config ConfigFor(int port = 0) => ConfigurationFactory.ParseString($$"""
            akka.actor.provider = "Akka.Remote.RemoteActorRefProvider, Akka.Remote"
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = {{port}}
            akka.remote.artery.advanced.outbound-restart-backoff = 200ms
            akka.remote.artery.advanced.control-heartbeat-interval = 200ms
            akka.remote.artery.advanced.handshake-retry-interval = 100ms
            """);

        public ArteryIdleAssociationSpec(ITestOutputHelper output) : base(ConfigFor(), output)
        {
        }

        private sealed class Echo : ReceiveActor
        {
            public Echo() => ReceiveAny(message => Sender.Tell(message));
        }

        [Fact(DisplayName = "8857: new traffic wakes an idle association and reaches a replacement actor system with a fresh UID")]
        public async Task Should_Reconnect_On_Demand_After_Idle_Peer_Is_Replaced()
        {
            var cancellation = TestContext.Current.CancellationToken;
            const string peerName = "IdleReplacementPeer";
            var peer = ActorSystem.Create(peerName, ConfigFor());
            ActorSystem? replacement = null;
            try
            {
                peer.ActorOf(Props.Create(() => new Echo()), "echo");
                var address = RARP.For(peer).Provider.DefaultAddress;
                var oldUid = AddressUidExtension.Uid(peer);
                var selection = Sys.ActorSelection($"{address}/user/echo");
                selection.Tell("before-idle", TestActor);
                await ExpectMsgAsync("before-idle", TimeSpan.FromSeconds(10), cancellationToken: cancellation);
                var transport = (ArteryRemoting)RARP.For(Sys).Provider.Transport;
                var association = transport.Registry.AssociationFor(address);
                await peer.Terminate().AwaitWithTimeout(TimeSpan.FromSeconds(10));
                await AwaitAssertAsync(() =>
                {
                    association.IsControlOutboundMaterialized.Should().BeFalse();
                    association.IsOutboundMaterialized.Should().BeFalse();
                }, TimeSpan.FromSeconds(10), cancellationToken: cancellation);

                // This test owns the port throughout; give the OS time to release the listener.
                for (var attempt = 0; replacement is null; attempt++)
                {
                    try
                    {
                        replacement = ActorSystem.Create(peerName, ConfigFor(address.Port!.Value));
                    }
                    catch (Exception) when (attempt < 20)
                    {
                        await Task.Delay(TimeSpan.FromMilliseconds(100), cancellation);
                    }
                }
                replacement.ActorOf(Props.Create(() => new Echo()), "echo");
                var newUid = AddressUidExtension.Uid(replacement);
                newUid.Should().NotBe(oldUid);
                await AwaitAssertAsync(async () =>
                {
                    selection.Tell("after-idle", TestActor);
                    await ExpectMsgAsync("after-idle", TimeSpan.FromSeconds(2), cancellationToken: cancellation);
                }, TimeSpan.FromSeconds(10), cancellationToken: cancellation);
                association.CurrentState.UniqueRemoteAddress!.Value.Uid.Should().Be(newUid);
                association.IsControlShutDown.Should().BeFalse("quiescence must not permanently close the channel");
            }
            finally
            {
                await peer.Terminate().AwaitWithTimeout(TimeSpan.FromSeconds(10));
                if (replacement is not null)
                    await replacement.Terminate().AwaitWithTimeout(TimeSpan.FromSeconds(10));
            }
        }
    }
}

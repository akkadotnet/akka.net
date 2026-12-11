//-----------------------------------------------------------------------
// <copyright file="ArteryInboundContextPublishSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Remote.Artery;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// Verifies that Artery initializes the inbound context before handling accepted connections.
    /// </summary>
    public class ArteryInboundContextPublishSpec : AkkaSpec
    {
        public ArteryInboundContextPublishSpec(ITestOutputHelper output) : base(output)
        {
        }

        private static Config ArteryConfig() => ConfigurationFactory.ParseString("""
            akka.actor.provider = "Akka.Remote.RemoteActorRefProvider, Akka.Remote"
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = 0
            """);

        [Fact(DisplayName = "Artery should publish the inbound context before reporting the bound address")]
        public async Task InboundContext_should_be_published_before_bound_port_is_reported()
        {
            bool? publishedAlready = null;
            var setup = BootstrapSetup.Create().WithConfig(ArteryConfig())
                .And(new ArteryTransportSetup(onBoundPortKnown: p => publishedAlready = p));

            var system = ActorSystem.Create("ArteryInboundContextPublishSpecSystem", setup);
            try
            {
                publishedAlready.Should().BeTrue();
            }
            finally
            {
                await system.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }

        [Fact(DisplayName = "Artery should still accept associations when a TCP connection arrives before the inbound context is ready")]
        public async Task Artery_should_keep_listening_when_a_connection_arrives_during_startup()
        {
            using var client = new TcpClient();
            var config = ConfigurationFactory.ParseString("akka.remote.artery.advanced.inbound-lanes = 2")
                .WithFallback(ArteryConfig());
            var setup = BootstrapSetup.Create().WithConfig(config)
                .And(new ArteryTransportSetup(beforeInboundContextInitialized: async (endpoint, firstConnectionReached) =>
                {
                    using var timeout = new CancellationTokenSource(10.Seconds());
                    await client.ConnectAsync(endpoint, timeout.Token).ConfigureAwait(false);
                    await firstConnectionReached.WaitAsync(timeout.Token).ConfigureAwait(false);
                }));

            var peer = ActorSystem.Create("ArteryStartupPeer", ArteryConfig());
            try
            {
                var system = ActorSystem.Create("ArteryStartupListener", setup);
                try
                {
                    var probe = CreateTestProbe(system);
                    var address = RARP.For(system).Provider.DefaultAddress;
                    peer.ActorSelection(probe.Ref.Path.ToStringWithAddress(address)).Tell("after startup");
                    await probe.ExpectMsgAsync("after startup", 10.Seconds());
                }
                finally
                {
                    await system.Terminate().WaitAsync(10.Seconds());
                }
            }
            finally
            {
                await peer.Terminate().WaitAsync(10.Seconds());
            }
        }
    }
}

//-----------------------------------------------------------------------
// <copyright file="ArteryConfigSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Remote.Artery;
using Akka.Remote.Configuration;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// Covers Artery TCP remoting task group 1, "Configuration and entry point"
    /// (<c>openspec/changes/artery-tcp-remoting/tasks.md</c>): the <c>akka.remote.artery</c>
    /// config section, <see cref="ArterySettings"/> parsing/validation, and the
    /// <see cref="RemoteActorRefProvider"/> classic-vs-Artery transport switch wired in
    /// <c>RemoteActorRefProvider.CreateInternals()</c>. See
    /// <c>openspec/changes/artery-tcp-remoting/design.md</c>, "Handshake + association/UID
    /// (gate G2)" -&gt; "Provider integration".
    /// </summary>
    public class ArteryConfigSpec : AkkaSpec
    {
        private static readonly Config ClassicRemotingConfig = ConfigurationFactory.ParseString(@"
            akka.actor.provider = ""Akka.Remote.RemoteActorRefProvider, Akka.Remote""
            akka.remote.dot-netty.tcp {
                hostname = 127.0.0.1
                port = 0
            }
        ");

        public ArteryConfigSpec(ITestOutputHelper output) : base(ClassicRemotingConfig, output)
        {
        }

        [Fact(DisplayName = "Should_HaveArteryDisabled_ByDefault_InReferenceConf")]
        public void Should_HaveArteryDisabled_ByDefault_InReferenceConf()
        {
            var config = RARP.For(Sys).Provider.RemoteSettings.Config;
            config.GetBoolean("akka.remote.artery.enabled").Should().BeFalse();
        }

        [Fact(DisplayName = "Should_SelectClassicRemoting_When_ArteryNotEnabled")]
        public void Should_SelectClassicRemoting_When_ArteryNotEnabled()
        {
            var provider = RARP.For(Sys).Provider;
            provider.Transport.Should().BeOfType<Remoting>();
        }

        [Fact(DisplayName = "Should_UseAkkaTcpScheme_When_ClassicRemotingIsActive")]
        public void Should_UseAkkaTcpScheme_When_ClassicRemotingIsActive()
        {
            var defaultAddress = RARP.For(Sys).Provider.DefaultAddress;
            defaultAddress.Protocol.Should().Be("akka.tcp");
        }

        [Fact(DisplayName = "Should_ParseArterySettingsDefaults_When_ConfigNotOverridden")]
        public void Should_ParseArterySettingsDefaults_When_ConfigNotOverridden()
        {
            var arteryConfig = RARP.For(Sys).Provider.RemoteSettings.Config.GetConfig("akka.remote.artery");
            var settings = new ArterySettings(arteryConfig);

            settings.Enabled.Should().BeFalse();
            settings.Transport.Should().Be("tcp");
            settings.CanonicalHostname.Should().Be("localhost");
            settings.CanonicalPort.Should().Be(25520);
            settings.BindHostname.Should().Be("localhost");
            settings.BindPort.Should().Be(25520);
            settings.BindTimeout.Should().BeNull();
            settings.MaximumFrameSize.Should().Be(256 * 1024);

            // Ships at 1 (single-lane, fused pipeline -- byte-identical to pre-lanes processing)
            // until the scaling gates pass -- see ArterySettings.InboundLanes's remarks.
            settings.InboundLanes.Should().Be(1);
            settings.InboundLaneBufferSize.Should().Be(4096);
            settings.OutboundLanes.Should().Be(1);
            settings.HandshakeTimeout.Should().Be(20.Seconds());
            settings.HandshakeRetryInterval.Should().Be(1.Seconds());
            settings.InjectHandshakeInterval.Should().Be(1.Seconds());
            settings.ControlHeartbeatInterval.Should().Be(5.Seconds());

            // Bounded queues (task group 8) -- outbound-message-queue-size is the ordinary
            // default, unchanged; outbound-control-queue-size matches Pekko's default and this
            // fix's widened Association.DefaultControlQueueCapacity (was 256).
            settings.OutboundMessageQueueSize.Should().Be(3072);
            settings.OutboundControlQueueSize.Should().Be(20_000);

            // Reliable system-message delivery (design.md gate G3).
            settings.SystemMessageBufferSize.Should().Be(20_000);
            settings.SystemMessageResendInterval.Should().Be(1.Seconds());
            settings.GiveUpSystemMessageAfter.Should().Be(6.Hours(),
                "Pekko's Artery default (NOT classic Akka.NET's much shorter ~3-minute analogue) -- see ArterySettings.GiveUpSystemMessageAfter's remarks");

            // Association outbound-stream lifecycle: reconnect (design.md group 9).
            settings.OutboundRestartBackoff.Should().Be(1.Seconds());
            settings.TcpConnectionTimeout.Should().Be(5.Seconds(), "Pekko's default");

            // Shutdown flush -- same default as classic remoting's flush-wait-on-shutdown.
            settings.FlushWaitOnShutdown.Should().Be(2.Seconds());

            // TCP input-pipe pause/resume watermarks (mirrors the 1 MiB socket buffers
            // ArteryRemoting.BuildArterySocketOptions pins on every connection).
            settings.TcpPipeBufferSize.Should().Be(1024 * 1024);
        }

        [Theory(DisplayName = "Should_ParseBindSettings_When_ArteryUsesACustomCanonicalAddress")]
        [InlineData("", "public.example", 25521)]
        [InlineData("bind.hostname = \"\"\nbind.port = \"\"", "public.example", 25521)]
        [InlineData("bind.hostname = \"0.0.0.0\"\nbind.port = 25522", "0.0.0.0", 25522)]
        [InlineData("bind.port = 0", "public.example", 0)]
        public void Should_ParseBindSettings_When_ArteryUsesACustomCanonicalAddress(
            string bindConfig, string expectedHost, int expectedPort)
        {
            var config = ConfigurationFactory.ParseString($"""
                canonical.hostname = "public.example"
                canonical.port = 25521
                {bindConfig}
                """);
            var settings = new ArterySettings(config);

            settings.BindHostname.Should().Be(expectedHost);
            settings.BindPort.Should().Be(expectedPort);
        }

        [Theory(DisplayName = "Should_ParseBindTimeout_When_Configured")]
        [InlineData("3s", 3000)]
        [InlineData("2147483647ms", int.MaxValue)]
        public void Should_ParseBindTimeout_When_Configured(string timeout, int expectedMilliseconds)
        {
            var settings = new ArterySettings(ConfigurationFactory.ParseString($"bind.bind-timeout = {timeout}"));

            settings.BindTimeout.Should().Be(TimeSpan.FromMilliseconds(expectedMilliseconds));
        }

        [Theory(DisplayName = "Should_ThrowConfigurationException_When_ArterySettingIsInvalid")]
        [InlineData("akka.remote.artery.canonical.hostname = \"0.0.0.0\"")]
        [InlineData("akka.remote.artery.canonical.hostname = \"::\"")]
        [InlineData("akka.remote.artery.canonical.hostname = \"[::]\"")]
        [InlineData("akka.remote.artery.canonical.port = 65536")]
        [InlineData("akka.remote.artery.bind.port = -1")]
        [InlineData("akka.remote.artery.bind.port = 65536")]
        [InlineData("akka.remote.artery.bind.bind-timeout = 0s")]
        [InlineData("akka.remote.artery.bind.bind-timeout = infinite")]
        [InlineData("akka.remote.artery.bind.bind-timeout = 2147483648ms")]
        [InlineData("akka.remote.artery.bind.bind-timeout = 1000000000000d")]
        [InlineData("akka.remote.artery.advanced.maximum-frame-size = 0b")]
        [InlineData("akka.remote.artery.advanced.maximum-frame-size = 20000000b")] // > 0x00FFFFFF (16 MiB - 1)
        [InlineData("akka.remote.artery.advanced.inbound-lanes = 0")]
        [InlineData("akka.remote.artery.advanced.inbound-lane-buffer-size = 0")]
        [InlineData("akka.remote.artery.advanced.outbound-lanes = 0")]
        [InlineData("akka.remote.artery.transport = aeron")]
        [InlineData("akka.remote.artery.advanced.system-message-buffer-size = 0")]
        [InlineData("akka.remote.artery.advanced.system-message-resend-interval = 0s")]
        [InlineData("akka.remote.artery.advanced.give-up-system-message-after = 0s")]
        [InlineData("akka.remote.artery.advanced.outbound-restart-backoff = 0s")]
        [InlineData("akka.remote.artery.advanced.tcp.pipe-buffer-size = 0b")]
        [InlineData("akka.remote.artery.advanced.tcp.connection-timeout = 0s")]
        [InlineData("akka.remote.artery.advanced.outbound-message-queue-size = 0")]
        [InlineData("akka.remote.artery.advanced.outbound-control-queue-size = 0")]
        public void Should_ThrowConfigurationException_When_ArterySettingIsInvalid(string overrideHocon)
        {
            var arteryConfig = ConfigurationFactory.ParseString(overrideHocon)
                .WithFallback(RemoteConfigFactory.Default())
                .GetConfig("akka.remote.artery");

            Assert.Throws<ConfigurationException>(() => new ArterySettings(arteryConfig));
        }

        [Fact(DisplayName = "Should_OverrideTcpPipeBufferSize_When_ConfigProvided")]
        public void Should_OverrideTcpPipeBufferSize_When_ConfigProvided()
        {
            var arteryConfig = ConfigurationFactory.ParseString("akka.remote.artery.advanced.tcp.pipe-buffer-size = 2m")
                .WithFallback(RemoteConfigFactory.Default())
                .GetConfig("akka.remote.artery");

            var settings = new ArterySettings(arteryConfig);
            settings.TcpPipeBufferSize.Should().Be(2 * 1024 * 1024);
        }

        [Fact(DisplayName = "Should_IncludePipeBufferSizeOption_When_BuildingArterySocketOptions")]
        public void Should_IncludePipeBufferSizeOption_When_BuildingArterySocketOptions()
        {
            var arteryConfig = ConfigurationFactory.ParseString("akka.remote.artery.advanced.tcp.pipe-buffer-size = 2m")
                .WithFallback(RemoteConfigFactory.Default())
                .GetConfig("akka.remote.artery");
            var settings = new ArterySettings(arteryConfig);

            var options = ArteryRemoting.BuildArterySocketOptions(settings);

            var pipeBufferSize = options.OfType<Akka.IO.Inet.SO.PipeBufferSize>().Should().ContainSingle().Subject;
            pipeBufferSize.Size.Should().Be(2 * 1024 * 1024);
            pipeBufferSize.MinimumWriteSegmentSize.Should().Be(64 * 1024);
            pipeBufferSize.MinimumReadSegmentSize.Should().Be(32 * 1024);

            // The 1 MiB OS socket buffers are unaffected by this change.
            options.OfType<Akka.IO.Inet.SO.ReceiveBufferSize>().Should().ContainSingle();
            options.OfType<Akka.IO.Inet.SO.SendBufferSize>().Should().ContainSingle();
        }

        [Fact(DisplayName = "Should_AcceptZeroFlushWait_When_ConfigDisablesTheShutdownFlush")]
        public void Should_AcceptZeroFlushWait_When_ConfigDisablesTheShutdownFlush()
        {
            // Zero is legal here, unlike every other timeout in ArterySettings: it selects the
            // pre-flush behavior of draining straight to Dropped. ArterySettings also rejects a
            // negative bound, but HOCON's duration parser refuses a negative literal first, so
            // that guard cannot be reached from config and is not exercised here.
            var arteryConfig = ConfigurationFactory.ParseString("akka.remote.artery.advanced.flush-wait-on-shutdown = 0s")
                .WithFallback(RemoteConfigFactory.Default())
                .GetConfig("akka.remote.artery");

            new ArterySettings(arteryConfig).FlushWaitOnShutdown.Should().Be(TimeSpan.Zero);
        }

        [Fact(DisplayName = "Should_ParseOutboundQueueSizeOverrides_When_ConfigOverridden")]
        public void Should_ParseOutboundQueueSizeOverrides_When_ConfigOverridden()
        {
            var arteryConfig = ConfigurationFactory.ParseString(@"
                akka.remote.artery.advanced.outbound-message-queue-size = 512
                akka.remote.artery.advanced.outbound-control-queue-size = 64
            ").WithFallback(RemoteConfigFactory.Default()).GetConfig("akka.remote.artery");

            var settings = new ArterySettings(arteryConfig);

            settings.OutboundMessageQueueSize.Should().Be(512);
            settings.OutboundControlQueueSize.Should().Be(64);
        }

        [Fact(DisplayName = "Should_SelectArteryRemoting_When_ArteryEnabled_ViaConfig")]
        public async Task Should_SelectArteryRemoting_When_ArteryEnabled_ViaConfig()
        {
            // canonical.port = 0 would mean "bind ephemeral", which the G2 configuration/entry-point
            // skeleton does not implement yet (no socket is actually bound) -- use an explicit port.
            var config = ConfigurationFactory.ParseString(@"
                akka.actor.provider = ""Akka.Remote.RemoteActorRefProvider, Akka.Remote""
                akka.remote.artery.enabled = on
                akka.remote.artery.canonical.hostname = localhost
                akka.remote.artery.canonical.port = 25521
            ");

            var system = ActorSystem.Create("ArteryEnabledSystem", config);
            try
            {
                var provider = RARP.For(system).Provider;
                provider.Transport.Should().BeOfType<ArteryRemoting>();

                var expectedAddress = new Address("akka", system.Name, "localhost", 25521);
                provider.DefaultAddress.Should().Be(expectedAddress);
                provider.DefaultAddress.Protocol.Should().Be("akka");
                provider.DefaultAddress.ToString().Should().Be($"akka://{system.Name}@localhost:25521");
            }
            finally
            {
                await system.Terminate().AwaitWithTimeout(10.Seconds());
            }
        }
    }
}

// -----------------------------------------------------------------------
// <copyright file="ArteryRemoteHostingSpecs.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
// -----------------------------------------------------------------------

#nullable enable

using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Hosting;
using Akka.IO;
using Akka.Remote.Artery;
using Akka.Remote.Hosting;
using Akka.Tests.IO;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Akka.Remote.Hosting.Tests
{
    public sealed class ArteryRemoteHostingSpecs
    {
        [Fact(DisplayName = "WithArteryRemoting enables Artery and maps explicitly supplied address values")]
        public void Should_EnableArteryAndMapExplicitHostAndPort()
        {
            var builder = CreateBuilder();

            builder.WithArteryRemoting(options =>
            {
                options.HostName = "localhost";
                options.Port = 25520;
            });

            var config = builder.Configuration.GetOrElse(Config.Empty);
            config.GetBoolean("akka.remote.artery.enabled").Should().BeTrue();
            config.GetString("akka.remote.artery.canonical.hostname").Should().Be("localhost");
            config.GetInt("akka.remote.artery.canonical.port").Should().Be(25520);
            builder.ActorRefProvider.Value.Should().Be(ProviderSelection.Remote.Instance);
        }

        [Fact(DisplayName = "Should_MapTypedOptions_When_ConfiguringArteryRemoting")]
        public void Should_MapTypedOptions_When_ConfiguringArteryRemoting()
        {
            var options = new ArteryRemoteOptions();
            ConfigureOptions(options);
            var builder = CreateBuilder().WithArteryRemoting(options);

            var artery = builder.Configuration.Value.GetConfig("akka.remote.artery");
            artery.GetString("bind.hostname").Should().Be("0.0.0.0");
            artery.GetInt("bind.port").Should().Be(0);
            artery.GetByteSize("advanced.maximum-frame-size").Should().Be(524288);
            artery.GetByteSize("advanced.maximum-large-frame-size").Should().Be(4194304);
            artery.GetStringList("large-message-destinations").Should().Equal("/user/large/*", "/user/bulk/**");
            artery.GetInt("advanced.outbound-message-queue-size").Should().Be(4096);
            artery.GetTimeSpan("advanced.handshake-timeout").Should().Be(TimeSpan.FromSeconds(30.5));

            var configuredByDelegate = CreateBuilder().WithArteryRemoting(ConfigureOptions);
            configuredByDelegate.Configuration.Value.ToString().Should().Be(builder.Configuration.Value.ToString());
        }

        [Fact(DisplayName = "Should_BindArteryOptions_When_LoadingJsonConfiguration")]
        public void Should_BindArteryOptions_When_LoadingJsonConfiguration()
        {
            using var certificate = CreateCertificate();
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes($$"""
                {
                  "Akka": {
                    "Artery": {
                      "HostName": "my-pod.my-service",
                      "Port": 25520,
                      "BindHostName": "0.0.0.0",
                      "BindPort": 0,
                      "MaximumFrameSize": 524288,
                      "MaximumLargeFrameSize": 4194304,
                      "LargeMessageDestinations": ["/user/large/*", "/user/bulk/**"],
                      "OutboundMessageQueueSize": 4096,
                      "HandshakeTimeout": "00:00:30.5",
                      "TlsOptions": {
                        "Mode": "Mutual",
                        "Certificate": { "Folder": "/etc/akka/certs", "Password": "pw" },
                        "PinnedThumbprints": ["{{certificate.Thumbprint}}"]
                      }
                    }
                  }
                }
                """));
            var config = new ConfigurationBuilder().AddJsonStream(stream).Build();
            var options = config.GetSection("Akka:Artery").Get<ArteryRemoteOptions>();

            var expected = new ArteryRemoteOptions();
            ConfigureOptions(expected);
            expected.TlsOptions = new ArteryTlsOptions
            {
                Mode = ArteryTlsMode.Mutual,
                Certificate = new ArteryCertificateOptions { Folder = "/etc/akka/certs", Password = "pw" },
                PinnedThumbprints = [certificate.Thumbprint]
            };
            options.Should().BeEquivalentTo(expected);

            var builder = CreateBuilder();
            var directSetup = new ArteryTlsSetup(ArteryTlsSettings.ServerOnly(certificate, AcceptAllPolicy()));
            builder.AddSetup(directSetup);
            builder.WithArteryRemoting(options!);

            Assert.NotSame(directSetup, Assert.Single(builder.Setups.OfType<ArteryTlsSetup>()));
        }

        [Theory(DisplayName = "Should_RegisterTlsSetup_When_BindingStoreBackedServerOnlyTlsWithoutPins")]
        [InlineData("""{ "Mode": "ServerOnly", "Certificate": { "CommonName": "akka-node" } }""",
            null, null)]
        [InlineData("""
            {
              "Mode": "ServerOnly",
              "Certificate": { "CommonName": "akka-node", "StoreName": "CustomStore", "StoreLocation": "LocalMachine" },
              "PinnedThumbprints": []
            }
            """,
            "CustomStore", StoreLocation.LocalMachine)]
        public void Should_RegisterTlsSetup_When_BindingStoreBackedServerOnlyTlsWithoutPins(
            string tlsJson, string? storeName, StoreLocation? storeLocation)
        {
            using var stream = new MemoryStream(Encoding.UTF8.GetBytes($$"""
                { "TlsOptions": {{tlsJson}} }
                """));
            var options = new ConfigurationBuilder().AddJsonStream(stream).Build().Get<ArteryRemoteOptions>();
            Assert.NotNull(options?.TlsOptions);
            Assert.Equal(ArteryTlsMode.ServerOnly, options.TlsOptions.Mode);
            Assert.Equal("akka-node", options.TlsOptions.Certificate.CommonName);
            Assert.Equal(storeName, options.TlsOptions.Certificate.StoreName);
            Assert.Equal(storeLocation, options.TlsOptions.Certificate.StoreLocation);

            var builder = CreateBuilder().WithArteryRemoting(options);
            Assert.Single(builder.Setups.OfType<ArteryTlsSetup>());
        }

        [Fact(DisplayName = "Should_UseCodeSuppliedTls_When_TlsOptionsAreAlsoSet")]
        public void Should_UseCodeSuppliedTls_When_TlsOptionsAreAlsoSet()
        {
            using var certificate = CreateCertificate();
            var codeProfile = ArteryTlsSettings.ServerOnly(certificate, AcceptAllPolicy());
            var builder = CreateBuilder().WithArteryRemoting(new ArteryRemoteOptions
            {
                Tls = codeProfile,
                TlsOptions = new ArteryTlsOptions() // Invalid on its own because the source is missing.
            });

            Assert.Same(codeProfile, Assert.Single(builder.Setups.OfType<ArteryTlsSetup>()).Settings);
        }

        [Theory(DisplayName = "Should_RejectInvalidCertificateOptions_When_ConfiguringArteryTls")]
        [InlineData(null, null, null, null, null)]
        [InlineData("certs", "akka-node", null, null, null)]
        [InlineData("certs", null, "My", null, null)]
        [InlineData("certs", null, null, StoreLocation.CurrentUser, null)]
        [InlineData(null, "akka-node", null, null, "pw")]
        [InlineData(" ", null, null, null, null)]
        [InlineData(null, " ", null, null, null)]
        public void Should_RejectInvalidCertificateOptions_When_ConfiguringArteryTls(
            string? folder, string? commonName, string? storeName, StoreLocation? storeLocation, string? password)
        {
            var options = new ArteryRemoteOptions
            {
                TlsOptions = new ArteryTlsOptions
                {
                    Certificate = new ArteryCertificateOptions
                    {
                        Folder = folder,
                        CommonName = commonName,
                        StoreName = storeName,
                        StoreLocation = storeLocation,
                        Password = password
                    }
                }
            };

            Assert.ThrowsAny<ArgumentException>(() => CreateBuilder().WithArteryRemoting(options));
        }

        [Fact(DisplayName = "Should_RejectBlankThumbprints_When_ConfiguringArteryTls")]
        public void Should_RejectBlankThumbprints_When_ConfiguringArteryTls()
        {
            Assert.ThrowsAny<ArgumentException>(() => CreateBuilder().WithArteryRemoting(options =>
                options.TlsOptions = new ArteryTlsOptions
                {
                    Certificate = new ArteryCertificateOptions { Folder = "certs" },
                    PinnedThumbprints = ["A1B2C3", " \t"]
                }));
        }

        [Theory(DisplayName = "Should_RejectBothRemotingCalls_When_CreatingTheActorSystem")]
        [InlineData(true)]
        [InlineData(false)]
        public void Should_RejectBothRemotingCalls_When_CreatingTheActorSystem(bool classicFirst)
        {
            var services = new ServiceCollection();
            services.AddAkka("ConflictingRemoting", (builder, _) =>
            {
                if (classicFirst)
                    builder.WithRemoting("127.0.0.1", 0).WithArteryRemoting(new ArteryRemoteOptions { Port = 0 });
                else
                    builder.WithArteryRemoting(options => options.Port = 0).WithRemoting("127.0.0.1", 0);
            });

            using var provider = services.BuildServiceProvider();
            provider.GetRequiredService<AkkaConfigurationBuilder>();
            Assert.Throws<InvalidOperationException>(() => provider.GetRequiredService<ActorSystem>());
        }

        [Fact(DisplayName = "Should_RejectOutOfRangeValues_When_ConfiguringArteryRemoting")]
        public void Should_RejectOutOfRangeValues_When_ConfiguringArteryRemoting()
        {
            var builder = CreateBuilder();
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithArteryRemoting(o => o.BindPort = -1));
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithArteryRemoting(o => o.BindPort = 65536));
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithArteryRemoting(o => o.OutboundMessageQueueSize = 0));
            Assert.Throws<ArgumentOutOfRangeException>(() => builder.WithArteryRemoting(o => o.HandshakeTimeout = TimeSpan.Zero));
        }

        [Theory(DisplayName = "Should_RejectWildcardCanonicalHosts_When_ConfiguringArteryRemoting")]
        [InlineData("0.0.0.0")]
        [InlineData("::")]
        [InlineData("[::]")]
        public void Should_RejectWildcardCanonicalHosts_When_ConfiguringArteryRemoting(string hostName)
        {
            Assert.Throws<ArgumentException>(() => CreateBuilder().WithArteryRemoting(options => options.HostName = hostName));
        }

        [Theory(DisplayName = "Should_RejectInvalidFrameSizes_When_ConfiguringArteryRemoting")]
        [InlineData(0L, null)]
        [InlineData(null, 0L)]
        [InlineData(0x0100_0000L, null)]
        [InlineData(null, 0x0100_0000L)]
        [InlineData(1024L, 512L)]
        public void Should_RejectInvalidFrameSizes_When_ConfiguringArteryRemoting(long? maximumFrameSize, long? maximumLargeFrameSize)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => CreateBuilder().WithArteryRemoting(new ArteryRemoteOptions
            {
                MaximumFrameSize = maximumFrameSize,
                MaximumLargeFrameSize = maximumLargeFrameSize
            }));
        }

        [Theory(DisplayName = "Should_RejectBlankLargeMessageDestinations_When_ConfiguringArteryRemoting")]
        [InlineData(null)]
        [InlineData(" \t")]
        public void Should_RejectBlankLargeMessageDestinations_When_ConfiguringArteryRemoting(string? destination)
        {
            Assert.Throws<ArgumentException>(() => CreateBuilder().WithArteryRemoting(options =>
                options.LargeMessageDestinations = ["/user/large/*", destination!]));
        }

        [Fact(DisplayName = "WithArteryRemoting preserves configured address values when options omit them")]
        public void Should_PreserveConfiguredAddressWhenOptionsOmitValues()
        {
            var builder = CreateBuilder();
            builder.AddHocon(ConfigurationFactory.ParseString("""
                akka.remote.artery.canonical.hostname = "configured-host"
                akka.remote.artery.canonical.port = 12345
                akka.remote.artery.bind.hostname = "0.0.0.0"
                akka.remote.artery.bind.port = 0
                """), HoconAddMode.Append);

            builder.WithArteryRemoting(_ => { });

            var config = builder.Configuration.GetOrElse(Config.Empty);
            config.GetBoolean("akka.remote.artery.enabled").Should().BeTrue();
            config.GetString("akka.remote.artery.canonical.hostname").Should().Be("configured-host");
            config.GetInt("akka.remote.artery.canonical.port").Should().Be(12345);
            config.GetString("akka.remote.artery.bind.hostname").Should().Be("0.0.0.0");
            config.GetInt("akka.remote.artery.bind.port").Should().Be(0);
            config.HasPath("akka.remote.artery.advanced").Should().BeFalse();
            config.HasPath("akka.remote.artery.large-message-destinations").Should().BeFalse();
        }

        [Fact(DisplayName = "WithArteryRemoting keeps an existing Cluster provider")]
        public void Should_PreserveClusterProvider()
        {
            var builder = CreateBuilder();
            builder.AddSetup(BootstrapSetup.Create().WithActorRefProvider(ProviderSelection.Cluster.Instance));

            builder.WithArteryRemoting(_ => { });

            builder.ActorRefProvider.Value.Should().Be(ProviderSelection.Cluster.Instance);
        }

        [Theory(DisplayName = "WithArteryRemoting preserves a Cluster or Remote provider configured through HOCON")]
        [InlineData("cluster")]
        [InlineData("Akka.Cluster.ClusterActorRefProvider, Akka.Cluster")]
        [InlineData("remote")]
        [InlineData("Akka.Remote.RemoteActorRefProvider, Akka.Remote")]
        [InlineData("Custom.ActorRefProvider, Custom.Assembly")]
        public void Should_PreserveHoconConfiguredProvider(string provider)
        {
            var builder = CreateBuilder();
            builder.AddHocon(ConfigurationFactory.ParseString($"akka.actor.provider = \"{provider}\""),
                HoconAddMode.Append);

            builder.WithArteryRemoting(_ => { });

            builder.ActorRefProvider.HasValue.Should().BeFalse("HOCON remains the provider source when no typed provider was selected");
            builder.Configuration.GetOrElse(Config.Empty).GetString("akka.actor.provider").Should().Be(provider);
        }

        [Fact(DisplayName = "WithArteryRemoting replaces a HOCON local provider with the Remote provider")]
        public void Should_ReplaceHoconLocalProvider()
        {
            var builder = CreateBuilder();
            builder.AddHocon(ConfigurationFactory.ParseString("akka.actor.provider = local"), HoconAddMode.Append);

            builder.WithArteryRemoting(_ => { });

            builder.ActorRefProvider.Value.Should().Be(ProviderSelection.Remote.Instance);
        }

        [Fact(DisplayName = "WithArteryRemoting leaves a directly supplied TLS setup when TLS is omitted")]
        public void Should_KeepDirectTlsSetupWhenHostingTlsIsNull()
        {
            using var certificate = CreateCertificate();
            var directSetup = new ArteryTlsSetup(ArteryTlsSettings.ServerOnly(certificate, AcceptAllPolicy()));
            var builder = CreateBuilder();
            builder.AddSetup(directSetup);

            builder.WithArteryRemoting(_ => { });

            builder.Setups.Should().ContainSingle(setup => ReferenceEquals(setup, directSetup));
        }

        [Fact(DisplayName = "WithArteryRemoting replaces a direct TLS setup when a Hosting profile is supplied")]
        public void Should_ReplaceDirectTlsSetupWhenHostingTlsIsSet()
        {
            using var directCertificate = CreateCertificate();
            using var hostingCertificate = CreateCertificate();
            var directSetup = new ArteryTlsSetup(ArteryTlsSettings.ServerOnly(directCertificate, AcceptAllPolicy()));
            var hostedProfile = ArteryTlsSettings.ServerOnly(hostingCertificate, AcceptAllPolicy());
            var builder = CreateBuilder();
            builder.AddSetup(directSetup);

            builder.WithArteryRemoting(options => options.Tls = hostedProfile);

            var setup = builder.Setups.Should().ContainSingle(item => item is ArteryTlsSetup)
                .Which.Should().BeOfType<ArteryTlsSetup>().Subject;
            setup.Settings.Should().BeSameAs(hostedProfile);
        }

        [Fact(DisplayName = "Should_RegisterTheSourceBackedProfile_When_ArteryTlsIsBuiltFromACertificateSource")]
        public void Should_RegisterTheSourceBackedProfile_When_ArteryTlsIsBuiltFromACertificateSource()
        {
            using var directCertificate = CreateCertificate();
            var directSetup = new ArteryTlsSetup(ArteryTlsSettings.ServerOnly(directCertificate, AcceptAllPolicy()));
            var source = TlsCertificateSource.FromFolder("/etc/akka/tls", password: null);
            var hostedProfile = ArteryTlsSettings.Mutual(source, AcceptAllPolicy());
            var builder = CreateBuilder();
            builder.AddSetup(directSetup);

            builder.WithArteryRemoting(options => options.Tls = hostedProfile);

            // One profile per node: the source-backed one replaces the direct setup, as a fixed one does.
            var setup = builder.Setups.Should().ContainSingle(item => item is ArteryTlsSetup)
                .Which.Should().BeOfType<ArteryTlsSetup>().Subject;
            setup.Settings.Should().BeSameAs(hostedProfile);
        }

        [Fact(DisplayName = "Should_ExchangeMessage_When_TwoHostedArterySystemsUseACertificateSourceWithMutualTls")]
        public async Task Should_ExchangeMessage_When_TwoHostedArterySystemsUseACertificateSourceWithMutualTls()
        {
            using var certificate = TlsTestCertificates.Create("artery-hosting-source", -60, 60, true,
                TlsTestCertificates.ServerAuth, TlsTestCertificates.ClientAuth);
            var thumbprint = certificate.Thumbprint;
            var calls = 0;
            var source = TlsCertificateSource.FromCallback(() =>
            {
                Interlocked.Increment(ref calls);
                return certificate;
            });

            // The certificate is self-signed, so the policy accepts exactly this one.
            var policy = TlsPeerPolicy.CustomTrust((peer, _, _, _, _) => peer?.Thumbprint == thumbprint);

            void ConfigureTls(ArteryRemoteOptions options) => options.Tls = ArteryTlsSettings.Mutual(source, policy);
            using var server = CreateTlsHost("artery-tls-server", ConfigureTls, withEcho: true);
            using var client = CreateTlsHost("artery-tls-client", ConfigureTls);

            await server.StartAsync();
            await client.StartAsync();
            var atStart = Volatile.Read(ref calls);
            atStart.Should().Be(2, "each node checks its source once at startup");

            var serverSystem = (ExtendedActorSystem)server.Services.GetRequiredService<ActorSystem>();
            var clientSystem = client.Services.GetRequiredService<ActorSystem>();
            var address = serverSystem.Provider.DefaultAddress;

            var echo = await clientSystem.ActorSelection($"{address}/user/echo")
                .Ask<string>("ping", TimeSpan.FromSeconds(20));

            echo.Should().Be("echo:ping");
            Volatile.Read(ref calls).Should().BeGreaterThan(atStart, "each new connection asks the source");

            await server.StopAsync();
            await client.StopAsync();
        }

        [Theory(DisplayName = "Should_ExchangeMessageOnlyWithPinnedClient_When_UsingJsonFolderTlsOptions")]
        [InlineData(true)]
        [InlineData(false)]
        public async Task Should_ExchangeMessageOnlyWithPinnedClient_When_UsingJsonFolderTlsOptions(bool clientIsPinned)
        {
            using var serverCertificate = TlsTestCertificates.Create("artery-tls-folder-server", -60, 60, true,
                TlsTestCertificates.ServerAuth, TlsTestCertificates.ClientAuth);
            using var clientCertificate = TlsTestCertificates.Create("artery-tls-folder-client", -60, 60, true,
                TlsTestCertificates.ServerAuth, TlsTestCertificates.ClientAuth);
            var folder = Directory.CreateTempSubdirectory("akka-artery-tls-");
            var cancellationToken = TestContext.Current.CancellationToken;
            const string password = "pw";

            async Task<IHost> CreateFolderHostAsync(string name, X509Certificate2 certificate, string peerPin,
                bool withEcho = false)
            {
                var certificateFolder = Directory.CreateDirectory(Path.Combine(folder.FullName, name));
                await File.WriteAllBytesAsync(Path.Combine(certificateFolder.FullName, "node.pfx"),
                    certificate.Export(X509ContentType.Pfx, password), cancellationToken);

                using var stream = new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(new
                {
                    TlsOptions = new
                    {
                        Certificate = new { Folder = certificateFolder.FullName, Password = password },
                        PinnedThumbprints = new[] { peerPin }
                    }
                }));
                var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();
                return CreateTlsHost(name, options => configuration.Bind(options), withEcho);
            }

            try
            {
                var serverPin = clientIsPinned ? clientCertificate.Thumbprint : serverCertificate.Thumbprint;
                using var server = await CreateFolderHostAsync("artery-tls-folder-server", serverCertificate, serverPin,
                    withEcho: true);
                using var client = await CreateFolderHostAsync("artery-tls-folder-client", clientCertificate,
                    serverCertificate.Thumbprint);
                await server.StartAsync(cancellationToken);
                await client.StartAsync(cancellationToken);

                var serverSystem = (ExtendedActorSystem)server.Services.GetRequiredService<ActorSystem>();
                var clientSystem = client.Services.GetRequiredService<ActorSystem>();
                var echo = clientSystem.ActorSelection($"{serverSystem.Provider.DefaultAddress}/user/echo");
                if (clientIsPinned)
                {
                    var reply = await echo.Ask<string>("ping", TimeSpan.FromSeconds(20), cancellationToken);
                    Assert.Equal("echo:ping", reply);
                }
                else
                {
                    await Assert.ThrowsAsync<AskTimeoutException>(() =>
                        echo.Ask<string>("ping", TimeSpan.FromSeconds(5), cancellationToken));
                }

                await client.StopAsync(cancellationToken);
                await server.StopAsync(cancellationToken);
            }
            finally
            {
                folder.Delete(recursive: true);
            }
        }

        [Fact(DisplayName = "Should_RequireClientAuthenticationUsage_When_JsonTlsOptionsOmitMode")]
        public async Task Should_RequireClientAuthenticationUsage_When_JsonTlsOptionsOmitMode()
        {
            using var certificate = TlsTestCertificates.Create("artery-server-only", -60, 60, true,
                TlsTestCertificates.ServerAuth);
            var folder = Directory.CreateTempSubdirectory("akka-artery-tls-mode-");
            var cancellationToken = TestContext.Current.CancellationToken;
            try
            {
                await File.WriteAllBytesAsync(Path.Combine(folder.FullName, "node.pfx"),
                    certificate.Export(X509ContentType.Pfx), cancellationToken);
                using var stream = new MemoryStream(Encoding.UTF8.GetBytes($$"""
                    { "TlsOptions": { "Certificate": { "Folder": {{JsonSerializer.Serialize(folder.FullName)}} } } }
                    """));
                var configuration = new ConfigurationBuilder().AddJsonStream(stream).Build();

                using var serverOnly = CreateTlsHost("artery-server-only", options =>
                {
                    configuration.Bind(options);
                    options.TlsOptions!.Mode = ArteryTlsMode.ServerOnly;
                });
                await serverOnly.StartAsync(cancellationToken);
                await serverOnly.StopAsync(cancellationToken);

                using var defaultMode = CreateTlsHost("artery-default-tls-mode", options => configuration.Bind(options));
                await Assert.ThrowsAsync<ConfigurationException>(() => defaultMode.StartAsync(cancellationToken));
            }
            finally
            {
                folder.Delete(recursive: true);
            }
        }

        private sealed class EchoActor : ReceiveActor
        {
            public EchoActor()
            {
                Receive<string>(s => Sender.Tell("echo:" + s));
            }
        }

        private static AkkaConfigurationBuilder CreateBuilder() =>
            new(new ServiceCollection(), "ArteryHostingTest");

        private static IHost CreateTlsHost(string name, Action<ArteryRemoteOptions> configure, bool withEcho = false) =>
            new HostBuilder().ConfigureServices(services => services.AddAkka(name, (builder, _) =>
            {
                builder.WithArteryRemoting(options =>
                {
                    options.HostName = "127.0.0.1";
                    options.Port = 0;
                    options.BindHostName = "0.0.0.0";
                    options.BindPort = 0;
                    configure(options);
                });
                if (withEcho)
                {
                    builder.WithActors((system, _, _) =>
                        system.ActorOf(Props.Create(() => new EchoActor()), "echo"));
                }
            })).Build();

        private static void ConfigureOptions(ArteryRemoteOptions options)
        {
            options.HostName = "my-pod.my-service";
            options.Port = 25520;
            options.BindHostName = "0.0.0.0";
            options.BindPort = 0;
            options.MaximumFrameSize = 524288;
            options.MaximumLargeFrameSize = 4194304;
            options.LargeMessageDestinations = ["/user/large/*", "/user/bulk/**"];
            options.OutboundMessageQueueSize = 4096;
            options.HandshakeTimeout = TimeSpan.FromSeconds(30.5);
        }

        private static TlsPeerPolicy AcceptAllPolicy() =>
            TlsPeerPolicy.CustomTrust((_, _, _, _, _) => true);

        private static X509Certificate2 CreateCertificate()
        {
            using var key = RSA.Create(2048);
            var request = new CertificateRequest("CN=artery-hosting-test", key, HashAlgorithmName.SHA256,
                RSASignaturePadding.Pkcs1);
            request.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, critical: true));
            return request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-1), DateTimeOffset.UtcNow.AddHours(1));
        }
    }
}

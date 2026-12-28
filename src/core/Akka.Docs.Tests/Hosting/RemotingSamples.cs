//-----------------------------------------------------------------------
// <copyright file="RemotingSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System.Collections.Generic;
using Akka.Actor;
using Akka.Cluster.Hosting;
using Akka.Hosting;
using Akka.IO;
using Akka.Remote.Hosting;
using Akka.Remote.Transport.DotNetty;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace DocsExamples.Hosting.Remoting
{
    /// <summary>
    /// Samples for the "Configuring Akka.Remote With Akka.Hosting" article (docs/articles/hosting/remoting.md).
    /// The host builders only need to compile: none of them is started, so no socket is ever opened.
    /// </summary>
    public static class RemotingHostSamples
    {
        #region remoting-minimal
        public static IHost BuildMinimalHost()
        {
            return new HostBuilder()
                .ConfigureServices((context, services) =>
                {
                    services.AddAkka("MyActorSystem", builder =>
                    {
                        // listen on localhost:8081 - reachable from this machine only
                        builder.WithRemoting(hostname: "localhost", port: 8081);
                    });
                })
                .Build();
        }
        #endregion

        #region remoting-bind-and-advertise
        public static IHost BuildHost(string publicHostName)
        {
            return new HostBuilder()
                .ConfigureServices((context, services) =>
                {
                    services.AddAkka("MyActorSystem", builder =>
                    {
                        builder.WithRemoting(options =>
                        {
                            // the socket: accept connections on every network interface
                            options.HostName = "0.0.0.0";
                            options.Port = 4053;

                            // the address other nodes use to reach this one
                            options.PublicHostName = publicHostName;
                        });
                    });
                })
                .Build();
        }
        #endregion

        #region remoting-from-configuration-host
        public static IHost BuildConfiguredHost(string[] args)
        {
            // CreateDefaultBuilder reads appsettings.json, environment variables and the command line
            return Host.CreateDefaultBuilder(args)
                .ConfigureServices((context, services) =>
                {
                    services.AddAkka("MyActorSystem", (builder, provider) =>
                    {
                        builder.WithRemotingFromConfiguration(context.Configuration);
                    });
                })
                .Build();
        }
        #endregion

        #region remoting-with-clustering
        public static IHost BuildClusteredHost(string publicHostName)
        {
            return new HostBuilder()
                .ConfigureServices((context, services) =>
                {
                    services.AddAkka("MyActorSystem", builder =>
                    {
                        builder
                            .WithRemoting(options =>
                            {
                                options.HostName = "0.0.0.0";
                                options.Port = 4053;
                                options.PublicHostName = publicHostName;
                            })
                            .WithClustering(new ClusterOptions
                            {
                                // must match the seed's advertised address exactly
                                SeedNodes = new[] { "akka.tcp://MyActorSystem@seed-1.mycompany.internal:4053" }
                            });
                    });
                })
                .Build();
        }
        #endregion

        public static AkkaConfigurationBuilder ConfigureFrameSize(AkkaConfigurationBuilder builder, string publicHostName)
        {
            #region remoting-frame-size
            builder.WithRemoting(options =>
            {
                options.HostName = "0.0.0.0";
                options.Port = 4053;
                options.PublicHostName = publicHostName;

                // 1 MB - set the same value on every node
                options.MaxFrameSize = 1024 * 1024;
            });
            #endregion

            return builder;
        }

        public static AkkaConfigurationBuilder ConfigureTls(AkkaConfigurationBuilder builder, string publicHostName)
        {
            #region remoting-tls
            builder.WithRemoting(options =>
            {
                options.HostName = "0.0.0.0";
                options.Port = 4053;
                options.PublicHostName = publicHostName;

                options.EnableSsl = true;

                // a folder of PKCS#12 or PEM files, such as a mounted Kubernetes secret;
                // the node reads it again in the background, so a renewed certificate needs no restart
                options.Ssl.CertificateSource = TlsCertificateSource.FromFolder("/etc/akka/tls", password: null);
            });
            #endregion

            return builder;
        }

        public static AkkaConfigurationBuilder ConfigureTlsWithValidator(AkkaConfigurationBuilder builder, string publicHostName)
        {
            #region remoting-tls-validator
            builder.WithRemoting(options =>
            {
                options.HostName = "0.0.0.0";
                options.Port = 4053;
                options.PublicHostName = publicHostName;

                options.EnableSsl = true;
                options.Ssl.CertificateSource = TlsCertificateSource.FromFolder("/etc/akka/tls", password: null);

                // trust a peer only if its chain is valid and it was issued to one of our nodes
                options.Ssl.CustomValidator = CertificateValidation.Combine(
                    CertificateValidation.ValidateChain(),
                    CertificateValidation.ValidateSubject("CN=akka-node-*"));
            });
            #endregion

            return builder;
        }
    }

    #region remoting-from-configuration
    public static class RemotingConfigurationExtensions
    {
        public static AkkaConfigurationBuilder WithRemotingFromConfiguration(
            this AkkaConfigurationBuilder builder, IConfiguration configuration)
        {
            // RemoteOptions is a plain options class, so it binds straight from IConfiguration;
            // anything the section leaves out keeps the Akka.Remote default
            var options = configuration.GetSection("AkkaSettings:Remote").Get<RemoteOptions>() ?? new RemoteOptions();
            return builder.WithRemoting(options);
        }
    }
    #endregion

    public class RemotingConfigurationSpecs
    {
        #region remoting-config-test
        [Fact]
        public void Remoting_should_advertise_the_configured_public_hostname()
        {
            // the same keys the app reads from appsettings.json or environment variables
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["AkkaSettings:Remote:HostName"] = "0.0.0.0",
                    ["AkkaSettings:Remote:Port"] = "4053",
                    ["AkkaSettings:Remote:PublicHostName"] = "10.1.2.3"
                })
                .Build();

            // builds the configuration without starting an ActorSystem, so no socket is opened
            var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "MyActorSystem")
                .WithRemotingFromConfiguration(configuration);

            var tcp = builder.Configuration.Value.GetConfig("akka.remote.dot-netty.tcp");
            tcp.GetString("hostname").Should().Be("0.0.0.0");
            tcp.GetInt("port").Should().Be(4053);
            tcp.GetString("public-hostname").Should().Be("10.1.2.3");
            builder.ActorRefProvider.Value.Should().BeOfType<ProviderSelection.Remote>();
        }
        #endregion
    }
}

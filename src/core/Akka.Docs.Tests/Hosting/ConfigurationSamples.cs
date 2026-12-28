//-----------------------------------------------------------------------
// <copyright file="ConfigurationSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Hosting;
using Akka.Cluster.Hosting.SBR;
using Akka.Event;
using Akka.Hosting;
using Akka.Remote.Hosting;
using Akka.Serialization;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Xunit;

namespace DocsExamples.Hosting.Configuration
{
    // Samples for docs/articles/hosting/configuration-builder.md and docs/articles/hosting/configuration.md.
    // None of the hosts below is started, and the tests never create an ActorSystem with remoting
    // or clustering, so no socket is ever opened.
    public sealed class PlaceOrder
    {
        public PlaceOrder(string orderId)
        {
            OrderId = orderId;
        }

        public string OrderId { get; }
    }

    public sealed class GetOrderCount
    {
        public static readonly GetOrderCount Instance = new();

        private GetOrderCount()
        {
        }
    }

    public sealed class OrderActor : ReceiveActor
    {
        private readonly HashSet<string> _orders = new();

        public OrderActor()
        {
            Receive<PlaceOrder>(cmd => { _orders.Add(cmd.OrderId); });
            Receive<GetOrderCount>(_ => Sender.Tell(_orders.Count));
        }
    }

    #region custom-extension-methods
    public static class OrderActorConfigurations
    {
        public static AkkaConfigurationBuilder AddOrderActors(this AkkaConfigurationBuilder builder)
        {
            return builder.WithActors((system, registry, resolver) =>
            {
                // resolver.Props lets OrderActor take constructor dependencies from the IServiceProvider
                var orders = system.ActorOf(resolver.Props<OrderActor>(), "orders");
                registry.Register<OrderActor>(orders);
            });
        }
    }
    #endregion

    public static class ConfigurationBuilderProgram
    {
        #region program-shape
        public static IHost BuildHost(string[] args)
        {
            var builder = Host.CreateApplicationBuilder(args);

            builder.Services.AddAkka("OrdersSystem", akka =>
            {
                akka
                    .ConfigureLoggers(logging =>
                    {
                        logging.LogLevel = LogLevel.InfoLevel;
                        logging.ClearLoggers();
                        logging.AddLoggerFactory();
                    })
                    .WithRemoting(hostname: "0.0.0.0", port: 8081, publicHostname: "orders-1.internal")
                    .WithClustering(new ClusterOptions
                    {
                        Roles = new[] { "orders" },
                        SeedNodes = new[] { "akka.tcp://OrdersSystem@orders-1.internal:8081" },
                        SplitBrainResolver = new KeepMajorityOption()
                    })
                    .AddOrderActors()
                    .AddStartup(async (system, registry) =>
                    {
                        // runs once, after every WithActors delegate has finished
                        var orders = await registry.GetAsync<OrderActor>();
                        system.Log.Info("Order processing started at {0}", orders.Path);
                    });
            });

            return builder.Build();
        }
        #endregion
    }

    #region extension-method-test
    public class OrderActorConfigurationSpecs : Akka.Hosting.TestKit.TestKit
    {
        public OrderActorConfigurationSpecs() : base(nameof(OrderActorConfigurationSpecs))
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            // the same extension method the production host calls
            builder
                .AddOrderActors()
                .AddStartup(async (system, registry) =>
                {
                    var orders = await registry.GetAsync<OrderActor>();
                    orders.Tell(new PlaceOrder("order-1"));
                });
        }

        [Fact]
        public async Task Startup_task_should_run_after_the_actors_start()
        {
            var orders = await ActorRegistry.GetAsync<OrderActor>();

            var count = await orders.Ask<int>(GetOrderCount.Instance, TimeSpan.FromSeconds(3));

            count.Should().Be(1);
        }
    }
    #endregion

    public static class HoconInteropSamples
    {
        #region add-hocon-string
        public static AkkaConfigurationBuilder AddReportingDispatcher(this AkkaConfigurationBuilder builder)
        {
            // a dispatcher has no typed Akka.Hosting option, so it stays in HOCON
            return builder.AddHocon(@"
                reporting-dispatcher {
                    type = ForkJoinDispatcher
                    throughput = 30
                    dedicated-thread-pool.thread-count = 2
                }", HoconAddMode.Append);
        }
        #endregion

        #region add-hocon-file
        public static AkkaConfigurationBuilder AddLegacyHocon(this AkkaConfigurationBuilder builder)
        {
            // resolve against the application folder, not the process working directory
            var path = Path.Combine(AppContext.BaseDirectory, "akka.conf");

            // Append: anything the typed With* calls set wins over the file
            return builder.AddHoconFile(path, HoconAddMode.Append);
        }
        #endregion
    }

    public class HoconAddModeSpecs
    {
        #region hocon-add-mode-test
        [Fact]
        public void Prepend_should_override_and_Append_should_only_fill_gaps()
        {
            // builds the configuration without starting an ActorSystem
            var config = new AkkaConfigurationBuilder(new ServiceCollection(), "OrdersSystem")
                .AddHocon("akka.actor.ask-timeout = 10s", HoconAddMode.Prepend)
                .AddHocon("akka.actor.ask-timeout = 30s\nakka.actor.creation-timeout = 15s", HoconAddMode.Append)
                .AddHocon("akka.actor.ask-timeout = 5s", HoconAddMode.Prepend)
                .Configuration.Value;

            // the last Prepend wins
            config.GetTimeSpan("akka.actor.ask-timeout").Should().Be(TimeSpan.FromSeconds(5));

            // the Append lost on ask-timeout, but nobody else set creation-timeout
            config.GetTimeSpan("akka.actor.creation-timeout").Should().Be(TimeSpan.FromSeconds(15));
        }
        #endregion

        #region typed-vs-hocon-test
        [Fact]
        public void Typed_calls_should_beat_appended_hocon_but_not_a_later_prepend()
        {
            var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "OrdersSystem")
                // for example, an old akka.conf loaded with AddHoconFile(path, HoconAddMode.Append)
                .AddHocon("akka.remote.dot-netty.tcp.port = 9000", HoconAddMode.Append)
                .WithRemoting(hostname: "localhost", port: 8081);

            builder.Configuration.Value.GetInt("akka.remote.dot-netty.tcp.port").Should().Be(8081);

            // a Prepend beats everything added before it, typed calls included
            builder.AddHocon("akka.remote.dot-netty.tcp.port = 9001", HoconAddMode.Prepend);

            builder.Configuration.Value.GetInt("akka.remote.dot-netty.tcp.port").Should().Be(9001);
        }
        #endregion
    }

    #region custom-serializer
    public sealed class OrderPlaced
    {
        public OrderPlaced(string orderId)
        {
            OrderId = orderId;
        }

        public string OrderId { get; }
    }

    public sealed class OrderEventSerializer : SerializerWithStringManifest
    {
        private const string OrderPlacedManifest = "OP";

        public OrderEventSerializer(ExtendedActorSystem system) : base(system)
        {
        }

        // identifiers 0-100 are reserved for Akka.NET's own serializers
        public override int Identifier => 1042;

        public override string Manifest(object o) => o switch
        {
            OrderPlaced _ => OrderPlacedManifest,
            _ => throw new ArgumentException($"Cannot serialize {o.GetType()}", nameof(o))
        };

        public override byte[] ToBinary(object obj) => obj switch
        {
            OrderPlaced placed => Encoding.UTF8.GetBytes(placed.OrderId),
            _ => throw new ArgumentException($"Cannot serialize {obj.GetType()}", nameof(obj))
        };

        public override object FromBinary(byte[] bytes, string manifest) => manifest switch
        {
            OrderPlacedManifest => new OrderPlaced(Encoding.UTF8.GetString(bytes)),
            _ => throw new ArgumentException($"Unknown manifest {manifest}", nameof(manifest))
        };
    }
    #endregion

    #region with-custom-serializer
    public static class OrderSerializationConfigurations
    {
        public static AkkaConfigurationBuilder AddOrderSerialization(this AkkaConfigurationBuilder builder)
        {
            return builder.WithCustomSerializer(
                serializerIdentifier: "order-events",
                boundTypes: new[] { typeof(OrderPlaced) },
                serializerFactory: system => new OrderEventSerializer(system));
        }
    }
    #endregion

    #region custom-serializer-test
    public class OrderSerializationSpecs : Akka.Hosting.TestKit.TestKit
    {
        public OrderSerializationSpecs() : base(nameof(OrderSerializationSpecs))
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder.AddOrderSerialization();
        }

        [Fact]
        public void OrderPlaced_should_round_trip_through_the_registered_serializer()
        {
            var message = new OrderPlaced("order-1");

            var serializer = Sys.Serialization.FindSerializerFor(message);
            serializer.Should().BeOfType<OrderEventSerializer>();

            var bytes = serializer.ToBinary(message);
            var manifest = ((SerializerWithStringManifest)serializer).Manifest(message);
            var copy = (OrderPlaced)Sys.Serialization.Deserialize(bytes, serializer.Identifier, manifest);

            copy.OrderId.Should().Be("order-1");
        }
    }
    #endregion

    #region settings-class
    public sealed class AkkaSettings
    {
        // Akka.Hosting's option types are plain classes, so they bind like any other settings
        public RemoteOptions Remote { get; set; } = new();

        public ClusterOptions Cluster { get; set; } = new();
    }
    #endregion

    #region settings-validation
    public sealed class AkkaSettingsValidator : IValidateOptions<AkkaSettings>
    {
        public ValidateOptionsResult Validate(string name, AkkaSettings options)
        {
            var errors = new List<string>();

            if (options.Remote.Port is null or < 0 or > 65535)
                errors.Add("AkkaSettings:Remote:Port must be set to a value between 0 and 65535");

            foreach (var seed in options.Cluster.SeedNodes ?? Array.Empty<string>())
            {
                if (!Address.TryParse(seed, out _))
                    errors.Add($"AkkaSettings:Cluster:SeedNodes contains an invalid address: '{seed}'");
            }

            return errors.Count == 0
                ? ValidateOptionsResult.Success
                : ValidateOptionsResult.Fail(errors);
        }
    }
    #endregion

    #region settings-registration
    public static class AkkaSettingsExtensions
    {
        public static IServiceCollection AddAkkaSettings(this IServiceCollection services)
        {
            services.AddSingleton<IValidateOptions<AkkaSettings>, AkkaSettingsValidator>();
            services.AddOptionsWithValidateOnStart<AkkaSettings>()
                .BindConfiguration("AkkaSettings");

            return services;
        }

        public static AkkaConfigurationBuilder WithAkkaSettings(this AkkaConfigurationBuilder builder,
            AkkaSettings settings)
        {
            return builder
                .WithRemoting(settings.Remote)
                .WithClustering(settings.Cluster);
        }
    }
    #endregion

    public static class OptionsProgram
    {
        #region options-program
        public static IHost BuildHost(string[] args)
        {
            // reads appsettings.json, appsettings.{Environment}.json and environment variables
            var builder = Host.CreateApplicationBuilder(args);

            builder.Services.AddAkkaSettings();
            builder.Services.AddAkka("OrdersSystem", (akka, serviceProvider) =>
            {
                var settings = serviceProvider.GetRequiredService<IOptions<AkkaSettings>>().Value;

                akka
                    .WithAkkaSettings(settings)
                    .AddOrderActors();
            });

            return builder.Build();
        }
        #endregion
    }

    public static class HostBuilderSourcesProgram
    {
        #region host-builder-sources
        public static IHost BuildHost()
        {
            var hostBuilder = new HostBuilder();

            // a bare HostBuilder has no configuration sources until you add them
            hostBuilder.ConfigureAppConfiguration((context, builder) =>
            {
                builder
                    .AddJsonFile("appsettings.json", optional: true)
                    .AddJsonFile($"appsettings.{context.HostingEnvironment.EnvironmentName}.json", optional: true)
                    .AddEnvironmentVariables();
            });

            hostBuilder.ConfigureServices((context, services) =>
            {
                services.AddAkkaSettings();
                services.AddAkka("OrdersSystem", (akka, serviceProvider) =>
                {
                    var settings = serviceProvider.GetRequiredService<IOptions<AkkaSettings>>().Value;
                    akka.WithAkkaSettings(settings);
                });
            });

            return hostBuilder.Build();
        }
        #endregion
    }

    public class AkkaSettingsSpecs
    {
        private static ServiceProvider BuildServices(Dictionary<string, string> values)
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(values)
                .Build();

            return new ServiceCollection()
                .AddSingleton<IConfiguration>(configuration)
                .AddAkkaSettings()
                .BuildServiceProvider();
        }

        #region settings-test
        [Fact]
        public void AkkaSettings_should_bind_and_flow_into_the_builder()
        {
            // the same keys the app reads from appsettings.json or AkkaSettings__* environment variables
            using var services = BuildServices(new Dictionary<string, string>
            {
                ["AkkaSettings:Remote:HostName"] = "0.0.0.0",
                ["AkkaSettings:Remote:Port"] = "8081",
                ["AkkaSettings:Remote:PublicHostName"] = "orders-1.internal",
                ["AkkaSettings:Cluster:Roles:0"] = "orders",
                ["AkkaSettings:Cluster:SeedNodes:0"] = "akka.tcp://OrdersSystem@orders-1.internal:8081"
            });

            var settings = services.GetRequiredService<IOptions<AkkaSettings>>().Value;

            // builds the configuration without starting an ActorSystem, so nothing listens on 8081
            var config = new AkkaConfigurationBuilder(new ServiceCollection(), "OrdersSystem")
                .WithAkkaSettings(settings)
                .Configuration.Value;

            config.GetInt("akka.remote.dot-netty.tcp.port").Should().Be(8081);
            config.GetString("akka.remote.dot-netty.tcp.public-hostname").Should().Be("orders-1.internal");
            config.GetStringList("akka.cluster.roles").Should().Equal("orders");
            config.GetStringList("akka.cluster.seed-nodes")
                .Should().Equal("akka.tcp://OrdersSystem@orders-1.internal:8081");
        }
        #endregion

        [Fact]
        public void AkkaSettings_should_reject_an_invalid_seed_node()
        {
            using var services = BuildServices(new Dictionary<string, string>
            {
                ["AkkaSettings:Remote:Port"] = "8081",
                ["AkkaSettings:Cluster:SeedNodes:0"] = "orders-1.internal"
            });

            Action read = () => _ = services.GetRequiredService<IOptions<AkkaSettings>>().Value;

            read.Should().Throw<OptionsValidationException>();
        }
    }

    public static class HoconAdapterSamples
    {
        #region hocon-adapter
        public static IHost BuildHost(string[] args)
        {
            var builder = Host.CreateApplicationBuilder(args);

            builder.Services.AddAkka("OrdersSystem", (akka, serviceProvider) =>
            {
                var configuration = serviceProvider.GetRequiredService<IConfiguration>();

                akka
                    .WithRemoting(hostname: "0.0.0.0", port: 8081)
                    .WithClustering(new ClusterOptions { Roles = new[] { "orders" } })
                    // added last with Prepend, so akka:* keys from appsettings.json
                    // and AKKA__* environment variables override everything above
                    .AddHocon(configuration.GetSection("akka"), HoconAddMode.Prepend);
            });

            return builder.Build();
        }
        #endregion

        #region hocon-adapter-preserve-case
        public static AkkaConfigurationBuilder AddCaseSensitiveHocon(this AkkaConfigurationBuilder builder,
            IConfiguration configuration)
        {
            // normalizeKeys: false keeps key casing, so every key must already be valid HOCON
            return builder.AddHocon(configuration.GetSection("akka"), HoconAddMode.Prepend, normalizeKeys: false);
        }
        #endregion
    }

    public class HoconAdapterSpecs
    {
        #region env-var-adapter-test
        [Fact]
        public void Environment_variables_should_become_akka_hocon()
        {
            // a unique prefix keeps this test away from any real AKKA__ variables on the machine
            const string prefix = "DOCS_HOCON_ADAPTER_";
            var variables = new Dictionary<string, string>
            {
                [prefix + "AKKA__ACTOR__TELEMETRY__ENABLED"] = "true",
                [prefix + "AKKA__REMOTE__DOT_NETTY__TCP__PUBLIC_HOSTNAME"] = "orders-1.internal",
                [prefix + "AKKA__CLUSTER__SEED_NODES__0"] = "akka.tcp://OrdersSystem@orders-1.internal:4055",
                [prefix + "AKKA__CLUSTER__SEED_NODES__1"] = "akka.tcp://OrdersSystem@orders-2.internal:4055",
                [prefix + "AKKA__CLUSTER__SEED_NODE_TIMEOUT"] = "5s"
            };

            try
            {
                foreach (var variable in variables)
                    Environment.SetEnvironmentVariable(variable.Key, variable.Value);

                var configuration = new ConfigurationBuilder()
                    .AddEnvironmentVariables(prefix)
                    .Build();

                var config = new AkkaConfigurationBuilder(new ServiceCollection(), "OrdersSystem")
                    .AddHocon(configuration.GetSection("akka"), HoconAddMode.Prepend)
                    .Configuration.Value;

                // "__" nests, keys are lower-cased, "_" becomes "-"
                config.GetBoolean("akka.actor.telemetry.enabled").Should().BeTrue();
                config.GetString("akka.remote.dot-netty.tcp.public-hostname").Should().Be("orders-1.internal");

                // children named 0, 1, ... become a HOCON array
                config.GetStringList("akka.cluster.seed-nodes").Should().Equal(
                    "akka.tcp://OrdersSystem@orders-1.internal:4055",
                    "akka.tcp://OrdersSystem@orders-2.internal:4055");

                config.GetTimeSpan("akka.cluster.seed-node-timeout").Should().Be(TimeSpan.FromSeconds(5));
            }
            finally
            {
                foreach (var variable in variables)
                    Environment.SetEnvironmentVariable(variable.Key, null);
            }
        }
        #endregion
    }
}

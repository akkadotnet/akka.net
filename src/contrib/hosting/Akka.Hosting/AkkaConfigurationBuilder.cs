#nullable enable
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Annotations;
using Akka.Configuration;
using Akka.DependencyInjection;
using Akka.Hosting.HealthChecks;
using Akka.Hosting.Logging;
using Akka.Serialization;
using Akka.Util;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;

namespace Akka.Hosting
{
    /// <summary>
    /// Delegate used to configure how to merge new HOCON in with the previous HOCON
    /// that has already been added to the <see cref="AkkaConfigurationBuilder"/>.
    /// </summary>
    public delegate Config HoconConfigurator(Config currentConfig, Config configToAdd);

    /// <summary>
    /// Describes how to add a new <see cref="Config"/> section to our existing HOCON.
    /// </summary>
    public enum HoconAddMode
    {
        /// <summary>
        /// Appends this HOCON to the back as a fallback.
        /// </summary>
        Append,

        /// <summary>
        /// Prepend this HOCON to the front, overriding current values without deleting them.
        /// </summary>
        Prepend,

        /// <summary>
        /// Replace all current HOCON with this HOCON instead.
        /// </summary>
        /// <remarks>
        /// WARNING: this is a destructive action. If you are writing a plugin or extension, never
        /// call a method with this value directly. Always allow the user to choose. 
        /// </remarks>
        Replace
    }

    /// <summary>
    /// Delegate used to instantiate <see cref="IActorRef"/>s once the <see cref="ActorSystem"/> has booted.
    /// </summary>
    public delegate Task ActorStarter(ActorSystem system, IActorRegistry registry);
    
    public delegate Task ActorStarterWithResolver(ActorSystem system, IActorRegistry registry, IDependencyResolver resolver);

    public delegate Task StartupTask(ActorSystem system, IActorRegistry registry);
    
    public sealed class AkkaConfigurationBuilder
    {
        internal readonly string ActorSystemName;
        internal readonly IServiceCollection ServiceCollection;
        // in registration order: a later registration wins over an earlier one
        internal readonly List<Func<ExtendedActorSystem, SerializerDetails>> Serializers = new();
        
        // we use a name / registration dictionary to make health check registrations unique by name
        internal readonly Dictionary<string, AkkaHealthCheckRegistration> HealthChecks = new();
        // extension id types in registration order, each with the factory that creates it at ActorSystem build time
        internal readonly List<(Type Type, Func<IExtensionId> Create)> Extensions = new();

        /// <summary>
        /// INTERNAL API.
        /// 
        /// <para>
        /// Do NOT modify this field directly. This field is exposed only for testing purposes and is subject to change in the future.
        /// </para>
        /// Use the provided <see cref="AddSetup"/> method instead.
        /// </summary>
        [InternalApi]
        public readonly HashSet<Setup> Setups = new();
        
        /// <summary>
        /// The currently configured <see cref="ProviderSelection"/>.
        /// </summary>
        public Option<ProviderSelection> ActorRefProvider { get; private set; } = Option<ProviderSelection>.None;

        /// <summary>
        /// The current HOCON configuration.
        /// </summary>
        public Option<Config> Configuration { get; private set; } = Option<Config>.None;

        /// <summary>
        /// INTERNAL API.
        ///
        /// Used to hold a reference to the <see cref="Sys"/> being started.
        /// </summary>
        internal Option<ActorSystem> Sys { get; set; } = Option<ActorSystem>.None;

        private readonly List<ActorStarter> _actorStarters = new();
        private readonly List<StartupTask> _startupTasks = new();
        private HashSet<string>? _remotingConfigurationMethods;
        private bool _complete;

        public AkkaConfigurationBuilder(IServiceCollection serviceCollection, string actorSystemName)
        {
            ServiceCollection = serviceCollection;
            ActorSystemName = actorSystemName;
        }

        internal AkkaConfigurationBuilder AddSetup(Setup setup)
        {
            if (_complete) return this;

            // we will recreate our own BootstrapSetup later - just extract the parts for now.
            if (setup is BootstrapSetup bootstrapSetup)
            {
                if (bootstrapSetup.Config.HasValue)
                    Configuration = Configuration.HasValue
                        ? Configuration.FlatSelect<Config>(c => bootstrapSetup.Config.Value.WithFallback(c))
                        : bootstrapSetup.Config;
                // a BootstrapSetup that carries only config must not clear a provider chosen earlier
                if (bootstrapSetup.ActorRefProvider.HasValue)
                    ActorRefProvider = bootstrapSetup.ActorRefProvider;
                return this;
            }

            // don't apply the diSetup
            if (setup is DependencyResolverSetup)
            {
                return this;
            }

            Setups.Add(setup);
            return this;
        }

        internal AkkaConfigurationBuilder WithActorRefProvider(ProviderSelection provider)
        {
            if (provider == null)
                throw new ArgumentNullException(nameof(provider));
            if (_complete) return this;
            ActorRefProvider = provider;
            return this;
        }

        internal void RegisterRemotingConfiguration(string methodName)
        {
            if (_complete) return;
            (_remotingConfigurationMethods ??= new(StringComparer.Ordinal)).Add(methodName);
        }

        internal AkkaConfigurationBuilder AddHoconConfiguration(HoconConfigurator configurator, Config newHocon)
        {
            if (newHocon == null)
                throw new ArgumentNullException(nameof(newHocon));
            if (configurator == null)
                throw new ArgumentNullException(nameof(configurator));

            if (_complete) return this;
            Configuration = configurator(Configuration.GetOrElse(Config.Empty), newHocon);
            return this;
        }

        internal AkkaConfigurationBuilder AddHoconConfiguration(Config newHocon, HoconAddMode addMode)
        {
            return addMode switch
            {
                HoconAddMode.Append => AddHoconConfiguration((config, add) => config.WithFallback(add), newHocon),
                HoconAddMode.Prepend => AddHoconConfiguration((config, add) => add.WithFallback(config), newHocon),
                HoconAddMode.Replace => AddHoconConfiguration((_, add) => add, newHocon),
                _ => throw new ArgumentOutOfRangeException(nameof(addMode), addMode, null)
            };
        }

        private static ActorStarter ToAsyncStarter(Action<ActorSystem, IActorRegistry> nonAsyncStarter)
        {
            Task Starter(ActorSystem f, IActorRegistry registry)
            {
                nonAsyncStarter(f, registry);
                return Task.CompletedTask;
            }

            return Starter;
        }

        private static ActorStarter ToAsyncStarter(
            Action<ActorSystem, IActorRegistry, IDependencyResolver> nonAsyncStarter)
        {
            Task Starter(ActorSystem f, IActorRegistry registry)
            {
                nonAsyncStarter(f, registry, DependencyResolver.For(f).Resolver);
                return Task.CompletedTask;
            }

            return Starter;
        }
        
        private static StartupTask ToAsyncStartup(Action<ActorSystem, IActorRegistry> nonAsyncStartup)
        {
            Task Startup(ActorSystem f, IActorRegistry registry)
            {
                nonAsyncStartup(f, registry);
                return Task.CompletedTask;
            }

            return Startup;
        }

        public AkkaConfigurationBuilder StartActors(Action<ActorSystem, IActorRegistry> starter)
        {
            if (_complete) return this;
            _actorStarters.Add(ToAsyncStarter(starter));
            return this;
        }
        
        public AkkaConfigurationBuilder StartActors(Action<ActorSystem, IActorRegistry, IDependencyResolver> starter)
        {
            if (_complete) return this;
            _actorStarters.Add(ToAsyncStarter(starter));
            return this;
        }

        public AkkaConfigurationBuilder StartActors(ActorStarter starter)
        {
            if (_complete) return this;
            _actorStarters.Add(starter);
            return this;
        }
        
        public AkkaConfigurationBuilder StartActors(ActorStarterWithResolver starter)
        {
            if (_complete) return this;

            Task Starter1(ActorSystem f, IActorRegistry registry) => starter(f, registry, DependencyResolver.For(f).Resolver);

            _actorStarters.Add(Starter1);
            return this;
        }

        /// <summary>
        /// Adds a <see cref="StartupTask"/> delegate that will be executed exactly once for application initialization
        /// once the <see cref="ActorSystem"/> and all actors is started in this process.
        /// </summary>
        /// <param name="startupTask">A <see cref="StartupTask"/> delegate that will be run after all actors
        /// have been instantiated.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        public AkkaConfigurationBuilder AddStartup(Action<ActorSystem, IActorRegistry> startupTask)
        {
            if (_complete) return this;
            _startupTasks.Add(ToAsyncStartup(startupTask));
            return this;
        }

        /// <summary>
        /// Adds a <see cref="StartupTask"/> delegate that will be executed exactly once for application initialization
        /// once the <see cref="ActorSystem"/> and all actors is started in this process.
        /// </summary>
        /// <param name="startupTask">A <see cref="StartupTask"/> delegate that will be run after all actors
        /// have been instantiated.</param>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        public AkkaConfigurationBuilder AddStartup(StartupTask startupTask)
        {
            if (_complete) return this;
            _startupTasks.Add(startupTask);
            return this;
        }
        
        /// <summary>
        /// Registers a serializer and its message type bindings using a factory.
        /// </summary>
        /// <param name="factory">Creates the serializer and its message type bindings for the actor system.</param>
        /// <remarks>
        /// When two registrations bind the same type, the last one wins. Every <c>WithCustomSerializer</c> registration
        /// wins over a <see cref="SerializationSetup"/> added with <c>AddSetup</c>, whichever was called first. The
        /// setup's other types keep their serializers. Serializer ids must be unique: if two serializers share an id,
        /// only the last one reads messages with that id.
        /// </remarks>
        /// <returns>This builder for further configuration.</returns>
        /// <exception cref="ArgumentNullException">The factory is null.</exception>
        public AkkaConfigurationBuilder WithCustomSerializer(Func<ExtendedActorSystem, SerializerDetails> factory)
        {
            if (factory is null)
                throw new ArgumentNullException(nameof(factory));

            // registering the same factory again moves it to the end, so it's still only invoked once
            Serializers.Remove(factory);
            Serializers.Add(factory);
            return this;
        }

        /// <summary>
        /// Registers a serializer through its <see cref="ISerializerDetailsFactory.CreateSerializerDetails"/>
        /// factory. Serializers generated by Akka.Serialization.V2 implement <see cref="ISerializerDetailsFactory"/>.
        /// </summary>
        /// <remarks>
        /// This is equivalent to <c>WithCustomSerializer(TSerializer.CreateSerializerDetails)</c>. F# can't pass a
        /// method name as a delegate argument, so F# code calls <c>WithCustomSerializer&lt;TSerializer&gt;()</c>.
        /// </remarks>
        /// <typeparam name="TSerializer">The serializer type.</typeparam>
        /// <returns>This builder for further configuration.</returns>
        public AkkaConfigurationBuilder WithCustomSerializer<TSerializer>()
            where TSerializer : Serializer, ISerializerDetailsFactory
            => WithCustomSerializer(TSerializer.CreateSerializerDetails);

        public AkkaConfigurationBuilder WithCustomSerializer(
            string serializerIdentifier, IEnumerable<Type> boundTypes,
            Func<ExtendedActorSystem, Serializer> serializerFactory)
        {
            var bindings = boundTypes.ToImmutableHashSet();
            return WithCustomSerializer(system =>
                SerializerDetails.Create(serializerIdentifier, serializerFactory(system), bindings));
        }

        /// <summary>
        /// Adds a list of Akka.NET extensions that will be started automatically when the <see cref="ActorSystem"/>
        /// starts up.
        /// </summary>
        /// <example>
        /// <code>
        /// // Starts distributed pub-sub, cluster metrics, and cluster bootstrap extensions at start-up
        /// builder.WithExtensions(
        ///     typeof(DistributedPubSubExtensionProvider),
        ///     typeof(ClusterMetricsExtensionProvider),
        ///     typeof(ClusterBootstrapProvider));
        /// </code>
        /// </example>
        /// <param name="extensions">An array of extension providers that will be automatically started
        /// when the <see cref="ActorSystem"/> starts</param>
        /// <returns>This <see cref="AkkaConfigurationBuilder"/> instance, for fluent building pattern</returns>
        [RequiresUnreferencedCode("Creates each extension id from a runtime Type, whose constructor the trimmer may remove. Use WithExtension<T>() instead.")]
        public AkkaConfigurationBuilder WithExtensions(params Type[] extensions)
        {
            foreach (var extension in extensions)
            {
                if (!typeof(IExtensionId).IsAssignableFrom(extension))
                    throw new ConfigurationException($"Type must extends {nameof(IExtensionId)}: [{extension.FullName}]");
                
                var typeInfo = extension.GetTypeInfo();
                if (typeInfo.IsAbstract || !typeInfo.IsClass)
                    throw new ConfigurationException("Type class must not be abstract or static");
                
                AddExtension(extension, () => (IExtensionId)Activator.CreateInstance(extension)!);
            }
            return this;
        }

        /// <summary>
        /// Adds an Akka.NET extension that will be started automatically when the <see cref="ActorSystem"/> starts up.
        /// It is passed to the <see cref="ActorSystem"/> through an <see cref="ExtensionsSetup"/>, not <c>akka.extensions</c>.
        /// </summary>
        /// <typeparam name="T">The extension id (provider) type.</typeparam>
        /// <returns>This <see cref="AkkaConfigurationBuilder"/> instance, for fluent building pattern</returns>
        public AkkaConfigurationBuilder WithExtension<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] T>() where T : IExtensionId
        {
            var typeInfo = typeof(T).GetTypeInfo();
            if (typeInfo.IsAbstract || !typeInfo.IsClass)
                throw new ConfigurationException("Type class must not be abstract or static");

            AddExtension(typeof(T), static () => Activator.CreateInstance<T>());
            return this;
        }

        private void AddExtension(Type type, Func<IExtensionId> factory)
        {
            if (Extensions.All(e => e.Type != type))
                Extensions.Add((type, factory));
        }

        private static IExtensionId CreateExtensionId((Type Type, Func<IExtensionId> Create) extension)
        {
            try
            {
                return extension.Create();
            }
            catch (Exception ex)
            {
                // name the extension; a bare TargetInvocationException from DI does not
                throw new ConfigurationException($"Failed to create extension [{extension.Type.FullName}]", ex);
            }
        }

        /// <summary>
        /// Registers an <see cref="AkkaHealthCheckRegistration"/> with the <see cref="AkkaConfigurationBuilder"/>.
        /// </summary>
        /// <param name="registration">The health check registration.</param>
        public AkkaConfigurationBuilder WithHealthCheck(AkkaHealthCheckRegistration registration)
        {
            HealthChecks[registration.Name] = registration;
            return this;
        }
        
        /// <summary>
        /// Registers a DI-resolved health check with the <see cref="AkkaConfigurationBuilder"/>.
        /// The health check type must be registered in the DI container.
        /// </summary>
        /// <param name="name">The healthcheck name.</param>
        /// <param name="failureStatus">
        /// The <see cref="HealthStatus"/> that should be reported upon failure of the health check. If the provided value
        /// is <c>null</c>, then <see cref="HealthStatus.Unhealthy"/> will be reported.
        /// </param>
        /// <param name="tags">A list of tags that can be used for filtering health checks.</param>
        /// <param name="timeout">An optional <see cref="TimeSpan"/> representing the timeout of the check.</param>
        /// <typeparam name="T">The type of the health check that implements <see cref="IAkkaHealthCheck"/>.</typeparam>
        /// <returns>The same <see cref="AkkaConfigurationBuilder"/> instance originally passed in.</returns>
        // flows into ActivatorUtilities.GetServiceOrCreateInstance<T>, which needs PublicConstructors
        public AkkaConfigurationBuilder WithHealthCheck<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(
            string name, HealthStatus? failureStatus = null,
            IEnumerable<string>? tags = null, TimeSpan? timeout = null) where T : class, IAkkaHealthCheck
        {
            // Create a health check instance that will be resolved from DI when needed
            var registration = new AkkaHealthCheckRegistration(name, GetServiceOrCreateInstance, failureStatus, tags, timeout);
            
            HealthChecks[registration.Name] = registration;
            return this;
            
            static T GetServiceOrCreateInstance(IServiceProvider sp) => ActivatorUtilities.GetServiceOrCreateInstance<T>(sp);
        }
        
        internal void Bind()
        {
            // register as singleton - not interested in supporting multi-Sys use cases
            ServiceCollection.AddSingleton(ActorSystemFactory());

            ServiceCollection.AddSingleton<ActorRegistry>(sp =>
            {
                return ActorRegistry.For(sp.GetRequiredService<ActorSystem>());
            });
            
            ServiceCollection.AddSingleton<IActorRegistry>(sp =>
            {
                return sp.GetRequiredService<ActorRegistry>();
            });
            
            ServiceCollection.AddSingleton<IReadOnlyActorRegistry>(sp =>
            {
                return sp.GetRequiredService<ActorRegistry>();
            });

            ServiceCollection.AddSingleton(typeof(IRequiredActor<>), typeof(RequiredActor<>));

            // Automatically register all Akka.NET health checks with the HealthCheckServiceOptions
            ServiceCollection.AddOptions<HealthCheckServiceOptions>()   // creates an OptionsBuilder
                .PostConfigure<AkkaConfigurationBuilder>((opts, akka) =>
                {
                    // Ensure the user’s builder delegate has run
                    // and health checks are available on `akka`
                    foreach (var reg in akka.HealthChecks.Select(h => h.Value.ToHealthCheckRegistration()))
                        opts.Registrations.Add(reg);
                });
        }

        private static Func<IServiceProvider, ActorSystem> ActorSystemFactory()
        {
            return sp =>
            {
                var config = sp.GetRequiredService<AkkaConfigurationBuilder>();
                if (config._remotingConfigurationMethods is { Count: > 1 } methods)
                    throw new InvalidOperationException(
                        $"An actor system supports one remoting transport. Keep only one of {string.Join(" and ", methods.Order(StringComparer.Ordinal))}.");

                /*
                 * Build setups
                 */
                
                // check to see if we need a LoggerSetup
                var hasLoggerSetup = config.Setups.Any(c => c is LoggerFactorySetup);
                if (!hasLoggerSetup)
                {
                    var logger = sp.GetService<ILoggerFactory>();
                    
                    // on the off-chance that we're not running with ILogger support enabled
                    // (should be a rare case that only comes up during testing)
                    if (logger != null) 
                    {
                        var loggerSetup = new LoggerFactorySetup(logger);
                        config.AddSetup(loggerSetup);
                    }
                }
                
                var diSetup = DependencyResolverSetup.Create(sp);
                var bootstrapSetup = BootstrapSetup.Create().WithConfig(config.Configuration.GetOrElse(Config.Empty));
                if (config.ActorRefProvider.HasValue) // only set the provider when explicitly required
                {
                    bootstrapSetup = bootstrapSetup.WithActorRefProvider(config.ActorRefProvider.Value);
                }

                var actorSystemSetup = bootstrapSetup.And(diSetup);
                foreach (var setup in config.Setups)
                {
                    actorSystemSetup = actorSystemSetup.And(setup);
                }

                /* check to see if we have any custom serializers that need to be registered */
                if (config.Serializers.Count > 0)
                {
                    // And() replaces a setup of the same type, so the user's SerializationSetup has to be merged in
                    var userSetup = actorSystemSetup.Get<SerializationSetup>();
                    var serializationSetup = SerializationSetup.Create(system =>
                    {
                        // core accepts a setup that returns null, so this has to as well
                        var userDetails = (userSetup.HasValue ? userSetup.Value.CreateSerializers(system) : null)
                            ?? ImmutableHashSet<SerializerDetails>.Empty;
                        return InRegistrationOrder(userDetails.Concat(config.Serializers.Select(factory => factory(system))));
                    });

                    actorSystemSetup = actorSystemSetup.And(serializationSetup);
                }

                // auto-started extensions go in as ids, not type names in akka.extensions; keep any ExtensionsSetup the user added
                if (config.Extensions.Count > 0)
                {
                    var userIds = actorSystemSetup.Get<ExtensionsSetup>().Select(s => s.ExtensionIds).GetOrElse(Array.Empty<IExtensionId>());
                    actorSystemSetup = actorSystemSetup.And(
                        ExtensionsSetup.Create(config.Extensions.Select(CreateExtensionId).Concat(userIds)));
                }

                /*
                 * Start ActorSystem
                 */
                var sys = ActorSystem.Create(config.ActorSystemName, actorSystemSetup);

                return sys;
            };
        }

        /// <summary>
        /// Core applies <see cref="SerializationSetup"/> entries in enumeration order and the last one wins. An
        /// <see cref="ImmutableHashSet{T}"/> enumerates by hash code, so use each entry's position as its hash code.
        /// </summary>
        private static ImmutableHashSet<SerializerDetails> InRegistrationOrder(IEnumerable<SerializerDetails> details)
        {
            var positions = new Dictionary<SerializerDetails, int>();
            var position = 0;
            foreach (var entry in details)
                positions[entry] = position++;

            return positions.Keys.ToImmutableHashSet(
                EqualityComparer<SerializerDetails>.Create(ReferenceEquals, entry => positions.GetValueOrDefault(entry, -1)));
        }

        internal Task<ActorSystem> StartAsync(IServiceProvider sp)
        {
            return StartAsync(sp.GetRequiredService<ActorSystem>());
        }

        internal async Task<ActorSystem> StartAsync(ActorSystem sys)
        {
            if (_complete) return sys;
            _complete = true;

            /*
             * Start Actors
             */

            var registry = ActorRegistry.For(sys);

            // No ConfigureAwait(false) here: on a UI thread, every callback has to run on that thread so it can
            // create actors that use akka.actor.synchronized-dispatcher.
            foreach (var starter in _actorStarters)
            {
                await starter(sys, registry);
            }

            foreach (var startupTask in _startupTasks)
            {
                await startupTask(sys, registry);
            }

            return sys;
        }
    }
}

//-----------------------------------------------------------------------
// <copyright file="MauiAkkaHostingExtensions.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2025 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Maui.Hosting;

namespace Akka.Hosting.Maui
{
    /// <summary>
    /// Akka.Hosting for .NET MAUI applications.
    /// </summary>
    /// <remarks>
    /// <para>
    /// <c>AddAkka</c> relies on the host starting its <see cref="IHostedService"/>, and <c>MauiApp</c> never does
    /// (https://github.com/dotnet/maui/issues/2244), so <c>AddAkka</c> throws inside a MAUI app. <c>AddAkkaMaui</c>
    /// registers the same <see cref="ActorSystem"/>, <see cref="ActorRegistry"/> and <see cref="IRequiredActor{TKey}"/>
    /// services, and starts the system from an <see cref="IMauiInitializeService"/> instead. MAUI runs those inside
    /// <c>MauiAppBuilder.Build()</c>, so by the time <c>Build()</c> returns the <see cref="ActorSystem"/> is up and every
    /// <c>WithActors</c> / <c>StartActors</c> callback has run - the same guarantee <c>IHost.StartAsync</c> gives.
    /// </para>
    /// <para>
    /// Startup runs on the UI thread, so a callback can create actors that use <c>akka.actor.synchronized-dispatcher</c>.
    /// <c>Build()</c> blocks that thread: a callback that waits for work another thread sends to the UI thread hangs the app.
    /// </para>
    /// <para>
    /// Shutdown: the <see cref="ActorSystem"/> is a singleton in the app's service provider, so disposing the
    /// <c>MauiApp</c> terminates it, and <see cref="CoordinatedShutdown"/> also runs on process exit by default
    /// (<c>akka.coordinated-shutdown.run-by-clr-shutdown-hook</c>). Mobile platforms can kill an app without either.
    /// Nothing restarts the <see cref="ActorSystem"/>, so run <see cref="CoordinatedShutdown"/> yourself only when the app
    /// is exiting for good, never when it sleeps or a window is destroyed. Sleep and resume are not handled. If the
    /// <see cref="ActorSystem"/> terminates, the app keeps running without actors; Akka.Hosting.Maui 1.5.8 quit the app.
    /// </para>
    /// </remarks>
    public static class MauiAkkaHostingExtensions
    {
        /// <summary>
        /// Registers an <see cref="ActorSystem"/> for a .NET MAUI app and starts it while <c>MauiAppBuilder.Build()</c> runs.
        /// </summary>
        /// <param name="services">The MAUI app's service collection (<c>MauiAppBuilder.Services</c>).</param>
        /// <param name="actorSystemName">The name of the <see cref="ActorSystem"/> that will be instantiated.</param>
        /// <param name="builder">A configuration delegate.</param>
        /// <returns>The <see cref="IServiceCollection"/> instance.</returns>
        public static IServiceCollection AddAkkaMaui(this IServiceCollection services, string actorSystemName,
            Action<AkkaConfigurationBuilder> builder)
        {
            return services.AddAkkaMaui(actorSystemName, (configurationBuilder, _) => builder(configurationBuilder));
        }

        /// <summary>
        /// Registers an <see cref="ActorSystem"/> for a .NET MAUI app and starts it while <c>MauiAppBuilder.Build()</c> runs.
        /// </summary>
        /// <param name="services">The MAUI app's service collection (<c>MauiAppBuilder.Services</c>).</param>
        /// <param name="actorSystemName">The name of the <see cref="ActorSystem"/> that will be instantiated.</param>
        /// <param name="builder">A configuration delegate that accepts an <see cref="IServiceProvider"/>.</param>
        /// <returns>The <see cref="IServiceCollection"/> instance.</returns>
        public static IServiceCollection AddAkkaMaui(this IServiceCollection services, string actorSystemName,
            Action<AkkaConfigurationBuilder, IServiceProvider> builder)
        {
            AkkaHostingExtensions.RegisterActorSystem(services, actorSystemName, builder);

            // Not registered as an IHostedService: MAUI would not start it, and if a future MAUI version does, the
            // ActorSystem must not be started twice.
            services.AddSingleton<MauiAkkaService>(sp => new MauiAkkaService(
                sp.GetRequiredService<AkkaConfigurationBuilder>(),
                sp,
                sp.GetService<ILoggerFactory>()?.CreateLogger<AkkaHostedService>() ?? NullLogger<AkkaHostedService>.Instance,
                // MAUI registers no IHostApplicationLifetime; null means "don't stop the app when the ActorSystem terminates"
                sp.GetService<IHostApplicationLifetime>()));

            services.TryAddEnumerable(
                ServiceDescriptor.Transient<IMauiInitializeService, MauiAkkaInitializer>(_ => new MauiAkkaInitializer()));

            return services;
        }
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <remarks>
    /// The <see cref="AkkaHostedService"/> that Akka.Hosting.Maui starts. Its own type so it can never be confused
    /// with an <see cref="IHostedService"/> registration.
    /// </remarks>
    internal sealed class MauiAkkaService : AkkaHostedService
    {
        public MauiAkkaService(AkkaConfigurationBuilder configurationBuilder, IServiceProvider serviceProvider,
            ILogger<AkkaHostedService> logger, IHostApplicationLifetime? applicationLifetime)
            : base(configurationBuilder, serviceProvider, logger, applicationLifetime)
        {
        }
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <remarks>
    /// Runs inside <c>MauiAppBuilder.Build()</c>, on the UI thread, before any page exists.
    /// </remarks>
    internal sealed class MauiAkkaInitializer : IMauiInitializeService
    {
        public void Initialize(IServiceProvider services)
        {
            var akka = services.GetRequiredService<MauiAkkaService>();

            // Blocks Build() until the ActorSystem is up, like IHost.StartAsync does before an app runs.
            // A failed start throws out of Build().
            StartupSynchronizationContext.Run(() => akka.StartAsync(CancellationToken.None));
        }
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <remarks>
    /// Startup has to run on the UI thread, because <c>akka.actor.synchronized-dispatcher</c> captures the current
    /// <see cref="SynchronizationContext"/> when an actor is created. But Build() blocks that thread, so an <c>await</c>
    /// that posts back to it would deadlock. While startup runs, this context runs posted work on the blocked thread;
    /// after that it passes everything on to the UI thread's own context.
    /// </remarks>
    internal sealed class StartupSynchronizationContext : SynchronizationContext
    {
        private readonly SynchronizationContext _ui;
        private readonly Queue<(SendOrPostCallback Callback, object? State)> _work = new();
        private bool _started;

        private StartupSynchronizationContext(SynchronizationContext ui) => _ui = ui;

        public static void Run(Func<Task> start)
        {
            var ui = Current;
            if (ui is null)
            {
                start().GetAwaiter().GetResult();
                return;
            }

            var context = new StartupSynchronizationContext(ui);
            SetSynchronizationContext(context);
            try
            {
                var startup = start();
                // wakes the loop below if startup completes on another thread
                startup.ContinueWith(_ => context.Post(_ => { }, null), TaskScheduler.Default);
                while (!startup.IsCompleted)
                {
                    var (callback, state) = context.Take();
                    callback(state);
                }

                startup.GetAwaiter().GetResult();
            }
            finally
            {
                context.HandOver();
                SetSynchronizationContext(ui);
            }
        }

        public override void Post(SendOrPostCallback d, object? state)
        {
            lock (_work)
            {
                if (_started)
                {
                    _ui.Post(d, state);
                    return;
                }

                _work.Enqueue((d, state));
                Monitor.Pulse(_work);
            }
        }

        public override void Send(SendOrPostCallback d, object? state) => _ui.Send(d, state);

        public override SynchronizationContext CreateCopy() => this;

        private (SendOrPostCallback Callback, object? State) Take()
        {
            lock (_work)
            {
                while (_work.Count == 0)
                    Monitor.Wait(_work);

                return _work.Dequeue();
            }
        }

        // Work that is left over (such as UI actors that have just been created) runs after Build() returns.
        private void HandOver()
        {
            lock (_work)
            {
                while (_work.TryDequeue(out var work))
                    _ui.Post(work.Callback, work.State);

                _started = true;
            }
        }
    }
}

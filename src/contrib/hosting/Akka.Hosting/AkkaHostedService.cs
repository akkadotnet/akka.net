using System;
using System.Runtime.ExceptionServices;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Annotations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Akka.Hosting
{
    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <remarks>
    /// Open for modification in cases where users need fine-grained control over <see cref="Actor.ActorSystem"/> startup and
    /// DI - however, extend at your own risk. Look at the Akka.Hosting source code for ideas on how to extend this.
    /// </remarks>
    [InternalApi]
    // ReSharper disable once ClassWithVirtualMembersNeverInherited.Global
    public class AkkaHostedService : IHostedService
    {
        protected ActorSystem? ActorSystem;
        protected CoordinatedShutdown? CoordinatedShutdown; // grab a reference to CoordinatedShutdown early
        protected readonly IServiceProvider ServiceProvider;
        protected readonly AkkaConfigurationBuilder ConfigurationBuilder;
        protected readonly IHostApplicationLifetime? HostApplicationLifetime;
        protected readonly ILogger<AkkaHostedService> Logger;

        public AkkaHostedService(AkkaConfigurationBuilder configurationBuilder, IServiceProvider serviceProvider,
            ILogger<AkkaHostedService> logger, IHostApplicationLifetime? applicationLifetime)
        {
            ConfigurationBuilder = configurationBuilder;
            HostApplicationLifetime = applicationLifetime;
            ServiceProvider = serviceProvider;
            Logger = logger;
        }

        public virtual async Task StartAsync(CancellationToken cancellationToken)
        {
            try
            {
                ActorSystem = ServiceProvider.GetRequiredService<ActorSystem>();
                CoordinatedShutdown = CoordinatedShutdown.Get(ActorSystem);
                await ConfigurationBuilder.StartAsync(ActorSystem);

                async Task TerminationHook()
                {
                    await ActorSystem.WhenTerminated.ConfigureAwait(false);
                    
                    /*
                     * Set a non-zero exit code when CoordinatedShutdown ran for a reason that carries one,
                     * using the same exit code CoordinatedShutdown itself uses for exit-clr: the reason's
                     * own ExitCode (e.g. 3 for ClusterDowningReason, 4 for ClusterJoinUnsuccessfulReason).
                     */
                    if (GetExitCode(CoordinatedShutdown.ShutdownReason) is { } exitCode)
                        SetExitCode(exitCode);

                    HostApplicationLifetime?.StopApplication();
                }

                // terminate the application if the Sys is terminated first
                // this can happen in instances such as Akka.Cluster membership changes
#pragma warning disable CS4014
                TerminationHook();
#pragma warning restore CS4014
            }
            catch (Exception ex)
            {
                Logger.Log(LogLevel.Critical, ex, "Unable to start AkkaHostedService - shutting down application");
                
                // resolve https://github.com/akkadotnet/Akka.Hosting/issues/470 - never allow failures to be silent
                Console.WriteLine($"Unable to start AkkaHostedService - shutting down application.\nCause: {ex}");
                
                // Best effort to perform a clean stop
                var capturedException = ExceptionDispatchInfo.Capture(ex);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                await StopAsync(cts.Token);
                capturedException.Throw();
            }
        }

        /// <summary>
        /// INTERNAL API
        ///
        /// Sets the process exit code. Defaults to setting <see cref="Environment.ExitCode"/>; replaced only in tests.
        /// </summary>
        internal Action<int> SetExitCode { get; set; } = code => Environment.ExitCode = code;

        /// <summary>
        /// INTERNAL API
        ///
        /// The exit code to set for the host after the <see cref="Actor.ActorSystem"/> terminated: the
        /// <see cref="Actor.CoordinatedShutdown.Reason.ExitCode"/> of the shutdown reason, matching the exit code
        /// CoordinatedShutdown uses when <c>akka.coordinated-shutdown.exit-clr = on</c>. Returns
        /// <see langword="null"/> when there's no reason or its exit code is 0, so a clean shutdown never
        /// overwrites an exit code the application set itself.
        /// </summary>
        internal static int? GetExitCode(CoordinatedShutdown.Reason? reason)
            => reason is { ExitCode: not 0 } ? reason.ExitCode : null;

        public virtual async Task StopAsync(CancellationToken cancellationToken)
        {
            // ActorSystem may have failed to start - skip shutdown sequence if that's the case
            // so error message doesn't get conflated.
            if (CoordinatedShutdown == null)
            {
                return;
            }

            // run full CoordinatedShutdown on the Sys
            await CoordinatedShutdown.Run(CoordinatedShutdown.ClrExitReason.Instance)
                .ConfigureAwait(false);
        }
    }
}
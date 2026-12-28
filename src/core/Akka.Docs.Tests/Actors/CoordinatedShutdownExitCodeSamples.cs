//-----------------------------------------------------------------------
// <copyright file="CoordinatedShutdownExitCodeSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Akka;
using Akka.Actor;
using Akka.Event;
using Akka.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

#nullable enable

// Samples for docs/articles/actors/coordinated-shutdown.md
namespace DocsExamples.Actors.CoordinatedShutdownSamples
{
    // ---------------------------------------------------------------
    // Registering a task
    // ---------------------------------------------------------------

    public interface IAuditStore
    {
        Task WriteAsync(IReadOnlyList<string> entries);
    }

    /// <summary>
    /// Buffers audit entries and writes them in batches.
    /// </summary>
    public sealed class AuditLogWriter : ReceiveActor
    {
        public sealed class Flush
        {
            public static readonly Flush Instance = new();
            private Flush() { }
        }

        private readonly List<string> _buffer = new();

        public AuditLogWriter(IAuditStore store)
        {
            Receive<string>(entry => _buffer.Add(entry));

            ReceiveAsync<Flush>(async _ =>
            {
                await store.WriteAsync(_buffer.ToArray());
                _buffer.Clear();
                Sender.Tell(Done.Instance);
            });
        }
    }

    #region shutdown-add-task
    public static class AuditLogSetup
    {
        public static AkkaConfigurationBuilder WithAuditLog(this AkkaConfigurationBuilder builder, IAuditStore store)
        {
            return builder
                .WithActors((system, registry) =>
                    registry.Register<AuditLogWriter>(
                        system.ActorOf(Props.Create(() => new AuditLogWriter(store)), "audit-log")))
                // AddStartup runs after every WithActors delegate, so the writer is registered by now
                .AddStartup((system, registry) => RegisterFlushTask(system, registry.Get<AuditLogWriter>()));
        }

        public static void RegisterFlushTask(ActorSystem system, IActorRef auditLog)
        {
            CoordinatedShutdown.Get(system).AddTask(
                CoordinatedShutdown.PhaseServiceStop,
                "flush-audit-log",
                // keep the Ask timeout under the phase timeout (5 seconds by default)
                () => auditLog.Ask<Done>(AuditLogWriter.Flush.Instance, TimeSpan.FromSeconds(4)));
        }
    }
    #endregion

    public sealed class InMemoryAuditStore : IAuditStore
    {
        public ConcurrentQueue<string> Written { get; } = new();

        public Task WriteAsync(IReadOnlyList<string> entries)
        {
            foreach (var entry in entries)
                Written.Enqueue(entry);
            return Task.CompletedTask;
        }
    }

    public class AuditLogShutdownSpecs
    {
        [Fact]
        public async Task Buffered_entries_should_be_flushed_during_shutdown()
        {
            var store = new InMemoryAuditStore();
            var system = ActorSystem.Create("audit");
            var auditLog = system.ActorOf(Props.Create(() => new AuditLogWriter(store)), "audit-log");
            AuditLogSetup.RegisterFlushTask(system, auditLog);

            auditLog.Tell("order-42 approved");
            auditLog.Tell("order-43 rejected");

            await CoordinatedShutdown.Get(system).Run(CoordinatedShutdown.ClrExitReason.Instance);

            Assert.Equal(new[] { "order-42 approved", "order-43 rejected" }, store.Written.ToArray());
            Assert.True(system.WhenTerminated.IsCompleted);
        }
    }

    // ---------------------------------------------------------------
    // Custom reasons and exit codes
    // ---------------------------------------------------------------

    #region shutdown-custom-reason
    /// <summary>
    /// The node can't do useful work because its database is unreachable.
    /// </summary>
    public sealed class DatabaseUnavailableReason : CoordinatedShutdown.Reason
    {
        public DatabaseUnavailableReason(string detail)
        {
            Detail = detail;
        }

        public string Detail { get; }

        // clear of Akka.NET's own codes (0, 1, 3, 4, 79), sysexits.h (64-78) and shell-reserved codes (2, 126+)
        public override int ExitCode => 10;
    }
    #endregion

    public interface IInventoryDatabase
    {
        Task LoadAsync();
    }

    #region shutdown-run-custom-reason
    public sealed class InventoryLoaderActor : ReceiveActor
    {
        private sealed class Loaded
        {
            public static readonly Loaded Instance = new();
            private Loaded() { }
        }

        private readonly ILoggingAdapter _log = Context.GetLogger();
        private readonly IInventoryDatabase _database;

        public InventoryLoaderActor(IInventoryDatabase database)
        {
            _database = database;

            Receive<Loaded>(_ => _log.Info("Inventory loaded"));

            Receive<Status.Failure>(failure =>
            {
                _log.Error(failure.Cause, "Inventory database unreachable at startup, shutting down");

                // don't await the returned Task inside the actor - shutdown stops this actor too
                CoordinatedShutdown.Get(Context.System)
                    .Run(new DatabaseUnavailableReason(failure.Cause.Message));
            });
        }

        protected override void PreStart()
        {
            _database.LoadAsync().PipeTo(Self,
                success: () => Loaded.Instance,
                failure: ex => new Status.Failure(ex));
        }
    }
    #endregion

    #region shutdown-exit-code
    public static class InventoryServiceProgram
    {
        // Program.Main: return await InventoryServiceProgram.RunAsync(args, new SqlInventoryDatabase(...));
        public static async Task<int> RunAsync(string[] args, IInventoryDatabase database,
            CancellationToken cancellationToken = default)
        {
            using var host = BuildHost(args, database);

            await host.StartAsync(cancellationToken);
            // returns once the host has stopped, whether a signal or the ActorSystem started the shutdown
            await host.WaitForShutdownAsync(cancellationToken);

            var system = host.Services.GetRequiredService<ActorSystem>();
            var reason = CoordinatedShutdown.Get(system).ShutdownReason;
            return reason?.ExitCode ?? 0;
        }

        public static IHost BuildHost(string[] args, IInventoryDatabase database)
        {
            var builder = Host.CreateApplicationBuilder(args);

            builder.Services.AddAkka("inventory", akka =>
            {
                akka.WithActors((system, registry) =>
                    registry.Register<InventoryLoaderActor>(
                        system.ActorOf(Props.Create(() => new InventoryLoaderActor(database)), "inventory-loader")));
            });

            return builder.Build();
        }
    }
    #endregion

    public sealed class UnreachableInventoryDatabase : IInventoryDatabase
    {
        public async Task LoadAsync()
        {
            await Task.Delay(TimeSpan.FromMilliseconds(100));
            throw new TimeoutException("Connection timed out");
        }
    }

    public class ShutdownExitCodeSpecs
    {
        [Fact]
        public async Task Custom_reason_should_carry_its_exit_code()
        {
            var system = ActorSystem.Create("exit-codes");
            var shutdown = CoordinatedShutdown.Get(system);

            await shutdown.Run(new DatabaseUnavailableReason("Connection timed out"));

            var reason = Assert.IsType<DatabaseUnavailableReason>(shutdown.ShutdownReason);
            Assert.Equal(10, reason.ExitCode);
            Assert.True(system.WhenTerminated.IsCompleted);
        }

        [Fact]
        public void Built_in_reasons_should_map_to_documented_exit_codes()
        {
            Assert.Equal(0, CoordinatedShutdown.ClrExitReason.Instance.ExitCode);
            Assert.Equal(0, CoordinatedShutdown.ActorSystemTerminateReason.Instance.ExitCode);
            Assert.Equal(0, CoordinatedShutdown.ClusterLeavingReason.Instance.ExitCode);
            Assert.Equal(1, CoordinatedShutdown.UnknownReason.Instance.ExitCode);
            Assert.Equal(3, CoordinatedShutdown.ClusterDowningReason.Instance.ExitCode);
            Assert.Equal(4, CoordinatedShutdown.ClusterJoinUnsuccessfulReason.Instance.ExitCode);
        }

        [Fact]
        public async Task Service_should_exit_with_the_shutdown_reasons_code()
        {
            // a safety net: if shutdown never starts, the token stops the host and the exit code is 0
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));

            // AkkaHostedService sets Environment.ExitCode to the reason's code; don't leave 10 on the test runner
            var previousExitCode = Environment.ExitCode;
            try
            {
                var exitCode = await InventoryServiceProgram.RunAsync(
                    Array.Empty<string>(), new UnreachableInventoryDatabase(), cts.Token);

                Assert.Equal(10, exitCode);
                Assert.Equal(10, Environment.ExitCode);
            }
            finally
            {
                Environment.ExitCode = previousExitCode;
            }
        }
    }
}

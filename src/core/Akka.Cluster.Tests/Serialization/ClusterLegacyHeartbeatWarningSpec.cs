// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
#nullable enable
using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Serialization;
using Akka.Configuration;
using Akka.Event;
using Akka.Serialization;
using FluentAssertions;
using Xunit;

namespace Akka.Cluster.Tests.Serialization;

/// <summary>
/// The warning that <c>use-legacy-heartbeat-message</c> is ignored is written by the <see cref="Cluster"/> constructor, which
/// runs while the actor system starts. A logger configured on the system sees it; an event filter attached afterwards would not.
/// </summary>
public sealed class ClusterLegacyHeartbeatWarningSpec
{
    private const string Fragment = "use-legacy-heartbeat-message";
    private static readonly ConcurrentDictionary<string, ConcurrentQueue<string>> Warnings = new();

    /// <summary>Records the warnings of the system it is configured on, keyed by system name.</summary>
    public sealed class WarningRecorder : ReceiveActor
    {
        public WarningRecorder()
        {
            Receive<InitializeLogger>(_ =>
            {
                Sender.Tell(new LoggerInitialized());
            });
            Receive<Warning>(warning =>
                Warnings.GetOrAdd(Context.System.Name, _ => new ConcurrentQueue<string>()).Enqueue(warning.Message?.ToString() ?? string.Empty));
        }
    }

    [Theory(DisplayName = "Should_WarnOnce_When_TheV2ClusterSerializerWritesAndLegacyHeartbeatIsOn")]
    [InlineData(true, true, false, 1)] // both on: the V2 row takes over and ignores the setting
    [InlineData(true, true, true, 0)]  // the switch is on but a pin keeps the legacy serializer
    public async Task Should_WarnOnce_When_TheV2ClusterSerializerWritesAndLegacyHeartbeatIsOn(bool legacyHeartbeat, bool serializationV2, bool pinned, int expected)
    {
        var name = $"heartbeat-warning-{Guid.NewGuid():N}";
        var config = ConfigurationFactory.ParseString($$"""
            akka.actor.provider = cluster
            akka.loglevel = WARNING
            akka.loggers = ["{{typeof(WarningRecorder).AssemblyQualifiedName}}"]
            akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
            akka.remote.dot-netty.tcp.port = 0
            akka.cluster.use-legacy-heartbeat-message = {{(legacyHeartbeat ? "on" : "off")}}
            akka.actor.serialization-v2 = {{(serializationV2 ? "on" : "off")}}
            {{(pinned ? "akka.actor.serialization-bindings { \"Akka.Cluster.IClusterMessage, Akka.Cluster\" = akka-cluster }" : "")}}
            """);
        var system = ActorSystem.Create(name, config);
        try
        {
            // The constructor ran while the system started. The sentinel proves the recorder was listening and has caught up:
            // events reach the logger in the order they were published.
            Logging.GetLogger(system, "sentinel").Warning("sentinel");
            await AwaitAsync(() => Warnings.TryGetValue(name, out var seen) && seen.Contains("sentinel"));

            Warnings[name].Count(message => message.Contains(Fragment)).Should().Be(expected);

            if (expected > 0)
            {
                // The V2 row still writes the current heartbeat manifest in legacy mode.
                var heartbeat = new ClusterHeartbeatSender.Heartbeat(new Address("akka", "sys", "h", 1), 17, 1234);
                ((SerializerWithStringManifest)system.Serialization.FindSerializerFor(heartbeat)).Manifest(heartbeat)
                    .Should().Be(ClusterMessageSerializer.HeartBeatManifest);
            }
        }
        finally
        {
            await system.Terminate();
            Warnings.TryRemove(name, out _);
        }
    }

    private static async Task AwaitAsync(Func<bool> condition)
    {
        using var timeout = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (!condition())
            await Task.Delay(10, timeout.Token);
    }
}

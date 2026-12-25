//-----------------------------------------------------------------------
// <copyright file="ArteryTestSystems.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Configuration;
using Akka.Remote.Artery;
using Akka.TestKit;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// Shared helpers for tests that stop a system and start another at the same address, or send to an
    /// address where nothing listens.
    /// </summary>
    internal static class ArteryTestSystems
    {
        internal sealed class Echo : ReceiveActor
        {
            public Echo() => ReceiveAny(m => Sender.Tell(m));
        }

        internal sealed class Forward : ReceiveActor
        {
            public Forward(IActorRef to) => ReceiveAny(m => to.Forward(m));
        }

        /// <summary>
        /// The connection-timeout these specs set. A refused connect fails at once on Linux; on Windows
        /// it can take seconds of retries, which this cuts short.
        /// </summary>
        internal static readonly TimeSpan ConnectTimeout = 1.Seconds();

        /// <summary>
        /// The longest a run with a known uid takes to use up its restart budget when every connect
        /// fails: each of its connects takes up to <paramref name="connectTimeout"/>, and the wait
        /// before each restart doubles from <paramref name="backoff"/> up to five times it, plus a tenth
        /// at random.
        /// </summary>
        internal static TimeSpan BudgetUsedWithin(TimeSpan backoff, TimeSpan connectTimeout)
        {
            var total = connectTimeout * (OutboundRun.MaxRestartsAfterHandshake + 1);
            for (var restart = 0; restart < OutboundRun.MaxRestartsAfterHandshake; restart++)
                total += backoff * Math.Min(1 << restart, 5) * 1.1;
            return total;
        }

        internal static ArteryRemoting TransportOf(ActorSystem system) => (ArteryRemoting)RARP.For(system).Provider.Transport;

        internal static Address AddressOf(ActorSystem system) => RARP.For(system).Provider.DefaultAddress;

        private static readonly MethodInfo EnqueueControlMethod = typeof(ArteryRemoting)
            .GetMethod("EnqueueControl", BindingFlags.NonPublic | BindingFlags.Instance)
            ?? throw new InvalidOperationException("ArteryRemoting.EnqueueControl was not found.");

        /// <summary>Has <paramref name="from"/> send one transport heartbeat to <paramref name="to"/>, as its heartbeat stage does.</summary>
        internal static void SendControlHeartbeat(ActorSystem from, Address to) =>
            EnqueueControlMethod.Invoke(TransportOf(from), new object[] { to, new ArteryHeartbeat() });

        /// <summary>
        /// A loopback port that is free now and lies below every operating system's ephemeral port range
        /// (Linux starts at 32768, Windows and macOS at 49152). No bind to port 0 and no outgoing
        /// connection is given such a port, so a later system can take it, and nothing answers there
        /// until one does.
        /// </summary>
        internal static int PortOutsideEphemeralRange()
        {
            SocketException? taken = null;
            for (var attempt = 0; attempt < 100; attempt++)
            {
                var port = Random.Shared.Next(20000, 32000);
                try
                {
                    using var probe = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                    probe.Bind(new IPEndPoint(IPAddress.Loopback, port));
                    return port;
                }
                catch (SocketException e)
                {
                    // The port is taken; try another, and keep the reason for the failure below.
                    taken = e;
                }
            }

            throw new InvalidOperationException("No free loopback port was found between 20000 and 32000 in 100 tries.", taken);
        }

        /// <summary>An Artery address on which nothing listens; see <see cref="PortOutsideEphemeralRange"/>.</summary>
        internal static Address SilentAddress(string systemName) =>
            new("akka", systemName, "127.0.0.1", PortOutsideEphemeralRange());

        /// <summary>Starts a system on a free port outside the ephemeral range, so a later system can take it over.</summary>
        internal static async Task<ActorSystem> CreateOnFreePortAsync(TestKitBase kit, string name, Func<int, Config> config,
            Setup? setup = null)
        {
            ActorSystem? system = null;
            await kit.AwaitAssertAsync(() => system ??= Create(name, config(PortOutsideEphemeralRange()), setup), 10.Seconds(),
                cancellationToken: TestContext.Current.CancellationToken);
            return system!;
        }

        /// <summary>
        /// Starts a system on a port a system in this test released moments ago. Binding can fail until the
        /// operating system frees the port, so it is retried.
        /// </summary>
        internal static async Task<ActorSystem> CreateOnPortAsync(TestKitBase kit, string name, Config config, Setup? setup = null)
        {
            ActorSystem? system = null;
            await kit.AwaitAssertAsync(() => system ??= Create(name, config, setup), 10.Seconds(),
                cancellationToken: TestContext.Current.CancellationToken);
            return system!;
        }

        private static ActorSystem Create(string name, Config config, Setup? setup) =>
            setup is null
                ? ActorSystem.Create(name, config)
                : ActorSystem.Create(name, ActorSystemSetup.Create(BootstrapSetup.Create().WithConfig(config)).WithSetup(setup));

        /// <summary>Resolves the echo actor at <paramref name="to"/> from <paramref name="from"/> and gets a reply.</summary>
        internal static async Task ExchangeAsync(TestKitBase kit, ActorSystem from, Address to)
        {
            var cancellation = TestContext.Current.CancellationToken;
            var probe = kit.CreateTestProbe(from);
            var echo = await from.ActorSelection(new RootActorPath(to) / "user" / "echo").ResolveOne(10.Seconds(), cancellation);
            echo.Tell("hello", probe.Ref);
            await probe.ExpectMsgAsync("hello", 10.Seconds(), cancellationToken: cancellation);
        }

        /// <summary>No outbound stream of <paramref name="association"/> may be running.</summary>
        internal static void AssertNoStream(Association association)
        {
            association.IsOutboundMaterialized.Should().BeFalse($"no ordinary stream may run toward {association.RemoteAddress}");
            association.IsLargeOutboundMaterialized.Should().BeFalse($"no large-message stream may run toward {association.RemoteAddress}");
            association.IsControlOutboundMaterialized.Should().BeFalse($"no control stream may run toward {association.RemoteAddress}");
        }

        /// <summary>
        /// Nothing may stay queued or wait for an acknowledgement toward <paramref name="association"/>'s
        /// address, and unless <paramref name="streamsMayRun"/>, no stream may run.
        /// </summary>
        internal static void AssertNothingPending(Association association, bool streamsMayRun = false)
        {
            var address = association.RemoteAddress;
            for (var lane = 0; lane < association.OutboundLanes; lane++)
                association.LaneQueueCount(lane).Should().Be(0, $"nothing may stay queued for {address} on ordinary lane {lane}");
            association.LargeQueueCount.Should().Be(0, $"nothing may stay queued for {address} on the large stream");
            association.ControlQueueCount.Should().Be(0, $"nothing may stay queued for {address} on the control stream");
            association.SystemMessageDeliveryState.Buffer.Count.Should().Be(0, $"nothing may wait for {address} to acknowledge it");
            association.SystemMessageDeliveryState.QueuedForControl.Should().Be(0, $"no system message may still count as owed to {address}");
            if (!streamsMayRun)
                AssertNoStream(association);
        }

        internal static int TotalFaults(Association association) =>
            association.OutboundRestartFaultCount(ArteryStreamId.Ordinary) +
            association.OutboundRestartFaultCount(ArteryStreamId.Large) +
            association.OutboundRestartFaultCount(ArteryStreamId.Control);

        /// <summary>
        /// Over <paramref name="window"/>: no outbound stream starts toward <paramref name="association"/>'s
        /// address and no connection attempt fails. The wait ends early, and fails, at the first sign of either.
        /// </summary>
        internal static async Task AssertStaysQuietAsync(TestKitBase kit, Association association, TimeSpan window)
        {
            var faults = TotalFaults(association);
            var busy = await kit.AwaitConditionNoThrowAsync(() =>
                    association.IsOutboundMaterialized || association.IsLargeOutboundMaterialized ||
                    association.IsControlOutboundMaterialized || TotalFaults(association) != faults,
                window, cancellationToken: TestContext.Current.CancellationToken);
            busy.Should().BeFalse($"nothing may reconnect toward {association.RemoteAddress}, which is quiet");
        }
    }
}

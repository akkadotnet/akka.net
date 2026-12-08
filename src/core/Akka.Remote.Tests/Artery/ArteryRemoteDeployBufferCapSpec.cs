//-----------------------------------------------------------------------
// <copyright file="ArteryRemoteDeployBufferCapSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Buffers;
using System.Reflection;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Akka.Remote.Artery;
using Akka.TestKit;
using Akka.TestKit.Configs;
using FluentAssertions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// Inbound messages for a remote-deployed actor that does not exist yet wait in retry buffers until
    /// its DaemonMsgCreate is processed. The peer picks the recipient paths, so the buffers are capped
    /// in total, and a message past the cap goes to dead letters at once.
    /// </summary>
    public sealed class ArteryRemoteDeployBufferCapSpec : AkkaSpec
    {
        private const int Capacity = 2;

        private static Config ArteryConfig() => ConfigurationFactory.ParseString("""
            akka.actor.provider = "Akka.Remote.RemoteActorRefProvider, Akka.Remote"
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = 0
            akka.remote.artery.advanced.inbound-lanes = 1
            """);

        public ArteryRemoteDeployBufferCapSpec(ITestOutputHelper output)
            : base(TestConfigs.TestSchedulerConfig.WithFallback(ArteryConfig()), output)
        {
            Transport.RemoteDeployedBufferCapacity = Capacity;
        }

        private RemoteActorRefProvider Provider => (RemoteActorRefProvider)((ExtendedActorSystem)Sys).Provider;

        private ArteryRemoting Transport => (ArteryRemoting)Provider.Transport;

        /// <summary>Dispatches one inbound frame the way an inbound connection's sink does.</summary>
        private void Dispatch(string recipientPath, string message)
        {
            var method = typeof(ArteryRemoting).GetMethod(
                "DispatchInbound",
                BindingFlags.Instance | BindingFlags.NonPublic,
                binder: null,
                types: new[] { typeof(IInboundEnvelope), typeof(ArteryRemoteSenderCache) },
                modifiers: null)!;
            using var frame = ArteryEnvelopeCodec.Encode(Sys.Serialization, 42L, null, recipientPath, message, ArteryEnvelopeCodecSpec.DefaultMaxFrameLength);
            var decoded = ArteryEnvelopeCodec.Decode(new ReadOnlySequence<byte>(frame.WrittenMemory.Slice(4).ToArray()));
            method.Invoke(Transport, new object[] { new InboundEnvelope(message, null, null, 42L, 1, "S") { Frame = decoded }, new ArteryRemoteSenderCache() });
        }

        [Fact(DisplayName = "Should_DeadLetterImmediately_When_RemoteDeployBuffersAreFull")]
        public async Task Should_DeadLetterImmediately_When_RemoteDeployBuffersAreFull()
        {
            var scheduler = Assert.IsType<TestScheduler>(Sys.Scheduler);
            var daemon = (RemoteSystemDaemon)Provider.RemoteDaemon;
            var deadLetters = CreateTestProbe();
            Sys.EventStream.Subscribe(deadLetters.Ref, typeof(DeadLetter));
            var recipient = CreateTestProbe();

            const string key = "akka/origin@127.0.0.1:2552/user/late";
            var recipientPath = $"{Provider.DefaultAddress}/remote/{key}";
            try
            {
                await EventFilter.Warning(contains: "are full").ExpectOneAsync(() =>
                {
                    // Each message to a different path that does not exist: the first two are buffered.
                    for (var i = 0; i < Capacity + 2; i++)
                        Dispatch(i == 0 ? recipientPath : $"{recipientPath}-{i}", $"m{i}");
                    return Task.CompletedTask;
                });

                Transport.BufferedRemoteDeployedMessageCount.Should().Be(Capacity);
                (await deadLetters.ExpectMsgAsync<DeadLetter>(TimeSpan.FromSeconds(3))).Message.Should().Be("m2");
                (await deadLetters.ExpectMsgAsync<DeadLetter>(TimeSpan.FromSeconds(3))).Message.Should().Be("m3");

                // The buffered message still reaches its actor once it is created.
                daemon.AddChild(key, (IInternalActorRef)recipient.Ref);
                scheduler.Advance(TimeSpan.FromMilliseconds(50));
                await recipient.ExpectMsgAsync("m0", TimeSpan.FromSeconds(3));
            }
            finally
            {
                daemon.RemoveChild(key);
            }
        }

        [Fact(DisplayName = "Should_DropWithoutOvertaking_When_RecipientExistsButItsEarlierMessagesWaitInFullBuffers")]
        public async Task Should_DropWithoutOvertaking_When_RecipientExistsButItsEarlierMessagesWaitInFullBuffers()
        {
            var scheduler = Assert.IsType<TestScheduler>(Sys.Scheduler);
            var daemon = (RemoteSystemDaemon)Provider.RemoteDaemon;
            var dropped = CreateTestProbe();
            Sys.EventStream.Subscribe(dropped.Ref, typeof(Dropped));
            var recipient = CreateTestProbe();

            const string key = "akka/origin@127.0.0.1:2552/user/racing";
            var recipientPath = $"{Provider.DefaultAddress}/remote/{key}";
            try
            {
                Dispatch(recipientPath, "m0");
                Dispatch(recipientPath, "m1");
                Transport.BufferedRemoteDeployedMessageCount.Should().Be(Capacity);

                // The actor now exists, but m0 and m1 still wait for the retry tick: m2 may not overtake
                // them, and the buffers have no room for it.
                daemon.AddChild(key, (IInternalActorRef)recipient.Ref);
                Dispatch(recipientPath, "m2");
                (await dropped.ExpectMsgAsync<Dropped>(TimeSpan.FromSeconds(3))).Message.Should().Be("m2");

                scheduler.Advance(TimeSpan.FromMilliseconds(50));
                await recipient.ExpectMsgAsync("m0", TimeSpan.FromSeconds(3));
                await recipient.ExpectMsgAsync("m1", TimeSpan.FromSeconds(3));
                Transport.BufferedRemoteDeployedMessageCount.Should().Be(0);

                // With the buffers drained, the next message goes straight to the actor.
                Dispatch(recipientPath, "m3");
                await recipient.ExpectMsgAsync("m3", TimeSpan.FromSeconds(3));
            }
            finally
            {
                daemon.RemoveChild(key);
            }
        }
    }
}

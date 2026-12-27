//-----------------------------------------------------------------------
// <copyright file="ArteryOrdinaryEncodeFailureEndToEndSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using Akka.Remote.Artery;
using Akka.Serialization;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// End to end: messages that cannot be sent (they fail to serialize, or exceed the frame limit) are
    /// interleaved with valid messages to another actor. Only the unsendable ones are lost.
    /// </summary>
    public class ArteryOrdinaryEncodeFailureEndToEndSpec : AkkaSpec
    {
        public ArteryOrdinaryEncodeFailureEndToEndSpec(ITestOutputHelper output) : base(output) { }

        public sealed record Bad(int Seq);

        public sealed record Huge(int Seq);

        /// <summary>Between the ordinary (4 KiB) and large (8 KiB) frame limits.</summary>
        public sealed record Medium(int Size);

        public sealed class MediumSerializer : Serializer
        {
            public MediumSerializer(ExtendedActorSystem system) : base(system) { }
            public override int Identifier => 918281;
            public override bool IncludeManifest => false;
            public override byte[] ToBinary(object obj) => new byte[((Medium)obj).Size];
            public override object FromBinary(byte[] bytes, Type? type) => new Medium(bytes.Length);
        }

        public sealed class HugeSerializer : Serializer
        {
            public HugeSerializer(ExtendedActorSystem system) : base(system) { }
            public override int Identifier => 918280;
            public override bool IncludeManifest => false;
            public override byte[] ToBinary(object obj) => new byte[64 * 1024];
            public override object FromBinary(byte[] bytes, Type? type) => throw new NotSupportedException();
        }

        public sealed class BadSerializer : Serializer
        {
            public BadSerializer(ExtendedActorSystem system) : base(system) { }
            public override int Identifier => 918278;
            public override bool IncludeManifest => false;
            public override byte[] ToBinary(object obj) => throw new InvalidOperationException("unserializable");
            public override object FromBinary(byte[] bytes, Type? type) => throw new NotSupportedException();
        }

        private sealed class ForwardToProbe : ReceiveActor
        {
            public ForwardToProbe(IActorRef target) => ReceiveAny(msg => target.Tell(msg));
        }

        private static Config Cfg(int lanes, bool large = false) => ConfigurationFactory.ParseString($$"""
            akka.actor.provider = "Akka.Remote.RemoteActorRefProvider, Akka.Remote"
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = 0
            akka.remote.artery.advanced.outbound-lanes = {{lanes}}
            akka.remote.artery.large-message-destinations = {{(large ? "[\"/user/sink\", \"/user/bad\", \"/user/echo\", \"/user/medium\"]" : "[]")}}
            akka.remote.artery.advanced.outbound-message-queue-size = 20000
            akka.remote.artery.advanced.outbound-large-message-queue-size = 20000
            akka.remote.artery.advanced.maximum-frame-size = 4 KiB
            akka.remote.artery.advanced.maximum-large-frame-size = 8 KiB
            akka.actor.serializers.huge = "{{typeof(HugeSerializer).AssemblyQualifiedName}}"
            akka.actor.serializers.medium = "{{typeof(MediumSerializer).AssemblyQualifiedName}}"
            akka.actor.serializers.bad = "{{typeof(BadSerializer).AssemblyQualifiedName}}"
            akka.actor.serialization-bindings {
              "{{typeof(Huge).AssemblyQualifiedName}}" = huge
              "{{typeof(Bad).AssemblyQualifiedName}}" = bad
              "{{typeof(Medium).AssemblyQualifiedName}}" = medium
            }
            """);

        private sealed class Echo : ReceiveActor
        {
            public Echo() => ReceiveAny(msg => Sender.Tell(msg));
        }

        [Theory(DisplayName = "Messages to one actor are all delivered in order, without restarting the stream, while messages to another fail to encode or exceed the frame limit")]
        [InlineData(1, false)]
        [InlineData(4, false)]
        [InlineData(1, true)]
        public async Task Valid_messages_survive_interleaved_encode_failures(int lanes, bool large)
        {
            const int count = 400;
            var a = ActorSystem.Create("EncIntA", Cfg(lanes, large));
            var b = ActorSystem.Create("EncIntB", Cfg(lanes, large));
            try
            {
                var probe = CreateTestProbe(b);
                b.ActorOf(Props.Create(() => new ForwardToProbe(probe.Ref)), "sink");
                b.ActorOf(Props.Create(() => new ForwardToProbe(probe.Ref)), "bad");
                b.ActorOf(Props.Create(() => new Echo()), "echo");
                var mediumProbe = CreateTestProbe(b);
                b.ActorOf(Props.Create(() => new ForwardToProbe(mediumProbe.Ref)), "medium");
                var address = RARP.For(b).Provider.DefaultAddress;
                var cancellation = TestContext.Current.CancellationToken;
                var requestTimeout = Dilated(TimeSpan.FromSeconds(30));
                var sink = await a.ActorSelection($"akka://EncIntB@127.0.0.1:{address.Port}/user/sink").ResolveOne(requestTimeout, cancellation);
                var bad = await a.ActorSelection($"akka://EncIntB@127.0.0.1:{address.Port}/user/bad").ResolveOne(requestTimeout, cancellation);
                var echo = await a.ActorSelection($"akka://EncIntB@127.0.0.1:{address.Port}/user/echo").ResolveOne(requestTimeout, cancellation);

                var medium = await a.ActorSelection($"akka://EncIntB@127.0.0.1:{address.Port}/user/medium").ResolveOne(requestTimeout, cancellation);

                var dropped = CreateTestProbe(a);
                a.EventStream.Subscribe(dropped.Ref, typeof(Dropped));

                // Let the association form first, so a later restart can only come from the failures.
                (await echo.Ask<int>(-1, requestTimeout, cancellation)).Should().Be(-1);

                // 6 KiB is over the ordinary frame limit and under the large one: only the large stream carries it.
                medium.Tell(new Medium(6 * 1024), ActorRefs.NoSender);
                if (large)
                    (await mediumProbe.ExpectMsgAsync<Medium>(10.Seconds())).Size.Should().Be(6 * 1024);
                else
                    (await dropped.ExpectMsgAsync<Dropped>(10.Seconds())).Message.Should().BeOfType<Medium>();

                for (var i = 0; i < count; i++)
                {
                    sink.Tell(i, ActorRefs.NoSender);
                    if (i % 4 == 0)
                        bad.Tell(new Bad(i), ActorRefs.NoSender);
                    if (i % 5 == 0)
                        bad.Tell(new Huge(i), ActorRefs.NoSender);
                }

                var received = await probe.ReceiveNAsync(count, 30.Seconds()).ToListAsync();
                received.Cast<int>().Should().Equal(Enumerable.Range(0, count));
                (await echo.Ask<int>(-2, requestTimeout, cancellation)).Should().Be(-2);

                var drops = await dropped.ReceiveNAsync(count / 5, 10.Seconds()).ToListAsync();
                drops.Cast<Dropped>().Should().OnlyContain(d => d.Message is Huge);

                var association = ((ArteryRemoting)RARP.For(a).Provider.Transport).Registry.AssociationFor(address);
                association.OutboundRestartFaultCount(large ? ArteryStreamId.Large : ArteryStreamId.Ordinary)
                    .Should().Be(0, "a message that cannot be encoded must not cost the stream its connection");
            }
            finally
            {
                await a.Terminate().AwaitWithTimeout(15.Seconds());
                await b.Terminate().AwaitWithTimeout(15.Seconds());
            }
        }
    }
}

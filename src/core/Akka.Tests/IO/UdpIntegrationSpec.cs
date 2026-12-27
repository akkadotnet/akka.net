//-----------------------------------------------------------------------
// <copyright file="UdpIntegrationSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using Akka.Actor;
using Akka.IO;
using Akka.TestKit;
using Xunit;
using FluentAssertions;
using FluentAssertions.Extensions;
using System.Threading.Tasks;

namespace Akka.Tests.IO
{
    public class UdpIntegrationSpec : AkkaSpec
    {
        public UdpIntegrationSpec(ITestOutputHelper output)
            : base(@"
                    akka.actor.serialize-creators = on
                    akka.actor.serialize-messages = on
                    akka.io.udp.max-channels = unlimited
                    akka.io.udp.nr-of-selectors = 1
                    # Legacy opt-in must no longer emit per-write diagnostics at DEBUG.
                    akka.io.udp.trace-logging = on
                    akka.loglevel = DEBUG", output)
        {
        }

        private async Task<(IActorRef, IPEndPoint)> BindUdpAsync(IActorRef handler)
        {
            var commander = CreateTestProbe();
            commander.Send(Sys.Udp(), new Udp.Bind(handler, new IPEndPoint(IPAddress.Loopback, 0)));
            IPEndPoint localEndpoint = null;
            await commander.ExpectMsgAsync<Udp.Bound>(x => localEndpoint = (IPEndPoint)x.LocalAddress);
            return (commander.Sender, localEndpoint);
        }

        private async Task<IActorRef> SimpleSender()
        {
            var commander = CreateTestProbe();
            commander.Send(Udp.Instance.Apply(Sys).Manager, Udp.SimpleSender.Instance);
            await commander.ExpectMsgAsync<Udp.SimpleSenderReady>(TimeSpan.FromSeconds(10));
            return commander.Sender;
        }

        [Fact]
        public async Task The_UDP_Fire_and_Forget_implementation_must_be_able_to_send_without_binding()
        {
            var (_, localEndpoint) = await BindUdpAsync(TestActor);
            var data = Encoding.ASCII.GetBytes("To infinity and beyond!").AsMemory();
            var sender = await SimpleSender();
            await EventFilter.Debug(start: "Wrote [").ExpectAsync(0, TimeSpan.FromMilliseconds(100), async () =>
            {
                sender.Tell(Udp.Send.Create(data, localEndpoint));
                await ExpectMsgAsync<Udp.Received>(x => x.Data.Span.SequenceEqual(data.Span).Should().BeTrue(),
                    TimeSpan.FromSeconds(3));
            });
        }

        [Fact]
        public async Task The_UDP_Fire_and_Forget_implementation_must_be_able_to_send_multipart_ByteString_without_binding()
        {
            var (_, localEndpoint) = await BindUdpAsync(TestActor);
            var data = Encoding.ASCII.GetBytes("This is multiline  string!").AsMemory();
            (await SimpleSender()).Tell(Udp.Send.Create(data, localEndpoint));

            await ExpectMsgAsync<Udp.Received>(x => x.Data.Span.SequenceEqual(data.Span).Should().BeTrue());
        }

        [Fact]
        public async Task BugFix_UDP_fire_and_forget_must_handle_batch_writes_when_bound()
        {
            var (server, serverLocalEndpoint) = await BindUdpAsync(TestActor);
            var (client, clientLocalEndpoint) = await BindUdpAsync(TestActor);
            var data = Encoding.ASCII.GetBytes("Fly little packet!").AsMemory();

            // queue 3 writes
            client.Tell(Udp.Send.Create(data, serverLocalEndpoint));
            client.Tell(Udp.Send.Create(data, serverLocalEndpoint));
            client.Tell(Udp.Send.Create(data, serverLocalEndpoint));

            var raw = await ReceiveNAsync(3, default).ToListAsync();
            var msgs = raw.Cast<Udp.Received>();
            msgs.Sum(x => x.Data.Length).Should().Be(data.Length*3);
            await ExpectNoMsgAsync(100.Milliseconds());

            // repeat in the other direction
            server.Tell(Udp.Send.Create(data, clientLocalEndpoint));
            server.Tell(Udp.Send.Create(data, clientLocalEndpoint));
            server.Tell(Udp.Send.Create(data, clientLocalEndpoint));

            raw = await ReceiveNAsync(3, default).ToListAsync();
            msgs = raw.Cast<Udp.Received>();
            msgs.Sum(x => x.Data.Length).Should().Be(data.Length * 3);
        }

        [Fact]
        public async Task The_UDP_Fire_and_Forget_implementation_must_be_able_to_send_several_packet_back_and_forth_with_binding()
        {
            var serverProbe = CreateTestProbe();
            var clientProbe = CreateTestProbe();
            var (server, serverLocalEndpoint) = await BindUdpAsync(serverProbe);
            var (client, clientLocalEndpoint) = await BindUdpAsync(clientProbe);

            async Task CheckSendingToClient(int iteration)
            {
                var iterBytes = Encoding.ASCII.GetBytes(iteration.ToString()).AsMemory();
                server.Tell(Udp.Send.Create(iterBytes, clientLocalEndpoint));
                await clientProbe.ExpectMsgAsync<Udp.Received>(x =>
                {
                    Encoding.ASCII.GetString(x.Data.Span).ShouldBe(iteration.ToString());
                    x.Sender.Is(serverLocalEndpoint).ShouldBeTrue($"Client sender {x.Sender} was expected to be {serverLocalEndpoint}");
                }, hint: $"sending to client failed in {iteration} iteration");
            }

            async Task CheckSendingToServer(int iteration)
            {
                var iterBytes = Encoding.ASCII.GetBytes(iteration.ToString()).AsMemory();
                client.Tell(Udp.Send.Create(iterBytes, serverLocalEndpoint));
                await serverProbe.ExpectMsgAsync<Udp.Received>(x =>
                {
                    Encoding.ASCII.GetString(x.Data.Span).ShouldBe(iteration.ToString());
                    x.Sender.Is(clientLocalEndpoint).ShouldBeTrue($"Server sender {x.Sender} was expected to be {clientLocalEndpoint}");
                }, hint: $"sending to client failed in {iteration} iteration");
            }

            const int iterations = 20;
            for (int i = 1; i <= iterations; i++) await CheckSendingToServer(i);
            for (int i = 1; i <= iterations; i++) await CheckSendingToClient(i);
            for (int i = 1; i <= iterations; i++)
            {
                if (i % 2 == 0) await CheckSendingToServer(i);
                else await CheckSendingToClient(i);
            }
        }

        [Fact]
        public async Task The_UDP_Fire_and_Forget_implementation_must_be_able_to_send_several_packets_in_a_row()
        {
            var (server, serverLocalEndpoint) = await BindUdpAsync(TestActor);
            var (client, clientLocalEndpoint) = await BindUdpAsync(TestActor);

            async Task CheckSendingToClient(ReadOnlyMemory<byte> expected)
            {
                await ExpectMsgAsync<Udp.Received>(x =>
                {
                    x.Data.Span.SequenceEqual(expected.Span).Should().BeTrue();
                    x.Sender.Is(serverLocalEndpoint).ShouldBeTrue($"{x.Sender} was expected to be {serverLocalEndpoint}");
                });
            }

            async Task CheckSendingToServer(ReadOnlyMemory<byte> expected)
            {
                await ExpectMsgAsync<Udp.Received>(x =>
                {
                    x.Data.Span.SequenceEqual(expected.Span).Should().BeTrue();
                    x.Sender.Is(clientLocalEndpoint).ShouldBeTrue($"{x.Sender} was expected to be {clientLocalEndpoint}");
                });
            }

            var data = new[]
            {
                Encoding.ASCII.GetBytes("a").AsMemory(),
                Encoding.ASCII.GetBytes("bb").AsMemory(),
                Encoding.ASCII.GetBytes("ccc").AsMemory(),
                Encoding.ASCII.GetBytes("dddd").AsMemory(),
                Encoding.ASCII.GetBytes("eeeee").AsMemory(),
                Encoding.ASCII.GetBytes("ffffff").AsMemory(),
                Encoding.ASCII.GetBytes("ggggggg").AsMemory(),
                Encoding.ASCII.GetBytes("hhhhhhhh").AsMemory(),
                Encoding.ASCII.GetBytes("iiiiiiiii").AsMemory(),
                Encoding.ASCII.GetBytes("jjjjjjjjjj").AsMemory()
            };

            var iterations = data.Length;
            for (int i = 0; i < iterations; i++) client.Tell(Udp.Send.Create(data[i], serverLocalEndpoint));
            for (int i = 0; i < iterations; i++) await CheckSendingToServer(data[i]);

            for (int i = 0; i < iterations; i++) server.Tell(Udp.Send.Create(data[i], clientLocalEndpoint));
            for (int i = 0; i < iterations; i++) await CheckSendingToClient(data[i]);
        }

        [Fact]
        public async Task The_UDP_Fire_and_Forget_implementation_must_call_SocketOption_beforeBind_method_before_bind()
        {
            var commander = CreateTestProbe();
            var assertOption = new AssertBeforeBind();
            commander.Send(
                Udp.Instance.Apply(Sys).Manager,
                new Udp.Bind(TestActor, new IPEndPoint(IPAddress.Loopback, 0), options: new[] {assertOption}));
            await commander.ExpectMsgAsync<Udp.Bound>();
            Assert.Equal(1, assertOption.BeforeCalled);
        }

        [Fact]
        public async Task The_UDP_Fire_and_Forget_implementation_must_call_SocketOption_afterConnect_method_after_binding()
        {
            var commander = CreateTestProbe();
            var assertOption = new AssertAfterChannelBind();
            commander.Send(
                Udp.Instance.Apply(Sys).Manager,
                new Udp.Bind(TestActor, new IPEndPoint(IPAddress.Loopback, 0), options: new[] { assertOption }));
            await commander.ExpectMsgAsync<Udp.Bound>();
            Assert.Equal(1, assertOption.AfterCalled);
        }

        [Fact]
        public async Task The_UDP_Fire_and_Forget_implementation_must_call_DatagramChannelCreator_create_method_when_opening_channel()
        {
            var commander = CreateTestProbe();
            var assertOption = new AssertOpenDatagramChannel();
            commander.Send(
                Udp.Instance.Apply(Sys).Manager,
                new Udp.Bind(
                    TestActor,
                    new IPEndPoint(IPAddress.Loopback, 0),
                    options: new[] { assertOption }));
            await commander.ExpectMsgAsync<Udp.Bound>();
            Assert.Equal(1, assertOption.OpenCalled);
        }


        class AssertBeforeBind : Inet.SocketOption
        {
            public int BeforeCalled { get; private set; }

            public override void BeforeDatagramBind(Socket ds)
            {
                Assert.True(!ds.IsBound);
                BeforeCalled += 1;
            }
        }

        class AssertAfterChannelBind : Inet.SocketOptionV2
        {
            public int AfterCalled { get; set; }
            public override void AfterBind(Socket s)
            {
                Assert.True(s.IsBound);
                AfterCalled += 1;
            }
        }

        class AssertOpenDatagramChannel : Inet.DatagramChannelCreator
        {
            public int OpenCalled { get; set; }

            public override Socket Create(AddressFamily addressFamily)
            {
                OpenCalled += 1;
                return base.Create(addressFamily);
            }
        }
    }
}

//-----------------------------------------------------------------------
// <copyright file="UdpConnectedIntegrationSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.IO;
using Akka.IO.Buffers;
using Akka.TestKit;
using FluentAssertions;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Tests.IO
{
    public class UdpConnectedIntegrationSpec : AkkaSpec
    {
        public UdpConnectedIntegrationSpec(ITestOutputHelper output)
            : base("""
                   
                                       akka.actor.serialize-creators = on
                                       akka.actor.serialize-messages = on
                   
                                       akka.io.udp-connected.buffer-pool = "akka.io.udp-connected.direct-buffer-pool"
                                       akka.io.udp-connected.nr-of-selectors = 1
                                       # This comes out to be about 1.6 Mib maximum total buffer size
                                       akka.io.udp-connected.direct-buffer-pool.buffer-size = 512
                                       akka.io.udp-connected.direct-buffer-pool.buffers-per-segment = 32
                                       akka.io.udp-connected.direct-buffer-pool.buffer-pool-limit = 100
                   
                                       akka.io.udp.buffer-pool = "akka.io.udp.direct-buffer-pool"
                                       akka.io.udp.nr-of-selectors = 1
                                       # This comes out to be about 1.6 Mib maximum total buffer size
                                       akka.io.udp.direct-buffer-pool.buffer-size = 512
                                       akka.io.udp.direct-buffer-pool.buffers-per-segment = 32
                                       akka.io.udp.direct-buffer-pool.buffer-pool-limit = 100
                                       akka.io.udp.trace-logging = true
                                       akka.loglevel = DEBUG
                   """, output)
        {
        }

        private async Task<(IActorRef, IPEndPoint)> BindUdpAsync(IActorRef handler)
        {
            var commander = CreateTestProbe();
            commander.Send(Udp.Instance.Apply(Sys).Manager, new Udp.Bind(handler, new IPEndPoint(IPAddress.Loopback, 0)));
            IPEndPoint localAddress = null; 
            await commander.ExpectMsgAsync<Udp.Bound>(x => localAddress = (IPEndPoint)x.LocalAddress); 
            return (commander.Sender, localAddress);
        }

        private async Task<(IActorRef, IPEndPoint)> ConnectUdpAsync(IPEndPoint localAddress, IPEndPoint remoteAddress, IActorRef handler)
        {
            var commander = CreateTestProbe();
            IPEndPoint realLocalAddress = null; 
            commander.Send(
                UdpConnected.Instance.Apply(Sys).Manager, 
                new UdpConnected.Connect(handler, remoteAddress, localAddress, [
                    new TestSocketOption(socket => realLocalAddress = (IPEndPoint)socket.LocalEndPoint)
                ]));
            await commander.ExpectMsgAsync<UdpConnected.Connected>();
            return (commander.Sender, realLocalAddress);
        }

        private async Task<(IActorRef, IPEndPoint)> ConnectUdpAsync(IPEndPoint remoteAddress, IActorRef handler)
        {
            var commander = CreateTestProbe();
            IPEndPoint clientEndpoint = null; 
            commander.Send(
                UdpConnected.Instance.Apply(Sys).Manager, 
                new UdpConnected.Connect(handler, remoteAddress, options:
                [
                    new TestSocketOption(socket => 
                        clientEndpoint = (IPEndPoint)socket.LocalEndPoint)
                ]));
            await commander.ExpectMsgAsync<UdpConnected.Connected>();
            return (commander.Sender, clientEndpoint);
        }

        [Fact]
        public async Task The_UDP_connection_oriented_implementation_must_be_able_to_send_and_receive_without_binding()
        {
            var (server, serverLocalEndpoint) = await BindUdpAsync(TestActor);
            var data1 = ByteString.FromString("To infinity and beyond!");
            var data2 = ByteString.FromString("All your datagram belong to us");

            var (client, clientLocalEndpoint) =await ConnectUdpAsync(null, serverLocalEndpoint, TestActor);
            client.Tell(UdpConnected.Send.Create(data1));

            var clientAddress = await ExpectMsgOfAsync(TimeSpan.FromSeconds(3), "", msg =>
            {
                if (msg is not Udp.Received received) throw new Exception();
                received.Data.ShouldBe(data1);
                received.Sender.ShouldBe(clientLocalEndpoint);
                return received.Sender;
            });

            server.Tell(Udp.Send.Create(data2, clientAddress));

            await ExpectMsgAsync<UdpConnected.Received>(x => x.Data.ShouldBe(data2));
        }

        [Fact]
        public async Task The_UDP_connection_oriented_implementation_must_be_able_to_send_and_receive_with_binding()
        {
            var serverProbe = CreateTestProbe();
            var (server, serverLocalEndpoint) = await BindUdpAsync(serverProbe);
            var data1 = ByteString.FromString("To infinity") + ByteString.FromString(" and beyond!");
            var data2 = ByteString.FromString("All your datagram belong to us");
            var clientProbe = CreateTestProbe();
            var (client, clientLocalEndpoint) = await  ConnectUdpAsync(serverLocalEndpoint, clientProbe);
            client.Tell(UdpConnected.Send.Create(data1));

            await ExpectMsgOfAsync(TimeSpan.FromSeconds(3), "", serverProbe, msg =>
            {
                if (msg is not Udp.Received received) throw new Exception();
                received.Data.ShouldBe(data1);
                return received.Sender;
            });

            server.Tell(Udp.Send.Create(data2, clientLocalEndpoint));

            await clientProbe.ExpectMsgAsync<UdpConnected.Received>(x => x.Data.ShouldBe(data2));
        }

        [Fact]
        public async Task The_UDP_connection_oriented_implementation_must_to_send_batch_writes_and_reads()
        {
            var serverProbe = CreateTestProbe();
            var (server, serverEndPoint) = await BindUdpAsync(serverProbe);
            var clientProbe = CreateTestProbe();
            var (client, clientEndPoint) = await ConnectUdpAsync(serverEndPoint, clientProbe);
            
            var data = ByteString.FromString("Fly little packet!");

            // queue 3 writes
            client.Tell(UdpConnected.Send.Create(data));
            client.Tell(UdpConnected.Send.Create(data));
            client.Tell(UdpConnected.Send.Create(data));

            var raw = await serverProbe.ReceiveNAsync(3, default).ToListAsync();
            var serverMsgs = raw.Cast<Udp.Received>();
            serverMsgs.Sum(x => x.Data.Count).Should().Be(data.Count * 3);
            await serverProbe.ExpectNoMsgAsync(100.Milliseconds());

            // repeat in the other direction
            server.Tell(Udp.Send.Create(data, clientEndPoint));
            server.Tell(Udp.Send.Create(data, clientEndPoint));
            server.Tell(Udp.Send.Create(data, clientEndPoint));

            raw = await clientProbe.ReceiveNAsync(3, default).ToListAsync();
            var clientMsgs = raw.Cast<UdpConnected.Received>();
            clientMsgs.Sum(x => x.Data.Count).Should().Be(data.Count * 3);
        }
        
        [Fact]
        public async Task The_UDP_connection_oriented_implementation_must_not_leak_memory()
        {
            const int batchCount = 2000;
            const int batchSize = 100;
            
            var udpConnection = UdpConnected.Instance.Apply(Sys);
            var poolInfo = udpConnection.SocketEventArgsPool.BufferPoolInfo;
            poolInfo.Type.Should().Be(typeof(DirectBufferPool));
            poolInfo.Free.Should().Be(poolInfo.TotalSize);
            poolInfo.Used.Should().Be(0);
            
            var serverProbe = CreateTestProbe();
            var (server, serverEndPoint) = await BindUdpAsync(serverProbe);

            var clientProbe = CreateTestProbe();
            var (client, clientEndPoint) = await ConnectUdpAsync(serverEndPoint, clientProbe);
            
            var data = ByteString.FromString("Fly little packet!");

            // send a lot of packets through, the byte buffer pool should not leak anything
            for (var n = 0; n < batchCount; ++n)
            {
                for (var j = 0; j < batchSize; ++j)
                    client.Tell(UdpConnected.Send.Create(data));

                var msgs = await serverProbe.ReceiveNAsync(batchSize, TimeSpan.FromSeconds(10))
                    .Cast<Udp.Received>().ToListAsync();
                msgs.Sum(m => m.Data.Count).Should().Be(data.Count * batchSize);
            }

            // stop all connections so all receives are stopped and all pending SocketAsyncEventArgs are collected
            server.Tell(Udp.Unbind.Instance, serverProbe);
            await serverProbe.ExpectMsgAsync<Udp.Unbound>();
            client.Tell(UdpConnected.Disconnect.Instance, clientProbe);
            await clientProbe.ExpectMsgAsync<UdpConnected.Disconnected>();
            
            // wait for all SocketAsyncEventArgs to be released
            await Task.Delay(1000);
            
            poolInfo = udpConnection.SocketEventArgsPool.BufferPoolInfo;
            poolInfo.Type.Should().Be(typeof(DirectBufferPool));
            poolInfo.Free.Should().Be(poolInfo.TotalSize);
            poolInfo.Used.Should().Be(0);
        }

        [Fact(DisplayName = nameof(Should_BindRequestedLocalPort_When_ConnectSpecifiesLocalAddress))]
        public async Task Should_BindRequestedLocalPort_When_ConnectSpecifiesLocalAddress()
        {
            var server = CreateTestProbe();
            var (_, remoteAddress) = await BindUdpAsync(server.Ref);

            // port 0 lets the OS pick a free port; binding the remote address instead fails because the server holds it
            var (connection, actualAddress) = await ConnectUdpAsync(new IPEndPoint(IPAddress.Loopback, 0), remoteAddress, TestActor);
            Assert.NotEqual(remoteAddress, actualAddress);
            connection.Tell(UdpConnected.Send.Create(ByteString.FromBytes(new byte[] { 42 })));
            var received = await server.ExpectMsgAsync<Udp.Received>(TimeSpan.FromSeconds(3));
            Assert.Equal(actualAddress, received.Sender);
        }

        [Fact(DisplayName = nameof(Should_AcknowledgeDatagram_When_SentByAnotherActor))]
        public async Task Should_AcknowledgeDatagram_When_SentByAnotherActor()
        {
            var server = CreateTestProbe();
            var (_, remoteAddress) = await BindUdpAsync(server.Ref);
            var connector = CreateTestProbe();
            connector.Send(UdpConnected.Instance.Apply(Sys).Manager,
                new UdpConnected.Connect(connector.Ref, remoteAddress));
            await connector.ExpectMsgAsync<UdpConnected.Connected>(TimeSpan.FromSeconds(3));

            const string ack = "sent";
            var sender = CreateTestProbe();
            sender.Send(connector.Sender, new UdpConnected.Send(ByteString.FromBytes(new byte[] { 42 }), ack));
            await server.ExpectMsgAsync<Udp.Received>(TimeSpan.FromSeconds(3));
            await sender.ExpectMsgAsync(ack, TimeSpan.FromSeconds(3));
        }

    }
}

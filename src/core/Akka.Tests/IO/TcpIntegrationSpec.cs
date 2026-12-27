//-----------------------------------------------------------------------
// <copyright file="TcpIntegrationSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.IO;
using Akka.TestKit;
using Akka.Util.Internal;
using Xunit;
using FluentAssertions;
using System.Runtime.InteropServices;
using Akka.Util;

namespace Akka.Tests.IO
{
    public class TcpIntegrationSpec : AkkaSpec
    {
        public const int InternalConnectionActorMaxQueueSize = 10000;
        
        class Aye : Tcp.Event { public static readonly Aye Instance = new(); }
        class Yes : Tcp.Event { public static readonly Yes Instance = new(); }
        class Ack : Tcp.Event { public static readonly Ack Instance = new(); }

        class AckWithValue : Tcp.Event
        {
            public object Value { get; }
            public static AckWithValue Create(object value) => new(value);
            private AckWithValue(object value) { Value = value; }
        }

        
        public TcpIntegrationSpec(ITestOutputHelper output)
            : base($@"akka.loglevel = DEBUG
                     akka.actor.serialize-creators = on
                     akka.actor.serialize-messages = on
                     akka.io.tcp.trace-logging = true
                     akka.io.tcp.write-commands-queue-max-size = {InternalConnectionActorMaxQueueSize}", output: output)
        { }

        private async Task VerifyActorTermination(IActorRef actor)
        {
            await WatchAsync(actor);
            await ExpectTerminatedAsync(actor);
        }

        [Fact]
        public async Task The_TCP_transport_implementation_should_properly_bind_a_test_server()
        {
            await new TestSetup(this).RunAsync(async _ => await Task.CompletedTask);
        }

        [Fact]
        public async Task The_TCP_transport_implementation_should_allow_connecting_to_and_disconnecting_from_the_test_server()
        {
            await new TestSetup(this).RunAsync(async x =>
            {
                var actors = await x.EstablishNewClientConnectionAsync();
                actors.ClientHandler.Send(actors.ClientConnection, Tcp.Close.Instance);
                await actors.ClientHandler.ExpectMsgAsync<Tcp.Closed>();
                
                await actors.ServerHandler.ExpectMsgAsync<Tcp.PeerClosed>();
                await VerifyActorTermination(actors.ClientConnection);
                await VerifyActorTermination(actors.ServerConnection);
            });
        }

        [Fact(DisplayName = nameof(Should_CloseConnection_When_SelfRegisteredClientStops))]
        public async Task Should_CloseConnection_When_SelfRegisteredClientStops()
        {
            var server = CreateTestProbe();
            server.Send(Sys.Tcp(), new Tcp.Bind(server.Ref, new IPEndPoint(IPAddress.Loopback, 0)));
            var bound = await server.ExpectMsgAsync<Tcp.Bound>(TimeSpan.FromSeconds(3));

            var client = CreateTestProbe();
            client.Send(Sys.Tcp(), new Tcp.Connect(bound.LocalAddress));
            await client.ExpectMsgAsync<Tcp.Connected>(TimeSpan.FromSeconds(3));
            var connection = client.LastSender;
            client.Send(connection, new Tcp.Register(client.Ref));

            await server.ExpectMsgAsync<Tcp.Connected>(TimeSpan.FromSeconds(3));
            server.Reply(new Tcp.Register(server.Ref));

            // Wait for a write acknowledgment so the client is registered before it stops.
            client.Send(connection, Tcp.Write.Create(ByteString.FromBytes(new byte[] { 42 }), Ack.Instance));
            await client.ExpectMsgAsync<Ack>(TimeSpan.FromSeconds(3));
            await WatchAsync(connection);
            Sys.Stop(client.Ref);
            await ExpectTerminatedAsync(connection, TimeSpan.FromSeconds(3));
        }

        [Fact]
        public async Task The_TCP_transport_implementation_should_properly_handle_connection_abort_from_client_side()
        {
            await new TestSetup(this).RunAsync(async x =>
            {
                var actors = await x.EstablishNewClientConnectionAsync();
                actors.ClientHandler.Send(actors.ClientConnection, Tcp.Abort.Instance);
                await actors.ClientHandler.ExpectMsgAsync<Tcp.Aborted>();
                await actors.ServerHandler.ExpectMsgAsync<Tcp.ErrorClosed>();
                await VerifyActorTermination(actors.ClientConnection);
                await VerifyActorTermination(actors.ServerConnection);
            });
        }

        [Fact]
        public async Task The_TCP_transport_implementation_should_properly_handle_connection_abort_from_client_side_after_chit_chat()
        {
            await new TestSetup(this).RunAsync(async x =>
            {
                var actors = await x.EstablishNewClientConnectionAsync();
                await ChitChat(actors);

                actors.ClientHandler.Send(actors.ClientConnection, Tcp.Abort.Instance);
                await actors.ClientHandler.ExpectMsgAsync<Tcp.Aborted>();
                await actors.ServerHandler.ExpectMsgAsync<Tcp.ErrorClosed>();
                await VerifyActorTermination(actors.ClientConnection);
                await VerifyActorTermination(actors.ServerConnection);
            });   
        }

        [Fact]
        public async Task The_TCP_transport_implementation_should_properly_handle_connection_abort_via_PoisonPill_from_client_side()
        {
            await new TestSetup(this).RunAsync(async x =>
            {
                var actors = await x.EstablishNewClientConnectionAsync();
                actors.ClientHandler.Send(actors.ClientConnection, PoisonPill.Instance);
                await VerifyActorTermination(actors.ClientConnection);
                
                await actors.ServerHandler.ExpectMsgAsync<Tcp.ErrorClosed>();
                await VerifyActorTermination(actors.ServerConnection);
            });
        }

        [Fact]
        public async Task The_TCP_transport_implementation_should_properly_handle_connection_abort_via_PoisonPill_from_client_side_after_chit_chat()
        {
            await new TestSetup(this).RunAsync(async x =>
            {
                var actors = await x.EstablishNewClientConnectionAsync();
                await ChitChat(actors);

                actors.ClientHandler.Send(actors.ClientConnection, PoisonPill.Instance);
                await VerifyActorTermination(actors.ClientConnection);

                await actors.ServerHandler.ExpectMsgAsync<Tcp.ErrorClosed>();
                await VerifyActorTermination(actors.ServerConnection);
            });
        }

        [Fact]
        public async Task The_TCP_transport_implementation_should_properly_handle_connection_abort_via_PoisonPill_from_server_side()
        {
            await new TestSetup(this).RunAsync(async x =>
            {
                var actors = await x.EstablishNewClientConnectionAsync();
                actors.ServerHandler.Send(actors.ServerConnection, PoisonPill.Instance);
                await VerifyActorTermination(actors.ServerConnection);

                await actors.ClientHandler.ExpectMsgAsync<Tcp.ErrorClosed>();
                await VerifyActorTermination(actors.ClientConnection);
            });
        }

        [Fact]
        public async Task The_TCP_transport_implementation_should_properly_handle_connection_abort_via_PoisonPill_from_server_side_after_chit_chat()
        {
            await new TestSetup(this).RunAsync(async x =>
            {
                var actors = await x.EstablishNewClientConnectionAsync();
                await ChitChat(actors);

                actors.ServerHandler.Send(actors.ServerConnection, PoisonPill.Instance);
                await VerifyActorTermination(actors.ServerConnection);

                await actors.ClientHandler.ExpectMsgAsync<Tcp.ErrorClosed>();
                await VerifyActorTermination(actors.ClientConnection);
            });
        }

        [InlineData(AddressFamily.InterNetworkV6)]
        [InlineData(AddressFamily.InterNetwork)]
        [Theory]
        public async Task The_TCP_transport_implementation_should_properly_support_connecting_to_DNS_endpoints(AddressFamily family)
        {
            var serverHandler = CreateTestProbe();
            var bindCommander = CreateTestProbe();
            bindCommander.Send(Sys.Tcp(), new Tcp.Bind(serverHandler.Ref, new IPEndPoint(family == AddressFamily.InterNetwork ? IPAddress.Loopback 
                : IPAddress.IPv6Loopback, 0)));
            var boundMsg = await bindCommander.ExpectMsgAsync<Tcp.Bound>();

            // setup client to connect 
            var targetAddress = new DnsEndPoint("localhost", boundMsg.LocalAddress.AsInstanceOf<IPEndPoint>().Port);
            var clientHandler = CreateTestProbe();
            Sys.Tcp().Tell(new Tcp.Connect(targetAddress), clientHandler);
            await clientHandler.ExpectMsgAsync<Tcp.Connected>(TimeSpan.FromSeconds(3));
            var clientEp = clientHandler.Sender;
            clientEp.Tell(new Tcp.Register(clientHandler));
            await serverHandler.ExpectMsgAsync<Tcp.Connected>();
            serverHandler.Sender.Tell(new Tcp.Register(serverHandler));

            var str = Enumerable.Repeat("f", 567).Join("");
            var testData = ByteString.FromString(str);
            clientEp.Tell(Tcp.Write.Create(testData, Ack.Instance), clientHandler);
            await clientHandler.ExpectMsgAsync<Ack>();
            var received = await serverHandler
                .ReceiveWhileAsync(o => o as Tcp.Received, 
                    RemainingOrDefault, 
                    TimeSpan.FromSeconds(0.5)).ToListAsync();

            received.Sum(s => s.Data.Count).Should().Be(testData.Count);
        }

        [Fact]
        public async Task BugFix_3021_Tcp_Should_not_drop_large_messages()
        {
            await new TestSetup(this).RunAsync(async x =>
            {
                var actors = await x.EstablishNewClientConnectionAsync();

                // create a large-ish byte string
                const int length = 2064;
                var buffer1 = new byte[length];
                ThreadLocalRandom.Current.NextBytes(buffer1);
                
                var buffer2 = new byte[length];
                ThreadLocalRandom.Current.NextBytes(buffer2);
                
                var buffer3 = new byte[length];
                ThreadLocalRandom.Current.NextBytes(buffer3);

                // queue 3 writes
                actors.ClientHandler.Send(actors.ClientConnection, Tcp.Write.Create(ByteString.FromBytes(buffer1)));
                actors.ClientHandler.Send(actors.ClientConnection, Tcp.Write.Create(ByteString.FromBytes(buffer2)));
                actors.ClientHandler.Send(actors.ClientConnection, Tcp.Write.Create(ByteString.FromBytes(buffer3)));

                var serverMsgs = await actors.ServerHandler.ReceiveWhileAsync(o =>
                {
                    return o as Tcp.Received;
                }, RemainingOrDefault, TimeSpan.FromSeconds(2)).ToListAsync();

                serverMsgs.Sum(s => s.Data.Count).Should().Be(length*3);
                
                // verify that the messages are in the same order as they were sent
                var bigBuffer = new byte[length * 3];
                var offset = 0;
                foreach (var serverMsg in serverMsgs)
                {
                    serverMsg.Data.CopyTo(bigBuffer, offset, serverMsg.Data.Count);
                    offset += serverMsg.Data.Count;
                }
                
                var recv1 = bigBuffer.Slice(0, length).ToArray();
                Assert.Equivalent(recv1, buffer1);
                
                var recv2 = bigBuffer.Slice(length, length).ToArray();
                Assert.Equivalent(recv2, buffer2);
                
                var recv3 = bigBuffer.Slice(length * 2, length).ToArray();
                Assert.Equivalent(recv3, buffer3);
            });
        }

        [Fact]
        public async Task When_sending_Close_to_TcpManager_Should_log_detailed_error_message()
        {
            await new TestSetup(this).RunAsync(async x =>
            {
                // Setup multiple clients
                var actors = await x.EstablishNewClientConnectionAsync();

                // Error message should contain invalid message type
                await EventFilter.Error(contains: nameof(Tcp.Close)).ExpectOneAsync(() => {
                    // Sending `Tcp.Close` to TcpManager instead of outgoing connection
                    Sys.Tcp().Tell(Tcp.Close.Instance, actors.ClientHandler);
                    return Task.CompletedTask;
                });
                // Should also contain ref to documentation
                await EventFilter.Error(contains: "https://getakka.net/articles/networking/io.html").ExpectOneAsync(() => {
                    // Sending `Tcp.Close` to TcpManager instead of outgoing connection
                    Sys.Tcp().Tell(Tcp.Close.Instance, actors.ClientHandler);
                    return Task.CompletedTask;
                });
            });
        }

        [Fact]
        public async Task Write_before_Register_should_not_be_silently_dropped()
        {
            await new TestSetup(this).RunAsync(async x =>
            {
                var actors = await x.EstablishNewClientConnectionAsync(registerClientHandler: false);

                var msg = ByteString.FromString("msg"); // 3 bytes

                await EventFilter.Warning(new Regex("Received Write command before Register[^3]+3 bytes")).ExpectOneAsync(() => {
                    actors.ClientHandler.Send(actors.ClientConnection, Tcp.Write.Create(msg));
                    actors.ClientConnection.Tell(new Tcp.Register(actors.ClientHandler));
                    return Task.CompletedTask;
                });
                
                var serverMsgs = await actors.ServerHandler.ReceiveWhileAsync(o =>
                {
                    return o as Tcp.Received;
                }, RemainingOrDefault, TimeSpan.FromSeconds(2)).ToListAsync();

                serverMsgs.Should().HaveCount(1).And.Subject.Should().Contain(m => m.Data.Equals(msg));
            });
        }
        
        [Fact]
        public async Task Write_before_Register_should_Be_dropped_if_buffer_is_full()
        {
            await new TestSetup(this).RunAsync(async x =>
            {
                var actors = await x.EstablishNewClientConnectionAsync(registerClientHandler: false);

                var overflowData = ByteString.FromBytes(new byte[InternalConnectionActorMaxQueueSize + 1]);

                // We do not want message about receiving Write to be logged, if the write was actually discarded
                await EventFilter.Warning(new Regex("Received Write command before Register[^3]+3 bytes")).ExpectAsync(0, () => {
                    actors.ClientHandler.Send(actors.ClientConnection, Tcp.Write.Create(overflowData));
                    return Task.CompletedTask;
                });
                
                await actors.ClientHandler.ExpectMsgAsync<Tcp.CommandFailed>(TimeSpan.FromSeconds(10));
                
                // After failed receive, next "good" writes should be handled with no issues
                actors.ClientHandler.Send(actors.ClientConnection, Tcp.Write.Create(ByteString.FromBytes(new byte[1])));
                actors.ClientHandler.Send(actors.ClientConnection, new Tcp.Register(actors.ClientHandler));
                var serverMsgs = await actors.ServerHandler.ReceiveWhileAsync(o => o as Tcp.Received, RemainingOrDefault, TimeSpan.FromSeconds(2)).ToListAsync();
                serverMsgs.Should().HaveCount(1).And.Subject.Should().Contain(m => m.Data.Count == 1);
            });
        }

        [Fact]
        public async Task When_multiple_concurrent_writing_clients_Should_not_lose_messages()
        {
            const int clientsCount = 50;
            
            await new TestSetup(this).RunAsync(async x =>
            {
                // Setup multiple clients
                var actors = await x.EstablishNewClientConnectionAsync();

                // Each client sends his index to server
                var clients = Enumerable.Range(0, clientsCount).Select(i => (Index: i, Probe: CreateTestProbe($"test-client-{i}"))).ToArray();
                var counter = new AtomicCounter(0);
                Parallel.ForEach(clients, client =>
                {
                    var msg = ByteString.FromString(client.Index.ToString());
                    counter.AddAndGet(msg.Count);
                    client.Probe.Send(actors.ClientConnection, Tcp.Write.Create(msg));
                });
                
                // All messages data should be received
                var received = await actors.ServerHandler.ReceiveWhileAsync(o => o as Tcp.Received, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1.5)).ToListAsync();
                received.Sum(r => r.Data.Count).ShouldBe(counter.Current);
            });
        }
        
        [Fact]
        public async Task When_multiple_concurrent_writing_clients_All_acks_should_be_received()
        {
            const int clientsCount = 50;
            
            await new TestSetup(this).RunAsync(async x =>
            {
                // Setup multiple clients
                var actors = await x.EstablishNewClientConnectionAsync();

                // Each client sends their index to server
                var indexRange = Enumerable.Range(0, clientsCount).ToList();
                var clients = indexRange.Select(i => (Index: i, Probe: CreateTestProbe($"test-client-{i}"))).ToArray();
                Parallel.ForEach(clients, client =>
                {
                    var msg = ByteString.FromBytes([0]);
                    client.Probe.Send(actors.ClientConnection, Tcp.Write.Create(msg, AckWithValue.Create(client.Index)));
                });
                
                // All acks should be received
                foreach(var client in clients)
                {
                    await client.Probe.ExpectMsgAsync<AckWithValue>(ack => ack.Value.ShouldBe(client.Index), TimeSpan.FromSeconds(10));
                }
            });
        }
        
        [Fact]
        public async Task When_multiple_writing_clients_Should_receive_messages_in_order()
        {
            const int clientsCount = 50;
            
            await new TestSetup(this).RunAsync(async x =>
            {
                // Setup multiple clients
                var actors = await x.EstablishNewClientConnectionAsync();

                // Each client sends their index to server
                var clients = Enumerable.Range(0, clientsCount).Select(i => (Index: i, Probe: CreateTestProbe($"test-client-{i}"))).ToArray();
                var contentBuilder = new StringBuilder();
                clients.ForEach(client =>
                {
                    var msg = client.Index.ToString();
                    contentBuilder.Append(msg);
                    client.Probe.Send(actors.ClientConnection, Tcp.Write.Create(ByteString.FromString(msg)));
                });
                
                // All messages data should be received, and be in the same order as they were sent
                var received = await actors.ServerHandler.ReceiveWhileAsync(o => o as Tcp.Received, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(1.5)).ToListAsync();
                var content = string.Join("", received.Select(r => r.Data.ToString()));
                content.ShouldBe(contentBuilder.ToString());
            });
        }

         [Fact]
        public async Task Should_fail_writing_when_buffer_is_filled()
        {
            await new TestSetup(this).RunAsync(async x =>
            {
                var actors = await x.EstablishNewClientConnectionAsync();

                // create a buffer-overflow message
                var overflowData = ByteString.FromBytes(new byte[InternalConnectionActorMaxQueueSize + 1]);
                var goodData = ByteString.FromBytes(new byte[InternalConnectionActorMaxQueueSize]);

                // If test runner is too loaded, let it try ~3 times with 5 pause interval
                await AwaitAssertAsync(async () =>
                {
                    // try sending overflow
                    actors.ClientHandler.Send(actors.ClientConnection, Tcp.Write.Create(goodData)); // this is sent immediately
                    actors.ClientHandler.Send(actors.ClientConnection, Tcp.Write.Create(overflowData)); // this will fail
                    await actors.ClientHandler.ExpectMsgAsync<Tcp.CommandFailed>();

                    // First message will go through, second one will not
                    (await actors.ServerHandler.ReceiveWhileAsync(TimeSpan.FromSeconds(1), m => m as Tcp.Received).ToListAsync())
                        .Sum(m => m.Data.Count)
                        .Should().Be(InternalConnectionActorMaxQueueSize);
                
                    // Check that almost-overflow size does not cause any problems
                    //actors.ClientHandler.Send(actors.ClientConnection, Tcp.ResumeWriting.Instance); // Recover after send failure
                    actors.ClientHandler.Send(actors.ClientConnection, Tcp.Write.Create(goodData));
                    (await actors.ServerHandler.ReceiveWhileAsync(TimeSpan.FromSeconds(1), m => m as Tcp.Received).ToListAsync())
                        .Sum(m => m.Data.Count)
                        .Should().Be(InternalConnectionActorMaxQueueSize);
                }, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(3)); // 3 attempts by ~25 seconds + 5 sec pause
            });
        }

        
        [Fact]
        public async Task The_TCP_transport_implementation_should_properly_complete_one_client_server_request_response_cycle()
        {
            await new TestSetup(this).RunAsync(async x =>
            {
                var actors = await x.EstablishNewClientConnectionAsync();

                actors.ClientHandler.Send(actors.ClientConnection, Tcp.Write.Create(ByteString.FromString("Captain on the bridge!"), Aye.Instance));
                await actors.ClientHandler.ExpectMsgAsync(Aye.Instance);
                (await actors.ServerHandler.ExpectMsgAsync<Tcp.Received>()).Data.ToString(Encoding.ASCII).ShouldBe("Captain on the bridge!");

                actors.ServerHandler.Send(actors.ServerConnection, Tcp.Write.Create(ByteString.FromString("For the king!"), Yes.Instance));
                await actors.ServerHandler.ExpectMsgAsync(Yes.Instance);
                (await actors.ClientHandler.ExpectMsgAsync<Tcp.Received>()).Data.ToString(Encoding.ASCII).ShouldBe("For the king!");

                actors.ServerHandler.Send(actors.ServerConnection, Tcp.Close.Instance);
                await actors.ServerHandler.ExpectMsgAsync<Tcp.Closed>();
                await actors.ClientHandler.ExpectMsgAsync<Tcp.PeerClosed>();

                await VerifyActorTermination(actors.ClientConnection);
                await VerifyActorTermination(actors.ServerConnection);
            });
        }

        
        [Fact]
        public async Task The_TCP_transport_implementation_should_support_waiting_for_writes_with_backpressure()
        {
            var transmittedBytes = InternalConnectionActorMaxQueueSize;
            await new TestSetup(this).RunAsync(async x =>
            {
                x.BindOptions = [new Inet.SO.SendBufferSize(1024)];
                x.ConnectOptions = [new Inet.SO.SendBufferSize(1024)];

                var actors = await x.EstablishNewClientConnectionAsync();

                actors.ServerHandler.Send(actors.ServerConnection, Tcp.Write.Create(ByteString.FromBytes(new byte[transmittedBytes]), Ack.Instance));
                await actors.ServerHandler.ExpectMsgAsync(Ack.Instance);

                await x.ExpectReceivedDataAsync(actors.ClientHandler, transmittedBytes);
            });
        }

        [Fact]
        public async Task The_TCP_transport_implementation_dont_report_Connected_when_endpoint_isnt_responding()
        {
            var connectCommander = CreateTestProbe();
            // a "random" endpoint hopefully unavailable since it's in the test-net IP range
            var endpoint = new IPEndPoint(IPAddress.Parse("192.0.2.1"), 23825);
            connectCommander.Send(Sys.Tcp(), new Tcp.Connect(endpoint));
            // expecting CommandFailed or no reply (within timeout)
            var replies = await connectCommander.ReceiveWhileAsync(TimeSpan.FromSeconds(1), x => x as Tcp.Connected).ToListAsync();
            replies.Count.ShouldBe(0);
        }

        [Fact]
        public async Task Should_report_Error_only_once_when_connecting_to_unreachable_DnsEndpoint()
        {
            var probe = CreateTestProbe();
            var endpoint = new DnsEndPoint("fake", 1000);
            Sys.Tcp().Tell(new Tcp.Connect(endpoint), probe.Ref);
            
            // expecting CommandFailed or no reply (within timeout)
            var replies = await probe.ReceiveWhileAsync(TimeSpan.FromSeconds(5), x => x as Tcp.CommandFailed).ToListAsync();
            replies.Count.ShouldBe(1);
        }

        [Fact]
        public async Task Should_report_CommandFailed_when_a_scheduled_connect_retry_throws()
        {
            // Regression test for https://github.com/akkadotnet/akka.net/issues/8195
            //
            // When a connect attempt fails, TcpOutgoingConnection schedules a retry. That retry
            // used to run on the scheduler thread, so any exception it threw (e.g.
            // PlatformNotSupportedException on Linux when reusing a socket after a failed
            // connect) was logged and swallowed by the scheduler - the commander was never
            // told and stayed stuck forever.
            //
            // This exercises the same code path deterministically and cross-platform: an
            // IPv4-forced socket is driven down the DNS-fallback retry path and asked to
            // retry against an IPv6 address, which throws NotSupportedException everywhere.
            // The fix must surface that failure to the commander as Tcp.CommandFailed.

            const string host = "akka-test-8195.invalid";

            // Pre-seed the DNS cache so the host resolves to BOTH an IPv4 and an IPv6
            // address, forcing TcpOutgoingConnection down its DNS-fallback retry path.
            var cache = (SimpleDnsCache)Akka.IO.Dns.Instance.Apply(Sys).Cache;
            cache.Put(
                new Akka.IO.Dns.Resolved(host, new[] { IPAddress.Loopback }, new[] { IPAddress.IPv6Loopback }),
                ttl: (long)TimeSpan.FromMinutes(10).TotalMilliseconds);

            // Grab a free loopback port then release it, so the connection attempt is refused.
            int port;
            using (var probeSocket = new Socket(SocketType.Stream, ProtocolType.Tcp))
            {
                probeSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                port = ((IPEndPoint)probeSocket.LocalEndPoint).Port;
            }

            // OutgoingSocketForceIpv4 => the connection actor allocates an IPv4-only socket,
            // so the IPv6 fallback retry throws NotSupportedException.
            var settings = TcpSettings.Create(Sys) with { OutgoingSocketForceIpv4 = true };

            var connectCommander = CreateTestProbe();
            connectCommander.Send(Sys.Tcp(),
                new Tcp.Connect(new DnsEndPoint(host, port)) { TcpSettings = settings });

            await connectCommander.ExpectMsgAsync<Tcp.CommandFailed>(TimeSpan.FromSeconds(10));
        }

        [Fact]
        public async Task The_TCP_transport_implementation_handle_tcp_connection_actor_death_properly()
        {
            await new TestSetup(this, shouldBindServer:false).RunAsync(async _ =>
            {
                var serverSocket = new Socket(SocketType.Stream, ProtocolType.Tcp);
                serverSocket.Bind(new IPEndPoint(IPAddress.Loopback, 0));
                serverSocket.Listen(100);
                var endpoint = (IPEndPoint) serverSocket.LocalEndPoint;

                var connectCommander = CreateTestProbe();
                connectCommander.Send(Sys.Tcp(), new Tcp.Connect(endpoint));

                var accept = serverSocket.Accept();
                var connected = await connectCommander.ExpectMsgAsync<Tcp.Connected>();
                connected.RemoteAddress.AsInstanceOf<IPEndPoint>().Port.ShouldBe(endpoint.Port);
                var connectionActor = connectCommander.LastSender;
                connectCommander.Send(connectionActor, PoisonPill.Instance);

                await AwaitConditionNoThrowAsync(() =>
                {
                    try
                    {
                        var buffer = new byte[1024];
                        return Task.FromResult(accept.Receive(buffer) == 0);
                    }
                    catch (SocketException)
                    {
                        return Task.FromResult(true);
                    }
                }, TimeSpan.FromSeconds(3));

                await VerifyActorTermination(connectionActor);
            });
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Should_finish_ConfirmedClose_when_the_peer_closes_while_a_write_is_pending(bool peerResets)
        {
            // One frame, larger than both socket buffers, so the write stays in flight until the peer reads or resets
            const int totalBytes = 256 * 1024;

            using var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.ReceiveBufferSize = 4096;
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);

            var handler = CreateTestProbe();
            handler.Send(Sys.Tcp(), new Tcp.Connect(listener.LocalEndPoint, options: [new Inet.SO.SendBufferSize(0)])
            {
                TcpSettings = TcpSettings.Create(Sys) with { WriteCommandsQueueMaxSize = -1, MaxFrameSizeBytes = totalBytes }
            });
            await handler.ExpectMsgAsync<Tcp.Connected>();
            var connection = handler.LastSender;
            using var peer = listener.Accept();
            peer.ReceiveTimeout = 10_000;

            handler.Send(connection, new Tcp.Register(handler.Ref, keepOpenOnPeerClosed: true));
            handler.Send(connection, Tcp.Write.Create(ByteString.FromBytes(new byte[totalBytes])));
            await EventFilter.Debug(contains: "write is still pending").ExpectOneAsync(() =>
            {
                handler.Send(connection, Tcp.ConfirmedClose.Instance);
                return Task.CompletedTask;
            });

            peer.Shutdown(SocketShutdown.Send);
            await handler.ExpectMsgAsync<Tcp.PeerClosed>();

            if (peerResets)
            {
                peer.LingerState = new LingerOption(true, 0);
                peer.Close();
                await handler.ExpectMsgAsync<Tcp.ErrorClosed>();
            }
            else
            {
                var buffer = new byte[64 * 1024];
                for (var received = 0; received < totalBytes;)
                {
                    var read = peer.Receive(buffer);
                    read.Should().BeGreaterThan(0);
                    received += read;
                }

                await handler.ExpectMsgAsync<Tcp.ConfirmedClosed>();
            }

            await VerifyActorTermination(connection);
        }

        private async Task ChitChat(TestSetup.ConnectionDetail actors, int rounds = 100)
        {
            var testData = ByteString.FromBytes([0]);
            for (var i = 0; i < rounds; i++)
            {
                actors.ClientHandler.Send(actors.ClientConnection, Tcp.Write.Create(testData));
                await actors.ServerHandler.ExpectMsgAsync<Tcp.Received>(x => x.Data.Count == 1 && x.Data[0] == 0, hint: $"server didn't received at {i} round");
                actors.ServerHandler.Send(actors.ServerConnection, Tcp.Write.Create(testData));
                await actors.ClientHandler.ExpectMsgAsync<Tcp.Received>(x => x.Data.Count == 1 && x.Data[0] == 0, hint: $"client didn't received at {i} round");
            }
        }

        class TestSetup
        {
            private readonly AkkaSpec _spec;
            private readonly bool _shouldBindServer;
            private readonly TestProbe _bindHandler;
            private IPEndPoint _endpoint;
            private readonly TcpSettings _settings;

            public TestSetup(AkkaSpec spec, bool shouldBindServer = true, TcpSettings? settings = null)
            {
                _settings = settings ?? TcpSettings.Create(spec.Sys);
                BindOptions =  [];
                ConnectOptions = []; 
                _spec = spec;
                _shouldBindServer = shouldBindServer;
                _bindHandler = _spec.CreateTestProbe("bind-handler-probe");
            }

            public async Task BindServer()
            {
                var bindCommander = _spec.CreateTestProbe();
                bindCommander.Send(_spec.Sys.Tcp(), 
                    new Tcp.Bind(_bindHandler.Ref, new IPEndPoint(IPAddress.Loopback, 0), options: BindOptions){ TcpSettings = _settings});
                await bindCommander.ExpectMsgAsync<Tcp.Bound>(bound => _endpoint = (IPEndPoint) bound.LocalAddress);
            }

            public async Task<ConnectionDetail> EstablishNewClientConnectionAsync(bool registerClientHandler = true, TcpSettings? settings = null)
            {
                var connectCommander = _spec.CreateTestProbe("connect-commander-probe");
                connectCommander.Send(_spec.Sys.Tcp(), new Tcp.Connect(_endpoint, options: ConnectOptions){ TcpSettings = settings ?? _settings});
                await connectCommander.ExpectMsgAsync<Tcp.Connected>();
                
                var clientHandler = _spec.CreateTestProbe("client-handler-probe");
                if (registerClientHandler)
                    connectCommander.Sender.Tell(new Tcp.Register(clientHandler.Ref));

                await _bindHandler.ExpectMsgAsync<Tcp.Connected>();
                var serverHandler = _spec.CreateTestProbe("server-handler-probe");
                _bindHandler.Sender.Tell(new Tcp.Register(serverHandler.Ref));

                return new ConnectionDetail
                {
                    ClientHandler = clientHandler,
                    ClientConnection = connectCommander.Sender,
                    ServerHandler = serverHandler,
                    ServerConnection = _bindHandler.Sender
                };
            }

            public class ConnectionDetail
            {
                public TestProbe ClientHandler { get; set; }
                public IActorRef ClientConnection { get; set; }
                public TestProbe ServerHandler { get; set; }
                public IActorRef ServerConnection { get; set; }
            }

            public async Task ExpectReceivedDataAsync(TestProbe handler, int remaining)
            {
                while (true)
                {
                    if (remaining > 0)
                    {
                        var recv = await handler.ExpectMsgAsync<Tcp.Received>();
                        remaining = remaining - recv.Data.Count;
                        continue;
                    }

                    break;
                }
            }

            public IEnumerable<Inet.SocketOption> BindOptions { get; set; }
            public IEnumerable<Inet.SocketOption> ConnectOptions { get; set; }

            public IPEndPoint Endpoint { get { return _endpoint; } }

            public async Task RunAsync(Func<TestSetup, Task> asyncAction)
            {
                if (_shouldBindServer) await BindServer();
                await asyncAction(this);
            }
        }

    }
}

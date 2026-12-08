//-----------------------------------------------------------------------
// <copyright file="TcpConnectionRegistrationSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Net;
using System.Net.Sockets;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.IO;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Tests.IO
{
    /// <summary>
    /// The connection actor's lifecycle around <see cref="Tcp.Register"/>: closing before a handler is
    /// registered, and watching the registered handler.
    /// </summary>
    public class TcpConnectionRegistrationSpec : AkkaSpec
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        private sealed class WriteAck : Tcp.Event
        {
            public static readonly WriteAck Instance = new();
        }

        public TcpConnectionRegistrationSpec(ITestOutputHelper output)
            : base(@"akka.loglevel = DEBUG
                     akka.io.tcp.trace-logging = true
                     akka.io.tcp.register-timeout = 2s", output: output)
        {
        }

        private static (Socket Listener, IPEndPoint Endpoint) CreateListener()
        {
            var listener = new Socket(SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(1);
            return (listener, (IPEndPoint)listener.LocalEndPoint!);
        }

        /// <summary>Connects an outgoing connection actor without registering a handler.</summary>
        private async Task<(IActorRef Connection, Socket Peer)> ConnectAsync(Socket listener, IPEndPoint endpoint, TestProbe commander)
        {
            commander.Send(Sys.Tcp(), new Tcp.Connect(endpoint));
            var peer = await listener.AcceptAsync();
            await commander.ExpectMsgAsync<Tcp.Connected>(Timeout);
            return (commander.LastSender, peer);
        }

        private async Task CloseBeforeRegister(Tcp.CloseCommand command, Type expected)
        {
            var (listener, endpoint) = CreateListener();
            using var _ = listener;
            var commander = CreateTestProbe();
            var (connection, peer) = await ConnectAsync(listener, endpoint, commander);
            using var __ = peer;
            await commander.WatchAsync(connection);

            // reject the connection instead of registering a handler
            commander.Send(connection, command);

            await commander.ExpectMsgAsync<Tcp.ConnectionClosed>(m => m.GetType() == expected, Timeout);
            await commander.ExpectTerminatedAsync(connection, Timeout);
        }

        [Fact(DisplayName = "Should_StopConnection_When_Close_SentBeforeRegister")]
        public Task Should_stop_connection_When_Close_sent_before_Register() =>
            CloseBeforeRegister(Tcp.Close.Instance, typeof(Tcp.Closed));

        [Fact(DisplayName = "Should_StopConnection_When_ConfirmedClose_SentBeforeRegister")]
        public Task Should_stop_connection_When_ConfirmedClose_sent_before_Register() =>
            CloseBeforeRegister(Tcp.ConfirmedClose.Instance, typeof(Tcp.ConfirmedClosed));

        [Fact(DisplayName = "Should_StopConnection_When_Abort_SentBeforeRegister")]
        public Task Should_stop_connection_When_Abort_sent_before_Register() =>
            CloseBeforeRegister(Tcp.Abort.Instance, typeof(Tcp.Aborted));

        [Fact(DisplayName = "Should_SendFinAndFailBufferedWrites_When_Close_SentBeforeRegister")]
        public async Task Should_send_FIN_and_fail_buffered_writes_When_Close_sent_before_Register()
        {
            var (listener, endpoint) = CreateListener();
            using var _ = listener;
            var commander = CreateTestProbe();
            var (connection, peer) = await ConnectAsync(listener, endpoint, commander);
            using var __ = peer;

            // buffered until Register, which never comes
            commander.Send(connection, Tcp.Write.Create(new byte[] { 1, 2, 3 }.AsMemory(), WriteAck.Instance));
            commander.Send(connection, Tcp.Close.Instance);

            var failed = await commander.ExpectMsgAsync<Tcp.CommandFailed>(Timeout);
            failed.Cmd.Should().BeOfType<Tcp.Write>();
            await commander.ExpectMsgAsync<Tcp.Closed>(Timeout);

            // A graceful close: the peer reads EOF rather than a connection reset, and none of the buffered bytes.
            var buffer = new byte[16];
            var read = await peer.ReceiveAsync(buffer.AsMemory(), SocketFlags.None).AsTask().WaitAsync(Timeout);
            read.Should().Be(0);
        }

        private async Task HandlerDeath(bool handlerIsCommander)
        {
            var (listener, endpoint) = CreateListener();
            using var _ = listener;
            var commander = CreateTestProbe();
            var (connection, peer) = await ConnectAsync(listener, endpoint, commander);
            using var __ = peer;

            var handler = handlerIsCommander ? commander : CreateTestProbe();
            commander.Send(connection, new Tcp.Register(handler.Ref));

            var watcher = CreateTestProbe();
            await watcher.WatchAsync(connection);

            // make sure the registration was processed
            handler.Send(connection, Tcp.Write.Create(new byte[] { 1 }, Tcp.NoAck.Instance));
            var buf = new byte[1];
            await peer.ReceiveAsync(buf.AsMemory(), SocketFlags.None).AsTask().WaitAsync(Timeout);

            Sys.Stop(handler.Ref);
            await watcher.ExpectTerminatedAsync(connection, Timeout);
        }

        [Fact(DisplayName = "Should_StopConnection_When_Handler_Dies_And_Handler_Is_Commander")]
        public Task Should_stop_connection_When_handler_dies_and_handler_is_commander() => HandlerDeath(true);

        [Fact(DisplayName = "Should_StopConnection_When_Handler_Dies_And_Handler_Is_Not_Commander")]
        public Task Should_stop_connection_When_handler_dies_and_handler_is_not_commander() => HandlerDeath(false);
    }
}

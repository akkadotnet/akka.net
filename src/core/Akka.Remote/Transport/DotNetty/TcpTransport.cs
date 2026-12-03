//-----------------------------------------------------------------------
// <copyright file="TcpTransport.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using DotNetty.Buffers;
using DotNetty.Common.Utilities;
using DotNetty.Handlers.Tls;
using DotNetty.Transport.Channels;
using DotNetty.Transport.Channels.Sockets;
using Google.Protobuf;

namespace Akka.Remote.Transport.DotNetty
{
    internal sealed class TlsHandshakeFailureReason : CoordinatedShutdown.Reason
    {
        public TlsHandshakeFailureReason(string message)
        {
            Message = message;
        }

        public string Message { get; }

        public override int ExitCode => 79;

        public override string ToString() => Message;
    }

    // Fired on a channel that is closing gracefully: discard whatever the peer still sends.
    internal sealed class DrainInbound
    {
        public static readonly DrainInbound Instance = new();
        private DrainInbound() { }
    }

    internal abstract class TcpHandlers : CommonHandlers
    {
        private IHandleEventListener _listener;
        private bool _draining; // only touched on the event loop
        
        protected void NotifyListener(IHandleEvent msg)
        {
            _listener?.Notify(msg);
        }
        
        protected TcpHandlers(DotNettyTransport transport, ILoggingAdapter log) : base(transport, log)
        {
        }
        
        protected override void RegisterListener(IChannel channel, IHandleEventListener listener, object msg, IPEndPoint remoteAddress)
        {
            _listener = listener;
        }
        
        protected override AssociationHandle CreateHandle(IChannel channel, Address localAddress, Address remoteAddress)
        {
           return new TcpAssociationHandle(localAddress, remoteAddress, Transport, channel);
        }
        
        public override void ChannelInactive(IChannelHandlerContext context)
        {
            NotifyListener(new Disassociated(DisassociateInfo.Unknown));
            base.ChannelInactive(context);
        }
        
        public override void ChannelRead(IChannelHandlerContext context, object message)
        {
            var buf = ((IByteBuffer)message);
            if (!_draining && buf.ReadableBytes > 0)
            {
                // no need to copy the byte buffer contents; ByteString does that automatically
                var bytes = ByteString.CopyFrom(buf.Array, buf.ArrayOffset + buf.ReaderIndex, buf.ReadableBytes);
                NotifyListener(new InboundPayload(bytes));
            }

            // decrease the reference count to 0 (releases buffer)
            ReferenceCountUtil.SafeRelease(message);
        }

        public override void UserEventTriggered(IChannelHandlerContext context, object evt)
        {
            if (evt is DrainInbound)
            {
                _draining = true;
                return;
            }

            if (evt is TlsHandshakeCompletionEvent { IsSuccessful: false } tlsEvent)
            {
                var ex = tlsEvent.Exception ?? new Exception("TLS handshake failed.");

                // Determine if this is client or server side based on handler type
                var isClient = this is TcpClientHandler;
                var transportFailure = isClient && IsTransportFailure(ex);

                if (transportFailure)
                {
                    // Reset / closed channel: not a certificate problem, so no certificate advice. The
                    // TlsHandshakeTask fault fails this association and EndpointManager gates and retries it.
                    Log.Warning(ex, "TLS handshake to [{0}] failed due to a transport error; the association will be retried.",
                        context.Channel.RemoteAddress);
                }
                else
                {
                    var detailedError = TlsErrorMessageBuilder.BuildTlsHandshakeErrorMessage(ex, isClient);

                    Log.Error(ex, "TLS handshake failed on channel [{0}->{1}](Id={2})\n{3}",
                        context.Channel.LocalAddress, context.Channel.RemoteAddress,
                        context.Channel.Id, detailedError);

                    if (isClient)
                    {
                        // Client-side: our own certificate / TLS configuration failed - no connection can ever
                        // succeed, so this is critical
                        var cs = CoordinatedShutdown.Get(Transport.System);
                        cs.Run(new TlsHandshakeFailureReason($"TLS handshake failed on outbound connection to [{context.Channel.RemoteAddress}]"));
                    }
                    else
                    {
                        // Server-side: Someone connected to us with invalid TLS - just reject them
                        Log.Warning("Rejected incoming connection from [{0}] due to TLS handshake failure. This is likely invalid or malicious traffic.",
                            context.Channel.RemoteAddress);
                    }
                }

                context.CloseAsync();
                return; // don't pass to next handlers
            }

            base.UserEventTriggered(context, evt);
        }

        /// <summary>
        /// Returns true when a TLS handshake failure was caused by the connection itself (reset, closed channel,
        /// socket error) rather than by our certificate or TLS configuration. SslStream reports I/O failures
        /// during the handshake as an AuthenticationException wrapping an IOException, so a transport exception
        /// anywhere in the chain wins over the authentication/cryptographic types.
        /// </summary>
        internal static bool IsTransportFailure(Exception exception)
        {
            var transport = false;
            var pending = new Stack<Exception>();
            if (exception != null)
                pending.Push(exception);

            while (pending.Count > 0)
            {
                var current = pending.Pop();
                if (current is System.IO.IOException or SocketException or ClosedChannelException)
                    transport = true;
                if (current is AggregateException agg)
                    foreach (var inner in agg.InnerExceptions)
                        pending.Push(inner);
                else if (current.InnerException != null)
                    pending.Push(current.InnerException);
            }

            return transport;
        }

        /// <summary>
        /// Handles an exception raised while processing a TCP channel and closes the channel.
        /// Socket shutdown and reset errors notify the association listener of a shutdown; other
        /// errors notify it of an unknown disassociation, with TLS errors logged with details.
        /// </summary>
        /// <param name="context">The channel context for the connection that raised the exception.</param>
        /// <param name="exception">The exception raised while processing the channel.</param>
        public override void ExceptionCaught(IChannelHandlerContext context, Exception exception)
        {
            var se = exception as SocketException;

            if (se?.SocketErrorCode is SocketError.OperationAborted or SocketError.ConnectionAborted)
            {
                Log.Info("Socket read operation aborted. Connection is about to be closed. Channel [{0}->{1}](Id={2})",
                    context.Channel.LocalAddress, context.Channel.RemoteAddress, context.Channel.Id);

                NotifyListener(new Disassociated(DisassociateInfo.Shutdown));
            }
            else if (se?.SocketErrorCode == SocketError.ConnectionReset)
            {
                Log.Info("Connection was reset by the remote peer. Channel [{0}->{1}](Id={2})",
                    context.Channel.LocalAddress, context.Channel.RemoteAddress, context.Channel.Id);

                NotifyListener(new Disassociated(DisassociateInfo.Shutdown));
            }
            // Enhanced TLS exception handling
            else if (exception is System.Security.Authentication.AuthenticationException
                     or System.Security.Cryptography.CryptographicException)
            {
                // Determine if this is client or server side based on handler type
                var isClient = this is TcpClientHandler;
                var detailedError = TlsErrorMessageBuilder.BuildTlsHandshakeErrorMessage(exception, isClient);

                Log.Error(exception, "TLS exception on channel [{0}->{1}](Id={2})\n{3}",
                    context.Channel.LocalAddress, context.Channel.RemoteAddress, context.Channel.Id, detailedError);

                NotifyListener(new Disassociated(DisassociateInfo.Unknown));
            }
            else
            {
                base.ExceptionCaught(context, exception);
                NotifyListener(new Disassociated(DisassociateInfo.Unknown));
            }

            context.CloseAsync(); // close the channel
        }
    }

    internal sealed class TcpServerHandler : TcpHandlers
    {
        private readonly Task<IAssociationEventListener> _associationEventListener;
        
        public TcpServerHandler(DotNettyTransport transport, ILoggingAdapter log, Task<IAssociationEventListener> associationEventListener) 
            : base(transport, log)
        {
            _associationEventListener = associationEventListener;
        }
        
        public override void ChannelActive(IChannelHandlerContext context)
        {
            InitInbound(context.Channel, (IPEndPoint)context.Channel.RemoteAddress, null);
            base.ChannelActive(context);
        }

        void InitInbound(IChannel channel, IPEndPoint socketAddress, object msg)
        {
            // disable automatic reads
            channel.Configuration.AutoRead = false;

            _associationEventListener.ContinueWith(r =>
            {
                var listener = r.Result;
                var remoteAddress = DotNettyTransport.MapSocketToAddress(
                    socketAddress: socketAddress, 
                    schemeIdentifier: Transport.SchemeIdentifier,
                    systemName: Transport.System.Name);
                Init(channel, socketAddress, remoteAddress, msg, out var handle);
                listener.Notify(new InboundAssociation(handle));
            }, TaskContinuationOptions.OnlyOnRanToCompletion);
        }
    }

    internal sealed class TcpClientHandler : TcpHandlers
    {
        private readonly TaskCompletionSource<AssociationHandle> _statusPromise = new();
        private readonly TaskCompletionSource<bool> _tlsHandshakePromise = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly Address _remoteAddress;

        public Task<AssociationHandle> StatusFuture => _statusPromise.Task;
        public Task TlsHandshakeTask => _tlsHandshakePromise.Task;
        
        public TcpClientHandler(DotNettyTransport transport, ILoggingAdapter log, Address remoteAddress) 
            : base(transport, log)
        {
            _remoteAddress = remoteAddress;
        }
        
        public override void ChannelActive(IChannelHandlerContext context)
        {
            InitOutbound(context.Channel, (IPEndPoint)context.Channel.RemoteAddress, null);
            base.ChannelActive(context);

        }

        public override void UserEventTriggered(IChannelHandlerContext context, object evt)
        {
            if (evt is TlsHandshakeCompletionEvent tlsEvent)
            {
                if (tlsEvent.IsSuccessful)
                {
                    _tlsHandshakePromise.TrySetResult(true);
                }
                else
                {
                    var ex = tlsEvent.Exception ?? new Exception("TLS handshake failed.");
                    _tlsHandshakePromise.TrySetException(ex);
                }
            }

            base.UserEventTriggered(context, evt);
        }

        private void InitOutbound(IChannel channel, IPEndPoint socketAddress, object msg)
        {
            Init(channel, socketAddress, _remoteAddress, msg, out var handle);
            _statusPromise.TrySetResult(handle);
        }
    }

    internal sealed class TcpAssociationHandle : AssociationHandle
    {
        private readonly IChannel _channel;
        private readonly DotNettyTransport _transport;
        private readonly object _gate = new();
        private Task _lastWrite = Task.CompletedTask;
        private bool _closing;

        public TcpAssociationHandle(Address localAddress, Address remoteAddress, DotNettyTransport transport, IChannel channel)
            : base(localAddress, remoteAddress)
        {
            _channel = channel;
            _transport = transport;
        }

        public override bool Write(ByteString payload)
        {
            lock (_gate)
            {
                // a write after the output shutdown fails in DoWrite and hard-closes the socket
                if (_closing || !_channel.Open)
                    return false;

                _lastWrite = _channel.WriteAndFlushAsync(ToByteBuffer(_channel, payload));
                return true;
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static IByteBuffer ToByteBuffer(IChannel channel, ByteString payload)
        {
            var buffer = Unpooled.WrappedBuffer(payload.ToByteArray());
            return buffer;
        }
#pragma warning disable CS0672
        public override void Disassociate()
#pragma warning restore CS0672
        {
            Task lastWrite;
            lock (_gate)
            {
                if (_closing)
                    return;
                _closing = true;
                lastWrite = _lastWrite;
            }

            if (_channel is TcpSocketChannel { Active: true } tcp)
                _transport.BeginGracefulClose(tcp, lastWrite);
            else
                _channel.CloseAsync();
        }
    }

    internal sealed class TcpTransport : DotNettyTransport
    {
        public TcpTransport(ActorSystem system, Config config) : base(system, config)
        {
        }

        protected override async Task<AssociationHandle> AssociateInternal(Address remoteAddress)
        {
            try
            {
                var clientBootstrap = ClientFactory(remoteAddress);
                var socketAddress = AddressToSocketAddress(remoteAddress);
                socketAddress = await MapEndpointAsync(socketAddress).ConfigureAwait(false);
                var associate = await clientBootstrap.ConnectAsync(socketAddress).ConfigureAwait(false);
                var handler = (TcpClientHandler)associate.Pipeline.Last();
                // Wait for channel activation (socket connect)
                var handle = await handler.StatusFuture.ConfigureAwait(false);

                if (!Settings.EnableSsl) 
                    return handle;
                
                // If SSL is enabled, ensure the TLS handshake has completed successfully
                try
                {
                    await handler.TlsHandshakeTask.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    throw new InvalidAssociationException($"TLS handshake failed for {remoteAddress}: {ex.Message}", ex);
                }

                return handle;
            }
            catch (ConnectException c)
            {
                throw HandleConnectException(remoteAddress, c, null);
            }
            catch (AggregateException e) when (e.InnerException is ConnectException cause)
            {
                throw HandleConnectException(remoteAddress, cause, e);
            }
            catch (ConnectTimeoutException t)
            {
                throw new InvalidAssociationException(t.Message);
            }
            catch (AggregateException e) when (e.InnerException is ConnectTimeoutException cause)
            {
                throw new InvalidAssociationException(cause.Message);
            }
        }

        private static Exception HandleConnectException(Address remoteAddress, ConnectException cause, AggregateException e)
        {
            var socketException = cause?.InnerException as SocketException;

            if (socketException?.SocketErrorCode == SocketError.ConnectionRefused)
            {
                return new InvalidAssociationException(socketException.Message + " " + remoteAddress);
            }

            return new InvalidAssociationException("Failed to associate with " + remoteAddress, e ?? (Exception)cause);
        }

        private async Task<IPEndPoint> MapEndpointAsync(EndPoint socketAddress)
        {
            IPEndPoint ipEndPoint;

            if (socketAddress is DnsEndPoint dns)
                ipEndPoint = await DnsToIPEndpoint(dns).ConfigureAwait(false);
            else
                ipEndPoint = (IPEndPoint) socketAddress;

            if (ipEndPoint.Address.Equals(IPAddress.Any) || ipEndPoint.Address.Equals(IPAddress.IPv6Any))
            {
                // client hack
                return ipEndPoint.AddressFamily == AddressFamily.InterNetworkV6
                    ? new IPEndPoint(IPAddress.IPv6Loopback, ipEndPoint.Port)
                    : new IPEndPoint(IPAddress.Loopback, ipEndPoint.Port);
            }
            return ipEndPoint;
        }
    }

}

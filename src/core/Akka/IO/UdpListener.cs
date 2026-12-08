//-----------------------------------------------------------------------
// <copyright file="UdpListener.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Linq;
using System.Net.Sockets;
using Akka.Actor;
using Akka.Annotations;
using Akka.Dispatch;
using Akka.Event;
using Akka.Util.Internal;

namespace Akka.IO
{
    using static Udp;

    /// <summary>
    /// INTERNAL API
    /// </summary>
    [InternalApi]
    internal class UdpListener : WithUdpSend, IRequiresMessageQueue<IUnboundedMessageQueueSemantics>
    {
        private readonly IActorRef _bindCommander;
        private readonly Bind _bind;
        protected readonly ILoggingAdapter Log = Context.GetLogger();

        // Reading flow control. At most one ReceiveFromAsync is in flight; SuspendReading stops
        // re-arming it, and a datagram that arrives through the in-flight receive while reading is
        // suspended is held until ResumeReading.
        private bool _readingSuspended;
        private bool _receivePending;
        private Received _pendingRead;

        public UdpListener(UdpExt udp, IActorRef bindCommander, Bind bind)
        {
            Udp = udp;
            _bindCommander = bindCommander;
            _bind = bind;

            Context.Watch(bind.Handler);        // sign death pact

            Socket = (bind.Options.OfType<Inet.DatagramChannelCreator>().FirstOrDefault() ??
                      new Inet.DatagramChannelCreator()).Create(bind.LocalAddress.AddressFamily);
            Socket.Blocking = false;
            
            try
            {
                foreach (var option in bind.Options)
                {
                    option.BeforeDatagramBind(Socket);
                }

                Socket.Bind(bind.LocalAddress);
                var ret = Socket.LocalEndPoint;
                if (ret == null)
                    throw new ArgumentException($"bound to unknown SocketAddress [{Socket.LocalEndPoint}]");
                
                Log.Debug("Successfully bound to [{0}]", ret);
                bind.Options.OfType<Inet.SocketOptionV2>().ForEach(x => x.AfterBind(Socket));

                ReceiveAsync();
            }
            catch (Exception e)
            {
                bindCommander.Tell(new CommandFailed(bind));
                Log.Error(e, "Failed to bind UDP channel to endpoint [{0}]", bind.LocalAddress);
                Context.Stop(Self);
            }
        }

        protected sealed override Socket Socket { get; }
        /// <summary>
        /// Gets the UDP extension instance used for socket configuration and resource management.
        /// </summary>
        protected sealed override UdpExt Udp { get; }

        protected override void PreStart()
        {
            _bindCommander.Tell(new Bound(Socket.LocalEndPoint));
            Context.Become(m => ReadHandlers(m) || SendHandlers(m));
        }

        protected override bool Receive(object message)
        {
            throw new NotSupportedException();
        }

        private bool ReadHandlers(object message)
        {
            switch (message)
            {
                case SuspendReading _:
                    // A pending ReceiveFromAsync can't be canceled; just don't re-arm it (see DoReceive).
                    _readingSuspended = true;
                    return true;
                case ResumeReading _:
                    _readingSuspended = false;
                    if (_pendingRead != null)
                    {
                        _bind.Handler.Tell(_pendingRead);
                        _pendingRead = null;
                    }
                    ReceiveAsync();
                    return true;
                case SocketReceived received:
                    _receivePending = false;
                    DoReceive(received, _bind.Handler);
                    return true;
                case Unbind _:
                    Log.Debug("Unbinding endpoint [{0}]", _bind.LocalAddress);
                    try
                    {
                        Socket.Dispose();
                        Sender.Tell(Unbound.Instance);
                        Log.Debug("Unbound endpoint [{0}], stopping listener", _bind.LocalAddress);
                    }
                    finally
                    {
                        Context.Stop(Self);
                    }
                    return true;
            }

            return false;
        }

        private void DoReceive(SocketReceived e, IActorRef handler)
        {
            if(e.IsIcmpError)
            {
                Log.Debug("Ignoring client connection reset.");
                ReceiveAsync();
                return;
            }

            if (e.SocketError != SocketError.Success)
                throw new SocketException((int)e.SocketError);

            var data = new Received(e.Data, e.RemoteEndPoint);
            if (_readingSuspended)
            {
                _pendingRead = data;
                return;
            }

            handler.Tell(data);
            ReceiveAsync();
        }

        /// <inheritdoc/>
        protected override void PostStop()
        {
            // Always close: a bound (unconnected) UDP socket never reports Connected, so gating on it
            // leaked the socket -- and its port -- whenever the listener stopped without an Unbind.
            Log.Debug("Closing DatagramChannel after being stopped");
            try
            {
                Socket.Dispose();
            }
            catch (Exception e)
            {
                Log.Debug("Error closing DatagramChannel: {0}", e);
            }
        }
        
        private void ReceiveAsync()
        {
            if (_receivePending || _readingSuspended)
                return;

            _receivePending = true;
            var e = Udp.SocketEventArgsPool.Acquire(Self);
            e.RemoteEndPoint = Socket.LocalEndPoint;
            if (!Socket.ReceiveFromAsync(e))
            {
                Self.Tell(new SocketReceived(e));
                Udp.SocketEventArgsPool.Release(e);
            }
        }
    }
}

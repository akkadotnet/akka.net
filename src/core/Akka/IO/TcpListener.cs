//-----------------------------------------------------------------------
// <copyright file="TcpListener.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Net.Sockets;
using Akka.Actor;
using Akka.Dispatch;
using Akka.Event;
using Akka.Util.Internal;
using System.Threading;
using System.Threading.Tasks;

#nullable enable

namespace Akka.IO
{
    /// <summary>
    /// INTERNAL API
    ///
    /// TcpListener is an internal actor that binds to a local address and listens for incoming TCP connections.
    /// </summary>
    internal sealed class TcpListener : ActorBase, IRequiresMessageQueue<IUnboundedMessageQueueSemantics>, IWithTimers
    {
        private readonly TcpExt _tcp;
        private readonly IActorRef _bindCommander; // forwarded destination for Connected
        private Tcp.Bind _bind = null!;
        private Socket _socket = null!;
        private readonly ILoggingAdapter _log = Context.GetLogger();
        private readonly int _acceptLimit;
        private AcceptEventArgs[]? _acceptPool;
        private bool _binding;

        private long _acceptCount;
        private long _failedCount;
        private long _retryCount;
        private long _closedCount;

        private readonly HashSet<IActorRef> _subscribers = [];

        /// <summary>
        /// Internal for testing purposes
        /// </summary>
        internal sealed class PublishStats
        {
            private PublishStats()
            {
            }

            public static PublishStats Instance { get; } = new();
        }

        private sealed class BindCommanderDied
        {
            private BindCommanderDied()
            {
            }

            public static BindCommanderDied Instance { get; } = new();
        }

        private sealed class ConnectionTerminated
        {
            private ConnectionTerminated()
            {
            }

            public static ConnectionTerminated Instance { get; } = new();
        }

        internal sealed class AcceptEventArgs(IActorRef listener) : SocketAsyncEventArgs
        {
            private const int Idle = 0;
            private const int Pending = 1;
            private const int Stopped = 2;
            private int _state;

            public void Start(Socket socket)
            {
                // Only the listener starts accepts and stops the pool. Completion can run on an I/O thread.
                Interlocked.Exchange(ref _state, Pending);
                try
                {
                    if (!socket.AcceptAsync(this))
                        OnCompleted(this);
                }
                catch
                {
                    Interlocked.Exchange(ref _state, Idle);
                    throw;
                }
            }

            protected override void OnCompleted(SocketAsyncEventArgs e)
            {
                if (Interlocked.CompareExchange(ref _state, Idle, Pending) == Stopped)
                {
                    CloseSlot();
                    return;
                }

                listener.Tell(new AcceptCompleted(this), listener);
            }

            public void Stop()
            {
                // A pending operation still owns its event args. Its completion closes the slot.
                if (Interlocked.Exchange(ref _state, Stopped) == Idle)
                    CloseSlot();
            }

            private void CloseSlot()
            {
                AcceptSocket?.Dispose();
                Dispose();
            }
        }

        private sealed record AcceptCompleted(AcceptEventArgs EventArgs) : INoSerializationVerificationNeeded, IDeadLetterSuppression;

        private sealed record RetryAccept(AcceptEventArgs EventArgs) : INoSerializationVerificationNeeded, IDeadLetterSuppression;

        public TcpListener(TcpExt tcp, IActorRef bindCommander,
            Tcp.Bind bind)
        {
            _tcp = tcp;
            _acceptLimit = tcp.Settings.BatchAcceptLimit;

            if (_acceptLimit <= 0)
            {
                _log.Warning("Batch accept limit is set to {0}, which is less than or equal to 0. " +
                             "This value will HANG the listener.", _acceptLimit);
                ;

                _acceptLimit = TcpSettings.DefaultAcceptLimit;
                _log.Warning("Using default value of {0} for batch accept limit", _acceptLimit);
            }

            _bindCommander = bindCommander;

            Self.Tell(bind);
        }

        protected override void PreStart()
        {
            // periodically publish stats updates to subscribers
            Timers.StartPeriodicTimer("PublishStats", PublishStats.Instance, TimeSpan.FromSeconds(10));
        }

        private Tcp.TcpListenerStatistics GetTcpListenerStats()
        {
            return new Tcp.TcpListenerStatistics()
            {
                AcceptedIncomingConnections = _acceptCount,
                FailedIncomingConnections = _failedCount,
                RetriedIncomingConnections = _retryCount,
                IncomingConnectionsClosed = _closedCount
            };
        }

        private bool HandleStatsMessages(object msg)
        {
            switch (msg)
            {
                case PublishStats:
                    {
                        // send stats to all subscribers
                        var stats = GetTcpListenerStats();
                        foreach (var subscriber in _subscribers)
                        {
                            subscriber.Tell(stats);
                        }
                    }
                    return true;

                case Tcp.SubscribeToTcpListenerStats subscribe:
                    if (_subscribers.Add(subscribe.Subscriber))
                    {
                        // send some stats immediately
                        var stats = GetTcpListenerStats();
                        subscribe.Subscriber.Tell(stats);

                        // set up automatic unsubscribe
                        Context.WatchWith(subscribe.Subscriber,
                            new Tcp.UnsubscribeFromTcpListenerStats(subscribe.Subscriber));
                    }
                    return true;

                case Tcp.UnsubscribeFromTcpListenerStats unsubscribe:
                    _subscribers.Remove(unsubscribe.Subscriber);
                    return true;

                case ConnectionTerminated:
                    _closedCount++;
                    return true;
            }

            return false;
        }

        private Receive Bound() => message =>
        {
            switch (message)
            {
                case AcceptCompleted accepted:
                    HandleAccept(accepted.EventArgs);
                    return true;

                case RetryAccept retry:
                    retry.EventArgs.Start(_socket);
                    return true;

                case Tcp.ResumeAccepting:
                    // NO-OP - this is obsolete
                    return true;

                case Tcp.Unbind:
                    Become(Unbinding(Sender));
                    UnbindAsync().PipeTo(Self);
                    return true;

                case Status.Failure failure:
                    _log.Error(failure.Cause, "Received SocketAsyncEventArgs failure");
                    return true;


                case BindCommanderDied:
                    _log.Warning("Bind commander died, stopping listener");
                    Context.Stop(Self);
                    return true;

                default:
                    return HandleStatsMessages(message);
            }
        };

        private Receive Unbinding(IActorRef requester) => message =>
        {
            switch (message)
            {
                case Tcp.Unbound unbound:
                    requester.Tell(unbound);
                    _log.Debug("Unbound endpoint {0}, stopping listener", _bind.LocalAddress);
                    Context.Stop(Self);
                    return true;

                case Status.Failure fail:
                    _log.Error(fail.Cause, "Failed to unbind TCP listener for address [{0}]", _bind.LocalAddress);
                    Context.Stop(Self);
                    return true;

                case BindCommanderDied: // no-op
                    return true;

                case AcceptCompleted accepted:
                    // An accept that completed before the listening socket closed: nobody will own the
                    // connection, so close it instead of leaking it; the pool is not re-armed.
                    accepted.EventArgs.Stop();
                    return true;

                case RetryAccept: // the listening socket is closed; nothing to retry
                    return true;

                default:
                    return HandleStatsMessages(message);
            }
        };

        private void HandleAccept(AcceptEventArgs saea)
        {
            switch (saea.SocketError)
            {
                case SocketError.Success:
                    _acceptCount++;
                    var accepted = saea.AcceptSocket!;
                    saea.AcceptSocket = null; // ready for re‑use
                    accepted.Blocking = true; // Transport's NetworkStream requires blocking mode
                    var tlsSettings = _bind.Tls;
                    var incomingProps = tlsSettings is null
                        ? Props.Create<TcpIncomingConnection>(_bind.TcpSettings ?? _tcp.Settings, accepted, _bind.Handler, _bind.Options, _bind.PullMode)
                        : Props.Create<TcpIncomingConnection>(_bind.TcpSettings ?? _tcp.Settings, accepted, _bind.Handler, _bind.Options, _bind.PullMode, tlsSettings);
                    var incomingConnection = Context.ActorOf(incomingProps.WithDeploy(Deploy.Local));

                    // set up the watch for monitoring purposes
                    Context.WatchWith(incomingConnection, ConnectionTerminated.Instance);
                    saea.Start(_socket); // keep the pool full
                    break;

                case SocketError.ConnectionReset:
                case SocketError.ConnectionAborted:
                case SocketError.NoBufferSpaceAvailable:
                case SocketError.TryAgain:
                case SocketError.TimedOut:
                case SocketError.WouldBlock:
                case SocketError.Interrupted:
                case SocketError.TooManyOpenSockets:
                case SocketError.NetworkUnreachable:
                case SocketError.HostDown:
                case SocketError.HostUnreachable:
                case SocketError.ConnectionRefused:
                    _retryCount++;
                    _log.Warning("Retriable socket error in TcpListener: {0} - retrying accept operation in 10ms",
                        saea.SocketError);
                    // transient – short back‑off then retry
                    saea.AcceptSocket = null;
                    Context.System.Scheduler.ScheduleTellOnce(TimeSpan.FromMilliseconds(10), Self,
                        new RetryAccept(saea), ActorRefs.NoSender);
                    break;

                // Fatal errors - the listener socket itself is broken
                default:
                    _failedCount++;
                    _log.Error("Fatal socket error in TcpListener: {0} - stopping listener", saea.SocketError);
                    Context.Stop(Self);
                    break;
            }
        }

        private Task<Tcp.Bound> BindAsync()
        {
            try
            {
                // Fail the bind command immediately for invalid TLS settings instead of starting a
                // listener that would reject every accepted socket later. Settings that ask a provider for
                // the certificate are left out: the provider is asked per connection, and its owner checks
                // it before binding.
                if (_bind.Tls is { HasCertificateProvider: false } tls)
                    tls.CreateAuthenticationOptions(_bind.LocalAddress.ToString()!, _log);

                _socket = new Socket(_bind.LocalAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    Blocking = false
                };

                _bind.Options.ForEach(x => x.BeforeServerSocketBind(_socket));
                _socket.Bind(_bind.LocalAddress);
                _socket.Listen(_bind.Backlog);

                _acceptPool = new AcceptEventArgs[_acceptLimit];
                for (var i = 0; i < _acceptPool.Length; i++)
                {
                    var saea = new AcceptEventArgs(Self);
                    _acceptPool[i] = saea;
                }

                // Accepting starts once Bound has been handled (see Receive), so no AcceptCompleted
                // can reach the actor before it is ready for one.
                return Task.FromResult(new Tcp.Bound(_socket.LocalEndPoint!));
            }
            catch (Exception ex)
            {
                return Task.FromException<Tcp.Bound>(ex);
            }
        }

        private Task<Tcp.Unbound> UnbindAsync()
        {
            try
            {
                _log.Debug("Unbinding endpoint {0}", _bind.LocalAddress);
                _socket.Close();
                return Task.FromResult(Tcp.Unbound.Instance);
            }
            catch (Exception ex)
            {
                return Task.FromException<Tcp.Unbound>(ex);
            }
        }

        protected override SupervisorStrategy SupervisorStrategy()
        {
            return Tcp.ConnectionSupervisorStrategy;
        }

        protected override bool Receive(object message)
        {
            switch (message)
            {
                case Tcp.Bind bind:
                    if (_binding)
                    {
                        _log.Warning("Already trying to bind to TCP channel on endpoint [{0}]", _bind.LocalAddress);
                        return true;
                    }

                    _binding = true;
                    _bind = bind;

                    _log.Info("Binding TCP channel on endpoint [{0}]", _bind.LocalAddress);

                    BindAsync().PipeTo(Self);
                    return true;

                case Status.Failure fail:
                    _bindCommander.Tell(_bind.FailureMessage.WithCause(fail.Cause));
                    _log.Error(fail.Cause, "Bind failed for TCP channel on endpoint [{0}]", _bind.LocalAddress);
                    Context.Stop(Self);
                    _binding = false;
                    return true;

                case Tcp.Bound bound:
                    Context.WatchWith(_bind.Handler, BindCommanderDied.Instance);
                    _bindCommander.Tell(bound);
                    Become(Bound());
                    _binding = false;

                    // start accepting connections
                    foreach (var saea in _acceptPool!)
                        saea.Start(_socket);
                    return true;

                default:
                    return false;
            }
        }

        protected override void PostStop()
        {
            try
            {
                _socket?.Dispose();

                if (_acceptPool != null)
                    foreach (var saea in _acceptPool)
                        saea?.Stop();
            }
            catch (Exception e)
            {
                _log.Debug("Error closing ServerSocketChannel: {0}", e);
            }
        }

        public ITimerScheduler Timers { get; set; } = null!;
    }
}

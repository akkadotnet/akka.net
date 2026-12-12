//-----------------------------------------------------------------------
// <copyright file="TcpListener.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Dispatch;
using Akka.Event;
using Akka.Util.Internal;

#nullable enable

namespace Akka.IO
{
    /// <summary>
    /// SocketAsyncEventArgs is a wrapper around SocketAsyncEventArgs that allows us to deliver
    /// notifications to actors upon completion of the operation.
    /// </summary>
    internal sealed class SocketAsyncActorEventArgs : SocketAsyncEventArgs
    {
        public SocketAsyncActorEventArgs(IActorRef notifyMe, EventHandler<SocketAsyncEventArgs> onCompleted)
        {
            NotifyMe = notifyMe;
            Completed += onCompleted;
        }

        /// <summary>
        /// The actor we're going to notify once the operation is completed.
        /// </summary>
        public IActorRef NotifyMe { get; }
    }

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
        private SocketAsyncActorEventArgs[]? _acceptPool;
        private CancellationTokenSource? _bindCancellation;
        private bool _binding;
        private static readonly EventHandler<SocketAsyncEventArgs> OnCompleted = OnIoCompleted;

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

        private sealed class BindReady : INoSerializationVerificationNeeded, IDeadLetterSuppression
        {
            public static BindReady Instance { get; } = new();
        }

        private sealed class PollCertificateSource : INoSerializationVerificationNeeded, IDeadLetterSuppression
        {
            public static PollCertificateSource Instance { get; } = new();
        }

        private sealed class ConnectionTerminated
        {
            private ConnectionTerminated()
            {
            }

            public static ConnectionTerminated Instance { get; } = new();
        }

        private sealed record AcceptCompleted(SocketAsyncEventArgs EventArgs) : INoSerializationVerificationNeeded, IDeadLetterSuppression;

        private sealed record RetryAccept(SocketAsyncEventArgs EventArgs) : INoSerializationVerificationNeeded, IDeadLetterSuppression;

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

            Context.WatchWith(bind.Handler, BindCommanderDied.Instance);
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

        private bool HandleCommonMessages(object msg)
        {
            switch (msg)
            {
                case BindCommanderDied:
                    _log.Warning("Bind commander died, stopping listener");
                    Context.Stop(Self);
                    return true;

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
                    StartAccept(retry.EventArgs);
                    return true;

                case Tcp.ResumeAccepting:
                    // NO-OP - this is obsolete
                    return true;

                case Tcp.Unbind:
                    Timers.Cancel(PollCertificateSource.Instance);
                    Become(Unbinding(Sender));
                    UnbindAsync().PipeTo(Self);
                    return true;

                case PollCertificateSource:
                    _bind.Tls?.CertificateSource?.Poll(_log);
                    return true;

                case Status.Failure failure:
                    _log.Error(failure.Cause, "Received SocketAsyncEventArgs failure");
                    return true;

                default:
                    return HandleCommonMessages(message);
            }
        };

        private Receive Unbinding(IActorRef requester) => message =>
        {
            switch (message)
            {
                case Tcp.Unbound:
                    CompleteUnbind(requester);
                    return true;

                case Status.Failure fail:
                    _log.Error(fail.Cause, "Failed to unbind TCP listener for address [{0}]", _bind.LocalAddress);
                    Context.Stop(Self);
                    return true;

                case BindCommanderDied: // no-op
                    return true;

                default:
                    return HandleCommonMessages(message);
            }
        };

        private void StartAccept(SocketAsyncEventArgs saea)
        {
            var pending = _socket.AcceptAsync(saea);
            if (!pending)
                Self.Tell(new AcceptCompleted(saea), Self); // synchronous completion ➔ mailbox
        }

        private static void OnIoCompleted(object? sender, SocketAsyncEventArgs saea)
        {
            // Marshall back into the actor context – keeps user code off the IOCP thread.
            var actorArgs = (SocketAsyncActorEventArgs)saea;

            var actor = actorArgs.NotifyMe;
            if (actorArgs.LastOperation == SocketAsyncOperation.Accept)
            {
                actor.Tell(new AcceptCompleted(saea), actor);
            }
            else // should never happen
            {
                // This should never happen, but just in case.
                var ioe = new InvalidOperationException(
                    $"SocketAsyncEventArgs last operation is not Accept: {actorArgs.LastOperation}");
                actor.Tell(new Status.Failure(ioe), actor);

                // retry the operation
                actorArgs.AcceptSocket = null;
                actor.Tell(new RetryAccept(actorArgs));
            }
        }

        private void HandleAccept(SocketAsyncEventArgs saea)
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
                    StartAccept(saea); // keep the pool full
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

        private async Task<BindReady> BindAsync()
        {
            // Validate fixed certificates and wait for a folder or store to find an initial certificate.
            // Callback sources run per connection. Artery uses its own startup check.
            if (_bind.Tls is { CertificateSource: { NeedsPolling: true } source })
            {
                _bindCancellation = new CancellationTokenSource();
                await source.CheckAtStartupAsync(_log, _bindCancellation.Token).ConfigureAwait(false);
            }
            else if (_bind.Tls is { HasCertificateProvider: false } tls)
                tls.CreateAuthenticationOptions(_bind.LocalAddress.ToString()!, _log);

            return BindReady.Instance;
        }

        private void BindSocket()
        {
            _socket = new Socket(_bind.LocalAddress.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
            {
                Blocking = false
            };

            _bind.Options.ForEach(x => x.BeforeServerSocketBind(_socket));
            _socket.Bind(_bind.LocalAddress);
            _socket.Listen(_bind.Backlog);

            _acceptPool = new SocketAsyncActorEventArgs[_acceptLimit];
            for (var i = 0; i < _acceptPool.Length; i++)
            {
                var saea = new SocketAsyncActorEventArgs(Self, OnCompleted);
                _acceptPool[i] = saea;
            }

            foreach (var saea in _acceptPool)
                StartAccept(saea);
        }

        private void BindFailed(Exception cause)
        {
            _bindCommander.Tell(_bind.FailureMessage.WithCause(cause));
            _log.Error(cause, "Bind failed for TCP channel on endpoint [{0}]", _bind.LocalAddress);
            Context.Stop(Self);
            _binding = false;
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

        private void CompleteUnbind(IActorRef requester)
        {
            requester.Tell(Tcp.Unbound.Instance);
            _log.Debug("Unbound endpoint {0}, stopping listener", _bind.LocalAddress);
            Context.Stop(Self);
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

                case Tcp.Unbind when _binding:
                    CompleteUnbind(Sender);
                    return true;

                case Status.Failure fail:
                    BindFailed(fail.Cause);
                    return true;

                case BindReady:
                    try
                    {
                        BindSocket();
                    }
                    catch (Exception ex)
                    {
                        BindFailed(ex);
                        return true;
                    }

                    if (_bind.Tls is { CertificateSource.NeedsPolling: true })
                        Timers.StartPeriodicTimer(PollCertificateSource.Instance, PollCertificateSource.Instance,
                            TlsCertificateRotation.PollInterval);
                    _bindCommander.Tell(new Tcp.Bound(_socket.LocalEndPoint!));
                    Become(Bound());
                    _binding = false;
                    return true;

                default:
                    return HandleCommonMessages(message);
            }
        }

        protected override void PostStop()
        {
            _bindCancellation?.Cancel();
            _bindCancellation?.Dispose();
            try
            {
                if (_acceptPool != null)
                    foreach (var saea in _acceptPool)
                    {
                        // remove event handler
                        saea.Completed -= OnCompleted;
                        saea.Dispose();
                    }

                _socket?.Dispose();
            }
            catch (Exception e)
            {
                _log.Debug("Error closing ServerSocketChannel: {0}", e);
            }
        }

        public ITimerScheduler Timers { get; set; } = null!;
    }
}

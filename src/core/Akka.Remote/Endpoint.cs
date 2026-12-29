//-----------------------------------------------------------------------
// <copyright file="Endpoint.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------
#pragma warning disable AK1004
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Dispatch;
using Akka.Dispatch.SysMsg;
using Akka.Event;
using Akka.Pattern;
using Akka.Remote.Serialization;
using Akka.Remote.Transport;
using Akka.Serialization;
using Akka.Util;
using Akka.Util.Internal;
using Google.Protobuf;
using SerializedMessage = Akka.Remote.Serialization.Proto.Msg.Payload;

namespace Akka.Remote
{
    /// <summary>
    /// INTERNAL API
    /// </summary>
    // ReSharper disable once InconsistentNaming
    internal interface IInboundMessageDispatcher
    {
        /// <summary>
        /// Deserializes and dispatches an inbound message to its local or remote recipient.
        /// </summary>
        /// <param name="recipient">The actor reference resolved for the message recipient.</param>
        /// <param name="recipientAddress">The address associated with the resolved recipient path.</param>
        /// <param name="message">The serialized message payload.</param>
        /// <param name="senderOption">The sender actor reference, if the message has one.</param>
        void Dispatch(IInternalActorRef recipient, Address recipientAddress, SerializedMessage message,
            IActorRef senderOption = null);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class DefaultMessageDispatcher : IInboundMessageDispatcher
    {
        private readonly ExtendedActorSystem _system;
        private readonly IRemoteActorRefProvider _provider;
        private readonly ILoggingAdapter _log;
        private readonly IInternalActorRef _remoteDaemon;
        private readonly RemoteSettings _settings;

        /// <summary>
        /// Creates a dispatcher that applies remoting security and routes deserialized inbound messages.
        /// </summary>
        /// <param name="system">The actor system used to deserialize messages and resolve dead letters.</param>
        /// <param name="provider">The remoting actor reference provider.</param>
        /// <param name="log">The logger used for dispatch diagnostics.</param>
        public DefaultMessageDispatcher(ExtendedActorSystem system, IRemoteActorRefProvider provider, ILoggingAdapter log)
        {
            _system = system;
            _provider = provider;
            _log = log;
            _remoteDaemon = provider.RemoteDaemon;
            _settings = provider.RemoteSettings;
        }

        /// <summary>
        /// Deserializes a payload and dispatches it according to recipient locality and untrusted-mode settings.
        /// </summary>
        /// <param name="recipient">The actor reference resolved for the message recipient.</param>
        /// <param name="recipientAddress">The address associated with the resolved recipient path.</param>
        /// <param name="message">The serialized message payload.</param>
        /// <param name="senderOption">The sender actor reference, if the message has one.</param>
        public void Dispatch(IInternalActorRef recipient, Address recipientAddress, SerializedMessage message,
            IActorRef senderOption = null)
        {
            var payload = MessageSerializer.Deserialize(_system, message);
            var payloadClass = payload?.GetType();
            var sender = senderOption ?? _system.DeadLetters;
            var originalReceiver = recipient.Path;

            // message is intended for the RemoteDaemon, usually a command to create a remote actor
            if (recipient.Equals(_remoteDaemon))
            {
                if (_settings.UntrustedMode) _log.Debug("dropping daemon message in untrusted mode");
                else
                {
                    if (_settings.LogReceive)
                    {
                        var msgLog = $"RemoteMessage: {payload} to {recipient}<+{originalReceiver} from {sender}";
                        _log.Debug("received daemon message [{0}]", msgLog);
                    }
                    _remoteDaemon.Tell(payload);
                }
            }

            else switch (recipient)
            {
                //message is intended for a local recipient
                case ILocalRef or RepointableActorRef when recipient.IsLocal:
                {
                    if (_settings.LogReceive)
                    {
                        var msgLog = $"RemoteMessage: {payload} to {recipient}<+{originalReceiver} from {sender}";
                        _log.Debug("received local message [{0}]", msgLog);
                    }

                    switch (payload)
                    {
                        case ActorSelectionMessage sel when _settings.UntrustedMode
                                                            && (!_settings.TrustedSelectionPaths.Contains(FormatActorPath(sel))
                                                                || sel.Message is IPossiblyHarmful
                                                                || !recipient.Equals(_provider.RootGuardian)):
                            _log.Debug(
                                "operating in UntrustedMode, dropping inbound actor selection to [{0}], allow it" +
                                "by adding the path to 'akka.remote.trusted-selection-paths' in configuration",
                                FormatActorPath(sel));
                            break;
                        case ActorSelectionMessage sel:
                            //run the receive logic for ActorSelectionMessage here to make sure it is not stuck on busy user actor
                            ActorSelection.DeliverSelection(recipient, sender, sel);
                            break;
                        case IPossiblyHarmful when _settings.UntrustedMode:
                            _log.Debug("operating in UntrustedMode, dropping inbound IPossiblyHarmful message of type {0}",
                                payload.GetType());
                            break;
                        case ISystemMessage systemMessage:
                            recipient.SendSystemMessage(systemMessage);
                            break;
                        default:
                            recipient.Tell(payload, sender);
                            break;
                    }

                    break;
                }
                // message is intended for a remote-deployed recipient
                case IRemoteRef or RepointableActorRef when !recipient.IsLocal &&
                                                            !_settings.UntrustedMode:
                {
                    if (_settings.LogReceive)
                    {
                        var msgLog = $"RemoteMessage: {payload} to {recipient}<+{originalReceiver} from {sender}";
                        _log.Debug("received remote-destined message {0}", msgLog);
                    }
                    if (_provider.Transport.Addresses.Contains(recipientAddress))
                    {
                        //if it was originally addressed to us but is in fact remote from our point of view (i.e. remote-deployed)
                        recipient.Tell(payload, sender);
                    }
                    else
                    {
                        _log.Error(
                            "Dropping message [{0}] for non-local recipient [{1}] arriving at [{2}] inbound addresses [{3}]",
                            payloadClass, recipient, recipientAddress, string.Join(",", _provider.Transport.Addresses));
                    }

                    break;
                }
                default:
                    _log.Error(
                        "Dropping message [{0}] for non-local recipient [{1}] arriving at [{2}] inbound addresses [{3}]",
                        payloadClass, recipient, recipientAddress, string.Join(",", _provider.Transport.Addresses));
                    break;
            }
        }

        private static string FormatActorPath(ActorSelectionMessage sel)
        {
            return "/" + string.Join("/", sel.Elements.Select(x => x.ToString()));
        }
    }

    #region Endpoint Exception Types

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal class EndpointException : AkkaException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="EndpointException"/> class.
        /// </summary>
        /// <param name="message">The message that describes the error.</param>
        /// <param name="cause">The exception that is the cause of the current exception.</param>
        public EndpointException(string message, Exception cause = null) : base(message, cause) { }

        /// <summary>
        /// Initializes a new instance of the <see cref="EndpointException"/> class.
        /// </summary>
        /// <param name="info">The <see cref="SerializationInfo"/> that holds the serialized object data about the exception being thrown.</param>
        /// <param name="context">The <see cref="StreamingContext"/> that contains contextual information about the source or destination.</param>
        protected EndpointException(SerializationInfo info, StreamingContext context)
            : base(info, context)
        {
        }
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal interface IAssociationProblem { }



    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class ShutDownAssociation : EndpointException, IAssociationProblem
    {
        /// <summary>
        /// Creates an exception for an association terminated because a system is shutting down.
        /// </summary>
        /// <param name="message">The reason the association was shut down.</param>
        /// <param name="localAddress">The local system address.</param>
        /// <param name="remoteAddress">The remote system address.</param>
        /// <param name="cause">The exception that caused shutdown, if any.</param>
        public ShutDownAssociation(string message, Address localAddress, Address remoteAddress, Exception cause = null)
            : base(message, cause)
        {
            RemoteAddress = remoteAddress;
            LocalAddress = localAddress;
        }

        /// <summary>
        /// Gets the local address of the shut-down association.
        /// </summary>
        public Address LocalAddress { get; private set; }

        /// <summary>
        /// Gets the remote address of the shut-down association.
        /// </summary>
        public Address RemoteAddress { get; private set; }
    }

    /// <summary>
    /// Describes an association that cannot be established or used because of invalid state or a rejected remote identity.
    /// </summary>
    internal sealed class InvalidAssociation : EndpointException, IAssociationProblem
    {
        /// <summary>
        /// Creates an exception describing an invalid association.
        /// </summary>
        /// <param name="message">The reason the association is invalid.</param>
        /// <param name="localAddress">The local system address.</param>
        /// <param name="remoteAddress">The remote system address.</param>
        /// <param name="cause">The exception that caused the invalid association, if any.</param>
        /// <param name="disassociateInfo">The disassociation reason to report, if one is specified.</param>
        /// <param name="remoteUid">The UID of the remote system, when known from the handshake.</param>
        public InvalidAssociation(string message, Address localAddress, Address remoteAddress, Exception cause = null, DisassociateInfo? disassociateInfo = null, long? remoteUid = null)
            : base(message, cause)
        {
            RemoteAddress = remoteAddress;
            LocalAddress = localAddress;
            DisassociationInfo = disassociateInfo;
            RemoteUid = remoteUid;
        }

        /// <summary>
        /// Gets the local address of the invalid association.
        /// </summary>
        public Address LocalAddress { get; private set; }

        /// <summary>
        /// Gets the remote address of the invalid association.
        /// </summary>
        public Address RemoteAddress { get; private set; }

        /// <summary>
        /// Gets the optional reason used to disassociate the connection.
        /// </summary>
        public DisassociateInfo? DisassociationInfo { get; private set; }

        /// <summary>
        /// The UID of the remote system, when known from the handshake.
        /// </summary>
        public long? RemoteUid { get; private set; }
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class HopelessAssociation : EndpointException, IAssociationProblem
    {
        /// <summary>
        /// Creates an exception for an association whose reliable system-message delivery cannot recover.
        /// </summary>
        /// <param name="localAddress">The local system address.</param>
        /// <param name="remoteAddress">The remote system address.</param>
        /// <param name="uid">The remote system UID, if it has been confirmed.</param>
        /// <param name="cause">The failure that made the association unrecoverable.</param>
        public HopelessAssociation(Address localAddress, Address remoteAddress, long? uid = null, Exception cause = null)
            : base("Catastrophic association error.", cause)
        {
            RemoteAddress = remoteAddress;
            LocalAddress = localAddress;
            Uid = uid;
        }

        /// <summary>
        /// Gets the local address of the hopeless association.
        /// </summary>
        public Address LocalAddress { get; private set; }

        /// <summary>
        /// Gets the remote address of the hopeless association.
        /// </summary>
        public Address RemoteAddress { get; private set; }

        /// <summary>
        /// Gets the confirmed UID of the remote system, if known.
        /// </summary>
        public long? Uid { get; private set; }
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class EndpointDisassociatedException : EndpointException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="EndpointDisassociatedException"/> class.
        /// </summary>
        /// <param name="message">The message that describes the error.</param>
        public EndpointDisassociatedException(string message)
            : base(message)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="EndpointDisassociatedException"/> class.
        /// </summary>
        /// <param name="info">The <see cref="SerializationInfo"/> that holds the serialized object data about the exception being thrown.</param>
        /// <param name="context">The <see cref="StreamingContext"/> that contains contextual information about the source or destination.</param>
        public EndpointDisassociatedException(SerializationInfo info, StreamingContext context)
            : base(info, context)
        {
        }
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class EndpointAssociationException : EndpointException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="EndpointAssociationException"/> class.
        /// </summary>
        /// <param name="message">The message that describes the error.</param>
        public EndpointAssociationException(string message)
            : base(message)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="EndpointAssociationException"/> class.
        /// </summary>
        /// <param name="message">The message that describes the error.</param>
        /// <param name="innerException">The exception that is the cause of the current exception.</param>
        public EndpointAssociationException(string message, Exception innerException) : base(message, innerException) { }

        /// <summary>
        /// Initializes a new instance of the <see cref="EndpointAssociationException"/> class.
        /// </summary>
        /// <param name="info">The <see cref="SerializationInfo"/> that holds the serialized object data about the exception being thrown.</param>
        /// <param name="context">The <see cref="StreamingContext"/> that contains contextual information about the source or destination.</param>
        EndpointAssociationException(SerializationInfo info, StreamingContext context)
            : base(info, context)
        {
        }
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class OversizedPayloadException : EndpointException
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="OversizedPayloadException"/> class.
        /// </summary>
        /// <param name="message">The message that describes the error.</param>
        public OversizedPayloadException(string message)
            : base(message)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="OversizedPayloadException"/> class.
        /// </summary>
        /// <param name="info">The <see cref="SerializationInfo"/> that holds the serialized object data about the exception being thrown.</param>
        /// <param name="context">The <see cref="StreamingContext"/> that contains contextual information about the source or destination.</param>
        OversizedPayloadException(SerializationInfo info, StreamingContext context)
            : base(info, context)
        {
        }
    }

    #endregion

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class ReliableDeliverySupervisor : ReceiveActor
    {
        #region Internal message classes

        /// <summary>
        /// Query if the <see cref="ReliableDeliverySupervisor"/> is idle
        /// </summary>
        public class IsIdle : INoSerializationVerificationNeeded
        {
            public static readonly IsIdle Instance = new();
            private IsIdle() { }
        }

        /// <summary>
        /// Response to a <see cref="IsIdle"/> query
        /// </summary>
        public class Idle : INoSerializationVerificationNeeded
        {
            public static readonly Idle Instance = new();
            private Idle() { }
        }

        /// <summary>
        /// Triggers a <see cref="HopelessAssociation"/> exception when the <see cref="ReliableDeliverySupervisor"/> has been idle for too long
        /// </summary>
        public class TooLongIdle : INoSerializationVerificationNeeded
        {
            public static readonly TooLongIdle Instance = new();
            private TooLongIdle() { }
        }

        #endregion

        private readonly ILoggingAdapter _log = Context.GetLogger();

        private readonly Address _localAddress;
        private readonly Address _remoteAddress;
        private readonly long? _refuseUid;
        private readonly AkkaProtocolTransport _transport;
        private readonly RemoteSettings _settings;
        private readonly AkkaPduCodec _codec;
        private AkkaProtocolHandle _currentHandle;
        private readonly ConcurrentDictionary<EndpointManager.Link, EndpointManager.ResendState> _receiveBuffers;

        /// <summary>
        /// Creates a new instance of the <see cref="ReliableDeliverySupervisor"/> class.
        /// </summary>
        /// <param name="handleOrActive">The Akka.Remote protocol handle for sending messages</param>
        /// <param name="localAddress">Our local address per the <paramref name="transport"/></param>
        /// <param name="remoteAddress">The remote address we're communicating with</param>
        /// <param name="refuseUid">Optional - the quarantined UID for the <paramref name="remoteAddress"/>, if we've previously quarantined it.</param>
        /// <param name="transport">The underlying transport.</param>
        /// <param name="settings">The general Akka.Remote transport settings.</param>
        /// <param name="codec">The Akka.Remote protocol codec for encoding and decoding messages.</param>
        /// <param name="receiveBuffers">The set of receive buffers for resending messages in the event that the connection to <paramref name="remoteAddress"/> is disrupted.</param>
        public ReliableDeliverySupervisor(
                    AkkaProtocolHandle handleOrActive,
                    Address localAddress,
                    Address remoteAddress,
                    long? refuseUid,
                    AkkaProtocolTransport transport,
                    RemoteSettings settings,
                    AkkaPduCodec codec,
                    ConcurrentDictionary<EndpointManager.Link, EndpointManager.ResendState> receiveBuffers)
        {
            _localAddress = localAddress;
            _remoteAddress = remoteAddress;
            _refuseUid = refuseUid;
            _transport = transport;
            _settings = settings;
            _codec = codec;
            _currentHandle = handleOrActive;
            _receiveBuffers = receiveBuffers;
            Reset(); // needs to be called at startup
            _writer = CreateWriter(); // need to create writer at startup
            Uid = handleOrActive?.HandshakeInfo.Uid;
            UidConfirmed = Uid.HasValue && (Uid != _refuseUid);

            if (Uid.HasValue && Uid == _refuseUid)
                throw new HopelessAssociation(localAddress, remoteAddress, Uid,
                    new InvalidOperationException(
                        $"The remote system [{remoteAddress}] has a UID [{Uid}] that has been quarantined. Association aborted."));

            Receiving();
            _autoResendTimer = Context.System.Scheduler.ScheduleTellRepeatedlyCancelable(_settings.SysResendTimeout, _settings.SysResendTimeout, Self, new AttemptSysMsgRedelivery(),
                    Self);
        }

        private readonly ICancelable _autoResendTimer;

        /// <summary>
        /// The UID of the remote system we're communicating with.
        /// </summary>
        public long? Uid { get; set; }

        /// <summary>
        /// Processing of <see cref="Ack"/>s has to be delayed until the UID is discovered after a reconnect. Depending whether the
        /// UID matches the expected one, pending Acks can be processed or must be dropped. It is guaranteed that for any inbound
        /// connections (calling <see cref="CreateWriter"/>) the first message from that connection is <see cref="GotUid"/>, therefore it serves
        /// a separator.
        ///
        /// If we already have an inbound handle then UID is initially confirmed.
        /// (This actor is never restarted.)
        /// </summary>
        public bool UidConfirmed { get; private set; }

        private Deadline _bailoutAt = null;

        /// <summary>
        /// Selects how the reliable delivery supervisor handles failures in its receive behavior.
        /// </summary>
        /// <returns>A strategy that escalates association problems and stops the writer after other failures.</returns>
        protected override SupervisorStrategy SupervisorStrategy()
        {
            return new OneForOneStrategy(ex =>
            {
                if (ex is IAssociationProblem)
                    return Directive.Escalate;

                _log.Warning("Association with remote system {0} has failed; address is now gated for {1} ms. Reason is: [{2}]", _remoteAddress, _settings.RetryGateClosedFor.TotalMilliseconds, ex);
                UidConfirmed = false; // Need confirmation of UID again

                if ((_resendBuffer.Nacked.Any() || _resendBuffer.NonAcked.Any()) && _bailoutAt == null)
                    _bailoutAt = Deadline.Now + _settings.InitialSysMsgDeliveryTimeout;
                Become(() => Gated(writerTerminated: false, earlyUngateRequested: false));
                _currentHandle = null;
                Context.Parent.Tell(new EndpointWriter.StoppedReading(Self));
                return Directive.Stop;
            });
        }


        private ICancelable _maxSilenceTimer = null;
        private AckedSendBuffer<EndpointManager.Send> _resendBuffer;
        private long _seqCounter;

        private IActorRef _writer;

        private void Reset()
        {
            _resendBuffer = new AckedSendBuffer<EndpointManager.Send>(_settings.SysMsgBufferSize);
            _seqCounter = 0L;
            _bailoutAt = null;
        }

        private SeqNo NextSeq()
        {
            var tmp = _seqCounter;
            _seqCounter++;
            return new SeqNo(tmp);
        }

        #region ActorBase methods and Behaviors

        /// <summary>
        /// Dead-letters pending system messages, removes receive buffers, and cancels timers when the supervisor stops.
        /// </summary>
        protected override void PostStop()
        {
            // All remaining messages in the buffer has to be delivered to dead letters. It is important to clear the sequence
            // number otherwise deadLetters will ignore it to avoid reporting system messages as dead letters while they are
            // still possibly retransmitted.
            // Such a situation may arise when the EndpointWriter is shut down, and all of its mailbox contents are delivered
            // to dead letters. These messages should be ignored, as they still live in resendBuffer and might be delivered to
            // the remote system later.
            foreach (var msg in _resendBuffer.Nacked.Concat(_resendBuffer.NonAcked))
            {
                Context.System.DeadLetters.Tell(msg.Copy(opt: null));
            }

            _log.Info("Removing receive buffers for [{0}]->[{1}]", _localAddress, _remoteAddress);
            _receiveBuffers.TryRemove(new EndpointManager.Link(_localAddress, _remoteAddress), out _);
            _autoResendTimer.Cancel();
            _maxSilenceTimer?.Cancel();
        }

        /// <summary>
        /// N/A
        /// </summary>
        /// <param name="reason">N/A</param>
        /// <exception cref="IllegalActorStateException">
        /// This exception is thrown automatically since <see cref="ReliableDeliverySupervisor"/> must not be restarted.
        /// </exception>
        protected override void PostRestart(Exception reason)
        {
            throw new IllegalActorStateException("BUG: ReliableDeliverySupervisor has been attempted to be restarted. This must not happen.");
        }

        /// <summary>
        /// Handles messages while the association is active, including acknowledgements and resend requests.
        /// </summary>
        /// <exception cref="HopelessAssociation">Acknowledgement handling or buffering fails, or the system-message buffer cannot be recovered.</exception>
        private void Receiving()
        {
            Receive<EndpointWriter.FlushAndStop>(_ =>
            {
                //Trying to serve until our last breath
                ResendAll();
                _writer.Tell(EndpointWriter.FlushAndStop.Instance);
                Become(FlushWait);
            });
            Receive<IsIdle>(_ => { }); // Do not reply, we will Terminate soon, or send a GotUid
            Receive<EndpointManager.Send>(send => HandleSend(send));
            Receive<Ack>(ack =>
            {
                // If we are not sure about the UID just ignore the ack. Ignoring is fine.
                if (UidConfirmed)
                {
                    try
                    {
                        _resendBuffer = _resendBuffer.Acknowledge(ack);
                        if (ack.CumulativeAck > _resendBuffer.MaxSeq)
                        {
                            _log.Warning(
                                "Ignoring stale ACK [{0}] for send buffer [{1}] - likely from a previous association to [{2}]",
                                ack, _resendBuffer, _remoteAddress);
                        }
                    }
                    catch (Exception ex)
                    {
                        throw new HopelessAssociation(_localAddress, _remoteAddress, Uid,
                            new IllegalStateException($"Error encountered while processing system message acknowledgement buffer: {_resendBuffer} ack: {ack}", ex));
                    }

                    ResendNacked();
                }
            });
            Receive<AttemptSysMsgRedelivery>(_ =>
            {
                if (UidConfirmed) ResendAll();
            });
            Receive<Terminated>(_ =>
            {
                _currentHandle = null;
                Context.Parent.Tell(new EndpointWriter.StoppedReading(Self));
                if (_resendBuffer.NonAcked.Any() || _resendBuffer.Nacked.Any())
                    Context.System.Scheduler.ScheduleTellOnce(_settings.SysResendTimeout, Self,
                        new AttemptSysMsgRedelivery(), Self);
                GoToIdle();
            });
            Receive<GotUid>(g =>
            {
                _bailoutAt = null;
                Context.Parent.Tell(g);
                //New system that has the same address as the old - need to start from fresh state
                UidConfirmed = true;
                if (Uid.HasValue && Uid.Value != g.Uid) Reset();
                Uid = g.Uid;
                ResendAll();
            });
            Receive<EndpointWriter.StopReading>(stopped =>
            {
                _writer.Forward(stopped); //forward the request
            });
            Receive<Ungate>(_ => { }); //ok, not gated
        }

        private void GoToIdle()
        {
            if (_maxSilenceTimer == null)
                _maxSilenceTimer =
                    Context.System.Scheduler.ScheduleTellOnceCancelable(_settings.QuarantineSilentSystemTimeout, Self,
                        TooLongIdle.Instance, Self);
            Become(IdleBehavior);
        }

        private void GoToActive()
        {
            _maxSilenceTimer?.Cancel();
            _maxSilenceTimer = null;
            Become(Receiving);
        }

        /// <summary>
        /// Buffers system messages while the remote address is gated and waits for the writer to terminate before retrying.
        /// </summary>
        /// <param name="writerTerminated"><c>true</c> when the previous writer has terminated.</param>
        /// <param name="earlyUngateRequested"><c>true</c> when an ungate request arrived before writer termination.</param>
        /// <exception cref="HopelessAssociation">Pending system messages exceed their initial delivery deadline.</exception>
        private void Gated(bool writerTerminated, bool earlyUngateRequested)
        {
            Receive<Terminated>(_ =>
            {
                if (!writerTerminated)
                {
                    if (earlyUngateRequested)
                        Self.Tell(new Ungate());
                    else
                    {
                        Context.System.Scheduler.ScheduleTellOnce(_settings.RetryGateClosedFor, Self, new Ungate(), Self);
                    }
                }

                Become(() => Gated(true, earlyUngateRequested));
            });
            Receive<IsIdle>(_ => Sender.Tell(Idle.Instance));
            Receive<Ungate>(_ =>
            {
                if (!writerTerminated)
                {
                    // Ungate was sent from EndpointManager, but we must wait for Terminated first.
                    Become(() => Gated(false, true));
                }
                else if (_resendBuffer.NonAcked.Any() || _resendBuffer.Nacked.Any())
                {
                    // If we talk to a system we have not talked to before (or has given up talking to in the past) stop
                    // system delivery attempts after the specified time. This act will drop the pending system messages and gate the
                    // remote address at the EndpointManager level stopping this actor. In case the remote system becomes reachable
                    // again it will be immediately quarantined due to out-of-sync system message buffer and becomes quarantined.
                    // In other words, this action is safe.
                    if (_bailoutAt is { IsOverdue: true })
                    {
                        throw new HopelessAssociation(_localAddress, _remoteAddress, Uid,
                            new TimeoutException("Delivery of system messages timed out and they were dropped"));
                    }

                    _writer = CreateWriter();
                    //Resending will be triggered by the incoming GotUid message after the connection finished
                    GoToActive();
                }
                else
                {
                    GoToIdle();
                }
            });
            Receive<AttemptSysMsgRedelivery>(_ => { }); // Ignore
            Receive<EndpointManager.Send>(send => send.Message is ISystemMessage, send => TryBuffer(send.Copy(NextSeq())));
            Receive<EndpointManager.Send>(send => Context.System.DeadLetters.Tell(send));
            Receive<EndpointWriter.FlushAndStop>(_ => Context.Stop(Self));
            Receive<EndpointWriter.StopReading>(stop =>
            {
                stop.ReplyTo.Tell(new EndpointWriter.StoppedReading(stop.Writer));
                Sender.Tell(new EndpointWriter.StoppedReading(stop.Writer));
            });
        }

        /// <summary>
        /// Handles an idle association and reconnects when new work or a resend attempt requires a writer.
        /// </summary>
        private void IdleBehavior()
        {
            Receive<IsIdle>(_ => Sender.Tell(Idle.Instance));
            Receive<EndpointManager.Send>(send =>
            {
                _writer = CreateWriter();
                //Resending will be triggered by the incoming GotUid message after the connection finished
                HandleSend(send);
                GoToActive();
            });

            Receive<AttemptSysMsgRedelivery>(_ =>
            {
                if (_resendBuffer.Nacked.Any() || _resendBuffer.NonAcked.Any())
                {
                    _writer = CreateWriter();
                    //Resending will be triggered by the incoming GotUid message after the connection finished
                    GoToActive();
                }
            });
            Receive<TooLongIdle>(_ =>
            {
                HandleTooLongIdle();
            });
            Receive<EndpointWriter.FlushAndStop>(_ => Context.Stop(Self));
            Receive<EndpointWriter.StopReading>(stop => stop.ReplyTo.Tell(new EndpointWriter.StoppedReading(stop.Writer)));
            Receive<Ungate>(_ => { }); //ok, not gated
        }

        /// <summary>
        /// Waits for the endpoint writer to stop after flushing, ignoring other messages during shutdown.
        /// </summary>
        private void FlushWait()
        {
            Receive<IsIdle>(_ => { }); // Do not reply, we will Terminate soon, which will do the inbound connection unstashing
            Receive<Terminated>(_ =>
            {
                //Clear buffer to prevent sending system messages to dead letters -- at this point we are shutting down and
                //don't know if they were properly delivered or not
                _resendBuffer = new AckedSendBuffer<EndpointManager.Send>(0);
                Context.Stop(Self);
            });
            ReceiveAny(_ => { }); // ignore
        }

        #endregion

        #region Static methods and Internal Message Types

        /// <summary>
        /// Requests another attempt to deliver buffered system messages.
        /// </summary>
        public class AttemptSysMsgRedelivery : INoSerializationVerificationNeeded { }

        /// <summary>
        /// Requests that a gated association resume after its retry delay.
        /// </summary>
        public class Ungate : INoSerializationVerificationNeeded { }

        /// <summary>
        /// Identifies the remote actor system after an association handshake.
        /// </summary>
        public sealed class GotUid : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// Creates a message containing the remote system UID and address.
            /// </summary>
            /// <param name="uid">The UID announced by the remote system.</param>
            /// <param name="remoteAddress">The address of the remote system.</param>
            public GotUid(long uid, Address remoteAddress)
            {
                Uid = uid;
                RemoteAddress = remoteAddress;
            }

            /// <summary>
            /// Gets the UID announced by the remote system.
            /// </summary>
            public long Uid { get; private set; }

            /// <summary>
            /// Gets the address of the remote system that announced the UID.
            /// </summary>
            public Address RemoteAddress { get; private set; }
        }

        /// <summary>
        /// Creates props for a reliable-delivery supervisor for one remoting association.
        /// </summary>
        /// <param name="handleOrActive">An existing protocol handle, or <c>null</c> to establish an outbound association.</param>
        /// <param name="localAddress">The local address used by this association.</param>
        /// <param name="remoteAddress">The remote address of the peer.</param>
        /// <param name="refuseUid">A remote UID to reject, if the association must not connect to that incarnation.</param>
        /// <param name="transport">The transport used to establish and manage the association.</param>
        /// <param name="settings">The remoting settings that control delivery and retries.</param>
        /// <param name="codec">The protocol codec used by the endpoint writer.</param>
        /// <param name="receiveBuffers">Shared inbound sequence buffers keyed by association addresses.</param>
        /// <param name="dispatcher">The dispatcher ID assigned to the supervisor.</param>
        /// <returns>Props for creating the reliable-delivery supervisor actor.</returns>
        public static Props ReliableDeliverySupervisorProps(
                    AkkaProtocolHandle handleOrActive,
                    Address localAddress,
                    Address remoteAddress,
                    long? refuseUid,
                    AkkaProtocolTransport transport,
                    RemoteSettings settings,
                    AkkaPduCodec codec,
                    ConcurrentDictionary<EndpointManager.Link, EndpointManager.ResendState> receiveBuffers,
                    string dispatcher)
        {
            return
                Props.Create(
                    () =>
                        new ReliableDeliverySupervisor(handleOrActive, localAddress, remoteAddress, refuseUid, transport,
                            settings, codec, receiveBuffers))
                    .WithDispatcher(dispatcher);
        }

        #endregion

        // Extracted this method to solve a compiler issue with `Receive<TooLongIdle>`
        private void HandleTooLongIdle()
        {
            throw new HopelessAssociation(_localAddress, _remoteAddress, Uid,
                new TimeoutException("Delivery of system messages timed out and they were dropped"));
        }

        private void HandleSend(EndpointManager.Send send)
        {
            if (send.Message is ISystemMessage)
            {
                var sequencedSend = send.Copy(NextSeq());
                TryBuffer(sequencedSend);
                // If we have not confirmed the remote UID we cannot transfer the system message at this point just buffer it.
                // GotUid will kick ResendAll() causing the messages to be properly written.
                // Flow control by not sending more when we already have many outstanding.
                if (UidConfirmed && _resendBuffer.NonAcked.Count <= _settings.SysResendLimit) _writer.Tell(sequencedSend);
            }
            else
            {
                _writer.Tell(send);
            }
        }

        private void ResendNacked()
        {
            _resendBuffer.Nacked.ForEach(nacked => _writer.Tell(nacked));
        }

        private void ResendAll()
        {
            ResendNacked();
            _resendBuffer.NonAcked.Take(_settings.SysResendLimit).ForEach(nonacked => _writer.Tell(nonacked));
        }

        private void TryBuffer(EndpointManager.Send s)
        {
            try
            {
                _resendBuffer = _resendBuffer.Buffer(s);
            }
            catch (Exception ex)
            {
                throw new HopelessAssociation(_localAddress, _remoteAddress, Uid, ex);
            }
        }

        #region Writer create

        private IActorRef CreateWriter()
        {
            var writer =
                Context.ActorOf(RARP.For(Context.System)
                    .ConfigureDispatcher(
                        EndpointWriter.EndpointWriterProps(_currentHandle, _localAddress, _remoteAddress, _refuseUid, _transport,
                            _settings, new AkkaPduProtobuffCodec(Context.System), _receiveBuffers, Self)
                            .WithDeploy(Deploy.Local)),
                    "endpointWriter");
            Context.Watch(writer);
            return writer;
        }

        #endregion

    }

    /// <summary>
    /// Abstract base class for <see cref="EndpointReader"/> classes
    /// </summary>
    internal abstract class EndpointActor : ReceiveActor
    {
        /// <summary>
        /// Gets the local address of this endpoint actor.
        /// </summary>
        protected readonly Address LocalAddress;
        /// <summary>
        /// Gets the remote address of this endpoint actor.
        /// </summary>
        protected Address RemoteAddress;
        /// <summary>
        /// Gets the remoting settings used by this endpoint actor.
        /// </summary>
        protected RemoteSettings Settings;
        /// <summary>
        /// Gets the protocol transport used by this endpoint actor.
        /// </summary>
        protected AkkaProtocolTransport Transport;

        private readonly ILoggingAdapter _log = Context.GetLogger();

        /// <summary>
        /// Gets the publisher for association lifecycle events.
        /// </summary>
        protected readonly EventPublisher EventPublisher;
        /// <summary>
        /// Gets or sets whether this endpoint represents an inbound association.
        /// </summary>
        protected bool Inbound { get; set; }

        /// <summary>
        /// Initializes an endpoint actor with its addresses, transport, and remoting settings.
        /// </summary>
        /// <param name="localAddress">The local transport address.</param>
        /// <param name="remoteAddress">The remote transport address.</param>
        /// <param name="transport">The protocol transport associated with the endpoint.</param>
        /// <param name="settings">The remoting settings used by the endpoint.</param>
        protected EndpointActor(Address localAddress, Address remoteAddress, AkkaProtocolTransport transport,
            RemoteSettings settings)
        {
            EventPublisher = new EventPublisher(Context.System, _log, Logging.LogLevelFor(settings.RemoteLifecycleEventsLogLevel));
            LocalAddress = localAddress;
            RemoteAddress = remoteAddress;
            Transport = transport;
            Settings = settings;
        }

        #region Event publishing methods

        /// <summary>
        /// Publishes an association error with its log level to remoting lifecycle listeners.
        /// </summary>
        /// <param name="ex">The exception describing the association error.</param>
        /// <param name="level">The log level assigned to the event.</param>
        protected void PublishError(Exception ex, LogLevel level)
        {
            TryPublish(new AssociationErrorEvent(ex, LocalAddress, RemoteAddress, Inbound, level));
        }

        /// <summary>
        /// Publishes that the association between the local and remote addresses has ended.
        /// </summary>
        protected void PublishDisassociated()
        {
            TryPublish(new DisassociatedEvent(LocalAddress, RemoteAddress, Inbound));
        }

        private void TryPublish(RemotingLifecycleEvent ev)
        {
            try
            {
                EventPublisher.NotifyListeners(ev);
            }
            catch (Exception ex)
            {
                _log.Error(ex, "Unable to publish error event to EventStream");
            }
        }

        #endregion

    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class EndpointWriter : EndpointActor
    {
        public EndpointWriter(
                    AkkaProtocolHandle handleOrActive,
                    Address localAddress,
                    Address remoteAddress,
                    long? refuseUid,
                    AkkaProtocolTransport transport,
                    RemoteSettings settings,
                    AkkaPduCodec codec,
                    ConcurrentDictionary<EndpointManager.Link, EndpointManager.ResendState> receiveBuffers,
                    IActorRef reliableDeliverySupervisor = null) :
                        base(localAddress, remoteAddress, transport, settings)
        {
            _refuseUid = refuseUid;
            _codec = codec;
            _reliableDeliverySupervisor = reliableDeliverySupervisor;
            _system = Context.System.AsInstanceOf<ExtendedActorSystem>();
            _provider = RARP.For(Context.System).Provider;
            _msgDispatcher = new DefaultMessageDispatcher(_system, _provider, _log);
            _receiveBuffers = receiveBuffers;
            Inbound = handleOrActive != null;
            _ackDeadline = NewAckDeadline();
            _handle = handleOrActive;
            _transportInformation = new Information(localAddress, Context.System);
            _remoteMetrics = RemoteMetricsExtension.Create(Context.System.AsInstanceOf<ExtendedActorSystem>());

            if (_handle == null)
            {
                Initializing();
            }
            else
            {
                Writing();
            }
        }

        private readonly ILoggingAdapter _log = Context.GetLogger();
        private readonly Information _transportInformation;
        private readonly long? _refuseUid;
        private readonly AkkaPduCodec _codec;
        private readonly IActorRef _reliableDeliverySupervisor;
        private readonly ExtendedActorSystem _system;
        private readonly IRemoteActorRefProvider _provider;
        private readonly ConcurrentDictionary<EndpointManager.Link, EndpointManager.ResendState> _receiveBuffers;
        private DisassociateInfo _stopReason = DisassociateInfo.Unknown;

        private IActorRef _reader;
        private readonly AtomicCounter _readerId = new(0);
        private readonly IInboundMessageDispatcher _msgDispatcher;

        private Ack _lastAck = null;
        private Deadline _ackDeadline;
        private AkkaProtocolHandle _handle;

        private ICancelable _ackIdleTimerCancelable;

        // Use an internal buffer instead of Stash for efficiency
        // stash/unstashAll is slow when many messages are stashed
        // IMPORTANT: sender is not stored, so .Sender and forward must not be used in EndpointWriter
        private readonly LinkedList<object> _buffer = new();

        //buffer for IPriorityMessages - ensures that heartbeats get delivered before user-defined messages
        private readonly LinkedList<EndpointManager.Send> _prioBuffer = new();
        private long _largeBufferLogTimestamp = MonotonicClock.GetNanos();

        private readonly IRemoteMetrics _remoteMetrics;

        #region ActorBase methods
        
        protected override SupervisorStrategy SupervisorStrategy()
        {
            return new OneForOneStrategy(ex =>
            {
                PublishAndThrow(ex, LogLevel.ErrorLevel, false);
                return Directive.Escalate;
            });
        }
        
        protected override void PostRestart(Exception reason)
        {
            throw new IllegalActorStateException("EndpointWriter must not be restarted");
        }
        
        protected override void PreStart()
        {
            if (_handle == null)
            {
                var self = Self;
                AssociateAsync().PipeTo(self);
            }
            else
            {
                _reader = StartReadEndpoint(_handle);
            }

            var ackIdleInterval = new TimeSpan(Settings.SysMsgAckTimeout.Ticks / 2);
            _ackIdleTimerCancelable = Context.System.Scheduler.ScheduleTellRepeatedlyCancelable(ackIdleInterval, ackIdleInterval, Self, AckIdleCheckTimer.Instance, Self);
        }

        private async Task<object> AssociateAsync()
        {
            try
            {
                return new Handle(await Transport.Associate(RemoteAddress, _refuseUid).ConfigureAwait(false));
            }
            catch (Exception e)
            {
                return new Status.Failure(e.InnerException ?? e);
            }
        }
        
        protected override void PostStop()
        {
            _ackIdleTimerCancelable.CancelIfNotNull();

            foreach (var msg in _prioBuffer)
            {
                _system.DeadLetters.Tell(msg);
            }
            _prioBuffer.Clear();

            foreach (var msg in _buffer)
            {
                _system.DeadLetters.Tell(msg);
            }
            _buffer.Clear();

            _handle?.Disassociate(_stopReason);
            EventPublisher.NotifyListeners(new DisassociatedEvent(LocalAddress, RemoteAddress, Inbound));
        }

        #endregion

        #region Receives

        private void Initializing()
        {
            Receive<EndpointManager.Send>(send => EnqueueInBuffer(send));
            Receive<Status.Failure>(failure =>
            {
                if (failure.Cause is InvalidAssociationException)
                {
                    if (failure.Cause.InnerException == null)
                    {
                        PublishAndThrow(new InvalidAssociation(failure.Cause.Message, LocalAddress, RemoteAddress), LogLevel.WarningLevel);
                    }
                }

                PublishAndThrow(new InvalidAssociation($"Association failed with {RemoteAddress}", LocalAddress, RemoteAddress, failure.Cause), LogLevel.WarningLevel);
            });
            
            Receive<Handle>(handle =>
            {
                // Assert handle == None?
                Context.Parent.Tell(
                    new ReliableDeliverySupervisor.GotUid(handle.ProtocolHandle.HandshakeInfo.Uid, RemoteAddress));
                _handle = handle.ProtocolHandle;
                _reader = StartReadEndpoint(_handle);
                EventPublisher.NotifyListeners(new AssociatedEvent(LocalAddress, RemoteAddress, Inbound));
                BecomeWritingOrSendBufferedMessages();
            });
        }

        private void Buffering()
        {
            Receive<EndpointManager.Send>(send => EnqueueInBuffer(send));
            Receive<BackoffTimer>(_ => SendBufferedMessages());
            Receive<FlushAndStop>(stop =>
            {
                _buffer.AddLast(stop); //Flushing is postponed after the pending writes

                Context.System.Scheduler.ScheduleTellOnce(Settings.FlushWait, Self, FlushAndStopTimeout.Instance, Self);
            });
            Receive<FlushAndStopTimeout>(_ =>
            {
                // enough, ready to flush
                DoFlushAndStop();
            });
        }

        private void Writing()
        {
            Receive<EndpointManager.Send>(s =>
            {
                if (!WriteSend(s))
                {
                    if (s.Seq == null) EnqueueInBuffer(s);
                    ScheduleBackoffTimer();
                    Become(Buffering);
                }
            });
            Receive<FlushAndStop>(_ => DoFlushAndStop());
            Receive<AckIdleCheckTimer>(_ =>
            {
                if (_ackDeadline.IsOverdue)
                {
                    TrySendPureAck();
                }
            });
        }

        private void Handoff()
        {
            Receive<Terminated>(_ =>
            {
                _reader = StartReadEndpoint(_handle);
                BecomeWritingOrSendBufferedMessages();
            });
            Receive<EndpointManager.Send>(send => EnqueueInBuffer(send));

            // Ignore outgoing acks during take over, since we might have
            // replaced the handle with a connection to a new, restarted, system
            // and the ack might be targeted to the old incarnation.
            // Relates to https://github.com/akka/akka/pull/20093
            Receive<OutboundAck>(_ => { });
        }

        /// <summary>
        /// Handles endpoint-writer messages not consumed by the current writing behavior.
        /// </summary>
        /// <param name="message">The message not handled by the active receive behavior.</param>
        protected override void Unhandled(object message)
        {
            switch (message)
            {
                case Terminated t:
                {
                    if (_reader == null || t.ActorRef.Equals(_reader))
                    {
                        PublishAndThrow(new EndpointDisassociatedException("Disassociated"), LogLevel.DebugLevel);
                    }

                    break;
                }
                case StopReading stop when _reader != null:
                    _reader.Tell(stop, stop.ReplyTo);
                    break;
                case StopReading stop:
                    // initializing, buffer and take care of it later when buffer is sent
                    EnqueueInBuffer(stop);
                    break;
                case TakeOver takeover:
                    // Shutdown old reader
                    _handle.Disassociate("the association was replaced by a new one", _log);
                    _handle = takeover.ProtocolHandle;
                    takeover.ReplyTo.Tell(new TookOver(Self, _handle));
                    Become(Handoff);
                    break;
                case FlushAndStop _:
                    _stopReason = DisassociateInfo.Shutdown;
                    Context.Stop(Self);
                    break;
                case OutboundAck ack:
                {
                    _lastAck = ack.Ack;
                    if (_ackDeadline.IsOverdue)
                        TrySendPureAck();
                    break;
                }
                case AckIdleCheckTimer _:
                case FlushAndStopTimeout _:
                case BackoffTimer _:
                    //ignore
                    break;
                default:
                    base.Unhandled(message);
                    break;
            }
        }

        #endregion

        #region Internal methods

        private Deadline NewAckDeadline()
        {
            return Deadline.Now + Settings.SysMsgAckTimeout;
        }

        private void PublishAndThrow(Exception reason, LogLevel level, bool needToThrow = true)
        {
            switch (reason)
            {
                case EndpointDisassociatedException _:
                    PublishDisassociated();
                    break;
                case ShutDownAssociation _:
                    // don't log an error for planned shutdowns
                    break;
                default:
                    PublishError(reason, level);
                    break;
            }

            if (needToThrow)
            {
                throw reason;
            }
        }

        private IActorRef StartReadEndpoint(AkkaProtocolHandle handle)
        {
            var newReader =
                Context.ActorOf(RARP.For(Context.System)
                    .ConfigureDispatcher(
                        EndpointReader.ReaderProps(LocalAddress, RemoteAddress, Transport, Settings, _codec, _msgDispatcher,
                            Inbound, handle.HandshakeInfo.Uid, _receiveBuffers, _reliableDeliverySupervisor)
                            .WithDeploy(Deploy.Local)),
                    $"endpointReader-{AddressUrlEncoder.Encode(RemoteAddress)}-{_readerId.Next()}");
            Context.Watch(newReader);
            handle.ReadHandlerSource.SetResult(new ActorHandleEventListener(newReader));
            return newReader;
        }

        /// <summary>
        /// Serializes the outbound message going onto the wire.
        /// </summary>
        /// <param name="msg">The C# object we intend to serialize.</param>
        /// <returns>The Akka.NET envelope containing the serialized message and addressing information.</returns>
        /// <remarks>Differs from JVM implementation due to Scala implicits.</remarks>
        private SerializedMessage SerializeMessage(object msg)
        {
            if (_handle == null)
            {
                throw new EndpointException("Internal error: No handle was present during serialization of outbound message.");
            }
            return MessageSerializer.Serialize(_system, _transportInformation, msg);
        }

        private int _writeCount = 0;
        private int _maxWriteCount = MaxWriteCount;
        private long _adaptiveBackoffNanos = 1000000L; // 1 ms
        private bool _fullBackoff = false;

        // FIXME remove these counters when tuning/testing is completed
        private int _fullBackoffCount = 1;
        private int _smallBackoffCount = 0;
        private int _noBackoffCount = 0;

        private void AdjustAdaptiveBackup()
        {
            _maxWriteCount = Math.Max(_writeCount, _maxWriteCount);
            if (_writeCount <= SendBufferBatchSize)
            {
                _fullBackoff = true;
                _adaptiveBackoffNanos = Math.Min(Convert.ToInt64(_adaptiveBackoffNanos * 1.2), MaxAdaptiveBackoffNanos);
            }
            else if (_writeCount >= _maxWriteCount * 0.6)
            {
                _adaptiveBackoffNanos = Math.Max(Convert.ToInt64(_adaptiveBackoffNanos * 0.9), MinAdaptiveBackoffNanos);
            }
            else if (_writeCount <= _maxWriteCount * 0.2)
            {
                _adaptiveBackoffNanos = Math.Min(Convert.ToInt64(_adaptiveBackoffNanos * 1.1), MaxAdaptiveBackoffNanos);
            }
            _writeCount = 0;
        }

        private void ScheduleBackoffTimer()
        {
            if (_fullBackoff)
            {
                _fullBackoffCount += 1;
                _fullBackoff = false;
                Context.System.Scheduler.ScheduleTellOnce(Settings.BackoffPeriod, Self, BackoffTimer.Instance, Self, null);
            }
            else
            {
                _smallBackoffCount += 1;
                var backoffDeadlineNanoTime = TimeSpan.FromTicks(_adaptiveBackoffNanos.ToTicks());

                Context.System.Scheduler.ScheduleTellOnce(backoffDeadlineNanoTime, Self, BackoffTimer.Instance, Self);
            }
        }

        private void DoFlushAndStop()
        {
            //Try to send last Ack message
            TrySendPureAck();
            _stopReason = DisassociateInfo.Shutdown;
            Context.Stop(Self);
        }

        private void TrySendPureAck()
        {
            if (_handle != null && _lastAck != null)
            {
                if (_handle.Write(_codec.ConstructPureAck(_lastAck)))
                {
                    _ackDeadline = NewAckDeadline();
                    _lastAck = null;
                }
            }
        }

        private void EnqueueInBuffer(object message)
        {
            var send = message as EndpointManager.Send;
            if (send is { Message: IPriorityMessage })
                _prioBuffer.AddLast(send);
            else if (send is { Message: ActorSelectionMessage { Message: IPriorityMessage } })
            {
                _prioBuffer.AddLast(send);
            }
            else
            {
                _buffer.AddLast(message);
            }
        }

        private void BecomeWritingOrSendBufferedMessages()
        {
            if (!_buffer.Any())
            {
                Become(Writing);
            }
            else
            {
                Become(Buffering);
                SendBufferedMessages();
            }
        }

        /// <summary>
        /// Unwraps <see cref="IWrappedMessage"/> in order to help make it easier to troubleshoot
        /// which oversized message was sent.
        /// </summary>
        /// <returns>The formatted type string.</returns>
        /// <remarks>
        /// Internal for testing purposes only.
        /// </remarks>
        internal static string LogPossiblyWrappedMessageType(object failedMsg)
        {
            if (failedMsg is IWrappedMessage wrappedMessage)
            {
                var builder = new StringBuilder();
                LogWrapped(builder, wrappedMessage);
                return builder.ToString();

                static void LogWrapped(StringBuilder builder, IWrappedMessage nextMsg)
                {
                    builder.Append($"{nextMsg.GetType()}-->");
                    if (nextMsg.Message is IWrappedMessage wrappedAgain)
                    {
                        builder.Append('(');
                        LogWrapped(builder, wrappedAgain); // recursively iterate through all layers of wrapping
                        builder.Append(')');
                    }
                    else
                    {
                        builder.Append(nextMsg.Message.GetType());
                    }
                }
            }

            return failedMsg.GetType().ToString();
        }

        private bool WriteSend(EndpointManager.Send send)
        {
            try
            {
                if (_handle == null)
                    throw new EndpointException(
                        "Internal error: Endpoint is in state Writing, but no association handle is present.");
                if (_provider.RemoteSettings.LogSend)
                {
                    _log.Debug("RemoteMessage: {0} to [{1}]<+[{2}] from [{3}]", send.Message,
                        send.Recipient, send.Recipient.Path, send.SenderOption ?? _system.DeadLetters);
                }

                ByteString pdu;
                try
                {
                    pdu = _codec.ConstructMessage(send.Recipient.LocalAddressToUse, send.Recipient,
                        SerializeMessage(send.Message), send.SenderOption, send.Seq, _lastAck);
                }
                catch (Exception e) when (e is not SerializationException)
                {
                    // resolves https://github.com/akkadotnet/akka.net/issues/7922
                    throw new SerializationException("Serializer failed with exception", e);
                }

                _remoteMetrics.LogPayloadBytes(send.Message, pdu.Length);

                if (pdu.Length > Transport.MaximumPayloadBytes)
                {
                    var reason = new OversizedPayloadException(
                        string.Format("Discarding oversized payload sent to {0}: max allowed size {1} bytes, actual size of encoded {2} was {3} bytes.",
                            send.Recipient,
                            Transport.MaximumPayloadBytes,
                            LogPossiblyWrappedMessageType(send.Message),
                            pdu.Length));
                    _log.Error(reason, "Transient association error (association remains live)");
                    return true;
                }
                else
                {
                    var ok = _handle.Write(pdu);

                    if (ok)
                    {
                        _ackDeadline = NewAckDeadline();
                        _lastAck = null;
                        return true;
                    }
                }
                return false;
            }
            catch (SerializationException ex)
            {
                _log.Error(
                  ex,
                  "Serialization failed for message [{0}]. Transient association error (association remains live)",
                  LogPossiblyWrappedMessageType(send.Message));
                return true;
            }
            catch (EndpointException ex)
            {
                PublishAndThrow(ex, LogLevel.ErrorLevel);
            }
            catch (Exception ex)
            {
                PublishAndThrow(new EndpointException($"Failed to write message [{send.Message}] to the transport", ex),
                    LogLevel.ErrorLevel);
            }

            return false;
        }

        private void SendBufferedMessages()
        {
            var size = _buffer.Count;

            var ok = WritePrioLoop() && WriteLoop(SendBufferBatchSize);
            if (!_buffer.Any() && !_prioBuffer.Any())
            {
                // FIXME remove this when testing/tuning is completed
                if (_log.IsDebugEnabled)
                {
                    _log.Debug("Drained buffer with maxWriteCount: {0}, fullBackoffCount: {1}," +
                               "smallBackoffCount: {2}, noBackoffCount: {3}," +
                               "adaptiveBackoff: {4}", _maxWriteCount, _fullBackoffCount, _smallBackoffCount, _noBackoffCount, _adaptiveBackoffNanos / 1000);
                }
                _fullBackoffCount = 1;
                _smallBackoffCount = 0;
                _noBackoffCount = 0;
                _writeCount = 0;
                _maxWriteCount = MaxWriteCount;
                Become(Writing);
            }
            else if (ok)
            {
                _noBackoffCount += 1;
                Self.Tell(BackoffTimer.Instance);
            }
            else
            {
                if (size > Settings.LogBufferSizeExceeding)
                {
                    var now = MonotonicClock.GetNanos();
                    if (now - _largeBufferLogTimestamp >= LogBufferSizeInterval)
                    {
                        _log.Warning("[{0}] buffered messages in EndpointWriter for [{1}]. You should probably implement flow control to avoid flooding the remote connection.", size, RemoteAddress);
                        _largeBufferLogTimestamp = now;
                    }
                }
            }

            AdjustAdaptiveBackup();
            ScheduleBackoffTimer();
            return;

            bool SendDelegate(object msg)
            {
                switch (msg)
                {
                    case EndpointManager.Send s:
                        return WriteSend(s);
                    case FlushAndStop f:
                        DoFlushAndStop();
                        return false;
                    case StopReading stop:
                        _reader?.Tell(stop, stop.ReplyTo);
                        return true;
                    default:
                        return true;
                }
            }

            bool WriteLoop(int count)
            {
                while (true)
                {
                    if (count <= 0 || !_buffer.Any()) return true;
                    if (!SendDelegate(_buffer.First!.Value)) return false;
                    _buffer.RemoveFirst();
                    _writeCount += 1;
                    count -= 1;
                }
            }

            bool WritePrioLoop()
            {
                while (true)
                {
                    if (!_prioBuffer.Any()) return true;
                    if (WriteSend(_prioBuffer.First!.Value))
                    {
                        _prioBuffer.RemoveFirst();
                        continue;
                    }

                    return false;
                }
            }
        }

        #endregion

        #region Static methods and Internal messages

        // These settings are not configurable because wrong configuration will break the auto-tuning
        private const int SendBufferBatchSize = 5;
        private const long MinAdaptiveBackoffNanos = 300000L; // 0.3 ms
        private const long MaxAdaptiveBackoffNanos = 2000000L; // 2 ms
        private const long LogBufferSizeInterval = 5000000000L; // 5 s, in nanoseconds
        private const int MaxWriteCount = 50;
        
        public static Props EndpointWriterProps(AkkaProtocolHandle handleOrActive, Address localAddress,
                    Address remoteAddress, long? refuseUid, AkkaProtocolTransport transport, RemoteSettings settings,
                    AkkaPduCodec codec, ConcurrentDictionary<EndpointManager.Link, EndpointManager.ResendState> receiveBuffers, IActorRef reliableDeliverySupervisor = null)
        {
            return Props.Create(
                () =>
                    new EndpointWriter(handleOrActive, localAddress, remoteAddress, refuseUid, transport, settings,
                        codec, receiveBuffers, reliableDeliverySupervisor));
        }

        /// <summary>
        /// This message signals that the current association maintained by the local <see cref="EndpointWriter"/> and
        /// <see cref="EndpointReader"/> is to be overridden by a new inbound association. This is needed to avoid parallel inbound
        /// associations from the same remote endpoint: when a parallel inbound association is detected, the old one is removed and the new
        /// one is used instead.
        /// </summary>
        public sealed class TakeOver : INoSerializationVerificationNeeded
        {
            /// <summary>
            /// Create a new TakeOver command
            /// </summary>
            /// <param name="protocolHandle">The handle of the new association</param>
            /// <param name="replyTo">The local actor to reply to once the takeover is complete</param>
            public TakeOver(AkkaProtocolHandle protocolHandle, IActorRef replyTo)
            {
                ProtocolHandle = protocolHandle;
                ReplyTo = replyTo;
            }
            
            public AkkaProtocolHandle ProtocolHandle { get; }
            
            public IActorRef ReplyTo { get; }
        }
        
        public sealed class TookOver : INoSerializationVerificationNeeded
        {
            public TookOver(IActorRef writer, AkkaProtocolHandle protocolHandle)
            {
                ProtocolHandle = protocolHandle;
                Writer = writer;
            }
            
            public IActorRef Writer { get; private set; }
            
            public AkkaProtocolHandle ProtocolHandle { get; private set; }
        }
        
        public sealed class BackoffTimer : INoSerializationVerificationNeeded
        {
            private BackoffTimer() { }
            public static BackoffTimer Instance { get; } = new();
        }
        
        public sealed class FlushAndStop : INoSerializationVerificationNeeded
        {
            private FlushAndStop() { }
            public static FlushAndStop Instance { get; } = new();
        }
        
        public sealed class AckIdleCheckTimer : INoSerializationVerificationNeeded
        {
            private AckIdleCheckTimer() { }
            public static AckIdleCheckTimer Instance { get; } = new();
        }

        private sealed class FlushAndStopTimeout : INoSerializationVerificationNeeded
        {
            private FlushAndStopTimeout() { }
            public static FlushAndStopTimeout Instance { get; } = new();
        }
        
        public sealed class Handle : INoSerializationVerificationNeeded
        {
            public Handle(AkkaProtocolHandle protocolHandle)
            {
                ProtocolHandle = protocolHandle;
            }
            
            public AkkaProtocolHandle ProtocolHandle { get; }
        }
        
        public sealed class StopReading : INoSerializationVerificationNeeded
        {
            public StopReading(IActorRef writer, IActorRef replyTo)
            {
                Writer = writer;
                ReplyTo = replyTo;
            }
            
            public IActorRef Writer { get; private set; }
            
            public IActorRef ReplyTo { get; private set; }
        }
        
        public sealed class StoppedReading : INoSerializationVerificationNeeded
        {
            public StoppedReading(IActorRef writer)
            {
                Writer = writer;
            }
            
            public IActorRef Writer { get; private set; }
        }
        
        public sealed class OutboundAck : INoSerializationVerificationNeeded
        {
            public OutboundAck(Ack ack)
            {
                Ack = ack;
            }
            
            public Ack Ack { get; private set; }
        }

        private const string AckIdleTimerName = "AckIdleTimer";

        #endregion
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class EndpointReader : EndpointActor
    {
        public EndpointReader(
                    Address localAddress,
                    Address remoteAddress,
                    AkkaProtocolTransport transport,
                    RemoteSettings settings,
                    AkkaPduCodec codec,
                    IInboundMessageDispatcher msgDispatch,
                    bool inbound,
                    long uid,
                    ConcurrentDictionary<EndpointManager.Link, EndpointManager.ResendState> receiveBuffers,
                    IActorRef reliableDeliverySupervisor = null) :
                    base(localAddress, remoteAddress, transport, settings)
        {
            _receiveBuffers = receiveBuffers;
            _msgDispatch = msgDispatch;
            Inbound = inbound;
            _uid = uid;
            _reliableDeliverySupervisor = reliableDeliverySupervisor;
            _codec = codec;
            _provider = RARP.For(Context.System).Provider;
            Reading();
        }

        private readonly ILoggingAdapter _log = Context.GetLogger();
        private readonly AkkaPduCodec _codec;
        private readonly IActorRef _reliableDeliverySupervisor;
        private readonly ConcurrentDictionary<EndpointManager.Link, EndpointManager.ResendState> _receiveBuffers;
        private readonly long _uid;
        private readonly IInboundMessageDispatcher _msgDispatch;

        private readonly IRemoteActorRefProvider _provider;
        private AckedReceiveBuffer<Message> _ackedReceiveBuffer = new();

        #region ActorBase overrides
        
        protected override void PreStart()
        {
            if (_receiveBuffers.TryGetValue(new EndpointManager.Link(LocalAddress, RemoteAddress), out var resendState))
            {
                if(resendState.Uid == _uid)
                {
                    _ackedReceiveBuffer = resendState.Buffer;
                    DeliverAndAck();
                }
            }
        }
        
        protected override void PostStop()
        {
            SaveState();
        }

        private void Reading()
        {
           
            Receive<InboundPayload>(inbound =>
            {
                var payload = inbound.Payload;
                if (payload.Length > Transport.MaximumPayloadBytes)
                {
                    var reason = new OversizedPayloadException(
                        $"Discarding oversized payload received: max allowed size {Transport.MaximumPayloadBytes} bytes, actual size {payload.Length} bytes.");
                    _log.Error(reason, "Transient error while reading from association (association remains live)");
                }
                else
                {
                    var ackAndMessage = TryDecodeMessageAndAck(payload);
                    if (ackAndMessage.AckOption != null && _reliableDeliverySupervisor != null)
                        _reliableDeliverySupervisor.Tell(ackAndMessage.AckOption);
                    if (ackAndMessage.MessageOption != null)
                    {
                        if (ackAndMessage.MessageOption.ReliableDeliveryEnabled)
                        {
                            _ackedReceiveBuffer = _ackedReceiveBuffer.Receive(ackAndMessage.MessageOption);
                            DeliverAndAck();
                        }
                        else
                        {
                            try
                            {
                                _msgDispatch.Dispatch(ackAndMessage.MessageOption.Recipient,
                                    ackAndMessage.MessageOption.RecipientAddress,
                                    ackAndMessage.MessageOption.SerializedMessage,
                                    ackAndMessage.MessageOption.SenderOptional);
                            }
                            catch (Exception e)
                            {
                                LogTransientSerializationError(ackAndMessage.MessageOption, e);
                            }
                        }
                    }
                }
            });
            Receive<Disassociated>(disassociated => HandleDisassociated(disassociated.Info));
            Receive<EndpointWriter.StopReading>(stop =>
            {
                SaveState();
                Become(NotReading);
                stop.ReplyTo.Tell(new EndpointWriter.StoppedReading(stop.Writer));
            });
        }

        private void LogTransientSerializationError(Message msg, Exception error)
        {
            var sm = msg.SerializedMessage;
            _log.Warning(error,
              "Deserialization failed for message with serializer id [{0}] and manifest [{1}]. " +
                "Transient association error (association remains live). {2}. {3}",
              sm.SerializerId,
              sm.MessageManifest.IsEmpty ? "" : sm.MessageManifest.ToStringUtf8(),
              error.Message,
              Context.System.Serialization.GetMissingSerializerHint(sm.SerializerId));
        }

        private void NotReading()
        {
            Receive<Disassociated>(disassociated => HandleDisassociated(disassociated.Info));
            Receive<EndpointWriter.StopReading>(stop => stop.ReplyTo.Tell(new EndpointWriter.StoppedReading(stop.Writer)));
            Receive<InboundPayload>(payload =>
            {
                var ackAndMessage = TryDecodeMessageAndAck(payload.Payload);
                if (ackAndMessage.AckOption != null && _reliableDeliverySupervisor != null)
                    _reliableDeliverySupervisor.Tell(ackAndMessage.AckOption);
            });
            ReceiveAny(_ => { }); // ignore
        }

        #endregion



        #region Lifecycle event handlers

        private void SaveState()
        {
            var k = new EndpointManager.Link(LocalAddress, RemoteAddress);
            UpdateSavedState(k, _receiveBuffers.GetValueOrDefault(k));
            return;

            void UpdateSavedState(EndpointManager.Link key, EndpointManager.ResendState expectedState)
            {
                while (true)
                {
                    if (expectedState == null)
                    {
                        if (!_receiveBuffers.TryAdd(key, new EndpointManager.ResendState(_uid, _ackedReceiveBuffer)))
                        {
                            _receiveBuffers.TryGetValue(key, out var prevValue);
                            expectedState = prevValue;
                            continue;
                        }
                    }
                    else if (!_receiveBuffers.TryUpdate(key, Merge(new EndpointManager.ResendState(_uid, _ackedReceiveBuffer), expectedState), expectedState))
                    {
                        _receiveBuffers.TryGetValue(key, out var prevValue);
                        expectedState = prevValue;
                        continue;
                    }

                    break;
                }
            }

            EndpointManager.ResendState Merge(EndpointManager.ResendState current,
                EndpointManager.ResendState oldState)
            {
                if (current.Uid == oldState.Uid) return new EndpointManager.ResendState(_uid, oldState.Buffer.MergeFrom(current.Buffer));
                return current;
            }
        }

        private void HandleDisassociated(DisassociateInfo info)
        {
            switch (info)
            {
                case DisassociateInfo.Quarantined:
                    throw new InvalidAssociation("The remote system has quarantined this system. No further associations " +
                                                   "to the remote system are possible until this system is restarted.", LocalAddress, RemoteAddress, disassociateInfo: DisassociateInfo.Quarantined, remoteUid: _uid);
                case DisassociateInfo.Shutdown:
                    throw new ShutDownAssociation($"The remote system terminated the association because it is shutting down. Shut down address: {RemoteAddress}", LocalAddress, RemoteAddress);
                case DisassociateInfo.Unknown:
                default:
                    Context.Stop(Self);
                    break;
            }
        }

        private void DeliverAndAck()
        {
            var deliverable = _ackedReceiveBuffer.ExtractDeliverable();
            _ackedReceiveBuffer = deliverable.Buffer;

            // Notify writer that some messages can be acked
            Context.Parent.Tell(new EndpointWriter.OutboundAck(deliverable.Ack));
            deliverable.Deliverables.ForEach(msg => _msgDispatch.Dispatch(msg.Recipient, msg.RecipientAddress, msg.SerializedMessage, msg.SenderOptional));
        }

        private AckAndMessage TryDecodeMessageAndAck(ByteString pdu)
        {
            try
            {
                // Use the hand-rolled low-allocation tag-dispatch decoder (DecodeMessageFast), which produces
                // byte-identical results to DecodeMessage (asserted by AkkaPduCodecFastDecodeDifferentialSpec)
                // with ~39% less CPU / ~60% less allocation. DecodeMessage is retained as the differential oracle.
                return _codec.DecodeMessageFast(new ReadOnlySequence<byte>(pdu.Memory), _provider, LocalAddress);
            }
            catch (Exception ex)
            {
                throw new EndpointException("Error while decoding incoming Akka PDU", ex);
            }
        }

        #endregion

        #region Static members
        
        public static Props ReaderProps(
                    Address localAddress,
                    Address remoteAddress,
                    AkkaProtocolTransport transport,
                    RemoteSettings settings,
                    AkkaPduCodec codec,
                    IInboundMessageDispatcher dispatcher,
                    bool inbound,
                    long uid,
                    ConcurrentDictionary<EndpointManager.Link, EndpointManager.ResendState> receiveBuffers,
                    IActorRef reliableDeliverySupervisor = null)
        {
            return
                Props.Create(
                    () =>
                        new EndpointReader(localAddress, remoteAddress, transport, settings, codec, dispatcher, inbound,
                            uid, receiveBuffers, reliableDeliverySupervisor))
                            .WithDispatcher(settings.Dispatcher);
        }

        #endregion
    }
}

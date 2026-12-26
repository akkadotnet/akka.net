//-----------------------------------------------------------------------
// <copyright file="ClusterClient.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Akka.Actor;
using Akka.Event;
using Akka.Remote;
using Akka.Serialization.V2;
using Akka.Util.Internal;

namespace Akka.Cluster.Tools.Client;

/// <summary>
/// Marker interface for all ClusterClient message types
/// </summary>
public interface IClusterClientProtocolMessage
{
}
        
/// <summary>
/// This actor is intended to be used on an external node that is not member
/// of the cluster. It acts like a gateway for sending messages to actors
/// somewhere in the cluster. From the initial contact points it will establish
/// a connection to a <see cref="ClusterReceptionist"/> somewhere in the cluster. It will
/// monitor the connection to the receptionist and establish a new connection if
/// the link goes down. When looking for a new receptionist it uses fresh contact
/// points retrieved from previous establishment, or periodically refreshed
/// contacts, i.e. not necessarily the initial contact points.
/// </summary>
public sealed class ClusterClient : ActorBase, IWithTimers
{
    #region Messages

    /// <summary>
    /// Requests delivery through the receptionist to recipients registered under a matching path.
    /// The receptionist applies its configured routing logic to the matching entries. Local affinity
    /// can prefer an entry in the receptionist's actor system when one is available.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = "AA")]
    public sealed class Send: IClusterClientProtocolMessage, IEquatable<Send>
    {
        /// <summary>
        /// Actor path used to find a matching recipient in the cluster.
        /// </summary>
        [AkkaField(1)]
        public string Path { get; }
        /// <summary>
        /// Message forwarded to the selected recipient.
        /// </summary>
        [AkkaField(2)]
        public object Message { get; }
        /// <summary>
        /// Whether to prefer a matching recipient in the receptionist's local actor system.
        /// </summary>
        [AkkaField(3)]
        public bool LocalAffinity { get; }

        /// <summary>
        /// Creates a request to send a message to recipients registered under a matching cluster path.
        /// </summary>
        /// <param name="path">Actor path used by the receptionist to find matching registrations.</param>
        /// <param name="message">Message to deliver.</param>
        /// <param name="localAffinity">If <see langword="true"/>, prefer a matching recipient in the receptionist's local actor system.</param>
        public Send(string path, object message, bool localAffinity = false)
        {
            Path = path;
            Message = message;
            LocalAffinity = localAffinity;
        }

        public bool Equals(Send other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return Path == other.Path && Equals(Message, other.Message) && LocalAffinity == other.LocalAffinity;
        }

        public override bool Equals(object obj)
        {
            return ReferenceEquals(this, obj) || obj is Send other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                var hashCode = (Path != null ? Path.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Message != null ? Message.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ LocalAffinity.GetHashCode();
                return hashCode;
            }
        }
    }

    /// <summary>
    /// The message will be delivered to all recipients with a matching path.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = "AB")]
    public sealed class SendToAll: IClusterClientProtocolMessage, IEquatable<SendToAll>
    {
        /// <summary>
        /// Actor path used to find matching recipients in the cluster.
        /// </summary>
        [AkkaField(1)]
        public string Path { get; }
        /// <summary>
        /// Message forwarded to all matching recipients.
        /// </summary>
        [AkkaField(2)]
        public object Message { get; }

        /// <summary>
        /// Creates a request to send a message to every matching cluster recipient.
        /// </summary>
        /// <param name="path">Actor path used to find matching recipients.</param>
        /// <param name="message">Message to deliver.</param>
        public SendToAll(string path, object message)
        {
            Path = path;
            Message = message;
        }

        public bool Equals(SendToAll other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return Path == other.Path && Equals(Message, other.Message);
        }

        public override bool Equals(object obj)
        {
            return ReferenceEquals(this, obj) || obj is SendToAll other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return ((Path != null ? Path.GetHashCode() : 0) * 397) ^ (Message != null ? Message.GetHashCode() : 0);
            }
        }
    }

    /// <summary>
    /// The message will be delivered to all recipients Actors that have been registered as subscribers to
    /// to the named topic.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = "AC")]
    public sealed class Publish: IClusterClientProtocolMessage, IEquatable<Publish>
    {
        /// <summary>
        /// Topic to which the message is published.
        /// </summary>
        [AkkaField(1)]
        public string Topic { get; }
        /// <summary>
        /// Message published to subscribers of the topic.
        /// </summary>
        [AkkaField(2)]
        public object Message { get; }

        /// <summary>
        /// Creates a request to publish a message to a cluster topic.
        /// </summary>
        /// <param name="topic">Topic to publish to.</param>
        /// <param name="message">Message to publish.</param>
        public Publish(string topic, object message)
        {
            Topic = topic;
            Message = message;
        }

        public bool Equals(Publish other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return Topic == other.Topic && Equals(Message, other.Message);
        }

        public override bool Equals(object obj)
        {
            return ReferenceEquals(this, obj) || obj is Publish other && Equals(other);
        }

        public override int GetHashCode()
        {
            unchecked
            {
                return ((Topic != null ? Topic.GetHashCode() : 0) * 397) ^ (Message != null ? Message.GetHashCode() : 0);
            }
        }
    }

    /// <summary>
    /// Internal tick used to refresh the contact points from cluster receptionists.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = "AD", AllowEmpty = true)]
    internal sealed class RefreshContactsTick: IClusterClientProtocolMessage, IEquatable<RefreshContactsTick>
    {
        /// <summary>
        /// Singleton refresh-contact tick message.
        /// </summary>
        public static RefreshContactsTick Instance { get; } = new();
        private RefreshContactsTick() { }
            
        public bool Equals(RefreshContactsTick other) => other != null;

        public override bool Equals(object obj)
        {
            return ReferenceEquals(this, obj) || obj is RefreshContactsTick;
        }

        public override int GetHashCode() => 0;
    }

    /// <summary>
    /// Internal tick used to check whether the selected receptionist is still responsive.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = "AE", AllowEmpty = true)]
    internal sealed class HeartbeatTick: IClusterClientProtocolMessage, IEquatable<HeartbeatTick>
    {
        /// <summary>
        /// Singleton heartbeat tick message.
        /// </summary>
        public static HeartbeatTick Instance { get; } = new();
        private HeartbeatTick() { }

        public bool Equals(HeartbeatTick other) => other != null;

        public override bool Equals(object obj)
        {
            return ReferenceEquals(this, obj) || obj is HeartbeatTick;
        }

        public override int GetHashCode() => 0;
    }

    /// <summary>
    /// Internal tick that stops the client when it cannot reconnect before its configured deadline.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = "AF", AllowEmpty = true)]
    internal sealed class ReconnectTimeout: IClusterClientProtocolMessage, IEquatable<ReconnectTimeout>
    {
        /// <summary>
        /// Singleton reconnect-timeout message.
        /// </summary>
        public static ReconnectTimeout Instance { get; } = new();
        private ReconnectTimeout() { }

        public bool Equals(ReconnectTimeout other) => other != null;

        public override bool Equals(object obj)
        {
            return ReferenceEquals(this, obj) || obj is ReconnectTimeout;
        }

        public override int GetHashCode() => 0;
    }

    #endregion

    /// <summary>
    /// Factory method for <see cref="ClusterClient"/> <see cref="Actor.Props"/>.
    /// </summary>
    /// <param name="settings">Settings that configure receptionist contact points, buffering, and reconnect behavior.</param>
    /// <exception cref="ArgumentNullException">
    /// This exception is thrown when the specified <paramref name="settings"/> is undefined.
    /// </exception>
    /// <returns>Props that create a local cluster client, using contact-point discovery when enabled.</returns>
    public static Props Props(ClusterClientSettings settings)
    {
        if (settings == null)
            throw new ArgumentNullException(nameof(settings));

        return settings.UseInitialContactDiscovery 
            ? Actor.Props.Create(() => new ClusterClientDiscovery(settings)).WithDeploy(Deploy.Local)
            : Actor.Props.Create(() => new ClusterClient(settings)).WithDeploy(Deploy.Local);
    }

    private ILoggingAdapter _log = Context.GetLogger();
    private readonly ClusterClientSettings _settings;
    private readonly DeadlineFailureDetector _failureDetector;
    private ImmutableHashSet<ActorPath> _contactPaths;
    private readonly ActorSelection[] _initialContactsSelections;
    private ActorSelection[] _contacts;
    private ImmutableHashSet<ActorPath> _contactPathsPublished;
    private ImmutableList<IActorRef> _subscribers;
    private readonly Queue<(object, IActorRef)> _buffer;

    // All three timers below are keyed. A key means StartSingleTimer/StartPeriodicTimer REPLACES
    // any live timer under that key, so at most one of each can exist no matter where it is armed.
    // The scheduler also cancels every timer when the actor stops or restarts, so there is no
    // PostStop cleanup to forget.
    private const string ReconnectTimerKey = "reconnect-timeout";
    private const string HeartbeatTimerKey = "heartbeat";
    private const string RefreshContactsTimerKey = "refresh-contacts";

    /// <summary>
    /// Injected by the actor cell after construction. Timers are armed in <see cref="PreStart"/>,
    /// not in the constructor, because this is still null while the constructor runs.
    /// </summary>
    public ITimerScheduler Timers { get; set; }

    /// <summary>
    /// Initializes a new instance of the <see cref="ClusterClient" /> class.
    /// </summary>
    /// <param name="settings">The settings used to configure the client.</param>
    /// <exception cref="ArgumentException">
    /// This exception is thrown when the settings contains no initial contacts.
    /// </exception>
    public ClusterClient(ClusterClientSettings settings)
    {
        if (settings.InitialContacts.Count == 0)
        {
            throw new ArgumentException("Initial contacts for cluster client cannot be empty");
        }

        _settings = settings;

        if (_settings.UseLegacySerialization)
        {
            Context.System.Serialization.UseObjectSerializer(typeof(IClusterClientProtocolMessage));
        }
            
        _failureDetector = new DeadlineFailureDetector(_settings.AcceptableHeartbeatPause, _settings.HeartbeatInterval);

        _contactPaths = settings.InitialContacts.ToImmutableHashSet();
        _initialContactsSelections = _contactPaths.Select(Context.ActorSelection).ToArray();
        _contacts = _initialContactsSelections;

        SendGetContacts();

        _contactPathsPublished = _contactPaths;
        _subscribers = ImmutableList<IActorRef>.Empty;

        _buffer = new Queue<(object, IActorRef)>();
    }

    /// <summary>
    /// Arms the timers and enters the initial establishing phase. This runs after the constructor,
    /// which is the earliest point where <see cref="Timers"/> is available.
    /// </summary>
    protected override void PreStart()
    {
        base.PreStart();

        Timers.StartPeriodicTimer(
            HeartbeatTimerKey,
            HeartbeatTick.Instance,
            _settings.HeartbeatInterval,
            _settings.HeartbeatInterval);

        // Construction is the entry into the first establishing phase, so the reconnect deadline
        // starts here.
        ScheduleReconnectTimeout();
        ScheduleRefreshContactsTick(_settings.EstablishingGetContactsInterval);
        Self.Tell(RefreshContactsTick.Instance);
    }

    /// <summary>
    /// Starts the deadline that stops this client if it cannot reach a receptionist in time.
    /// </summary>
    private void ScheduleReconnectTimeout()
    {
        // The deadline measures time spent in the CURRENT establishing phase, so it must be armed
        // once per entry into that phase - never per message. Arming it per message was the bug in
        // issue #8508: each message left another one-shot timer behind, only the last was ever
        // cancelled, and a leftover firing after the client had gone back to establishing stopped a
        // healthy client mid-reconnect.
        //
        // Two properties of a keyed timer make this safe. Starting the timer replaces any live one
        // under the same key, so re-entering establishing cannot accumulate deadlines. And the
        // scheduler discards messages from a cancelled or replaced timer even when they are already
        // sitting in the mailbox - which a plain ICancelable cannot do, because Cancel() cannot
        // recall a message that has already been queued.
        //
        // reconnect-timeout defaults to off, in which case no timer is armed at all.
        if (_settings.ReconnectTimeout.HasValue)
        {
            Timers.StartSingleTimer(ReconnectTimerKey, ReconnectTimeout.Instance, _settings.ReconnectTimeout.Value);
        }
    }

    private void ScheduleRefreshContactsTick(TimeSpan interval)
    {
        // Keyed, so this replaces the timer running at the previous interval. A tick left over from
        // the old cadence is discarded rather than delivered against the new one.
        Timers.StartPeriodicTimer(RefreshContactsTimerKey, RefreshContactsTick.Instance, interval, interval);
    }

    /// <summary>
    /// Handles messages while the client is establishing a receptionist connection.
    /// </summary>
    /// <param name="message">Message delivered to the client actor.</param>
    /// <returns><see langword="true"/> when the message is handled; otherwise <see langword="false"/>.</returns>
    protected override bool Receive(object message)
    {
        return Establishing(message);
    }

    private bool Establishing(object message)
    {
        // No timer work here. The reconnect deadline belongs to the phase, not to each message -
        // see ScheduleReconnectTimeout. It is armed on entry (PreStart and Reestablish) and
        // cancelled on the transition to Active.
        switch (message)
        {
            case ClusterReceptionist.Contacts contacts:
            {
                if (contacts.ContactPoints.Count > 0)
                {
                    _contactPaths = contacts.ContactPoints.Select(ActorPath.Parse).ToImmutableHashSet();
                    _contacts = _contactPaths.Select(Context.ActorSelection).ToArray();
                    _contacts.ForEach(c => c.Tell(new Identify(null)));
                }

                PublishContactPoints();
                return true;
            }
                
            case ActorIdentity actorIdentify:
            {
                var receptionist = actorIdentify.Subject;

                if (receptionist != null)
                {
                    _log.Info("Connected to [{0}]", receptionist.Path);
                    ScheduleRefreshContactsTick(_settings.RefreshContactsInterval);
                    SendBuffered(receptionist);
                    Context.Become(Active(receptionist));
                    // Leaving the establishing phase, so the deadline no longer applies.
                    Timers.Cancel(ReconnectTimerKey);
                    _failureDetector.HeartBeat();
                    Self.Tell(HeartbeatTick.Instance); // will register us as active client of the selected receptionist
                }
                else
                {
                    // ok, use another instead
                }

                return true;
            }
                
            case HeartbeatTick:
                _failureDetector.HeartBeat();
                return true;
                
            case RefreshContactsTick:
                SendGetContacts();
                return true;
                
            case Send send:
                Buffer(new PublishSubscribe.Send(send.Path, send.Message, send.LocalAffinity));
                return true;
                
            case SendToAll sendToAll:
                Buffer(new PublishSubscribe.SendToAll(sendToAll.Path, sendToAll.Message));
                return true;
                
            case Publish publish:
                Buffer(new PublishSubscribe.Publish(publish.Topic, publish.Message));
                return true;
                
            case ReconnectTimeout:
                _log.Warning("Receptionist reconnect not successful within {0} stopping cluster client", _settings.ReconnectTimeout);
                Context.Stop(Self);
                return true;
                
            case ClusterReceptionist.ReceptionistShutdown:
                // ok, haven't chosen a receptionist yet
                return true;
                
            default:
                return ContactPointMessages(message);
        }
    }

    private Receive Active(IActorRef receptionist)
    {
        return message =>
        {
            switch (message)
            {
                case Send send:
                    receptionist.Forward(new PublishSubscribe.Send(send.Path, send.Message, send.LocalAffinity));
                    return true;
                    
                case SendToAll sendToAll:
                    receptionist.Forward(new PublishSubscribe.SendToAll(sendToAll.Path, sendToAll.Message));
                    return true;
                    
                case Publish publish:
                    receptionist.Forward(new PublishSubscribe.Publish(publish.Topic, publish.Message));
                    return true;
                    
                case HeartbeatTick when !_failureDetector.IsAvailable:
                    _log.Info("Lost contact with [{0}], reestablishing connection", receptionist);
                    Reestablish();
                    return true;
                    
                case HeartbeatTick:
                    receptionist.Tell(ClusterReceptionist.Heartbeat.Instance);
                    return true;
                    
                case ClusterReceptionist.HeartbeatRsp:
                    _failureDetector.HeartBeat();
                    return true;
                    
                case RefreshContactsTick:
                    receptionist.Tell(ClusterReceptionist.GetContacts.Instance);
                    return true;
                    
                case ClusterReceptionist.Contacts contacts:
                {
                    // refresh of contacts
                    if (contacts.ContactPoints.Count > 0)
                    {
                        _contactPaths = contacts.ContactPoints.Select(ActorPath.Parse).ToImmutableHashSet();
                        _contacts = _contactPaths.Select(Context.ActorSelection).ToArray();
                    }
                    PublishContactPoints();
                    return true;
                }
                    
                case ActorIdentity:
                    // ok, from previous establish, already handled
                    return true;
                    
                case ClusterReceptionist.ReceptionistShutdown:
                {
                    if (receptionist.Equals(Sender))
                    {
                        _log.Info("Receptionist [{0}] is shutting down, reestablishing connection", receptionist);
                        Reestablish();
                    }

                    return true;
                }
                    
                default:
                    return ContactPointMessages(message);
            }
        };
    }

    private void Reestablish()
    {
        SendGetContacts();
        ScheduleRefreshContactsTick(_settings.EstablishingGetContactsInterval);
        Context.Become(Establishing);
        // Entering a new establishing phase, so the deadline restarts from now.
        ScheduleReconnectTimeout();
        _failureDetector.HeartBeat();
    }

    private bool ContactPointMessages(object message)
    {
        switch (message)
        {
            case SubscribeContactPoints:
            {
                var subscriber = Sender;
                subscriber.Tell(new ContactPoints(_contactPaths));
                _subscribers = _subscribers.Add(subscriber);
                Context.Watch(subscriber);
                return true;
            }
                
            case UnsubscribeContactPoints:
            {
                var subscriber = Sender;
                _subscribers = _subscribers.Where(c => !c.Equals(subscriber)).ToImmutableList();
                return true;
            }
                
            case Terminated terminated:
                Self.Tell(UnsubscribeContactPoints.Instance, terminated.ActorRef);
                return true;
                
            case GetContactPoints:
                Sender.Tell(new ContactPoints(_contactPaths));
                return true;
                
            default:
                return false;
        }
    }

    private void SendGetContacts()
    {
        var sendTo = _contacts.Length switch
        {
            0 => _initialContactsSelections,
            1 => _initialContactsSelections.Union(_contacts).ToArray(),
            _ => _contacts
        };

        if (_log.IsDebugEnabled)
            _log.Debug("Sending GetContacts to [{0}]", string.Join(", ", sendTo.AsEnumerable()));

        sendTo.ForEach(c => c.Tell(ClusterReceptionist.GetContacts.Instance));
    }

    private void Buffer(object message)
    {
        if (_settings.BufferSize == 0)
        {
            _log.Warning("Receptionist not available and buffering is disabled, dropping message [{0}]", message.GetType().Name);
        }
        else if (_buffer.Count == _settings.BufferSize)
        {
            var m = _buffer.Dequeue();
            _log.Warning("Receptionist not available, buffer is full, dropping first message [{0}]", m.Item1.GetType().Name);
            _buffer.Enqueue((message, Sender));
        }
        else
        {
            if(_log.IsDebugEnabled) // don't invoke reflection call on message type if we don't have to
                _log.Debug("Receptionist not available, buffering message type [{0}]", message.GetType().Name);
            _buffer.Enqueue((message, Sender));
        }
    }

    private void SendBuffered(IActorRef receptionist)
    {
        _log.Debug("Sending buffered messages to receptionist");
        while (_buffer.Count != 0)
        {
            var t = _buffer.Dequeue();
            receptionist.Tell(t.Item1, t.Item2);
        }
    }

    private void PublishContactPoints()
    {
        foreach (var cp in _contactPaths)
        {
            if (!_contactPathsPublished.Contains(cp))
            {
                var contactPointAdded = new ContactPointAdded(cp);
                _subscribers.ForEach(s => s.Tell(contactPointAdded));
            }
        }

        foreach (var cp in _contactPathsPublished)
        {
            if (!_contactPaths.Contains(cp))
            {
                var contactPointRemoved = new ContactPointRemoved(cp);
                _subscribers.ForEach(s => s.Tell(contactPointRemoved));
            }
        }

        _contactPathsPublished = _contactPaths;
    }
}

/// <summary>
/// Declares a super type for all events emitted by the `ClusterClient`
/// in relation to contact points being added or removed.
/// </summary>
public interface IContactPointChange
{
    /// <summary>
    /// Actor path for a receptionist contact point that was added or removed.
    /// </summary>
    ActorPath ContactPoint { get; }
}

/// <summary>
/// Emitted to a subscriber when contact points have been
/// received by the <see cref="ClusterClient"/> and a new one has been added.
/// </summary>
public sealed class ContactPointAdded : IContactPointChange, INoSerializationVerificationNeeded
{
    /// <summary>
    /// Creates a notification that a receptionist contact point was added.
    /// </summary>
    /// <param name="contactPoint">Actor path of the added contact point.</param>
    public ContactPointAdded(ActorPath contactPoint)
    {
        ContactPoint = contactPoint;
    }

    /// <summary>
    /// Actor path of the added contact point.
    /// </summary>
    public ActorPath ContactPoint { get; }
}

/// <summary>
/// Emitted to a subscriber when contact points have been
/// received by the <see cref="ClusterClient"/> and a new one has been added.
/// </summary>
public sealed class ContactPointRemoved : IContactPointChange, INoSerializationVerificationNeeded
{
    /// <summary>
    /// Creates a notification that a receptionist contact point was removed.
    /// </summary>
    /// <param name="contactPoint">Actor path of the removed contact point.</param>
    public ContactPointRemoved(ActorPath contactPoint)
    {
        ContactPoint = contactPoint;
    }

    /// <summary>
    /// Actor path of the removed contact point.
    /// </summary>
    public ActorPath ContactPoint { get; }
}

/// <summary>
/// Marker interface for messages that subscribe to cluster client contact point changes.
/// </summary>
public interface ISubscribeContactPoints
{
}

/// <summary>
/// Subscribe to a cluster client's contact point changes where
/// it is guaranteed that a sender receives the initial state
/// of contact points prior to any events in relation to them
/// changing.
/// The sender will automatically become unsubscribed when it
/// terminates.
/// </summary>
public sealed class SubscribeContactPoints : ISubscribeContactPoints, INoSerializationVerificationNeeded
{
    /// <summary>
    /// Singleton instance of the subscribe request.
    /// </summary>
    public static readonly SubscribeContactPoints Instance = new();
    private SubscribeContactPoints() { }
}

/// <summary>
/// Marker interface for a request to unsubscribe from contact point change events.
/// </summary>
public interface IUnsubscribeContactPoints
{
}

/// <summary>
/// Explicitly unsubscribe from contact point change events.
/// </summary>
public sealed class UnsubscribeContactPoints : IUnsubscribeContactPoints, INoSerializationVerificationNeeded
{
    /// <summary>
    /// Singleton instance of the unsubscribe request.
    /// </summary>
    public static readonly UnsubscribeContactPoints Instance = new();
    private UnsubscribeContactPoints() { }
}

/// <summary>
/// Marker interface for a request to retrieve the contact points known to a cluster client.
/// </summary>
public interface IGetContactPoints
{
}

/// <summary>
/// Get the contact points known to this client. A <see cref="ContactPoints"/> message
/// will be replied.
/// </summary>
public sealed class GetContactPoints : IGetContactPoints, INoSerializationVerificationNeeded
{
    /// <summary>
    /// The singleton instance of this message.
    /// </summary>
    public static readonly GetContactPoints Instance = new();
    private GetContactPoints() { }
}

/// <summary>
/// The reply to <see cref="GetContactPoints"/>.
/// </summary>
public sealed class ContactPoints : INoSerializationVerificationNeeded
{
    /// <summary>
    /// Creates a reply containing the contact points currently known to the client.
    /// </summary>
    /// <param name="contactPoints">Actor paths of the contact points known to the client.</param>
    public ContactPoints(IImmutableSet<ActorPath> contactPoints)
    {
        ContactPointsList = contactPoints;
    }

    /// <summary>
    /// The set of actor paths contacted by this <see cref="ClusterClient"/>.
    /// </summary>
    public IImmutableSet<ActorPath> ContactPointsList { get; }
}

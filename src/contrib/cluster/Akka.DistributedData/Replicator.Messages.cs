//-----------------------------------------------------------------------
// <copyright file="Replicator.Messages.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Serialization.V2;

namespace Akka.DistributedData
{
    [Serializable]
    public class GetKeyIds : INoSerializationVerificationNeeded
    {
        public static readonly GetKeyIds Instance = new();

        private GetKeyIds() { }

        
        public override bool Equals(object obj) => obj is GetKeyIds;

        
        public override int GetHashCode() => nameof(GetKeyIds).GetHashCode();
    }

    [Serializable]
    public sealed class GetKeysIdsResult : IEquatable<GetKeysIdsResult>
    {
        public IImmutableSet<string> Keys { get; }

        public GetKeysIdsResult(IImmutableSet<string> keys)
        {
            Keys = keys;
        }

        
        public override bool Equals(object obj) =>
            obj is GetKeysIdsResult result && Equals(result);

        
        public bool Equals(GetKeysIdsResult other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return Keys.SetEquals(other.Keys);
        }

        
        public override int GetHashCode() => Keys.GetHashCode();

        
        public override string ToString() => $"GetKeysIdsResult({string.Join(", ", Keys)})";
    }

    internal interface ICommand
    {
        IKey Key { get; }
    }

    /// <summary>
    /// Send this message to the local <see cref="Replicator"/> to retrieve a data value for the
    /// given `key`. The `Replicator` will reply with one of the <see cref="IGetResponse"/> messages.
    /// 
    /// The optional `request` context is included in the reply messages. This is a convenient
    /// way to pass contextual information (e.g. original sender) without having to use `ask`
    /// or maintain local correlation data structures.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = "A")]
    public sealed class Get : ICommand, IEquatable<Get>, IReplicatorMessage
    {
        private readonly IKey _key;
        private readonly object _request;

        [AkkaField(1)]
        internal object WireKey => Key;

#nullable enable
        [AkkaField(3)]
        internal object? WireRequest => _request;

        internal Get(object wireKey, IReadConsistency consistency, object? wireRequest = null)
            : this((IKey)wireKey, consistency, wireRequest)
        {
        }
#nullable restore

        public IKey Key => _key;
        [AkkaField(2)]
        public IReadConsistency Consistency { get; }
        public object Request => _request;

        public Get(IKey key, IReadConsistency consistency, object request = null)
        {
            _key = key;
            Consistency = consistency;
            _request = request;
        }

        
        public bool Equals(Get other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return Equals(Key, other.Key) && Equals(Request, other.Request) &&
                   Equals(Consistency, other.Consistency);
        }

        
        public override bool Equals(object obj) => obj is Get get && Equals(get);

        
        public override int GetHashCode()
        {
            unchecked
            {
                var hashCode = Key.GetHashCode();
                hashCode = (hashCode * 397) ^ (Consistency != null ? Consistency.GetHashCode() : 0);
                hashCode = (hashCode * 397) ^ (Request != null ? Request.GetHashCode() : 0);
                return hashCode;
            }
        }

        
        public override string ToString() => $"Get({Key}:{Consistency}{(Request == null ? "" : ", req=" + Request)})";
    }

    /// <summary>
    /// Common response interface on <see cref="Get"/> request. It can take one of 
    /// the tree possible values:
    /// <ul>
    /// <li><see cref="GetSuccess"/> with the result of the request.</li>
    /// <li><see cref="NotFound"/> when a value for requested key didn't exist.</li>
    /// <li><see cref="GetFailure"/> when an exception happened when fulfilling the request.</li>
    /// </ul>
    /// </summary>
    public interface IGetResponse : INoSerializationVerificationNeeded
    {
        /// <summary>
        /// Initial key send by <see cref="Get"/> request.
        /// </summary>
        IKey Key { get; }

        /// <summary>
        /// Optional object used for request/response correlation.
        /// </summary>
        object Request { get; }

        /// <summary>
        /// True if value for request was successfully returned.
        /// False if value was either not found or ended with failure.
        /// </summary>
        bool IsSuccessful { get; }

        /// <summary>
        /// False if value for request was not found. True otherwise.
        /// </summary>
        bool IsFound { get; }

        /// <summary>
        /// True if a failure happened during request fulfillment.
        /// False if returned successfully or value not found for the key.
        /// </summary>
        bool IsFailure { get; }

        /// <summary>
        /// Tries to return a result of the request, given a replicated collection 
        /// <paramref name="key"/> used when sending a <see cref="Replicator"/> request.
        /// </summary>
        /// <typeparam name="T">Replicated data.</typeparam>
        /// <param name="key">Key send originally with a <see cref="Replicator"/> request.</param>
        /// <exception cref="KeyNotFoundException">Thrown when no value for provided <paramref name="key"/> was found.</exception>
        /// <exception cref="TimeoutException">Thrown when response with given consistency didn't arrive within specified timeout.</exception>
        /// <returns></returns>
        T Get<T>(IKey<T> key) where T : IReplicatedData;
    }

    [Serializable]
    [AkkaSerializable(Manifest = "B")]
    public sealed class GetSuccess : IGetResponse, IEquatable<GetSuccess>, IReplicatorMessage
    {
        private readonly IReplicatedData _data;
        private readonly IKey _key;
        private readonly object _request;

        [AkkaField(1)]
        internal object WireKey => Key;

        [AkkaField(3)]
        internal object WireData => Data;

#nullable enable
        [AkkaField(2)]
        internal object? WireRequest => _request;

        internal GetSuccess(object wireKey, object? wireRequest, object wireData)
            : this((IKey)wireKey, wireRequest, (IReplicatedData)wireData)
        {
        }
#nullable restore

        public IKey Key => _key;
        public object Request => _request;
        public IReplicatedData Data => _data;

        /// <summary>
        /// Reply from <see cref="Get"/>. The data value is retrieved with <see cref="Data"/>.
        /// </summary>
        public GetSuccess(IKey key, object request, IReplicatedData data)
        {
            _key = key;
            _request = request;
            _data = data;
        }

        
        public bool Equals(GetSuccess other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return Equals(Key, other.Key) && Equals(Request, other.Request) && Equals(Data, other.Data);
        }

        
        public override bool Equals(object obj) => obj is GetSuccess success && Equals(success);

        
        public override int GetHashCode()
        {
            unchecked
            {
                var hashCode = Key.GetHashCode();
                hashCode = (hashCode * 397) ^ (Request?.GetHashCode() ?? 0);
                hashCode = (hashCode * 397) ^ Data?.GetHashCode() ?? 0;
                return hashCode;
            }
        }

        public bool IsSuccessful => true;
        public bool IsFound => true;
        public bool IsFailure => false;

        public T Get<T>(IKey<T> key) where T : IReplicatedData
        {
            if (Data is T data) return data;

            throw new InvalidCastException($"Response returned for key '{Key}' is of type [{Data?.GetType()}] and cannot be casted using key '{key}' to type [{typeof(T)}]");
        }

        
        public override string ToString() => $"GetSuccess({Key}:{Data}{(Request == null ? "" : ", req=" + Request)})";
    }

    [Serializable]
    [AkkaSerializable(Manifest = "C")]
    public sealed class NotFound : IGetResponse, IEquatable<NotFound>, IReplicatorMessage
    {
        private readonly IKey _key;
        private readonly object _request;

        [AkkaField(1)]
        internal object WireKey => Key;

#nullable enable
        [AkkaField(2)]
        internal object? WireRequest => _request;

        internal NotFound(object wireKey, object? wireRequest)
            : this((IKey)wireKey, wireRequest)
        {
        }
#nullable restore

        public IKey Key => _key;

        public object Request => _request;

        public NotFound(IKey key, object request)
        {
            _key = key;
            _request = request;
        }

        public bool Equals(NotFound other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return Equals(Key, other.Key) && Equals(Request, other.Request);
        }

        
        public override bool Equals(object obj) => obj is NotFound found && Equals(found);

        
        public override string ToString() => $"NotFound({Key}{(Request == null ? "" : ", req=" + Request)})";

        
        public override int GetHashCode()
        {
            unchecked
            {
                return (Key.GetHashCode() * 397) ^ (Request?.GetHashCode() ?? 0);
            }
        }

        public bool IsSuccessful => false;
        public bool IsFound => false;
        public bool IsFailure => false;

        public T Get<T>(IKey<T> key) where T : IReplicatedData
        {
            throw new KeyNotFoundException($"No value was found for the key '{Key}'");
        }
    }

    /// <summary>
    /// The <see cref="Get{T}"/> request could not be fulfill according to the given
    /// <see cref="IReadConsistency"/> level and <see cref="IReadConsistency.Timeout"/> timeout.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = "D")]
    public sealed class GetFailure : IGetResponse, IEquatable<GetFailure>, IReplicatorMessage
    {
        private readonly IKey _key;
        private readonly object _request;

        [AkkaField(1)]
        internal object WireKey => Key;

#nullable enable
        [AkkaField(2)]
        internal object? WireRequest => _request;

        internal GetFailure(object wireKey, object? wireRequest)
            : this((IKey)wireKey, wireRequest)
        {
        }
#nullable restore

        public IKey Key => _key;
        public object Request => _request;

        public GetFailure(IKey key, object request)
        {
            _key = key;
            _request = request;
        }

        
        public bool Equals(GetFailure other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return Equals(Key, other.Key) && Equals(Request, other.Request);
        }

        
        public override bool Equals(object obj) => obj is GetFailure failure && Equals(failure);

        
        public override int GetHashCode()
        {
            unchecked
            {
                return (Key.GetHashCode() * 397) ^ (Request?.GetHashCode() ?? 0);
            }
        }

        public bool IsSuccessful => false;
        public bool IsFound => true;
        public bool IsFailure => true;

        public T Get<T>(IKey<T> key) where T : IReplicatedData
        {
            throw new TimeoutException($"A timeout occurred when trying to retrieve a value for key '{Key}' withing given read consistency");
        }

        
        public override string ToString() => $"GetFailure({Key}{(Request == null ? "" : ", req=" + Request)})";
    }

    /// <summary>
    /// Register a subscriber that will be notified with a <see cref="Changed"/> message
    /// when the value of the given <see cref="Key"/> is changed. Current value is also
    /// sent as a <see cref="Changed"/> message to a new subscriber.
    /// 
    /// Subscribers will be notified periodically with the configured `notify-subscribers-interval`,
    /// and it is also possible to send an explicit `FlushChanges` message to
    /// the <see cref="Replicator"/> to notify the subscribers immediately.
    /// 
    /// The subscriber will automatically be unregistered if it is terminated.
    /// 
    /// If the key is deleted the subscriber is notified with a <see cref="DataDeleted"/> message.
    /// </summary>
    [Serializable]
    [AkkaSerializable(Manifest = "E")]
    public sealed class Subscribe : IReplicatorMessage, IEquatable<Subscribe>
    {
        private readonly IKey _key;

        [AkkaField(1)]
        internal object WireKey => Key;

        internal Subscribe(object wireKey, IActorRef subscriber)
            : this((IKey)wireKey, subscriber)
        {
        }

        public IKey Key => _key;

        [AkkaField(2)]
        public IActorRef Subscriber { get; }

        public Subscribe(IKey key, IActorRef subscriber)
        {
            _key = key;
            Subscriber = subscriber;
        }

        
        public bool Equals(Subscribe other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return Equals(Key, other.Key) && Equals(Subscriber, other.Subscriber);
        }

        
        public override bool Equals(object obj) => obj is Subscribe subscribe && Equals(subscribe);

        
        public override int GetHashCode()
        {
            unchecked
            {
                return (Key.GetHashCode() * 397) ^ (Subscriber != null ? Subscriber.GetHashCode() : 0);
            }
        }

        
        public override string ToString() => $"Subscribe({Key}, {Subscriber})";
    }

    /// <summary>
    /// Unregister a subscriber.
    /// </summary>
    /// <seealso cref="Subscribe"/>
    [Serializable]
    [AkkaSerializable(Manifest = "F")]
    public sealed class Unsubscribe : IEquatable<Unsubscribe>, IReplicatorMessage
    {
        private readonly IKey _key;

        [AkkaField(1)]
        internal object WireKey => Key;

        internal Unsubscribe(object wireKey, IActorRef subscriber)
            : this((IKey)wireKey, subscriber)
        {
        }

        public IKey Key => _key;
        [AkkaField(2)]
        public IActorRef Subscriber { get; }

        public Unsubscribe(IKey key, IActorRef subscriber)
        {
            _key = key;
            Subscriber = subscriber;
        }

        
        public bool Equals(Unsubscribe other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return Equals(Key, other.Key) && Equals(Subscriber, other.Subscriber);
        }

        
        public override bool Equals(object obj) => obj is Unsubscribe unsubscribe && Equals(unsubscribe);

        
        public override int GetHashCode()
        {
            unchecked
            {
                return (Key.GetHashCode() * 397) ^ (Subscriber != null ? Subscriber.GetHashCode() : 0);
            }
        }

        
        public override string ToString() => $"Unsubscribe({Key}, {Subscriber})";
    }

    internal interface IChanged
    {
        IKey Key { get; }
        object Data { get; }
    }

    /// <summary>
    /// The data value is retrieved with <see cref="Data"/> using the typed key.
    /// </summary>
    /// <seealso cref="Subscribe"/>
    [Serializable]
    [AkkaSerializable(Manifest = "G")]
    public sealed class Changed : IChanged, IEquatable<Changed>, IReplicatorMessage
    {
        private readonly IKey _key;

        [AkkaField(1)]
        internal object WireKey => Key;

        internal Changed(object wireKey, object data)
            : this((IKey)wireKey, data)
        {
        }

        public IKey Key => _key;
        [AkkaField(2)]
        public object Data { get; }

        public Changed(IKey key, object data)
        {
            _key = key;
            Data = data;
        }

        IKey IChanged.Key => Key;

        
        public bool Equals(Changed other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return Equals(Key, other.Key) && Equals(Data, other.Data);
        }

        public T Get<T>(IKey<T> key) where T : IReplicatedData
        {
            if (!Equals(Key, key)) throw new ArgumentException("Wrong key used, must be contained key");
            return (T)Data;
        }

        
        public override bool Equals(object obj) => obj is Changed changed && Equals(changed);

        
        public override int GetHashCode()
        {
            unchecked
            {
                return (Key.GetHashCode() * 397) ^ Data?.GetHashCode() ?? 0;
            }
        }

        
        public override string ToString() => $"Changed({Key}:{Data})";
    }

    /// <summary>
    /// Send this message to the local <see cref="Replicator"/> to update a data value for the
    /// given <see cref="Key"/>. The <see cref="Replicator"/> will reply with one of the 
    /// <see cref="IUpdateResponse"/> messages.
    /// 
    /// The current data value for the <see cref="Key"/> is passed as parameter to the <see cref="Modify"/> function.
    /// It is <see langword="null"/> if there is no value for the <see cref="Key"/>, and otherwise <see cref="Request"/>. The function
    /// is supposed to return the new value of the data, which will then be replicated according to
    /// the given <see cref="IWriteConsistency"/>.
    /// 
    /// The <see cref="Modify"/> function is called by the `<see cref="Replicator"/>` actor and must therefore be a pure
    /// function that only uses the data parameter and stable fields from enclosing scope. It must
    /// for example not access `sender()` reference of an enclosing actor.
    /// </summary>
    [Serializable]
    public sealed class Update : ICommand, INoSerializationVerificationNeeded
    {
        private IReplicatedData ModifyWithInitial(IReplicatedData initial, Func<IReplicatedData, IReplicatedData> modifier, IReplicatedData data) =>
            modifier(data ?? initial);

        public IKey Key { get; }
        public IWriteConsistency Consistency { get; }
        public object Request { get; }
        public Func<IReplicatedData, IReplicatedData> Modify { get; }

        public Update(IKey key, IWriteConsistency consistency, Func<IReplicatedData, IReplicatedData> modify, object request = null)
        {
            Key = key;
            Consistency = consistency;
            Modify = modify;
            Request = request;
        }

        /// <summary>
        /// Modify value of local <see cref="Replicator"/> and replicate with given <see cref="IWriteConsistency"/>.
        /// 
        /// The current value for the <see cref="Key"/> is passed to the <see cref="Modify"/> function.
        /// If there is no current data value for the <see cref="Key"/> the <paramref name="initial"/> value will be
        /// passed to the <see cref="Modify"/> function.
        /// 
        /// The optional <paramref name="request"/> context is included in the reply messages. This is a convenient
        /// way to pass contextual information (e.g. original sender) without having to use `ask`
        /// or local correlation data structures.
        /// </summary>
        public Update(IKey key, IReplicatedData initial, IWriteConsistency consistency, Func<IReplicatedData, IReplicatedData> modify, object request = null)
        {
            Key = key;
            Consistency = consistency;
            Request = request;
            Modify = x => ModifyWithInitial(initial, modify, x);
        }

        
        public override string ToString() => $"Update({Key}, {Consistency}{(Request == null ? "" : ", req=" + Request)})";
    }

    /// <summary>
    /// A response message for the <see cref="Update"/> request. It can be one of the 3 possible types:
    /// <ul>
    /// <li><see cref="UpdateSuccess"/> when update has finished successfully with given write consistency withing provided time limit.</li>
    /// <li><see cref="ModifyFailure"/> if a <see cref="Update.Modify"/> delegate has thrown a failure.</li>
    /// <li><see cref="UpdateTimeout"/> if a request couldn't complete withing given timeout and write consistency constraints.</li>
    /// </ul>
    /// </summary>
    public interface IUpdateResponse : INoSerializationVerificationNeeded
    {
        /// <summary>
        /// Key, under with updated data is going to be stored.
        /// </summary>
        IKey Key { get; }

        /// <summary>
        /// Optional object that can be used to correlate this response with particular <see cref="Update"/> request.
        /// </summary>
        object Request { get; }

        /// <summary>
        /// Returns true if <see cref="Update"/> request has completed successfully.
        /// </summary>
        bool IsSuccessful { get; }

        /// <summary>
        /// Throws an exception if <see cref="Update"/> request has failed.
        /// </summary>
        void ThrowOnFailure();
    }

    [Serializable]
    public sealed class UpdateSuccess : IUpdateResponse, IEquatable<UpdateSuccess>, INoSerializationVerificationNeeded
    {
        public IKey Key { get; }
        public object Request { get; }

        public UpdateSuccess(IKey key, object request)
        {
            Key = key;
            Request = request;
        }

        
        public bool Equals(UpdateSuccess other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return Equals(Key, other.Key) && Equals(Request, other.Request);
        }

        
        public override bool Equals(object obj) => obj is UpdateSuccess success && Equals(success);

        
        public override int GetHashCode()
        {
            unchecked
            {
                return (Key.GetHashCode() * 397) ^ (Request?.GetHashCode() ?? 0);
            }
        }

        
        public override string ToString() => $"UpdateSuccess({Key}{(Request == null ? "" : ", req=" + Request)})";

        public bool IsSuccessful => true;
        public void ThrowOnFailure() { }
    }

    /// <summary>
    /// A common interface for <see cref="Update"/> responses that have ended with a failure.
    /// </summary>
    public interface IUpdateFailure : IUpdateResponse
    {
        /// <summary>
        /// Returns a cause of the exception.
        /// </summary>
        Exception Cause { get; }
    }

    /// <summary>
    /// The direct replication of the <see cref="Update"/> could not be fulfill according to
    /// the given <see cref="IWriteConsistency"/> level and <see cref="IWriteConsistency.Timeout"/>.
    /// 
    /// The <see cref="Update"/> was still performed locally and possibly replicated to some nodes.
    /// It will eventually be disseminated to other replicas, unless the local replica
    /// crashes before it has been able to communicate with other replicas.
    /// </summary>
    [Serializable]
    public sealed class UpdateTimeout : IUpdateFailure, IEquatable<UpdateTimeout>
    {
        public IKey Key { get; }
        public object Request { get; }

        public UpdateTimeout(IKey key, object request)
        {
            Key = key;
            Request = request;
        }

        
        public bool Equals(UpdateTimeout other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return Equals(Key, other.Key) && Equals(Request, other.Request);
        }

        
        public override bool Equals(object obj) => obj is UpdateTimeout timeout && Equals(timeout);

        
        public override string ToString() => $"UpdateTimeout({Key}{(Request == null ? "" : ", req=" + Request)})";

        
        public override int GetHashCode()
        {
            unchecked
            {
                return (Key.GetHashCode() * 397) ^ (Request?.GetHashCode() ?? 0);
            }
        }

        public bool IsSuccessful => false;
        public Exception Cause => new TimeoutException($"An update for key '{Key}' didn't completed within given timeout and write consistency constraints.");

        public void ThrowOnFailure()
        {
            ExceptionDispatchInfo.Capture(Cause).Throw();
        }
    }

    /// <summary>
    /// If the `modify` function of the <see cref="Update"/> throws an exception the reply message
    /// will be this <see cref="ModifyFailure"/> message. The original exception is included as <see cref="Cause"/>.
    /// </summary>
    [Serializable]
    public sealed class ModifyFailure : IUpdateFailure
    {
        public IKey Key { get; }
        public object Request { get; }
        public string ErrorMessage { get; }
        public Exception Cause { get; }

        public ModifyFailure(IKey key, string errorMessage, Exception cause, object request)
        {
            Key = key;
            Request = request;
            ErrorMessage = errorMessage;
            Cause = cause;
        }

        
        public override string ToString() => $"ModifyFailure({Key}, {Cause}{(Request == null ? "" : ", req=" + Request)})";

        public bool IsSuccessful => false;

        public void ThrowOnFailure()
        {
            ExceptionDispatchInfo.Capture(Cause).Throw();
        }
    }

    /// <summary>
    /// The local store or direct replication of the <see cref="Update"/> could not be fulfill according to
    /// the given <see cref="IWriteConsistency"/> due to durable store errors. This is
    /// only used for entries that have been configured to be durable.
    /// 
    /// The <see cref="Update"/> was still performed in memory locally and possibly replicated to some nodes,
    /// but it might not have been written to durable storage.
    /// It will eventually be disseminated to other replicas, unless the local replica
    /// crashes before it has been able to communicate with other replicas.
    /// </summary>
    public sealed class StoreFailure : IUpdateFailure, IDeleteResponse, IEquatable<StoreFailure>
    {
        private readonly IKey _key;
        private readonly object _request;

        public StoreFailure(IKey key, object request = null)
        {
            _key = key;
            _request = request;
        }

        IKey IUpdateResponse.Key => _key;
        bool IDeleteResponse.IsSuccessful => false;

        public bool AlreadyDeleted => false;
        public object Request => _request;

        IKey IDeleteResponse.Key => _key;
        bool IUpdateResponse.IsSuccessful => false;

        public void ThrowOnFailure()
        {
            throw Cause;
        }

        public Exception Cause => new($"Failed to store value under the key {_key}");

        
        public override string ToString() => $"StoreFailure({_key}{(_request == null ? "" : ", req=" + _request)})";

        
        public bool Equals(StoreFailure other)
        {
            if (ReferenceEquals(null, other)) return false;
            if (ReferenceEquals(this, other)) return true;
            return Equals(_key, other._key) && Equals(_request, other._request);
        }

        
        public override bool Equals(object obj)
        {
            if (ReferenceEquals(null, obj)) return false;
            if (ReferenceEquals(this, obj)) return true;
            return obj is StoreFailure failure && Equals(failure);
        }

        
        public override int GetHashCode()
        {
            unchecked
            {
                return (_key.GetHashCode() * 397) ^ (_request?.GetHashCode() ?? 0);
            }
        }
    }

    /// <summary>
    /// Send this message to the local <see cref="Replicator"/> to delete a data value for the
    /// given <see cref="Key"/>. The <see cref="Replicator"/> will reply with one of the <see cref="IDeleteResponse"/> messages.
    /// </summary>
    [Serializable]
    public sealed class Delete : ICommand, INoSerializationVerificationNeeded, IEquatable<Delete>
    {
        public IKey Key { get; }
        public IWriteConsistency Consistency { get; }
        public object Request { get; }

        public Delete(IKey key, IWriteConsistency consistency, object request = null)
        {
            Key = key;
            Consistency = consistency;
            Request = request;
        }

        
        public bool Equals(Delete other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return Equals(Key, other.Key) && Equals(Consistency, other.Consistency) && Equals(Request, other.Request);
        }

        
        public override bool Equals(object obj) => obj is Delete delete && Equals(delete);

        
        public override int GetHashCode()
        {
            unchecked
            {
                return (Key.GetHashCode() * 397) ^ (Consistency?.GetHashCode() ?? 0);
            }
        }

        
        public override string ToString() => $"Delete({Key}, {Consistency}{(Request == null ? "" : ", req=" + Request)})";
    }

    /// <summary>
    /// A response for a possible <see cref="Delete"/> request message. It can be one of 3 possible cases:
    /// <list type="bullet">
    ///     <item>
    ///         <term><see cref="DeleteSuccess"/></term>
    ///         <description>Returned when data was deleted successfully.</description>
    ///     </item>
    ///     <item>
    ///         <term><see cref="ReplicationDeleteFailure"/></term>
    ///         <description>Returned when delete operation ended with failure.</description>
    ///     </item>
    ///     <item>
    ///         <term><see cref="DataDeleted"/></term>
    ///         <description>Returned when an operation attempted to delete already deleted data.</description>
    ///     </item>
    /// </list>
    /// </summary>
    public interface IDeleteResponse : INoSerializationVerificationNeeded
    {
        /// <summary>
        /// Key, for which data was deleted.
        /// </summary>
        IKey Key { get; }

        /// <summary>
        /// Returns true if value for provided <see cref="Key"/> was either successfully deleted, or was deleted already.
        /// </summary>
        bool IsSuccessful { get; }

        /// <summary>
        /// Returns true if value for provided <see cref="Key"/> was already deleted.
        /// </summary>
        bool AlreadyDeleted { get; }
    }

    [Serializable]
    public sealed class DeleteSuccess : IDeleteResponse, IEquatable<DeleteSuccess>
    {
        public IKey Key { get; }
        public object Request { get; }

        public DeleteSuccess(IKey key, object request = null)
        {
            Key = key;
            Request = request;
        }
        public bool IsSuccessful => true;
        public bool AlreadyDeleted => false;

        
        public bool Equals(DeleteSuccess other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return Equals(Key, other.Key);
        }

        
        public override bool Equals(object obj) => obj is DeleteSuccess success && Equals(success);

        
        public override int GetHashCode() => Key.GetHashCode();

        
        public override string ToString() => $"DeleteSuccess({Key}{(Request == null ? "" : ", req=" + Request)})";
    }

    [Serializable]
    public sealed class ReplicationDeleteFailure : IDeleteResponse, IEquatable<ReplicationDeleteFailure>
    {
        public IKey Key { get; }

        public ReplicationDeleteFailure(IKey key)
        {
            Key = key;
        }
        public bool IsSuccessful => false;
        public bool AlreadyDeleted => false;

        
        public bool Equals(ReplicationDeleteFailure other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return Equals(Key, other.Key);
        }

        
        public override bool Equals(object obj) => obj is ReplicationDeleteFailure failure && Equals(failure);

        
        public override int GetHashCode() => Key.GetHashCode();

        
        public override string ToString() => $"ReplicationDeletedFailure({Key})";
    }

    [Serializable]
    public sealed class DataDeleted : Exception, IDeleteResponse, IGetResponse, IUpdateResponse, IEquatable<DataDeleted>
    {
        public IKey Key { get; }
        public object Request { get; }

        public DataDeleted(IKey key, object request = null)
        {
            Key = key;
            Request = request;
        }
        public bool IsSuccessful => true;
        public bool AlreadyDeleted => true;

        
        public override string ToString() => $"DataDeleted({Key}{(Request == null ? "" : ", req=" + Request)})";

        
        public bool Equals(DataDeleted other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return Equals(Key, other.Key) && Equals(Request, other.Request);
        }

        
        public override bool Equals(object obj) => obj is DataDeleted deleted && Equals(deleted);

        
        public override int GetHashCode() => Key.GetHashCode();
        public bool IsFound => false;
        public bool IsFailure => true;

        public T Get<T>(IKey<T> key) where T : IReplicatedData
        {
            throw new DataDeletedException($"Data for key '{Key}' has been deleted and is not longer accessible");
        }

        public void ThrowOnFailure()
        {
            throw new DataDeletedException($"Data for key '{Key}' has been deleted and is not longer accessible");
        }
    }

    /// <summary>
    /// Get current number of replicas, including the local replica.
    /// Will reply to sender with <see cref="ReplicaCount"/>.
    /// </summary>
    [Serializable]
    public sealed class GetReplicaCount : INoSerializationVerificationNeeded
    {
        public static readonly GetReplicaCount Instance = new();

        private GetReplicaCount() { }
    }

    /// <summary>
    /// Current number of replicas. Reply to <see cref="GetReplicaCount"/>.
    /// </summary>
    [Serializable]
    public sealed class ReplicaCount : IEquatable<ReplicaCount>, INoSerializationVerificationNeeded
    {
        public int N { get; }

        public ReplicaCount(int n)
        {
            N = n;
        }

        
        public bool Equals(ReplicaCount other) => other != null && N == other.N;

        
        public override bool Equals(object obj) => obj is ReplicaCount count && Equals(count);

        
        public override int GetHashCode() => N.GetHashCode();

        
        public override string ToString() => $"ReplicaCount({N})";
    }

    /// <summary>
    /// Notify subscribers of changes now, otherwise they will be notified periodically
    /// with the configured `notify-subscribers-interval`.
    /// </summary>
    [Serializable]
    public sealed class FlushChanges : INoSerializationVerificationNeeded
    {
        public static readonly FlushChanges Instance = new();

        private FlushChanges() { }

        
        public override bool Equals(object obj)
        {
            return obj is FlushChanges;
        }

        public override int GetHashCode() => 809;
    }

    /// <summary>
    /// Exception raised by the asynchronous distributed-data API when an operation targets a permanently deleted key.
    /// </summary>
    [Serializable]
    public class DataDeletedException : Exception
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="DataDeletedException"/> class.
        /// </summary>
        /// <param name="message">The message that describes the error.</param>
        public DataDeletedException(string message) : base(message)
        {
        }

        /// <summary>
        /// Initializes a new instance of the <see cref="DataDeletedException"/> class.
        /// </summary>
        /// <param name="info">The <see cref="SerializationInfo" /> that holds the serialized object data about the exception being thrown.</param>
        /// <param name="context">The <see cref="StreamingContext" /> that contains contextual information about the source or destination.</param>
        protected DataDeletedException(SerializationInfo info, StreamingContext context) : base(info, context) { }
    }

    public interface IReplicatorMessage { }
}

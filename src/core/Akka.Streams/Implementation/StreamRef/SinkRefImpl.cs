//-----------------------------------------------------------------------
// <copyright file="SinkRefImpl.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Annotations;
using Akka.Event;
using Akka.Streams.Dsl;
using Akka.Streams.Serialization;
using Akka.Streams.Stage;
using Akka.Util;
using Akka.Util.Internal;

namespace Akka.Streams.Implementation.StreamRef
{
    /// <summary>
    /// Abstract class defined serialization purposes of <see cref="SinkRefImpl{T}"/>.
    /// </summary>
    [InternalApi]
    internal abstract class SinkRefImpl : ISurrogated
    {
        /// <summary>
        /// Builds the closed <see cref="SinkRefImpl{T}"/> for a stream-ref element type discovered at
        /// deserialization time. With <see cref="AkkaFeatures.IsDynamicTypeLoadingSupported"/> off, this fails
        /// clearly instead of asking Native AOT to construct an arbitrary generic instantiation it never
        /// compiled ahead of time.
        /// </summary>
        public static SinkRefImpl Create(Type eventType, IActorRef initialPartnerRef)
        {
            if (AkkaFeatures.IsDynamicTypeLoadingSupported)
                return CreateGeneric(eventType, initialPartnerRef);

            throw new SerializationException(SerializationTools.StreamRefTypeNotSupported(eventType.FullName ?? eventType.Name));
        }

        [RequiresDynamicCode("Builds a SinkRefImpl<T> for a stream-ref element type discovered at runtime. Native AOT does not guarantee that constructing an arbitrary closed generic type at runtime will work.")]
        private static SinkRefImpl CreateGeneric(Type eventType, IActorRef initialPartnerRef)
        {
            var destType = typeof(SinkRefImpl<>).MakeGenericType(eventType);
            return (SinkRefImpl)Activator.CreateInstance(destType, initialPartnerRef);
        }

        protected SinkRefImpl(IActorRef initialPartnerRef)
        {
            InitialPartnerRef = initialPartnerRef;
        }

        public IActorRef InitialPartnerRef { get; }
        public abstract Type EventType { get; }

        public abstract ISurrogate ToSurrogate(ActorSystem system);
    }

    [InternalApi]
    internal sealed class SinkRefImpl<T> : SinkRefImpl, ISinkRef<T>
    {
        private readonly Lazy<Sink<T, NotUsed>> _sink;

        public SinkRefImpl(IActorRef initialPartnerRef) : base(initialPartnerRef)
        {
            _sink = new Lazy<Sink<T, NotUsed>>(() =>
                Dsl.Sink.FromGraph(new SinkRefStageImpl<T>(InitialPartnerRef))
                    .MapMaterializedValue(_ => NotUsed.Instance));
        }

        public override Type EventType => typeof(T);
        public Sink<T, NotUsed> Sink => _sink.Value;

        public override ISurrogate ToSurrogate(ActorSystem system) => SerializationTools.ToSurrogate(this);
    }

    /// <summary>
    /// INTERNAL API: Actual stage implementation backing <see cref="ISinkRef{TIn}"/>s.
    ///
    /// If initialPartnerRef is set, then the remote side is already set up. If it is none, then we are the side creating
    /// the ref.
    /// </summary>
    /// <typeparam name="TIn"></typeparam>
    [InternalApi]
    internal sealed class SinkRefStageImpl<TIn> : GraphStageWithMaterializedValue<SinkShape<TIn>, Task<ISourceRef<TIn>>>
    {
        #region logic

        private sealed class Logic : TimerGraphStageLogic, IInHandler
        {
            private const string SubscriptionTimeoutKey = "SubscriptionTimeoutKey";

            private readonly SinkRefStageImpl<TIn> _stage;
            private readonly TaskCompletionSource<ISourceRef<TIn>> _promise;
            private readonly Attributes _inheritedAttributes;

            private StreamRefsMaster _streamRefsMaster;
            private StreamRefSettings _settings;
            private StreamRefAttributes.SubscriptionTimeout _subscriptionTimeout;
            private string _stageActorName;

            private StreamRefsMaster StreamRefsMaster => _streamRefsMaster ??= StreamRefsMaster.Get(ActorMaterializerHelper.Downcast(Materializer).System);
            private StreamRefSettings Settings => _settings ??= ActorMaterializerHelper.Downcast(Materializer).Settings.StreamRefSettings;
            private StreamRefAttributes.SubscriptionTimeout SubscriptionTimeout => _subscriptionTimeout ??= _inheritedAttributes.GetAttribute(new StreamRefAttributes.SubscriptionTimeout(Settings.SubscriptionTimeout));
            protected override string StageActorName => _stageActorName ??= StreamRefsMaster.NextSinkRefName();

            private StageActor _stageActor;

            private IActorRef _partnerRef = null;

            #region demand management
            private long _remoteCumulativeDemandReceived = 0L;
            private long _remoteCumulativeDemandConsumed = 0L;
            #endregion

            private Status _completedBeforeRemoteConnected = null;

            // Some when this side of the stream has completed/failed, and we await the Terminated() signal back from the partner
            // so we can safely shut down completely; This is to avoid *our* Terminated() signal to reach the partner before the
            // Complete/Fail message does, which can happen on transports such as Artery which use a dedicated lane for system messages (Terminated)
            private Exception _failedWithAwaitingPartnerTermination = RemoteStreamRefActorTerminatedException.Default;

            public IActorRef Self => _stageActor.Ref;
            public IActorRef PartnerRef
            {
                get
                {
                    if (_partnerRef == null) throw new TargetRefNotInitializedYetException();
                    return _partnerRef;
                }
            }

            public Logic(SinkRefStageImpl<TIn> stage, TaskCompletionSource<ISourceRef<TIn>> promise,
                Attributes inheritedAttributes) : base(stage.Shape)
            {
                _stage = stage;
                _promise = promise;
                _inheritedAttributes = inheritedAttributes;

                this.SetHandler(_stage.Inlet, this);
            }

            public override void PreStart()
            {
                _stageActor = GetStageActor(InitialReceive);
                var initialPartnerRef = _stage._initialPartnerRef;
                if (initialPartnerRef != null)
                {
                    // this will set the `partnerRef`
                    ObserveAndValidateSender(initialPartnerRef, "Illegal initialPartnerRef! This would be a bug in the SinkRef usage or impl.");
                    TryPull();
                }
                else
                {
                    // only schedule timeout timer if partnerRef has not been resolved yet (i.e. if this instance of the Actor
                    // has not been provided with a valid initialPartnerRef)
                    ScheduleOnce(SubscriptionTimeoutKey, SubscriptionTimeout.Timeout);
                }

                Log.Debug("Created SinkRef, pointing to remote Sink receiver: {0}, local worker: {1}", initialPartnerRef, Self);

                _promise.SetResult(new SourceRefImpl<TIn>(Self));
            }

            private void InitialReceive((IActorRef, object) args)
            {
                var sender = args.Item1;
                var message = args.Item2;

                switch (message)
                {
                    case Terminated terminated when Equals(terminated.ActorRef, PartnerRef):
                        if (_failedWithAwaitingPartnerTermination == null)
                        {
                            // other side has terminated (in response to a completion message) so we can safely terminate
                            CompleteStage();
                        }
                        else
                        {
                            FailStage(_failedWithAwaitingPartnerTermination);
                        }
                        break;
                    case CumulativeDemand demand:
                        // the other side may attempt to "double subscribe", which we want to fail eagerly since we're 1:1 pairings;
                        // the demand of anyone but our partner must never be adopted, or we would overflow the partner's buffer
                        if (!ObserveAndValidateSender(sender, "Illegal sender for CumulativeDemand"))
                            break;
                        if (_remoteCumulativeDemandReceived < demand.SeqNr)
                        {
                            _remoteCumulativeDemandReceived = demand.SeqNr;
                            Log.Debug("Received cumulative demand [{0}], consumable demand: [{1}]", demand.SeqNr, _remoteCumulativeDemandReceived - _remoteCumulativeDemandConsumed);
                        }
                        TryPull();
                        break;
                }
            }

            public void OnPush()
            {
                var element = GrabSequenced(_stage.Inlet);
                PartnerRef.Tell(element, Self);
                Log.Debug("Sending sequenced: {0} to {1}", element, PartnerRef);
                TryPull();
            }

            private void TryPull()
            {
                if (_remoteCumulativeDemandConsumed < _remoteCumulativeDemandReceived && !HasBeenPulled(_stage.Inlet))
                {
                    Pull(_stage.Inlet);
                }
            }

            protected internal override void OnTimer(object timerKey)
            {
                if ((string)timerKey == SubscriptionTimeoutKey)
                {
                    // we know the future has been competed by now, since it is in preStart
                    var ex = new StreamRefSubscriptionTimeoutException($"[{StageActorName}] Remote side did not subscribe (materialize) handed out Sink reference [{_promise.Task.Result}], " +
                                                                       $"within subscription timeout: {SubscriptionTimeout.Timeout}!");

                    throw ex; // this will also log the exception, unlike failStage; this should fail rarely, but would be good to have it "loud"
                }
            }

            private SequencedOnNext GrabSequenced(Inlet<TIn> inlet)
            {
                var onNext = new SequencedOnNext(_remoteCumulativeDemandConsumed, Grab(inlet));
                _remoteCumulativeDemandConsumed++;
                return onNext;
            }

            public void OnUpstreamFailure(Exception cause)
            {
                if (_partnerRef != null)
                {
                    _partnerRef.Tell(new RemoteStreamFailure(cause.ToString()), Self);
                    _failedWithAwaitingPartnerTermination = cause;
                    SetKeepGoing(true); // we will terminate once partner ref has Terminated (to avoid racing Terminated with completion message)
                }
                else
                {
                    _completedBeforeRemoteConnected = new Status.Failure(cause);
                    // not terminating on purpose, since other side may subscribe still and then we want to fail it
                    // the stage will be terminated either by timeout, or by the handling in `observeAndValidateSender`
                    SetKeepGoing(true);
                }
            }

            public void OnUpstreamFinish()
            {
                if (_partnerRef != null)
                {
                    _partnerRef.Tell(new RemoteStreamCompleted(_remoteCumulativeDemandConsumed), Self);
                    _failedWithAwaitingPartnerTermination = null;
                    SetKeepGoing(true); // we will terminate once partner ref has Terminated (to avoid racing Terminated with completion message)
                }
                else
                {
                    _completedBeforeRemoteConnected = new Status.Success(Done.Instance);
                    // not terminating on purpose, since other side may subscribe still and then we want to complete it
                    SetKeepGoing(true);
                }
            }

            /// <summary>
            /// Records the first sender as the stream partner. Any other sender is told off with a
            /// <see cref="RemoteStreamFailure"/> and its message must be ignored by the caller.
            /// </summary>
            /// <returns><c>true</c> if <paramref name="partner"/> is the (now established) partner, <c>false</c> otherwise.</returns>
            private bool ObserveAndValidateSender(IActorRef partner, string failureMessage)
            {
                if (_partnerRef == null)
                {
                    _partnerRef = partner;
                    partner.Tell(new OnSubscribeHandshake(Self), Self);
                    CancelTimer(SubscriptionTimeoutKey);
                    _stageActor.Watch(_partnerRef);

                    switch (_completedBeforeRemoteConnected)
                    {
                        case Status.Failure failure:
                            Log.Warning("Stream already terminated with exception before remote side materialized, failing now.");
                            partner.Tell(new RemoteStreamFailure(failure.Cause.ToString()), Self);
                            _failedWithAwaitingPartnerTermination = failure.Cause;
                            SetKeepGoing(true);
                            break;
                        case Status.Success _:
                            Log.Warning("Stream already completed before remote side materialized, failing now.");
                            partner.Tell(new RemoteStreamCompleted(_remoteCumulativeDemandConsumed), Self);
                            _failedWithAwaitingPartnerTermination = null;
                            SetKeepGoing(true);
                            break;
                    }

                    return true;
                }

                if (Equals(_partnerRef, partner))
                    return true;

                // A second materialization of the same SourceRef (or any other stranger): fail it, but keep serving
                // the partner we're already paired with.
                var ex = new InvalidPartnerActorException(_partnerRef, partner, failureMessage);
                Log.Warning("Rejecting message from illegal partner [{0}]: {1}", partner, ex.Message);
                partner.Tell(new RemoteStreamFailure(ex.Message), Self);
                return false;
            }
        }

        #endregion

        private readonly IActorRef _initialPartnerRef;

        public SinkRefStageImpl(IActorRef initialPartnerRef)
        {
            _initialPartnerRef = initialPartnerRef;
            Shape = new SinkShape<TIn>(Inlet);
        }

        public Inlet<TIn> Inlet { get; } = new("SinkRef.in");
        public override SinkShape<TIn> Shape { get; }
        public override ILogicAndMaterializedValue<Task<ISourceRef<TIn>>> CreateLogicAndMaterializedValue(Attributes inheritedAttributes)
        {
            var promise = TaskEx.NonBlockingTaskCompletionSource<ISourceRef<TIn>>();
            return new LogicAndMaterializedValue<Task<ISourceRef<TIn>>>(new Logic(this, promise, inheritedAttributes), promise.Task);
        }
    }
}

//-----------------------------------------------------------------------
// <copyright file="StreamOfStreams.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using Akka.Event;
using Akka.Pattern;
using Akka.Streams.Actors;
using Akka.Streams.Dsl;
using Akka.Streams.Implementation.Stages;
using Akka.Streams.Stage;
using Akka.Streams.Supervision;
using Akka.Util;
using Akka.Util.Internal;
using Debug = System.Diagnostics.Debug;

namespace Akka.Streams.Implementation.Fusing
{
    /// <summary>
    /// Flattens a stream of source graphs by materializing and merging up to the configured breadth concurrently.
    /// </summary>
    /// <typeparam name="TGraph">The source graph type accepted as input.</typeparam>
    /// <typeparam name="T">The element type emitted by each source graph.</typeparam>
    /// <typeparam name="TMat">The materialized value type of each source graph.</typeparam>
    #nullable enable
    internal sealed class FlattenMerge<TGraph, T, TMat> : GraphStage<FlowShape<TGraph, T>> where TGraph : IGraph<SourceShape<T>, TMat>
    {
        #region internal classes

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly FlattenMerge<TGraph, T, TMat> _stage;
            private readonly Attributes _enclosingAttributes;
            private readonly HashSet<SubSinkInlet<T>> _sources = new();
            private IBuffer<SubSinkInlet<T>>? _q;
            private readonly Action _outHandler;

            public Logic(FlattenMerge<TGraph, T, TMat> stage, Attributes enclosingAttributes) : base(stage.Shape)
            {
                _stage = stage;
                _enclosingAttributes = enclosingAttributes;
                _outHandler = () =>
                {
                    Debug.Assert(_q != null, nameof(_q) + " != null");
                    
                    // could be unavailable due to async input having been executed before this notification
                    if (_q!.NonEmpty && IsAvailable(_stage._out))
                        PushOut();
                };

                SetHandlers(stage._in, stage._out, this);
            }
            public override void OnPush()
            {
                var source = Grab(_stage._in);
                AddSource(source);
                if (ActiveSources < _stage._breadth)
                    TryPull(_stage._in);
            }

            public override void OnUpstreamFinish()
            {
                if (ActiveSources == 0)
                    CompleteStage();
            }

            public override void OnPull()
            {
                Pull(_stage._in);
                SetHandler(_stage._out, _outHandler);
            }

            private int ActiveSources => _sources.Count;

            public override void PreStart()
                => _q = Buffer.Create<SubSinkInlet<T>>(_stage._breadth, Interpreter.Materializer);

            public override void PostStop() => _sources.ForEach(s => s.Cancel());

            private void PushOut()
            {
                Debug.Assert(_q != null, nameof(_q) + " != null");

                var src = _q!.Dequeue();
                Push(_stage._out, src.Grab());
                if (!src.IsClosed)
                    src.Pull();
                else
                    RemoveSource(src);
            }

            private void RemoveSource(SubSinkInlet<T> src)
            {
                var pullSuppressed = ActiveSources == _stage._breadth;
                _sources.Remove(src);

                if (pullSuppressed)
                    TryPull(_stage._in);
                if (ActiveSources == 0 && IsClosed(_stage._in))
                    CompleteStage();
            }

            private void AddSource(IGraph<SourceShape<T>, TMat> source)
            {
                var sinkIn = CreateSubSinkInlet<T>("FlattenMergeSink");
                sinkIn.SetHandler(new LambdaInHandler(
                    onPush: () =>
                    {
                        Debug.Assert(_q != null, nameof(_q) + " != null");
                        
                        if (IsAvailable(_stage._out))
                        {
                            Push(_stage._out, sinkIn.Grab());
                            sinkIn.Pull();
                        }
                        else
                            _q!.Enqueue(sinkIn);
                    },
                    onUpstreamFinish: () =>
                    {
                        if (!sinkIn.IsAvailable)
                            RemoveSource(sinkIn);
                    }));

                sinkIn.Pull();
                _sources.Add(sinkIn);

                var graph = Source.FromGraph(source).To(sinkIn.Sink);
                var attributes = _stage.InitialAttributes.And(_enclosingAttributes);
                Interpreter.SubFusingMaterializer.Materialize(graph, attributes);
            }

            public override string ToString() => $"FlattenMerge({_stage._breadth})";
        }

        #endregion

        private readonly Inlet<TGraph> _in = new("flatten.in");
        private readonly Outlet<T> _out = new("flatten.out");

        private readonly int _breadth;

        /// <summary>
        /// Creates a stage that merges elements from at most <paramref name="breadth"/> materialized sources at once.
        /// </summary>
        /// <param name="breadth">The maximum number of concurrently active sources.</param>
        public FlattenMerge(int breadth)
        {
            _breadth = breadth;

            InitialAttributes = DefaultAttributes.FlattenMerge;
            Shape = new FlowShape<TGraph, T>(_in, _out);
        }

        /// <summary>
        /// The default attributes for the flatten-merge stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; }

        /// <summary>
        /// The flow shape that accepts source graphs and emits their elements.
        /// </summary>
        public override FlowShape<TGraph, T> Shape { get; }

        /// <summary>
        /// Creates stage logic that materializes incoming sources with the enclosing attributes.
        /// </summary>
        /// <param name="enclosingAttributes">Attributes inherited from the enclosing graph.</param>
        /// <returns>The logic that merges elements from active source substreams.</returns>
        protected override GraphStageLogic CreateLogic(Attributes enclosingAttributes) => new Logic(this, enclosingAttributes);

        /// <summary>
        /// Returns a diagnostic representation of this stage.
        /// </summary>
        /// <returns>The stage name and configured breadth.</returns>
        public override string ToString() => $"FlattenMerge({_breadth})";
    }
    #nullable restore

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements in the input stream and emitted tail source.</typeparam>
    internal sealed class PrefixAndTail<T> : GraphStage<FlowShape<T, (IImmutableList<T>, Source<T, NotUsed>)>>
    {
        #region internal classes

        private sealed class Logic : TimerGraphStageLogic, IInHandler, IOutHandler
        {
            private const string SubscriptionTimer = "SubstreamSubscriptionTimer";

            private readonly PrefixAndTail<T> _stage;
            private readonly LambdaOutHandler _subHandler;
            private int _left;
            private ImmutableList<T>.Builder _builder;
            private SubSourceOutlet<T> _tailSource;

            public Logic(PrefixAndTail<T> stage) : base(stage.Shape)
            {
                _stage = stage;
                _left = _stage._count < 0 ? 0 : _stage._count;
                _builder = ImmutableList.CreateBuilder<T>();

                _subHandler = new LambdaOutHandler(onPull: () =>
                {
                    SetKeepGoing(false);
                    CancelTimer(SubscriptionTimer);
                    Pull(_stage._in);
                    _tailSource.SetHandler(new LambdaOutHandler(onPull: () => Pull(_stage._in)));
                });

                SetHandler(_stage._in, this);
                SetHandler(_stage._out, this);
            }

            protected internal override void OnTimer(object timerKey)
            {
                var materializer = ActorMaterializerHelper.Downcast(Interpreter.Materializer);
                var timeoutSettings = materializer.Settings.SubscriptionTimeoutSettings;
                var timeout = timeoutSettings.Timeout;

                switch (timeoutSettings.Mode)
                {
                    case StreamSubscriptionTimeoutTerminationMode.NoopTermination:
                        //do nothing
                        break;
                    case StreamSubscriptionTimeoutTerminationMode.WarnTermination:
                        materializer.Logger.Warning(
                            $"Substream subscription timeout triggered after {timeout} in prefixAndTail({_stage._count}).");
                        break;
                    case StreamSubscriptionTimeoutTerminationMode.CancelTermination:
                        _tailSource.Timeout(timeout);
                        if(_tailSource.IsClosed)
                            CompleteStage();
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }
            }

            private bool IsPrefixComplete => ReferenceEquals(_builder, null);

            private Source<T, NotUsed> OpenSubstream()
            {
                var timeout = ActorMaterializerHelper.Downcast(Interpreter.Materializer).Settings.SubscriptionTimeoutSettings.Timeout;
                _tailSource = new SubSourceOutlet<T>(this, "TailSource");
                _tailSource.SetHandler(_subHandler);
                SetKeepGoing(true);
                ScheduleOnce(SubscriptionTimer, timeout);
                _builder = null;
                return Source.FromGraph(_tailSource.Source);
            }

            public void OnPush()
            {
                if (IsPrefixComplete)
                    _tailSource.Push(Grab(_stage._in));
                else
                {
                    _builder.Add(Grab(_stage._in));
                    _left--;
                    if (_left == 0)
                    {
                        Push(_stage._out, ((IImmutableList<T>) _builder.ToImmutable(), OpenSubstream()));
                        Complete(_stage._out);
                    }
                    else
                        Pull(_stage._in);
                }
            }

            public void OnPull()
            {
                if (_left == 0)
                {
                    Push(_stage._out, ((IImmutableList<T>) ImmutableList<T>.Empty, OpenSubstream()));
                    Complete(_stage._out);
                }
                else
                    Pull(_stage._in);
            }

            public void OnUpstreamFinish()
            {
                if (!IsPrefixComplete)
                {
                    // This handles the unpulled out case as well
                    Emit(_stage._out, ((IImmutableList<T>) _builder.ToImmutable(), Source.Empty<T>()), CompleteStage);
                }
                else
                {
                    if (!_tailSource.IsClosed)
                        _tailSource.Complete();
                    CompleteStage();
                }
            }

            public void OnUpstreamFailure(Exception ex)
            {
                if (IsPrefixComplete)
                {
                    if (!_tailSource.IsClosed)
                        _tailSource.Fail(ex);
                    CompleteStage();
                }
                else
                    FailStage(ex);
            }

            public void OnDownstreamFinish(Exception cause)
            {
                if (!IsPrefixComplete)
                    CancelStage(cause);
                // Otherwise substream is open, ignore
            }
        }

        #endregion

        private readonly int _count;
        private readonly Inlet<T> _in = new("PrefixAndTail.in");
        private readonly Outlet<(IImmutableList<T>, Source<T, NotUsed>)> _out = new("PrefixAndTail.out");

        /// <summary>
        /// Creates a stage that emits up to the first <paramref name="count"/> elements and a source for the remaining stream.
        /// </summary>
        /// <param name="count">The number of elements to include in the prefix; non-positive values produce an empty prefix.</param>
        public PrefixAndTail(int count)
        {
            _count = count;

            Shape = new FlowShape<T, (IImmutableList<T>, Source<T, NotUsed>)>(_in, _out);
        }

        /// <summary>
        /// The default attributes for the prefix-and-tail stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.PrefixAndTail;

        /// <summary>
        /// The flow shape that emits the prefix together with a source for the remaining elements.
        /// </summary>
        public override FlowShape<T, (IImmutableList<T>, Source<T, NotUsed>)> Shape { get; }

        /// <summary>
        /// Creates the prefix collector and tail substream logic.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The logic that collects the prefix and exposes the remaining input as a source.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        /// <summary>
        /// Returns a diagnostic representation of this stage.
        /// </summary>
        /// <returns>The stage name and configured prefix count.</returns>
        public override string ToString() => $"PrefixAndTail({_count})";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements partitioned among substreams.</typeparam>
    /// <typeparam name="TKey">The type of key used to select a substream.</typeparam>
    internal sealed class GroupBy<T, TKey> : GraphStage<FlowShape<T, Source<T, NotUsed>>>
    {
        #region Logic 

        private sealed class Logic : TimerGraphStageLogic, IInHandler, IOutHandler
        {
            private readonly GroupBy<T, TKey> _stage;
            private readonly Dictionary<TKey, SubstreamSource> _activeSubstreams = new();
            private readonly HashSet<TKey> _closedSubstreams = new();
            private readonly HashSet<SubstreamSource> _substreamsJustStarted = new();
            private readonly Lazy<Decider> _decider;
            private TimeSpan _timeout;
            private Option<SubstreamSource> _substreamWaitingToBePushed = Option<SubstreamSource>.None;
            private Option<TKey> _nextElementKey = Option<TKey>.None;
            private Option<T> _nextElementValue = Option<T>.None;
            private long _nextId;
            private int _firstPushCounter;

            public Logic(GroupBy<T, TKey> stage, Attributes inheritedAttributes) : base(stage.Shape)
            {
                _stage = stage;

                _decider = new Lazy<Decider>(() =>
                {
                    var attribute = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                    return attribute != null ? attribute.Decider : Deciders.StoppingDecider;
                });

                SetHandler(_stage.In, this);
                SetHandler(_stage.Out, this);
            }

#nullable enable
            public void OnPush()
            {
                try
                {
                    var element = Grab(_stage.In);
                    var key = _stage._keyFor(element);
                    if (key == null)
                        throw new ArgumentNullException(nameof(key), "Key cannot be null");

                    if (_activeSubstreams.TryGetValue(key, out var substreamSource))
                    {
                        if (substreamSource.IsAvailable)
                            substreamSource.Push(element);
                        else
                        {
                            _nextElementKey = key;
                            _nextElementValue = element;
                        }
                    }
                    else if (_closedSubstreams.Contains(key))
                    {
                        // A remembered key already counts toward the limit and needs no new substream.
                        if (!HasBeenPulled(_stage.In))
                            Pull(_stage.In);
                    }
                    else
                    {
                        if (_stage._maxSubstreams > -1 && _activeSubstreams.Count + _closedSubstreams.Count == _stage._maxSubstreams)
                            throw new TooManySubstreamsOpenException();

                        RunSubstream(key, element);
                    }
                }
                catch (Exception ex)
                {
                    var directive = _decider.Value(ex);
                    if (directive == Directive.Stop)
                        Fail(ex);
                    else if (!HasBeenPulled(_stage.In))
                        Pull(_stage.In);
                }
            }
#nullable restore

            public void OnPull()
            {
                if (_substreamWaitingToBePushed.HasValue)
                {
                    var substreamSource = _substreamWaitingToBePushed.Value;
                    Push(_stage.Out, Source.FromGraph(substreamSource.Source));
                    ScheduleOnce(substreamSource.Key.Value, _timeout);
                    _substreamWaitingToBePushed = Option<SubstreamSource>.None;
                }
                else
                {
                    if (HasNextElement)
                    {
                        var subSubstreamSource = _activeSubstreams[_nextElementKey.Value];
                        if (subSubstreamSource.IsAvailable)
                        {
                            subSubstreamSource.Push(_nextElementValue.Value);
                            ClearNextElement();
                        }
                    }
                    else if (!HasBeenPulled(_stage.In))
                        TryPull(_stage.In);
                }
            }

            public void OnUpstreamFinish()
            {
                if (!TryCompleteAll())
                    SetKeepGoing(true);
            }

            public void OnUpstreamFailure(Exception ex) => Fail(ex);

            public void OnDownstreamFinish(Exception cause)
            {
                if (!TryCancel(cause)) 
                    SetKeepGoing(true);
            }

            private long NextId => ++_nextId;

            private bool HasNextElement => _nextElementKey.HasValue;

            private void ClearNextElement()
            {
                _nextElementKey = Option<TKey>.None;
                _nextElementValue = Option<T>.None;
            }

            private bool TryCompleteAll()
            {
                if (_activeSubstreams.Count == 0 || (!HasNextElement && _firstPushCounter == 0))
                {
                    foreach (var value in _activeSubstreams.Values)
                        value.Complete();
                    CompleteStage();
                    return true;
                }

                return false;
            }

            private bool TryCancel(Exception cause)
            {
                // if there's no active substreams or there's only one but it's not been pushed yet
                if (_activeSubstreams.Count == 0 || (_activeSubstreams.Count == 1 && _substreamWaitingToBePushed.HasValue))
                {
                    CancelStage(cause);
                    return true;
                }

                return false;
            }

            private void Fail(Exception ex)
            {
                foreach (var value in _activeSubstreams.Values)
                    value.Fail(ex);

                FailStage(ex);
            }

            private bool NeedToPull => !(HasBeenPulled(_stage.In) || IsClosed(_stage.In) || HasNextElement || _substreamWaitingToBePushed.HasValue);

            public override void PreStart()
            {
                var settings = ActorMaterializerHelper.Downcast(Interpreter.Materializer).Settings;
                _timeout = settings.SubscriptionTimeoutSettings.Timeout;
            }

            protected internal override void OnTimer(object timerKey)
            {
                var key = (TKey)timerKey;
                if (_activeSubstreams.ContainsKey(key))
                {
                    if (!_stage._allowClosedSubstreamRecreation)
                    {
                        _closedSubstreams.Add(key);
                    }
                    _activeSubstreams.Remove(key);
                    if (IsClosed(_stage.In)) TryCompleteAll();
                }
            }

            private void RunSubstream(TKey key, T value)
            {
                var substreamSource = new SubstreamSource(this, "GroupBySource " + NextId, key, value);
                _activeSubstreams.Add(key, substreamSource);
                _firstPushCounter++;
                if (IsAvailable(_stage.Out))
                {
                    Push(_stage.Out, Source.FromGraph(substreamSource.Source));
                    ScheduleOnce(key, _timeout);
                    _substreamWaitingToBePushed = Option<SubstreamSource>.None;
                }
                else
                {
                    SetKeepGoing(true);
                    _substreamsJustStarted.Add(substreamSource);
                    _substreamWaitingToBePushed = substreamSource;
                }
            }

            private sealed class SubstreamSource : SubSourceOutlet<T>, IOutHandler
            {
                private readonly Logic _logic;
                private Option<T> _firstElement;

                public SubstreamSource(Logic logic, string name, Option<TKey> key, Option<T> firstElement) : base(logic, name)
                {
                    _logic = logic;
                    _firstElement = firstElement;
                    Key = key;

                    SetHandler(this);
                }

                private bool FirstPush => _firstElement.HasValue;

                private bool HasNextForSubSource => _logic.HasNextElement && _logic._nextElementKey.Equals(Key);

                public Option<TKey> Key { get; }

                private void CompleteSubStream()
                {
                    Complete();
                    _logic._activeSubstreams.Remove(Key.Value);
                    if (!_logic._stage._allowClosedSubstreamRecreation) _logic._closedSubstreams.Add(Key.Value);
                }

                private void TryCompleteHandler()
                {
                    if (_logic.IsClosed(_logic._stage.In) && !HasNextForSubSource)
                    {
                        CompleteSubStream();
                        _logic.TryCompleteAll();
                    }
                }

                public void OnPull()
                {
                    _logic.CancelTimer(Key.Value);
                    if (FirstPush)
                    {
                        _logic._firstPushCounter--;
                        Push(_firstElement.Value);
                        _firstElement = Option<T>.None;
                        _logic._substreamsJustStarted.Remove(this);
                        if(_logic._substreamsJustStarted.Count == 0)
                            _logic.SetKeepGoing(false);
                    }
                    else if (HasNextForSubSource)
                    {
                        Push(_logic._nextElementValue.Value);
                        _logic.ClearNextElement();
                    }
                    else if (_logic.NeedToPull)
                        _logic.Pull(_logic._stage.In);

                    TryCompleteHandler();
                }

                public void OnDownstreamFinish(Exception cause)
                {
                    if(_logic.HasNextElement && _logic._nextElementKey.Equals(Key)) _logic.ClearNextElement();
                    if (FirstPush) _logic._firstPushCounter--;
                    CompleteSubStream();
                    if (_logic.IsClosed(_logic._stage.Out)) _logic.TryCancel(cause);
                    if (_logic.IsClosed(_logic._stage.In)) _logic.TryCompleteAll(); 
                    else if (_logic.NeedToPull) _logic.Pull(_logic._stage.In);
                }
            }
        }

        #endregion

        private readonly int _maxSubstreams;
        private readonly Func<T, TKey> _keyFor;
        private readonly bool _allowClosedSubstreamRecreation;

        /// <summary>
        /// Creates a stage that routes each element to a substream selected by its key.
        /// </summary>
        /// <param name="maxSubstreams">The maximum number of active substreams plus remembered closed keys; exceeding it is handled by the supervision strategy. Closed keys are not remembered when <paramref name="allowClosedSubstreamRecreation"/> is enabled. Use -1 for no limit.</param>
        /// <param name="keyFor">Computes the key for each element</param>
        /// <param name="allowClosedSubstreamRecreation">Enables recreation of already closed substreams if elements with their corresponding keys arrive after completion</param>
        public GroupBy(int maxSubstreams, Func<T, TKey> keyFor, bool allowClosedSubstreamRecreation = false)
        {
            _maxSubstreams = maxSubstreams;
            _keyFor = keyFor;
            _allowClosedSubstreamRecreation = allowClosedSubstreamRecreation;

            Shape = new FlowShape<T, Source<T, NotUsed>>(In, Out);
        }

        private Inlet<T> In { get; } = new("GroupBy.in");

        private Outlet<Source<T, NotUsed>> Out { get; } = new("GroupBy.out");

        /// <summary>
        /// The default attributes for the group-by stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.GroupBy;

        /// <summary>
        /// The flow shape that emits a source whenever a keyed substream is opened.
        /// </summary>
        public override FlowShape<T, Source<T, NotUsed>> Shape { get; }

        /// <summary>
        /// Creates stage logic that groups elements using the inherited supervision strategy.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>The logic that creates and feeds keyed substreams.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns the stage name.
        /// </summary>
        /// <returns>The string "GroupBy".</returns>
        public override string ToString() => "GroupBy";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal static class Split
    {
        /// <summary>
        /// Specifies whether a matching element starts a new substream or ends the current one.
        /// </summary>
        internal enum SplitDecision
        {
            /// <summary>
            /// Starts a new substream with the element that matched the predicate.
            /// </summary>
            SplitBefore,
            /// <summary>
            /// Ends the current substream with the element that matched the predicate.
            /// </summary>
            SplitAfter
        }

        /// <summary>
        /// Creates a flow that starts a new substream before each element matching the predicate.
        /// </summary>
        /// <typeparam name="T">The type of elements in the input and substreams.</typeparam>
        /// <param name="p">The predicate that selects boundaries and whose matching element begins the next substream.</param>
        /// <param name="substreamCancelStrategy">Whether cancellation propagates upstream or the remainder of the current segment is drained before later segments are processed.</param>
        /// <returns>A graph that emits a source for each segment delimited by matching elements.</returns>
        public static IGraph<FlowShape<T, Source<T, NotUsed>>, NotUsed> When<T>(Func<T, bool> p, SubstreamCancelStrategy substreamCancelStrategy) => new Split<T>(SplitDecision.SplitBefore, p, substreamCancelStrategy);


        /// <summary>
        /// Creates a flow that ends the current substream with each element matching the predicate.
        /// </summary>
        /// <typeparam name="T">The type of elements in the input and substreams.</typeparam>
        /// <param name="p">The predicate that selects the final element of each segment.</param>
        /// <param name="substreamCancelStrategy">Whether cancellation propagates upstream or the remainder of the current segment is drained before later segments are processed.</param>
        /// <returns>A graph that emits a source for each segment ending in a matching element.</returns>
        public static IGraph<FlowShape<T, Source<T, NotUsed>>, NotUsed> After<T>(Func<T, bool> p, SubstreamCancelStrategy substreamCancelStrategy) => new Split<T>(SplitDecision.SplitAfter, p, substreamCancelStrategy);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements in the input and emitted substreams.</typeparam>
    internal sealed class Split<T> : GraphStage<FlowShape<T, Source<T, NotUsed>>>
    {
        #region internal classes

        private sealed class Logic : TimerGraphStageLogic, IInHandler, IOutHandler
        {
            #region internal classes 

            private sealed class SubstreamHandler : InAndOutHandler
            {
                private readonly Logic _logic;
                private readonly Inlet<T> _inlet;
                private readonly Split.SplitDecision _decision;
                private bool _willCompleteAfterInitialElement;

                public SubstreamHandler(Logic logic)
                {
                    _logic = logic;
                    _inlet = logic._stage._in;
                    _decision = _logic._stage._decision;
                }

                public bool HasInitialElement => FirstElement.HasValue;

                public Option<T> FirstElement { private get; set; }

                // Substreams are always assumed to be pushable position when we enter this method
                private void CloseThis(SubstreamHandler handler, T currentElem)
                {
                    if (_decision == Split.SplitDecision.SplitAfter)
                    {
                        if (!_logic._substreamCancelled)
                        {
                            _logic._substreamSource.Push(currentElem);
                            _logic._substreamSource.Complete();
                        }
                    }
                    else if (_decision == Split.SplitDecision.SplitBefore)
                    {
                        handler.FirstElement = currentElem;
                        if (!_logic._substreamCancelled)
                            _logic._substreamSource.Complete();
                    }
                }

                public override void OnPull()
                {
                    _logic.CancelTimer(SubscriptionTimer);

                    if (HasInitialElement)
                    {
                        _logic._substreamSource.Push(FirstElement.Value);
                        FirstElement = Option<T>.None;
                        _logic.SetKeepGoing(false);

                        if (_willCompleteAfterInitialElement)
                        {
                            _logic._substreamSource.Complete();
                            _logic.CompleteStage();
                        }
                    }
                    else
                        _logic.Pull(_inlet);
                }

                public override void OnDownstreamFinish(Exception cause)
                {
                    _logic._substreamCancelled = true;
                    if (_logic.IsClosed(_inlet) || _logic._stage._propagateSubstreamCancel)
                    {
                        _logic.CancelStage(cause);
                    }
                    else
                    {
                        // Start draining
                        if (!_logic.HasBeenPulled(_inlet))
                        {
                            _logic.Pull(_inlet);
                        }
                    }
                }

                public override void OnPush()
                {
                    var elem = _logic.Grab(_inlet);
                    try
                    {
                        if (_logic._stage._predicate(elem))
                        {
                            var handler = new SubstreamHandler(_logic);
                            CloseThis(handler, elem);
                            if(_decision == Split.SplitDecision.SplitBefore)
                                _logic.HandOver(handler);
                            else
                            {
                                _logic._substreamSource = null;
                                _logic.SetHandler(_inlet, _logic);
                                _logic.Pull(_inlet);
                            }
                        }
                        else
                        {
                            // Drain into the void
                            if (_logic._substreamCancelled)
                                _logic.Pull(_inlet);
                            else
                                _logic._substreamSource.Push(elem);
                        }
                    }
                    catch (Exception ex)
                    {
                        OnUpstreamFailure(ex);
                    }
                }

                public override void OnUpstreamFinish()
                {
                    if (HasInitialElement)
                        _willCompleteAfterInitialElement = true;
                    else
                    {
                        _logic._substreamSource.Complete();
                        _logic.CompleteStage();
                    }
                }

                public override void OnUpstreamFailure(Exception ex)
                {
                    _logic._substreamSource.Fail(ex);
                    _logic.FailStage(ex);
                }
            }

            #endregion

            private const string SubscriptionTimer = "SubstreamSubscriptionTimer";

            private TimeSpan _timeout;
            private SubSourceOutlet<T> _substreamSource;
            private bool _substreamWaitingToBePushed;
            private bool _substreamCancelled;
            private readonly Split<T> _stage;

            public Logic(Split<T> stage) : base(stage.Shape)
            {
                _stage = stage;
                SetHandler(stage._out, this);
                // initial input handler
                SetHandler(stage._in, this);
            }

            public void OnPush()
            {
                var handler = new SubstreamHandler(this);
                var elem = Grab(_stage._in);

                if (_stage._decision == Split.SplitDecision.SplitAfter && _stage._predicate(elem))
                    Push(_stage._out, Source.Single(elem));
                // Next pull will come from the next substream that we will open
                else
                    handler.FirstElement = elem;

                HandOver(handler);
            }

            public void OnUpstreamFinish() => CompleteStage();

            public void OnUpstreamFailure(Exception e) => FailStage(e);

            public void OnPull()
            {
                if (_substreamSource == null)
                {
                    //can be already pulled from substream in case split after
                    if (!HasBeenPulled(_stage._in))
                        Pull(_stage._in);
                }
                else if (_substreamWaitingToBePushed)
                    PushSubstreamSource();
            }

            public void OnDownstreamFinish(Exception cause)
            {
                // If the substream is already cancelled or it has not been handed out, we can go away
                if (_substreamSource == null || _substreamWaitingToBePushed || _substreamCancelled)
                    CancelStage(cause);
            }

            public override void PreStart()
            {
                var settings = ActorMaterializerHelper.Downcast(Interpreter.Materializer).Settings;
                _timeout = settings.SubscriptionTimeoutSettings.Timeout;
            }

            private void HandOver(SubstreamHandler handler)
            {
                if (IsClosed(_stage._out))
                    CompleteStage();
                else
                {
                    _substreamSource = new SubSourceOutlet<T>(this, "SplitSource");
                    _substreamSource.SetHandler(handler);
                    _substreamCancelled = false;
                    SetHandler(_stage._in, handler);
                    SetKeepGoing(handler.HasInitialElement);

                    if (IsAvailable(_stage._out))
                    {
                        if(_stage._decision == Split.SplitDecision.SplitBefore || handler.HasInitialElement)
                            PushSubstreamSource();
                        else
                            Pull(_stage._in);
                    }
                    else
                        _substreamWaitingToBePushed = true;
                }
            }

            private void PushSubstreamSource()
            {
                Push(_stage._out, Source.FromGraph(_substreamSource.Source));
                ScheduleOnce(SubscriptionTimer, _timeout);
                _substreamWaitingToBePushed = false;
            }

            protected internal override void OnTimer(object timerKey) => _substreamSource.Timeout(_timeout);
        }

        #endregion

        private readonly Inlet<T> _in = new("Split.in");
        private readonly Outlet<Source<T, NotUsed>> _out = new("Split.out");

        private readonly Split.SplitDecision _decision;
        private readonly Func<T, bool> _predicate;
        private readonly bool _propagateSubstreamCancel;

        /// <summary>
        /// Creates a stage that splits the input into substreams at matching elements.
        /// </summary>
        /// <param name="decision">Whether a matching element starts the next substream or ends the current substream.</param>
        /// <param name="predicate">The predicate that identifies substream boundaries.</param>
        /// <param name="substreamCancelStrategy">Whether cancellation propagates upstream or the remainder of the current segment is drained before later segments are processed.</param>
        public Split(Split.SplitDecision decision, Func<T, bool> predicate, SubstreamCancelStrategy substreamCancelStrategy)
        {
            _decision = decision;
            _predicate = predicate;
            _propagateSubstreamCancel = substreamCancelStrategy == SubstreamCancelStrategy.Propagate;

            Shape = new FlowShape<T, Source<T, NotUsed>>(_in, _out);
        }

        /// <summary>
        /// The flow shape that emits a source for each split segment.
        /// </summary>
        public override FlowShape<T, Source<T, NotUsed>> Shape { get; }

        /// <summary>
        /// Creates the logic that detects boundaries and manages each substream.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The logic that emits and feeds split substreams.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        /// <summary>
        /// Returns the stage name.
        /// </summary>
        /// <returns>The string "Split".</returns>
        public override string ToString() => "Split";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal static class SubSink
    {
        internal interface IState
        {
        }

        /// <summary>
        /// Not yet materialized and no command has been scheduled
        /// </summary>
        internal sealed class Uninitialized : IState
        {
            public static readonly Uninitialized Instance = new();

            private Uninitialized()
            {
            }
        }

        /// <summary>
        /// A command was scheduled before materialization
        /// </summary>
        internal abstract class CommandScheduledBeforeMaterialization : IState
        {
            protected CommandScheduledBeforeMaterialization(ICommand command)
            {
                Command = command;
            }

            public ICommand Command { get; }
        }

        /// <summary>
        /// A RequestOne command was scheduled before materialization
        /// </summary>
        internal sealed class RequestOneScheduledBeforeMaterialization : CommandScheduledBeforeMaterialization
        {
            public static readonly RequestOneScheduledBeforeMaterialization Instance = new(RequestOne.Instance);

            private RequestOneScheduledBeforeMaterialization(ICommand command) : base(command)
            {
            }
        }

        /// <summary>
        /// A Cancel command was scheduled before materialization
        /// </summary>
        internal sealed class CancelScheduledBeforeMaterialization : CommandScheduledBeforeMaterialization
        {
            public CancelScheduledBeforeMaterialization(Exception cause) : base(new Cancel(cause))
            {
            }
        }

        /*
         Steady state: sink has been materialized, commands can be delivered through the callback 
         Represented in unwrapped form as AsyncCallback[Command] directly to prevent a level of indirection
         case class Materialized(callback: AsyncCallback[Command]) extends State
        */

        internal interface ICommand
        {
        }

        internal sealed class RequestOne : ICommand
        {
            public static readonly RequestOne Instance = new();

            private RequestOne()
            {
            }
        }

        internal sealed class Cancel : ICommand
        {
            public Cancel(Exception cause)
            {
                Cause = cause;
            }

            public Exception Cause { get; }
        }
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal sealed class SubSink<T> : GraphStage<SinkShape<T>>
    {
        #region internal classes

        // Preserve value elements without boxing them into OnNext.Element.
        internal sealed class TypedOnNext : IActorSubscriberMessage
        {
            public readonly T Element;

            public TypedOnNext(T element) => Element = element;
        }

        private sealed class Logic : InGraphStageLogic
        {
            private readonly SubSink<T> _stage;

            public Logic(SubSink<T> stage) : base(stage.Shape)
            {
                _stage = stage;

                SetHandler(stage._in, this);
            }

            public override void OnPush()
            {
                var element = Grab(_stage._in);
                _stage._externalCallback(typeof(T).IsValueType
                    ? new TypedOnNext(element)
                    : new OnNext(element));
            }

            public override void OnUpstreamFinish() => _stage._externalCallback(OnComplete.Instance);

            public override void OnUpstreamFailure(Exception e) => _stage._externalCallback(new OnError(e));

            private void SetCallback(Action<SubSink.ICommand> callback)
            {
                var status = _stage._status;
                switch (status.Value)
                {
                    case SubSink.Uninitialized _:
                        if(!status.CompareAndSet(SubSink.Uninitialized.Instance, /* Materialized */ GetAsyncCallback(callback)))
                            SetCallback(callback);
                        break;
                    case SubSink.CommandScheduledBeforeMaterialization command:
                        if (status.CompareAndSet(command, /* Materialized */ GetAsyncCallback(callback)))
                        {
                            // between those two lines a new command might have been scheduled, but that will go through the
                            // async interface, so that the ordering is still kept
                            callback(command.Command);
                        }
                        else
                            SetCallback(callback);
                        break;
                    case Action<SubSink.ICommand> _: /* Materialized */
                        FailStage(new IllegalStateException("Substream Source cannot be materialized more than once"));
                        break;
                }
            }

            public override void PreStart()
            {
                SetCallback(command =>
                {
                    if (command is SubSink.RequestOne)
                        TryPull(_stage._in);
                    else if (command is SubSink.Cancel)
                        CompleteStage();
                });
            }
        }

        #endregion

        private readonly Inlet<T> _in = new("SubSink.in");
        private readonly AtomicReference<object> _status = new(SubSink.Uninitialized.Instance);
        private readonly string _name;
        private readonly Action<IActorSubscriberMessage> _externalCallback;

        /// <summary>
        /// Creates a sink stage that forwards upstream elements and termination signals to a callback.
        /// </summary>
        /// <param name="name">The name used to set the stage name and attributes.</param>
        /// <param name="externalCallback">The callback that receives upstream element, completion, and failure signals.</param>
        public SubSink(string name, Action<IActorSubscriberMessage> externalCallback)
        {
            _name = name;
            _externalCallback = externalCallback;

            InitialAttributes = Attributes.CreateName($"SubSink({name})");
            Shape = new SinkShape<T>(_in);
        }

        /// <summary>
        /// The stage name derived from the constructor argument.
        /// </summary>
        protected override Attributes InitialAttributes { get; }

        /// <summary>
        /// The sink shape that receives substream elements.
        /// </summary>
        public override SinkShape<T> Shape { get; }

        /// <summary>
        /// Requests one element from the materialized substream, or records one pending request until materialization.
        /// </summary>
        /// <exception cref="IllegalStateException">Thrown if another command is already pending before materialization.</exception>
        public void PullSubstream() => DispatchCommand(SubSink.RequestOneScheduledBeforeMaterialization.Instance);

        /// <summary>
        /// Completes the materialized sink on cancellation, or records one pending cancel until materialization. The cause is not propagated as a stage failure.
        /// </summary>
        /// <param name="cause">The cause carried by the cancellation command.</param>
        /// <exception cref="IllegalStateException">Thrown if a cancel command is already pending before materialization. A pending pull may be replaced by this cancellation.</exception>
        public void CancelSubstream(Exception cause) => DispatchCommand(new SubSink.CancelScheduledBeforeMaterialization(cause));

        private void DispatchCommand(SubSink.CommandScheduledBeforeMaterialization newState)
        {
            switch (_status.Value)
            {
                case Action<SubSink.ICommand> callback: callback(newState.Command); break;
                case SubSink.Uninitialized _:
                    if(!_status.CompareAndSet(SubSink.Uninitialized.Instance, newState))
                        DispatchCommand(newState); // changed to materialized in the meantime
                    break;
                case SubSink.RequestOneScheduledBeforeMaterialization _ when newState is SubSink.CancelScheduledBeforeMaterialization:
                    // cancellation is allowed to replace pull
                    if(!_status.CompareAndSet(SubSink.RequestOneScheduledBeforeMaterialization.Instance, newState))
                        DispatchCommand(SubSink.RequestOneScheduledBeforeMaterialization.Instance);
                    break;
                case SubSink.CommandScheduledBeforeMaterialization command:
                    throw new IllegalStateException($"{newState.Command} on subsink is illegal when {command.Command} is still pending");
            }
        }

        /// <summary>
        /// Creates sink logic that forwards upstream elements and termination signals to the external callback, and applies pending pull or cancel commands.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The logic that receives the substream elements.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        /// <summary>
        /// Returns the configured stage name.
        /// </summary>
        /// <returns>The name supplied to the constructor.</returns>
        public override string ToString() => _name;
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements emitted by the substream source.</typeparam>
    #nullable enable
    internal sealed class SubSource<T> : GraphStage<SourceShape<T>>
    {
        #region internal classes 

        // Keep value elements inside the callback message instead of boxing them into OnNext.Element.
        // Reference elements continue to use the existing actor-subscriber message.
        private sealed class TypedOnNext : IActorSubscriberMessage
        {
            public readonly T Element;

            public TypedOnNext(T element) => Element = element;
        }

        private sealed class Logic : OutGraphStageLogic
        {
            private readonly SubSource<T> _stage;

            public Logic(SubSource<T> stage) : base(stage.Shape)
            {
                _stage = stage;

                SetHandler(stage._out, this);
            }

            public override void OnPull() => _stage.ExternalCallback(SubSink.RequestOne.Instance);

            public override void OnDownstreamFinish(Exception cause) => _stage.ExternalCallback(new SubSink.Cancel(cause));

            private void SetCallback(Action<IActorSubscriberMessage> callback)
            {
                // Single atomic operation that both attempts the change AND returns the previous value
                var previous = _stage._status.CompareExchange(null, callback);
                
                switch (previous)
                {
                    case null:
                        return; // Success - we set the callback, previous was null
                    // CompareExchange failed - handle the different states based on what was actually there
                    case OnComplete:
                        CompleteStage();
                        break;
                    case OnError error:
                        FailStage(error.Cause);
                        break;
                    case Action<IActorSubscriberMessage>:
                        FailStage(new IllegalStateException("Substream Source cannot be materialized more than once"));
                        break;
                    default:
                        // Unexpected state - should not happen but be safe
                        FailStage(new IllegalStateException($"Substream Source cannot be materialized more than once - found [{previous}]"));
                        break;
                }
            }

            public override void PreStart()
            {
                var ourOwnCallback = GetAsyncCallback<IActorSubscriberMessage>(msg =>
                {
                    switch (msg)
                    {
                        case OnComplete:
                            CompleteStage();
                            break;
                        case OnError error:
                            FailStage(error.Cause);
                            break;
                        case OnNext next:
                            Push(_stage._out, (T) next.Element);
                            break;
                        case TypedOnNext typed:
                            Push(_stage._out, typed.Element);
                            break;
                    }
                });
                SetCallback(ourOwnCallback);
            }
        }

        #endregion

        private readonly string _name;
        private readonly Outlet<T> _out = new("SubSource.out");
        private readonly AtomicReference<object?> _status = new();

        /// <summary>
        /// Creates a source stage that forwards downstream demand and cancellation to its owner.
        /// </summary>
        /// <param name="name">The name used to set the stage name and attributes.</param>
        /// <param name="externalCallback">The callback that receives pull and cancellation commands.</param>
        public SubSource(string name, Action<SubSink.ICommand> externalCallback)
        {
            _name = name;

            Shape = new SourceShape<T>(_out);
            InitialAttributes = Attributes.CreateName($"SubSource({name})");
            ExternalCallback = externalCallback;
        }

        /// <summary>
        /// The source shape that emits substream elements.
        /// </summary>
        public override SourceShape<T> Shape { get; }

        /// <summary>
        /// The stage name derived from the constructor argument.
        /// </summary>
        protected override Attributes InitialAttributes { get; }

        /// <summary>
        /// The callback used to deliver pull and cancellation commands to the substream owner.
        /// </summary>
        internal Action<SubSink.ICommand> ExternalCallback { get; }

        /// <summary>
        /// Sends an element to the materialized substream source.
        /// </summary>
        /// <param name="elem">The element to send.</param>
        /// <exception cref="IllegalStateException">Thrown when the source has not been materialized.</exception>
        public void PushSubstream(T elem)
        {
            var s = _status.Value;
            var f = s as Action<IActorSubscriberMessage>;

            if (f == null)
                throw new IllegalStateException("cannot push to uninitialized substream");
            if (typeof(T).IsValueType)
                f(new TypedOnNext(elem));
            else
                f(new OnNext(elem!));
        }

        /// <summary>
        /// Completes the substream, recording completion if the source is not yet materialized.
        /// </summary>
        public void CompleteSubstream()
        {
            var s = _status.Value;
            var f = s as Action<IActorSubscriberMessage>;

            if (f != null)
                f(OnComplete.Instance);
            else if (!_status.CompareAndSet(null, OnComplete.Instance))
                ((Action<IActorSubscriberMessage>) _status.Value!)(OnComplete.Instance);
        }

        /// <summary>
        /// Fails the substream, recording the failure if the source is not yet materialized.
        /// </summary>
        /// <param name="ex">The failure cause.</param>
        public void FailSubstream(Exception ex)
        {
            var s = _status.Value;
            var f = s as Action<IActorSubscriberMessage>;
            var failure = new OnError(ex);

            if (f != null)
                f(failure);
            else if (!_status.CompareAndSet(null, failure))
                ((Action<IActorSubscriberMessage>) _status.Value!)(failure);
        }

        /// <summary>
        /// Fails a source that has not been materialized before its subscription timeout.
        /// </summary>
        /// <param name="d">The timeout duration included in the failure message.</param>
        /// <returns><c>true</c> if the timeout failure was recorded before materialization.</returns>
        public bool Timeout(TimeSpan d) => _status.CompareAndSet(null, new OnError(new SubscriptionTimeoutException($"Substream Source has not been materialized in {d}")));

        /// <summary>
        /// Creates the logic that emits callback messages as stream signals.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The logic for the substream source.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        /// <summary>
        /// Returns the configured stage name.
        /// </summary>
        /// <returns>The name supplied to the constructor.</returns>
        public override string ToString() => _name;
    }
    #nullable restore
}

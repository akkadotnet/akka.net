//-----------------------------------------------------------------------
// <copyright file="Ops.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using System.Threading.Tasks.Sources;
using Akka.Annotations;
using Akka.Event;
using Akka.Pattern;
using Akka.Streams.Dsl;
using Akka.Streams.Implementation.Stages;
using Akka.Streams.Stage;
using Akka.Streams.Supervision;
using Akka.Streams.Util;
using Akka.Util;
using Akka.Util.Internal;
using Debug = System.Diagnostics.Debug;
using Decider = Akka.Streams.Supervision.Decider;
using Directive = Akka.Streams.Supervision.Directive;

namespace Akka.Streams.Implementation.Fusing
{
    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="TIn">The type of input elements passed to the mapping function.</typeparam>
    /// <typeparam name="TOut">The type of elements produced by the mapping function.</typeparam>
    [InternalApi]
    public sealed class Select<TIn, TOut> : GraphStage<FlowShape<TIn, TOut>>
    {
        #region Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly Select<TIn, TOut> _stage;
            private readonly Decider _decider;

            public Logic(Select<TIn, TOut> stage, Attributes inheritedAttributes) : base(stage.Shape)
            {
                _stage = stage;
                var attr = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                _decider = attr != null ? attr.Decider : Deciders.StoppingDecider;

                SetHandlers(stage.In, stage.Out, this);
            }

            public override void OnPush()
            {
                try
                {
                    Push(_stage.Out, _stage._func(Grab(_stage.In)));
                }
                catch (Exception ex)
                {
                    if (_decider(ex) == Directive.Stop)
                        FailStage(ex);
                    else
                        Pull(_stage.In);
                }
            }

            public override void OnPull() => Pull(_stage.In);
        }

        #endregion

        private readonly Func<TIn, TOut> _func;

        /// <summary>
        /// Creates a stage that maps each input element with the supplied function.
        /// </summary>
        /// <param name="func">The function applied to each input element.</param>
        public Select(Func<TIn, TOut> func)
        {
            _func = func;

            Shape = new FlowShape<TIn, TOut>(In, Out);
        }

        /// <summary>
        /// The default attributes for the select stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.Select;

        /// <summary>
        /// The inlet that accepts elements to map.
        /// </summary>
        public Inlet<TIn> In { get; } = new("Select.in");

        /// <summary>
        /// The outlet that emits mapped elements.
        /// </summary>
        public Outlet<TOut> Out { get; } = new("Select.out");

        /// <summary>
        /// The flow shape connecting the input and output ports.
        /// </summary>
        public override FlowShape<TIn, TOut> Shape { get; }

        /// <summary>
        /// Creates stage logic that applies the mapping function under the inherited supervision strategy.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>Logic that emits an output when mapping succeeds and handles mapping failures according to supervision.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "Select";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements tested by the predicate.</typeparam>
    [InternalApi]
    public sealed class Where<T> : SimpleLinearGraphStage<T>
    {
        #region Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly Where<T> _stage;
            private readonly Decider _decider;

            public Logic(Where<T> stage, Attributes inheritedAttributes) : base(stage.Shape)
            {
                _stage = stage;
                var attr = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                _decider = attr != null ? attr.Decider : Deciders.StoppingDecider;

                SetHandler(stage.Inlet, this);
                SetHandler(stage.Outlet, this);
            }
            public override void OnPush()
            {
                try
                {
                    var element = Grab(_stage.Inlet);
                    if (_stage._predicate(element))
                        Push(_stage.Outlet, element);
                    else
                        Pull(_stage.Inlet);
                }
                catch (Exception ex)
                {
                    if (_decider(ex) == Directive.Stop)
                        FailStage(ex);
                    else
                        Pull(_stage.Inlet);
                }
            }

            public override void OnPull() => Pull(_stage.Inlet);

            public override string ToString() => "WhereLogic";
        }

        #endregion

        private readonly Predicate<T> _predicate;

        /// <summary>
        /// Creates a stage that passes through elements for which the predicate returns true.
        /// </summary>
        /// <param name="predicate">The predicate that selects elements to pass through.</param>
        public Where(Predicate<T> predicate)
        {
            _predicate = predicate;
        }

        /// <summary>
        /// Creates stage logic that evaluates the predicate under the inherited supervision strategy.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>The logic that passes through elements for which the predicate returns true.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "Where";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements tested and emitted by this stage.</typeparam>
    [InternalApi]
    public sealed class TakeWhile<T> : SimpleLinearGraphStage<T>
    {
        #region Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly TakeWhile<T> _stage;
            private readonly Decider _decider;

            public Logic(TakeWhile<T> stage, Attributes inheritedAttributes) : base(stage.Shape)
            {
                _stage = stage;
                var attr = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                _decider = attr != null ? attr.Decider : Deciders.StoppingDecider;

                SetHandler(stage.Outlet, this);
                SetHandler(stage.Inlet, this);
            }

            public override void OnPush()
            {
                try
                {
                    var element = Grab(_stage.Inlet);
                    if (_stage._predicate(element))
                        Push(_stage.Outlet, element);
                    else
                    {
                        if (_stage._inclusive)
                            Push(_stage.Outlet, element);

                        CompleteStage();
                    }
                }
                catch (Exception ex)
                {
                    if (_decider(ex) == Directive.Stop)
                        FailStage(ex);
                    else
                        Pull(_stage.Inlet);
                }
            }

            public override void OnPull() => Pull(_stage.Inlet);

            public override string ToString() => "TakeWhileLogic";
        }

        #endregion

        private readonly Predicate<T> _predicate;
        private readonly bool _inclusive;

        /// <summary>
        /// Creates a stage that completes when the predicate first returns false.
        /// </summary>
        /// <param name="predicate">The predicate that determines whether to continue emitting elements.</param>
        /// <param name="inclusive">Whether to emit the first element for which the predicate returns false before completing.</param>
        public TakeWhile(Predicate<T> predicate, bool inclusive)
        {
            _inclusive = inclusive;
            _predicate = predicate;
        }

        /// <summary>
        /// The default attributes for the take-while stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.TakeWhile;

        /// <summary>
        /// Creates logic that evaluates the predicate under the inherited supervision strategy.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>The logic that emits elements until the predicate returns false.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "TakeWhile";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements tested and emitted by this stage.</typeparam>
    [InternalApi]
    public sealed class SkipWhile<T> : SimpleLinearGraphStage<T>
    {
        #region Logic

        private sealed class Logic : SupervisedGraphStageLogic, IInHandler, IOutHandler
        {
            private readonly SkipWhile<T> _stage;

            public Logic(SkipWhile<T> stage, Attributes inheritedAttributes) : base(inheritedAttributes, stage.Shape)
            {
                _stage = stage;

                SetHandler(stage.Inlet, this);
                SetHandler(stage.Outlet, this);
            }

            public void OnPush()
            {
                var element = Grab(_stage.Inlet);
                var result = WithSupervision(() => _stage._predicate(element));
                if (result.HasValue)
                {
                    if (result.Value)
                        Pull(_stage.Inlet);
                    else
                    {
                        Push(_stage.Outlet, element);
                        SetHandler(_stage.Inlet, onPush: () => Push(_stage.Outlet, Grab(_stage.Inlet)));
                    }
                }
            }

            public void OnUpstreamFinish() => CompleteStage();

            public void OnUpstreamFailure(Exception e) => FailStage(e);

            public void OnPull() => Pull(_stage.Inlet);

            public void OnDownstreamFinish(Exception cause) => InternalOnDownstreamFinish(cause);

            protected override void OnResume(Exception ex)
            {
                if (!HasBeenPulled(_stage.Inlet))
                    Pull(_stage.Inlet);
            }
        }

        #endregion

        private readonly Predicate<T> _predicate;

        /// <summary>
        /// Creates a stage that discards elements while the predicate returns true, then passes through the rest.
        /// </summary>
        /// <param name="predicate">The predicate that determines which initial elements to discard.</param>
        public SkipWhile(Predicate<T> predicate) : base("SkipWhile")
        {
            _predicate = predicate;
        }

        /// <summary>
        /// The default attributes for the skip-while stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.SkipWhile;

        /// <summary>
        /// Creates logic that evaluates the predicate under the inherited supervision strategy.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>The logic that discards matching initial elements and then passes through subsequent elements.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "SkipWhile";
    }

    /// <summary>
    /// Base logic that applies the inherited stream supervision strategy to operations that can throw.
    /// </summary>
    [InternalApi]
    public abstract class SupervisedGraphStageLogic : GraphStageLogic
    {
        private readonly Lazy<Decider> _decider;

        /// <summary>
        /// Creates logic that obtains its decider from the inherited attributes.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes containing the optional supervision strategy.</param>
        /// <param name="shape">The shape handled by this stage logic.</param>
        protected SupervisedGraphStageLogic(Attributes inheritedAttributes, Shape shape) : base(shape)
        {
            _decider = new Lazy<Decider>(() =>
            {
                var attr = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                return attr != null ? attr.Decider : Deciders.StoppingDecider;
            });
        }

        /// <summary>
        /// Executes a function and applies the configured supervision directive if it throws.
        /// </summary>
        /// <typeparam name="T">The result type of the function.</typeparam>
        /// <param name="function">The operation to execute under supervision.</param>
        /// <exception cref="ArgumentOutOfRangeException">Thrown if the decider returns an unsupported directive.</exception>
        /// <returns>The function result when it succeeds, or no value after the decider handles an exception.</returns>
        protected Option<T> WithSupervision<T>(Func<T> function)
        {
            try
            {
                return function();
            }
            catch (Exception ex)
            {
                switch (_decider.Value(ex))
                {
                    case Directive.Stop:
                        OnStop(ex);
                        break;
                    case Directive.Resume:
                        OnResume(ex);
                        break;
                    case Directive.Restart:
                        OnRestart(ex);
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }
                return Option<T>.None;
            }
        }

        /// <summary>
        /// Handles a restart directive; by default, delegates to <see cref="OnResume"/>.
        /// </summary>
        /// <param name="ex">The exception that triggered the directive.</param>
        protected virtual void OnRestart(Exception ex) => OnResume(ex);

        /// <summary>
        /// Handles a resume directive. The base implementation takes no action.
        /// </summary>
        /// <param name="ex">The exception that triggered the directive.</param>
        protected virtual void OnResume(Exception ex)
        {
        }

        /// <summary>
        /// Handles a stop directive by failing the stage with the triggering exception.
        /// </summary>
        /// <param name="ex">The exception that triggered the directive.</param>
        protected virtual void OnStop(Exception ex) => FailStage(ex);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="TIn">The type of input elements inspected by the collector.</typeparam>
    /// <typeparam name="TOut">The type of defined values emitted by the collector.</typeparam>
    [InternalApi]
    public sealed class Collect<TIn, TOut> : GraphStage<FlowShape<TIn, TOut>>
    {
        #region Logic

        private sealed class Logic : SupervisedGraphStageLogic, IInHandler, IOutHandler
        {
            private readonly Collect<TIn, TOut> _stage;

            public Logic(Collect<TIn, TOut> stage, Attributes inheritedAttributes)
                : base(inheritedAttributes, stage.Shape)
            {
                _stage = stage;

                SetHandler(stage.In, this);
                SetHandler(stage.Out, this);
            }

            public void OnPush()
            {
                Option<object> result;
                if (_stage._isDefinedFunc is null)
                {
                    // Old faulty behaviour, depends on the collector function
                    // to return null to signal no processing happened.
                    // Wrap the function to check for null
                    result = WithSupervision(() =>
                    {
                        var r = _stage._func(Grab(_stage.In));
                        return r != null ? r : (object)NotApplied.Instance;
                    });
                }
                else
                {
                    var input = Grab(_stage.In);
                    result = WithSupervision(() =>
                        _stage._isDefinedFunc(input) ? _stage._func(input) : (object)NotApplied.Instance);
                }

                if (result.HasValue)
                {
                    switch (result.Value)
                    {
                        case NotApplied _:
                            Pull(_stage.In);
                            break;
                        case TOut r:
                            Push(_stage.Out, r);
                            break;
                    }
                }
            }

            public void OnUpstreamFinish() => CompleteStage();

            public void OnUpstreamFailure(Exception e) => FailStage(e);

            public void OnPull() => Pull(_stage.In);

            public void OnDownstreamFinish(Exception cause) => InternalOnDownstreamFinish(cause);

            protected override void OnResume(Exception ex)
            {
                if (!HasBeenPulled(_stage.In))
                    Pull(_stage.In);
            }

            private class NotApplied
            {
                public static readonly NotApplied Instance = new();
                private NotApplied() { }
            }
        }

        #endregion

        private readonly Func<TIn, bool> _isDefinedFunc = null;
        private readonly Func<TIn, TOut> _func;

        /// <summary>
        /// Creates a collector that treats a null result as an undefined element.
        /// </summary>
        /// <param name="func">The function that maps input elements; returning null means that no output is produced.</param>
        [Obsolete("Deprecated. Please use the .ctor(Func, Func) constructor")]
        public Collect(Func<TIn, TOut> func) : this(null, func)
        { }

        public Collect(Func<TIn, bool> isDefined, Func<TIn, TOut> collector)
        {
            _func = collector;
            _isDefinedFunc = isDefined;
            Shape = new FlowShape<TIn, TOut>(In, Out);
        }

        /// <summary>
        /// The default attributes for the collect stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.Collect;

        /// <summary>
        /// The inlet that accepts elements to inspect and collect.
        /// </summary>
        public Inlet<TIn> In { get; } = new("Collect.in");

        /// <summary>
        /// The outlet that emits results for input elements selected by the collector.
        /// </summary>
        public Outlet<TOut> Out { get; } = new("Collect.out");

        /// <summary>
        /// The flow shape connecting the input and output ports.
        /// </summary>
        public override FlowShape<TIn, TOut> Shape { get; }

        /// <summary>
        /// Creates stage logic that applies collection under the inherited supervision strategy.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>The logic that emits results for defined input elements.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "Collect";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements emitted by the flow and recovery function.</typeparam>
    [InternalApi]
    public sealed class Recover<T> : SimpleLinearGraphStage<T>
    {
        #region Logic 

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly Recover<T> _stage;
            private Option<T> _recovered = Option<T>.None;

            public Logic(Recover<T> stage) : base(stage.Shape)
            {
                _stage = stage;

                SetHandlers(stage.Inlet, stage.Outlet, this);
            }

            public override void OnPush() => Push(_stage.Outlet, Grab(_stage.Inlet));

            public override void OnUpstreamFailure(Exception ex)
            {
                var result = _stage._recovery(ex);
                if (result.HasValue)
                {
                    if (IsAvailable(_stage.Outlet))
                    {
                        Push(_stage.Outlet, result.Value);
                        CompleteStage();
                    }
                    else
                        _recovered = result;
                }
                else
                    FailStage(ex);
            }

            public override void OnPull()
            {
                if (_recovered.HasValue)
                {
                    Push(_stage.Outlet, _recovered.Value);
                    CompleteStage();
                }
                else
                    Pull(_stage.Inlet);
            }


            public override string ToString() => "RecoverLogic";
        }

        #endregion

        private readonly Func<Exception, Option<T>> _recovery;

        /// <summary>
        /// Creates a stage that maps an upstream failure to an optional final element.
        /// </summary>
        /// <param name="recovery">The function that returns a replacement element, or no value to preserve the failure.</param>
        public Recover(Func<Exception, Option<T>> recovery) : base("Recover")
        {
            _recovery = recovery;
        }

        /// <summary>
        /// The default attributes for the recovery stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.Recover;

        /// <summary>
        /// Creates the logic that applies the recovery function when upstream fails.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The logic that emits a replacement element or forwards the failure.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "Recover";
    }

    /// <summary>
    /// INTERNAL API
    /// 
    /// Maps error with the provided function if it is defined for an error or, otherwise, passes it on unchanged.
    /// 
    /// While similar to <see cref="Recover{T}"/> this stage can be used to transform an error signal to a different one without logging
    /// it as an error in the process. So in that sense it is NOT exactly equivalent to Recover(e => throw e2) since Recover
    /// would log the e2 error.
    /// </summary>
    /// <typeparam name="T"></typeparam>
    [InternalApi]
    public sealed class SelectError<T> : SimpleLinearGraphStage<T>
    {
        #region Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly SelectError<T> _stage;

            public Logic(SelectError<T> stage) : base(stage.Shape)
            {
                _stage = stage;
                SetHandlers(stage.Inlet, stage.Outlet, this);
            }

            public override void OnPush() => Push(_stage.Outlet, Grab(_stage.Inlet));

            public override void OnPull() => Pull(_stage.Inlet);

            public override void OnUpstreamFailure(Exception e)
            {
                // scala code uses if (f.isDefinedAt(ex)), 
                // doesn't work here so always call the selector and one can simply return e 
                // if no other exception should be used
                base.OnUpstreamFailure(_stage._selector(e));
            }
        }

        #endregion

        private readonly Func<Exception, Exception> _selector;

        public SelectError(Func<Exception, Exception> selector)
        {
            _selector = selector;
        }

        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements passed through the stage.</typeparam>
    [InternalApi]
    public sealed class Take<T> : SimpleLinearGraphStage<T>
    {
        #region Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly Take<T> _stage;
            private long _left;

            public Logic(Take<T> stage) : base(stage.Shape)
            {
                _stage = stage;
                _left = stage._count;

                SetHandlers(stage.Inlet, stage.Outlet, this);
            }

            public override void OnPush()
            {
                var leftBefore = _left;
                if (leftBefore >= 1)
                {
                    _left = leftBefore - 1;
                    Push(_stage.Outlet, Grab(_stage.Inlet));
                }

                if (leftBefore <= 1)
                    CompleteStage();
            }

            public override void OnPull()
            {
                if (_left > 0)
                    Pull(_stage.Inlet);
                else
                    CompleteStage();
            }
        }

        #endregion

        private readonly long _count;

        /// <summary>
        /// Creates a stage that emits at most the specified number of elements and then completes.
        /// </summary>
        /// <param name="count">The maximum number of elements to emit; non-positive values emit none.</param>
        public Take(long count)
        {
            _count = count;
        }

        /// <summary>
        /// The default attributes for the take stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.Take;

        /// <summary>
        /// Creates the logic that counts emitted elements and completes at the limit.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The logic that emits no more than the configured count.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "Take";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements passed through the stage.</typeparam>
    [InternalApi]
    public sealed class Skip<T> : SimpleLinearGraphStage<T>
    {
        #region Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly Skip<T> _stage;
            private long _left;

            public Logic(Skip<T> stage) : base(stage.Shape)
            {
                _stage = stage;
                _left = stage._count;

                SetHandlers(stage.Inlet, stage.Outlet, this);
            }

            public override void OnPush()
            {
                if (_left > 0)
                {
                    _left--;
                    Pull(_stage.Inlet);
                }
                else
                    Push(_stage.Outlet, Grab(_stage.Inlet));
            }

            public override void OnPull() => Pull(_stage.Inlet);
        }

        #endregion

        private readonly long _count;

        /// <summary>
        /// Creates a stage that discards the specified number of initial elements.
        /// </summary>
        /// <param name="count">The number of initial elements to discard; non-positive values discard none.</param>
        public Skip(long count)
        {
            _count = count;
        }

        /// <summary>
        /// The default attributes for the skip stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.Drop;

        /// <summary>
        /// Creates the logic that discards the configured initial elements.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The logic that passes through all elements after the skipped prefix.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "Skip";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="TIn">The type of input elements accumulated by the stage.</typeparam>
    /// <typeparam name="TOut">The type of the initial and accumulated output values.</typeparam>
    [InternalApi]
    public sealed class Scan<TIn, TOut> : GraphStage<FlowShape<TIn, TOut>>
    {
        #region Logic 

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly Scan<TIn, TOut> _stage;
            private readonly Action _rest;
            private TOut _stageAggregate;

            public Logic(Scan<TIn, TOut> stage, Attributes inheritedAttributes) : base(stage.Shape)
            {
                _stage = stage;
                _stageAggregate = stage._zero;
                var attr = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                var decider = attr != null ? attr.Decider : Deciders.StoppingDecider;

                _rest = () =>
                {
                    try
                    {
                        _stageAggregate = stage._aggregate(_stageAggregate, Grab(stage.In));
                        Push(stage.Out, _stageAggregate);
                    }
                    catch (Exception ex)
                    {
                        switch (decider(ex))
                        {
                            case Directive.Stop:
                                FailStage(ex);
                                break;
                            case Directive.Resume:
                                if (!HasBeenPulled(stage.In))
                                    Pull(stage.In);
                                break;
                            case Directive.Restart:
                                _stageAggregate = stage._zero;
                                Push(stage.Out, _stageAggregate);
                                break;
                            default:
                                throw new ArgumentOutOfRangeException();
                        }
                    }
                };

                SetHandlers(stage.In, stage.Out, this);
            }

            public override void OnPush()
            {
                // Initial behavior makes sure that the zero gets flushed if upstream is empty
            }

            public override void OnUpstreamFinish()
            {
                SetHandler(_stage.Out, onPull: () =>
                {
                    Push(_stage.Out, _stageAggregate);
                    CompleteStage();
                });
            }

            public override void OnPull()
            {
                Push(_stage.Out, _stageAggregate);
                SetHandler(_stage.Out, onPull: () => Pull(_stage.In));
                SetHandler(_stage.In, onPush: _rest);
            }
        }

        #endregion

        private readonly Func<TOut, TIn, TOut> _aggregate;
        private readonly TOut _zero;

        /// <summary>
        /// Creates a stage that emits an initial value and each successive accumulated value.
        /// </summary>
        /// <param name="zero">The initial accumulator value, also emitted before input elements are processed.</param>
        /// <param name="aggregate">The function that combines the current accumulator with each input element.</param>
        public Scan(TOut zero, Func<TOut, TIn, TOut> aggregate)
        {
            _zero = zero;
            _aggregate = aggregate;

            Shape = new FlowShape<TIn, TOut>(In, Out);
        }

        /// <summary>
        /// The default attributes for the scan stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.Scan;

        /// <summary>
        /// The inlet that accepts elements to accumulate.
        /// </summary>
        public Inlet<TIn> In { get; } = new("Scan.in");

        /// <summary>
        /// The outlet that emits the initial value and accumulated results.
        /// </summary>
        public Outlet<TOut> Out { get; } = new("Scan.out");

        /// <summary>
        /// The flow shape connecting the input and output ports.
        /// </summary>
        public override FlowShape<TIn, TOut> Shape { get; }

        /// <summary>
        /// Creates stage logic that accumulates input elements under the inherited supervision strategy.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>The logic that emits the initial and successive accumulated values.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "Scan";
    }


    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="TIn">The type of input elements consumed by the asynchronous scan.</typeparam>
    /// <typeparam name="TOut">The type of the initial and accumulated values emitted by the scan.</typeparam>
    [InternalApi]
    public sealed class ScanAsync<TIn, TOut> : GraphStage<FlowShape<TIn, TOut>>
    {
        #region Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private TOut _current;
            private Task<TOut> _evemtualCurrent;
            private readonly ScanAsync<TIn, TOut> _stage;
            private readonly Decider _decider;
            private readonly Action<Result<TOut>> _callback;

            public Logic(ScanAsync<TIn, TOut> stage, Attributes inheritedAttributes) : base(stage.Shape)
            {
                _stage = stage;
                _current = stage._zero;
                _evemtualCurrent = Task.FromResult(_current);

                var attr = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                _decider = attr != null ? attr.Decider : Deciders.StoppingDecider;

                _callback = GetAsyncCallback<Result<TOut>>(result =>
                {
                    if (result.IsSuccess && result.Value != null)
                    {
                        _current = result.Value;
                        PushAndPullOrFinish(_current);
                        return;
                    }

                    DoSupervision(result.IsSuccess
                        ? ReactiveStreamsCompliance.ElementMustNotBeNullException
                        : result.Exception);
                });

                SetHandler(_stage.Out, () =>
                {
                    Push(_stage.Out, _current);
                    SetHandler(_stage.In, this);
                    SetHandler(_stage.Out, this);
                });

                SetHandler(_stage.In, () => { }, onUpstreamFinish: () => SetHandler(_stage.Out, onPull: () =>
                {
                    Push(_stage.Out, _current);
                    CompleteStage();
                }));
            }

            private void OnRestart() => _current = _stage._zero;

            private void SafePull()
            {
                if (!HasBeenPulled(_stage.In))
                    TryPull(_stage.In);
            }

            private void PushAndPullOrFinish(TOut update)
            {
                Push(_stage.Out, update);

                if (IsClosed(_stage.In))
                    CompleteStage();
                else if (IsAvailable(_stage.Out))
                    SafePull();
            }

            private void DoSupervision(Exception ex)
            {
                switch (_decider(ex))
                {
                    case Directive.Stop:
                        FailStage(ex);
                        break;
                    case Directive.Resume:
                        SafePull();
                        break;
                    case Directive.Restart:
                        OnRestart();
                        SafePull();
                        break;
                }
            }

            public override void OnPush()
            {
                try
                {
                    _evemtualCurrent = _stage._aggregate(_current, Grab(_stage.In));

                    if (_evemtualCurrent.IsCompleted)
                        _callback(Result.FromTask(_evemtualCurrent));
                    else
                        _evemtualCurrent.ContinueWith(t => _callback(Result.FromTask(t)),
                            TaskContinuationOptions.ExecuteSynchronously);
                }
                catch (Exception ex)
                {
                    switch (_decider(ex))
                    {
                        case Directive.Stop:
                            FailStage(ex);
                            break;
                        case Directive.Restart:
                            OnRestart();
                            break;
                        case Directive.Resume:
                            break;
                    }

                    TryPull(_stage.In);
                }
            }

            public override void OnPull() => SafePull();

            public override void OnUpstreamFinish() { }

            public override string ToString() => $"ScanAsync.Logic(completed={_evemtualCurrent.IsCompleted}";
        }

        #endregion

        private readonly Func<TOut, TIn, Task<TOut>> _aggregate;
        private readonly TOut _zero;

        /// <summary>
        /// Creates a stage that emits an initial value and asynchronously accumulated values.
        /// </summary>
        /// <param name="zero">The initial accumulator value, emitted before input is processed.</param>
        /// <param name="aggregate">The asynchronous function that combines the current value with each input element.</param>
        public ScanAsync(TOut zero, Func<TOut, TIn, Task<TOut>> aggregate)
        {
            _zero = zero;
            _aggregate = aggregate;

            Shape = new FlowShape<TIn, TOut>(In, Out);
        }

        /// <summary>
        /// The default attributes for the asynchronous scan stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.ScanAsync;

        /// <summary>
        /// The inlet that accepts elements to accumulate.
        /// </summary>
        public Inlet<TIn> In { get; } = new("ScanAsync.in");

        /// <summary>
        /// The outlet that emits the initial value and asynchronous aggregate results.
        /// </summary>
        public Outlet<TOut> Out { get; } = new("ScanAsync.out");

        /// <summary>
        /// The flow shape connecting the input and output ports.
        /// </summary>
        public override FlowShape<TIn, TOut> Shape { get; }

        /// <summary>
        /// Creates asynchronous scan logic that uses the inherited supervision strategy for failures.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>The logic that emits accumulated values after the aggregate task completes.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "ScanAsync";

    }


    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="TIn">The type of input elements combined into the aggregate.</typeparam>
    /// <typeparam name="TOut">The type of the initial and accumulated aggregate value.</typeparam>
    [InternalApi]
    public sealed class Aggregate<TIn, TOut> : GraphStage<FlowShape<TIn, TOut>>
    {
        #region Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly Aggregate<TIn, TOut> _stage;
            private readonly Decider _decider;
            private TOut _aggregator;

            public Logic(Aggregate<TIn, TOut> stage, Attributes inheritedAttributes) : base(stage.Shape)
            {
                _stage = stage;
                _aggregator = stage._zero;

                var attr = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                _decider = attr != null ? attr.Decider : Deciders.StoppingDecider;

                SetHandlers(stage.In, stage.Out, this);
            }

            public override void OnPush()
            {
                try
                {
                    _aggregator = _stage._aggregate(_aggregator, Grab(_stage.In));
                }
                catch (Exception ex)
                {
                    var strategy = _decider(ex);
                    if (strategy == Directive.Stop)
                        FailStage(ex);
                    else if (strategy == Directive.Restart)
                        _aggregator = _stage._zero;
                }
                finally
                {
                    if (!IsClosed(_stage.In))
                        Pull(_stage.In);
                }
            }

            public override void OnUpstreamFinish()
            {
                if (IsAvailable(_stage.Out))
                {
                    Push(_stage.Out, _aggregator);
                    CompleteStage();
                }
            }

            public override void OnPull()
            {
                if (IsClosed(_stage.In))
                {
                    Push(_stage.Out, _aggregator);
                    CompleteStage();
                }
                else
                    Pull(_stage.In);
            }
        }

        #endregion

        private readonly TOut _zero;
        private readonly Func<TOut, TIn, TOut> _aggregate;

        /// <summary>
        /// Creates a stage that folds the entire input stream into one value.
        /// </summary>
        /// <param name="zero">The initial accumulator value, also used for an empty input stream.</param>
        /// <param name="aggregate">The function that combines the current accumulator with each input element.</param>
        public Aggregate(TOut zero, Func<TOut, TIn, TOut> aggregate)
        {
            _zero = zero;
            _aggregate = aggregate;

            Shape = new FlowShape<TIn, TOut>(In, Out);
        }

        /// <summary>
        /// The default attributes for the aggregate stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.Aggregate;

        /// <summary>
        /// The inlet that accepts elements to aggregate.
        /// </summary>
        public Inlet<TIn> In { get; } = new("Aggregate.in");

        /// <summary>
        /// The outlet that emits the final aggregate value.
        /// </summary>
        public Outlet<TOut> Out { get; } = new("Aggregate.out");

        /// <summary>
        /// The flow shape connecting the input and output ports.
        /// </summary>
        public override FlowShape<TIn, TOut> Shape { get; }

        /// <summary>
        /// Creates logic that aggregates the stream under the inherited supervision strategy.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>The logic that emits one final aggregate value.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "Aggregate";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="TIn">The type of input elements combined into the aggregate.</typeparam>
    /// <typeparam name="TOut">The type of the initial and accumulated aggregate value.</typeparam>
    [InternalApi]
    public sealed class AggregateAsync<TIn, TOut> : GraphStage<FlowShape<TIn, TOut>>
    {
        #region Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly AggregateAsync<TIn, TOut> _stage;
            private readonly Decider _decider;
            private readonly Action<Result<TOut>> _taskCallback;
            private TOut _aggregator;
            private Task<TOut> _aggregating;


            public Logic(AggregateAsync<TIn, TOut> stage, Attributes inheritedAttributes) : base(stage.Shape)
            {
                _stage = stage;
                _aggregator = stage._zero;
                _aggregating = Task.FromResult(_aggregator);

                var attr = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                _decider = attr != null ? attr.Decider : Deciders.StoppingDecider;

                _taskCallback = GetAsyncCallback<Result<TOut>>(result =>
                {
                    if (result.IsSuccess && result.Value != null)
                    {
                        var update = result.Value;
                        _aggregator = update;

                        if (IsClosed(stage.In))
                        {
                            Push(stage.Out, update);
                            CompleteStage();
                        }
                        else if (IsAvailable(stage.Out) && !HasBeenPulled(stage.In))
                            TryPull(stage.In);
                    }
                    else
                    {
                        var ex = !result.IsSuccess
                            ? result.Exception
                            : ReactiveStreamsCompliance.ElementMustNotBeNullException;

                        var supervision = _decider(ex);
                        if (supervision == Directive.Stop)
                            FailStage(ex);
                        else
                        {
                            if (supervision == Directive.Restart)
                                OnRestart();

                            if (IsClosed(stage.In))
                            {
                                Push(stage.Out, _aggregator);
                                CompleteStage();
                            }
                            else if (IsAvailable(stage.Out) && !HasBeenPulled(stage.In))
                                TryPull(stage.In);
                        }
                    }
                });

                SetHandlers(stage.In, stage.Out, this);
            }

            public override void OnPush()
            {
                try
                {
                    _aggregating = _stage._aggregate(_aggregator, Grab(_stage.In));
                    HandleAggregatingValue();
                }
                catch (Exception ex)
                {
                    var supervision = _decider(ex);
                    if (supervision == Directive.Stop)
                    {
                        FailStage(ex);
                        return;
                    }

                    if (supervision == Directive.Restart)
                        OnRestart();

                    // just ignore on Resume

                    TryPull(_stage.In);
                }
            }

            public override void OnUpstreamFinish() => HandleAggregatingValue();

            private void HandleAggregatingValue()
            {
                if (_aggregating.IsCompleted)
                    _taskCallback(Result.FromTask(_aggregating));
                else
                    _aggregating.ContinueWith(t => _taskCallback(Result.FromTask(t)),
                        TaskContinuationOptions.ExecuteSynchronously);
            }

            public override void OnPull()
            {
                if (!HasBeenPulled(_stage.In))
                    TryPull(_stage.In);
            }

            private void OnRestart() => _aggregator = _stage._zero;

            public override string ToString() => $"AggregateAsync.Logic(completed={_aggregating.IsCompleted})";
        }

        #endregion

        private readonly TOut _zero;
        private readonly Func<TOut, TIn, Task<TOut>> _aggregate;

        /// <summary>
        /// Creates a stage that folds the input stream into one value using an asynchronous function.
        /// </summary>
        /// <param name="zero">The initial accumulator value, also used for an empty input stream.</param>
        /// <param name="aggregate">The asynchronous function that combines the current accumulator with each input element.</param>
        public AggregateAsync(TOut zero, Func<TOut, TIn, Task<TOut>> aggregate)
        {
            _zero = zero;
            _aggregate = aggregate;

            Shape = new FlowShape<TIn, TOut>(In, Out);
        }

        /// <summary>
        /// The default attributes for the asynchronous aggregate stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.AggregateAsync;

        /// <summary>
        /// The inlet that accepts elements to aggregate.
        /// </summary>
        public Inlet<TIn> In { get; } = new("AggregateAsync.in");

        /// <summary>
        /// The outlet that emits the final aggregate value.
        /// </summary>
        public Outlet<TOut> Out { get; } = new("AggregateAsync.out");

        /// <summary>
        /// The flow shape connecting the input and output ports.
        /// </summary>
        public override FlowShape<TIn, TOut> Shape { get; }

        /// <summary>
        /// Creates logic that aggregates the stream under the inherited supervision strategy.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>The logic that emits one final aggregate value after asynchronous updates complete.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "AggregateAsync";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of stream elements and the injected separator values.</typeparam>
    [InternalApi]
    public sealed class Intersperse<T> : SimpleLinearGraphStage<T>
    {
        #region internal class

        private sealed class StartInHandler : InHandler
        {
            private readonly Intersperse<T> _stage;
            private readonly Logic _logic;

            public StartInHandler(Intersperse<T> stage, Logic logic)
            {
                _stage = stage;
                _logic = logic;
            }

            public override void OnPush()
            {
                // if else (to avoid using Iterator[T].flatten in hot code)
                if (_stage.InjectStartEnd)
                    _logic.EmitMultiple(_stage.Outlet, new[] { _stage._start, _logic.Grab(_stage.Inlet) });
                else _logic.Emit(_stage.Outlet, _logic.Grab(_stage.Inlet));
                _logic.SetHandler(_stage.Inlet, new RestInHandler(_stage, _logic));
            }

            public override void OnUpstreamFinish()
            {
                if (_stage.InjectStartEnd) _logic.EmitMultiple(_stage.Outlet, new[] { _stage._start, _stage._end });
                _logic.CompleteStage();
            }
        }

        private sealed class RestInHandler : InHandler
        {
            private readonly Intersperse<T> _stage;
            private readonly Logic _logic;

            public RestInHandler(Intersperse<T> stage, Logic logic)
            {
                _stage = stage;
                _logic = logic;
            }

            public override void OnPush()
                => _logic.EmitMultiple(_stage.Outlet, new[] { _stage._inject, _logic.Grab(_stage.Inlet) });

            public override void OnUpstreamFinish()
            {
                if (_stage.InjectStartEnd) _logic.Emit(_stage.Outlet, _stage._end);
                _logic.CompleteStage();
            }
        }

        private sealed class Logic : GraphStageLogic, IOutHandler
        {
            private readonly Intersperse<T> _stage;

            public Logic(Intersperse<T> stage) : base(stage.Shape)
            {
                _stage = stage;
                SetHandler(stage.Inlet, new StartInHandler(stage, this));
                SetHandler(stage.Outlet, this);
            }

            public void OnPull() => Pull(_stage.Inlet);

            public void OnDownstreamFinish(Exception cause) => InternalOnDownstreamFinish(cause);
        }

        #endregion

        private readonly T _start;
        private readonly T _inject;
        private readonly T _end;

        /// <summary>
        /// Creates a stage that emits the supplied separator between consecutive input elements.
        /// </summary>
        /// <param name="inject">The element emitted between each pair of input elements.</param>
        public Intersperse(T inject) : base("Intersperse")
        {
            _inject = inject;
            InjectStartEnd = false;
        }

        /// <summary>
        /// Creates a stage that emits a start element, separators between input elements, and an end element.
        /// </summary>
        /// <param name="start">The element emitted before the first input element, or before the end element for empty input.</param>
        /// <param name="inject">The element emitted between consecutive input elements.</param>
        /// <param name="end">The element emitted after upstream completes.</param>
        public Intersperse(T start, T inject, T end) : base("Intersperse")
        {
            _start = start;
            _inject = inject;
            _end = end;
            InjectStartEnd = true;
        }

        /// <summary>
        /// Whether this stage emits configured start and end elements around the input.
        /// </summary>
        public bool InjectStartEnd { get; }

        /// <summary>
        /// Creates the logic that emits separators and optional boundary elements.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The logic that intersperses configured elements into the stream.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements collected into each group.</typeparam>
    [InternalApi]
    public sealed class Grouped<T> : GraphStage<FlowShape<T, IEnumerable<T>>>
    {
        #region Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly Grouped<T> _stage;
            private List<T> _buffer;
            private int _left;

            public Logic(Grouped<T> stage) : base(stage.Shape)
            {
                _stage = stage;
                _buffer = new List<T>(stage._count);
                _left = stage._count;

                SetHandlers(stage.In, stage.Out, this);
            }

            public override void OnPush()
            {
                _buffer.Add(Grab(_stage.In));
                _left--;

                if (_left == 0)
                    PushAndClearBuffer();
                else
                    Pull(_stage.In);
            }

            public override void OnUpstreamFinish()
            {
                // This means the buf is filled with some elements but not enough (left < n) to group together.
                // Since the upstream has finished we have to push them to downstream though.
                if (_left < _stage._count)
                    PushAndClearBuffer();

                CompleteStage();
            }

            public override void OnPull() => Pull(_stage.In);

            private void PushAndClearBuffer()
            {
                var elements = _buffer;
                _buffer = new List<T>(_stage._count);
                _left = _stage._count;
                Push(_stage.Out, elements);
            }
        }

        #endregion

        private readonly int _count;

        /// <summary>
        /// Creates a stage that groups input into batches and emits a final partial batch on upstream completion.
        /// </summary>
        /// <param name="count">The number of elements in each full group; must be greater than zero.</param>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when the specified <paramref name="count"/> is less than or equal to zero.
        /// </exception>
        public Grouped(int count)
        {
            if (count <= 0)
                throw new ArgumentException("count must be greater than 0", nameof(count));

            _count = count;

            Shape = new FlowShape<T, IEnumerable<T>>(In, Out);
        }

        /// <summary>
        /// The default attributes for the grouped stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.Grouped;

        /// <summary>
        /// The inlet that accepts elements to group.
        /// </summary>
        public Inlet<T> In { get; } = new("Grouped.in");

        /// <summary>
        /// The outlet that emits each completed group.
        /// </summary>
        public Outlet<IEnumerable<T>> Out { get; } = new("Grouped.out");

        /// <summary>
        /// The flow shape connecting input elements to groups.
        /// </summary>
        public override FlowShape<T, IEnumerable<T>> Shape { get; }

        /// <summary>
        /// Creates the logic that collects elements into groups.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The logic that emits full groups and a final partial group when present.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "Grouped";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements whose costs are accumulated.</typeparam>
    [InternalApi]
    public sealed class LimitWeighted<T> : SimpleLinearGraphStage<T>
    {
        #region Logic

        private sealed class Logic : SupervisedGraphStageLogic, IInHandler, IOutHandler
        {
            private readonly LimitWeighted<T> _stage;
            private long _left;

            public Logic(LimitWeighted<T> stage, Attributes inheritedAttributes) : base(inheritedAttributes, stage.Shape)
            {
                _stage = stage;
                _left = stage._max;

                SetHandler(stage.Inlet, this);
                SetHandler(stage.Outlet, this);
            }

            public void OnPush()
            {
                var element = Grab(_stage.Inlet);
                var result = WithSupervision(() => _stage._costFunc(element));
                if (result.HasValue)
                {
                    _left -= result.Value;
                    if (_left >= 0)
                        Push(_stage.Outlet, element);
                    else
                        FailStage(new StreamLimitReachedException(_stage._max));
                }
            }

            public void OnUpstreamFinish() => CompleteStage();

            public void OnUpstreamFailure(Exception e) => FailStage(e);

            public void OnPull() => Pull(_stage.Inlet);

            public void OnDownstreamFinish(Exception cause) => InternalOnDownstreamFinish(cause);

            protected override void OnResume(Exception ex) => TryPull();

            protected override void OnRestart(Exception ex)
            {
                _left = _stage._max;
                TryPull();
            }

            private void TryPull()
            {
                if (!HasBeenPulled(_stage.Inlet))
                    Pull(_stage.Inlet);
            }
        }

        #endregion

        private readonly long _max;
        private readonly Func<T, long> _costFunc;

        /// <summary>
        /// Creates a stage that fails when the accumulated cost of passed elements exceeds the configured limit.
        /// </summary>
        /// <param name="max">The maximum accumulated cost allowed before the stage fails.</param>
        /// <param name="costFunc">The function that assigns a cost to each input element.</param>
        public LimitWeighted(long max, Func<T, long> costFunc) : base("LimitWeighted")
        {
            _max = max;
            _costFunc = costFunc;
        }

        /// <summary>
        /// The default attributes for the weighted-limit stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.LimitWeighted;

        /// <summary>
        /// Creates logic that evaluates element costs under the inherited supervision strategy.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>The logic that tracks remaining cost and fails when the limit is exceeded.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "LimitWeighted";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements collected into each window.</typeparam>
    [InternalApi]
    public sealed class Sliding<T> : GraphStage<FlowShape<T, IEnumerable<T>>>
    {
        #region Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly Sliding<T> _stage;
            private IImmutableList<T> _buffer;

            public Logic(Sliding<T> stage) : base(stage.Shape)
            {
                _stage = stage;
                _buffer = ImmutableList<T>.Empty;

                SetHandlers(stage.In, stage.Out, this);
            }

            public override void OnPush()
            {
                _buffer = _buffer.Add(Grab(_stage.In));
                if (_buffer.Count < _stage._count)
                    Pull(_stage.In);
                else if (_buffer.Count == _stage._count)
                    Push(_stage.Out, _buffer);
                else if (_stage._step <= _stage._count)
                {
                    _buffer = _buffer.Drop(_stage._step).ToImmutableList();
                    if (_buffer.Count == _stage._count)
                        Push(_stage.Out, _buffer);
                    else
                        Pull(_stage.In);
                }
                else if (_stage._step > _stage._count)
                {
                    if (_buffer.Count == _stage._step)
                        _buffer = _buffer.Drop(_stage._step).ToImmutableList();
                    Pull(_stage.In);
                }
            }

            public override void OnUpstreamFinish()
            {
                // We can finish current _stage directly if:
                //  1. the buf is empty or
                //  2. when the step size is greater than the sliding size (step > n) and current _stage is in between
                //     two sliding (ie. buf.size >= n && buf.size < step).
                // Otherwise it means there is still a not finished sliding so we have to push them before finish current _stage.
                if (_buffer.Count < _stage._count && _buffer.Count > 0)
                    Push(_stage.Out, _buffer);

                CompleteStage();
            }

            public override void OnPull() => Pull(_stage.In);
        }

        #endregion

        private readonly int _count;
        private readonly int _step;

        /// <summary>
        /// Creates a stage that emits windows of the configured size at the configured interval.
        /// </summary>
        /// <param name="count">The number of elements in each window; must be greater than zero.</param>
        /// <param name="step">The number of elements between the start of successive windows; must be greater than zero.</param>
        /// <exception cref="ArgumentException">
        /// This exception is thrown when either the specified <paramref name="count"/>
        /// or <paramref name="step"/> is less than or equal to zero.
        /// </exception>
        public Sliding(int count, int step)
        {
            if (count <= 0)
                throw new ArgumentException("count must be greater than 0", nameof(count));
            if (step <= 0)
                throw new ArgumentException("step must be greater than 0", nameof(step));

            _count = count;
            _step = step;

            Shape = new FlowShape<T, IEnumerable<T>>(In, Out);
        }

        /// <summary>
        /// The default attributes for the sliding-window stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.Sliding;

        /// <summary>
        /// The inlet that accepts elements for the windows.
        /// </summary>
        public Inlet<T> In { get; } = new("Sliding.in");

        /// <summary>
        /// The outlet that emits each window.
        /// </summary>
        public Outlet<IEnumerable<T>> Out { get; } = new("Sliding.out");

        /// <summary>
        /// The flow shape connecting input elements to sliding windows.
        /// </summary>
        public override FlowShape<T, IEnumerable<T>> Shape { get; }

        /// <summary>
        /// Creates the logic that collects and emits sliding windows.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The logic that emits full windows and a final partial window when present.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "Sliding";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements held in the buffer.</typeparam>
    #nullable enable
    [InternalApi]
    public sealed class Buffer<T> : SimpleLinearGraphStage<T>
    {
        #region Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly Buffer<T> _stage;
            private readonly Action<T> _enqueue;
            private IBuffer<T>? _buffer;


            public Logic(Buffer<T> stage) : base(stage.Shape)
            {
                _stage = stage;

                var strategy = _stage._overflowStrategy;
                switch (strategy)
                {
                    case OverflowStrategy.DropHead:
                        _enqueue = element =>
                        {
                            Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                            if (_buffer!.IsFull)
                                _buffer.DropHead();
                            _buffer.Enqueue(element);
                            Pull(_stage.Inlet);
                        };
                        break;
                    case OverflowStrategy.DropTail:
                        _enqueue = element =>
                        {
                            Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                            if (_buffer!.IsFull)
                                _buffer.DropTail();
                            _buffer.Enqueue(element);
                            Pull(_stage.Inlet);
                        };
                        break;
                    case OverflowStrategy.DropBuffer:
                        _enqueue = element =>
                        {
                            Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                            if (_buffer!.IsFull)
                                _buffer.Clear();
                            _buffer.Enqueue(element);
                            Pull(_stage.Inlet);
                        };
                        break;
                    case OverflowStrategy.DropNew:
                        _enqueue = element =>
                        {
                            Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                            if (!_buffer!.IsFull)
                                _buffer.Enqueue(element);

                            Pull(_stage.Inlet);
                        };
                        break;
                    case OverflowStrategy.Backpressure:
                        _enqueue = element =>
                        {
                            Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                            _buffer!.Enqueue(element);

                            if (!_buffer.IsFull)
                                Pull(_stage.Inlet);
                        };
                        break;
                    case OverflowStrategy.Fail:
                        _enqueue = element =>
                        {
                            Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                            if (_buffer!.IsFull)
                                FailStage(new BufferOverflowException(
                                    $"Buffer overflow (max capacity was {_stage._count})"));
                            else
                            {
                                _buffer.Enqueue(element);
                                Pull(_stage.Inlet);
                            }
                        };
                        break;
                    default:
                        throw new ArgumentOutOfRangeException();
                }

                SetHandler(_stage.Outlet, this);
                SetHandler(_stage.Inlet, this);
            }

            public override void PreStart()
            {
                _buffer = Buffer.Create<T>(_stage._count, Materializer);
                Pull(_stage.Inlet);
            }

            public override void OnPush()
            {
                var element = Grab(_stage.Inlet);

                // If out is available, then it has been pulled but no dequeued element has been delivered.
                // It means the buffer at this moment is definitely empty,
                // so we just push the current element to out, then pull.
                if (IsAvailable(_stage.Outlet))
                {
                    Push(_stage.Outlet, element);
                    Pull(_stage.Inlet);
                }
                else
                    _enqueue(element);
            }

            public override void OnPull()
            {
                Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                if (_buffer!.NonEmpty)
                    Push(_stage.Outlet, _buffer.Dequeue());
                if (IsClosed(_stage.Inlet))
                {
                    if (_buffer.IsEmpty)
                        CompleteStage();
                }
                else if (!HasBeenPulled(_stage.Inlet))
                    Pull(_stage.Inlet);
            }

            public override void OnUpstreamFinish()
            {
                Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                if (_buffer!.IsEmpty)
                    CompleteStage();
            }
        }

        #endregion

        private readonly int _count;
        private readonly OverflowStrategy _overflowStrategy;

        /// <summary>
        /// Creates a stage that buffers elements up to a fixed capacity and applies the selected strategy when full.
        /// </summary>
        /// <param name="count">The buffer capacity; it must be at least one.</param>
        /// <param name="overflowStrategy">The action to take when an element arrives while the buffer is full.</param>
        /// <exception cref="ArgumentException">Thrown during materialization when <paramref name="count"/> is less than one.</exception>
        /// <exception cref="ArgumentOutOfRangeException">Thrown when <paramref name="overflowStrategy"/> is not a recognized strategy.</exception>
        public Buffer(int count, OverflowStrategy overflowStrategy)
        {
            _count = count;
            _overflowStrategy = overflowStrategy;
        }

        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);
    }
    #nullable restore

    /// <summary>
    /// INTERNAL API
    /// </summary>
    [InternalApi]
    public sealed class OnCompleted<T> : GraphStage<FlowShape<T, NotUsed>>
    {
        #region Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly OnCompleted<T> _stage;
            private bool _completionSignalled;

            public Logic(OnCompleted<T> stage) : base(stage.Shape)
            {
                _stage = stage;
                SetHandlers(stage.In, stage.Out, this);
            }

            public override void OnPush() => Pull(_stage.In);

            public override void OnPull() => Pull(_stage.In);

            public override void OnUpstreamFinish()
            {
                _stage._success();
                _completionSignalled = true;
                CompleteStage();
            }

            public override void OnUpstreamFailure(Exception e)
            {
                _stage._failure(e);
                _completionSignalled = true;
                FailStage(e);
            }

            public override void PostStop()
            {
                if (!_completionSignalled)
                    _stage._failure(new AbruptStageTerminationException(this));
            }
        }

        #endregion

        private readonly Action _success;
        private readonly Action<Exception> _failure;

        public OnCompleted(Action success, Action<Exception> failure)
        {
            _success = success;
            _failure = failure;

            Shape = new FlowShape<T, NotUsed>(In, Out);
        }

        public Inlet<T> In { get; } = new("OnCompleted.in");

        public Outlet<NotUsed> Out { get; } = new("OnCompleted.out");

        public override FlowShape<T, NotUsed> Shape { get; }

        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="TIn">The type of elements grouped into batches.</typeparam>
    /// <typeparam name="TOut">The type of the aggregate emitted for each batch.</typeparam>
    [InternalApi]
    public sealed class Batch<TIn, TOut> : GraphStage<FlowShape<TIn, TOut>>
    {
        #region internal classes

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly FlowShape<TIn, TOut> _shape;
            private readonly Batch<TIn, TOut> _stage;
            private readonly Decider _decider;
            private Option<TOut> _aggregate;
            private long _left;
            private Option<TIn> _pending;

            // Trace contexts of the elements currently aggregated in _aggregate. The first entry
            // becomes the primary trace parent of the flushed output; the rest are attached as
            // ActivityLinks so the merged downstream span links back to every input element.
            private List<System.Diagnostics.ActivityContext> _aggregateContexts;
            // Trace context of _pending (the element that arrived after the batch was full and is
            // waiting to seed the next aggregation). One element, at most.
            private System.Diagnostics.ActivityContext? _pendingContext;

            public Logic(Attributes inheritedAttributes, Batch<TIn, TOut> stage) : base(stage.Shape)
            {
                _shape = stage.Shape;
                _stage = stage;
                var attr = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                _decider = attr != null ? attr.Decider : Deciders.StoppingDecider;
                _left = stage._max;

                SetHandlers(_shape.Inlet, _shape.Outlet, this);
            }

            public override void OnPush()
            {
                // Read the upstream trace context BEFORE Grab clears it. Captured per-element so
                // that a later flush can link back to every contributing producer trace.
                var elementContext = CurrentInletTraceContext(_shape.Inlet);
                var element = Grab(_shape.Inlet);
                var cost = _stage._costFunc(element);
                if (!_aggregate.HasValue)
                {
                    try
                    {
                        _aggregate = _stage._seed(element);
                        _left -= cost;
                        AddAggregateContext(elementContext);
                    }
                    catch (Exception ex)
                    {
                        switch (_decider(ex))
                        {
                            case Directive.Stop:
                                FailStage(ex);
                                break;
                            case Directive.Restart:
                                RestartState();
                                break;
                            case Directive.Resume:
                                break;
                        }
                    }
                }
                else if (_left < cost)
                {
                    _pending = element;
                    _pendingContext = elementContext;
                }
                else
                {
                    try
                    {
                        _aggregate = _stage._aggregate(_aggregate.Value, element);
                        _left -= cost;
                        AddAggregateContext(elementContext);
                    }
                    catch (Exception ex)
                    {
                        switch (_decider(ex))
                        {
                            case Directive.Stop:
                                FailStage(ex);
                                break;
                            case Directive.Restart:
                                RestartState();
                                break;
                            case Directive.Resume:
                                break;
                        }
                    }
                }

                if (IsAvailable(_shape.Outlet))
                    Flush();
                if (!_pending.HasValue)
                    Pull(_shape.Inlet);
            }

            private void AddAggregateContext(System.Diagnostics.ActivityContext? ctx)
            {
                if (!ctx.HasValue) return;
                if (_aggregateContexts == null)
                    _aggregateContexts = new List<System.Diagnostics.ActivityContext>();
                _aggregateContexts.Add(ctx.Value);
            }

            private void EmitAggregateContextsIfAny()
            {
                StreamsDiagnostics.EmitFanInTraceContexts(this, _shape.Outlet, _aggregateContexts);
                _aggregateContexts?.Clear();
            }

            public override void OnUpstreamFinish()
            {
                if (!_aggregate.HasValue)
                    CompleteStage();
            }

            public override void OnPull()
            {
                if (!_aggregate.HasValue)
                {
                    if (IsClosed(_shape.Inlet))
                        CompleteStage();
                    else if (!HasBeenPulled(_shape.Inlet))
                        Pull(_shape.Inlet);
                }
                else if (IsClosed(_shape.Inlet))
                {
                    EmitAggregateContextsIfAny();
                    Push(_shape.Outlet, _aggregate.Value);
                    if (!_pending.HasValue)
                        CompleteStage();
                    else
                    {
                        try
                        {
                            _aggregate = _stage._seed(_pending.Value);
                            AddAggregateContext(_pendingContext);
                        }
                        catch (Exception ex)
                        {
                            switch (_decider(ex))
                            {
                                case Directive.Stop:
                                    FailStage(ex);
                                    break;
                                case Directive.Restart:
                                    RestartState();
                                    if (!HasBeenPulled(_shape.Inlet)) Pull(_shape.Inlet);
                                    break;
                                case Directive.Resume:
                                    break;
                            }
                        }
                        _pending = Option<TIn>.None;
                        _pendingContext = null;
                    }
                }
                else
                {
                    Flush();
                    if (!HasBeenPulled(_shape.Inlet))
                        Pull(_shape.Inlet);
                }
            }

            private void Flush()
            {
                if (_aggregate.HasValue)
                {
                    EmitAggregateContextsIfAny();
                    Push(_shape.Outlet, _aggregate.Value);
                    _left = _stage._max;
                }
                if (_pending.HasValue)
                {
                    try
                    {
                        _aggregate = _stage._seed(_pending.Value);
                        _left -= _stage._costFunc(_pending.Value);
                        AddAggregateContext(_pendingContext);
                        _pending = Option<TIn>.None;
                        _pendingContext = null;
                    }
                    catch (Exception ex)
                    {
                        switch (_decider(ex))
                        {
                            case Directive.Stop:
                                FailStage(ex);
                                break;
                            case Directive.Restart:
                                RestartState();
                                break;
                            case Directive.Resume:
                                _pending = Option<TIn>.None;
                                _pendingContext = null;
                                break;
                        }
                    }
                }
                else
                    _aggregate = Option<TOut>.None;
            }

            public override void PreStart() => Pull(_shape.Inlet);

            private void RestartState()
            {
                _aggregate = Option<TOut>.None;
                _left = _stage._max;
                _pending = Option<TIn>.None;
                _pendingContext = null;
                _aggregateContexts?.Clear();
            }
        }

        #endregion

        private readonly long _max;
        private readonly Func<TIn, long> _costFunc;
        private readonly Func<TIn, TOut> _seed;
        private readonly Func<TOut, TIn, TOut> _aggregate;

        /// <summary>
        /// Creates a stage that aggregates input elements into batches according to their calculated costs.
        /// </summary>
        /// <param name="max">The cost budget available for adding elements to the current batch; an element that exceeds the remaining budget starts the next batch.</param>
        /// <param name="costFunc">The function that calculates the cost of each input element.</param>
        /// <param name="seed">The function that creates the initial aggregate from the first element of a batch.</param>
        /// <param name="aggregate">The function that adds each later element in the batch to the current aggregate.</param>
        public Batch(long max, Func<TIn, long> costFunc, Func<TIn, TOut> seed, Func<TOut, TIn, TOut> aggregate)
        {
            _max = max;
            _costFunc = costFunc;
            _seed = seed;
            _aggregate = aggregate;

            var inlet = new Inlet<TIn>("Batch.in");
            var outlet = new Outlet<TOut>("Batch.out");

            Shape = new FlowShape<TIn, TOut>(inlet, outlet);
        }

        /// <summary>
        /// The flow shape that accepts elements and emits their batch aggregates.
        /// </summary>
        public override FlowShape<TIn, TOut> Shape { get; }

        /// <summary>
        /// Creates batching logic that applies the inherited supervision strategy to aggregation failures.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>Logic that separates batches when an element exceeds the remaining cost budget and emits an available aggregate on downstream demand, including after upstream completion.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(inheritedAttributes, this);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="TIn">The type of input elements passed to the expansion function.</typeparam>
    /// <typeparam name="TOut">The type of elements produced by each returned iterator.</typeparam>
    [InternalApi]
    public sealed class Expand<TIn, TOut> : GraphStage<FlowShape<TIn, TOut>>
    {
        #region internal classes

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly Expand<TIn, TOut> _stage;
            private IIterator<TOut> _iterator;
            private bool _expanded;

            public Logic(Expand<TIn, TOut> stage) : base(stage.Shape)
            {
                _stage = stage;
                _iterator = new IteratorAdapter<TOut>(Enumerable.Empty<TOut>().GetEnumerator());

                SetHandlers(stage.In, stage.Out, this);
            }

            public override void PreStart() => Pull(_stage.In);

            public override void OnPush()
            {
                _iterator = new IteratorAdapter<TOut>(_stage._extrapolate(Grab(_stage.In)));
                if (_iterator.HasNext())
                {
                    if (IsAvailable(_stage.Out))
                    {
                        _expanded = true;
                        Pull(_stage.In);
                        Push(_stage.Out, _iterator.Next());
                    }
                    else
                        _expanded = false;
                }
                else
                    Pull(_stage.In);
            }

            public override void OnUpstreamFinish()
            {
                if (_iterator.HasNext() && !_expanded)
                {
                    // need to wait
                }
                else
                    CompleteStage();
            }

            public override void OnPull()
            {
                if (_iterator.HasNext())
                {
                    if (!_expanded)
                    {
                        _expanded = true;
                        if (IsClosed(_stage.In))
                        {
                            Push(_stage.Out, _iterator.Next());
                            CompleteStage();
                        }
                        else
                        {
                            // expand needs to pull first to be "fair" when upstream is not actually slow
                            Pull(_stage.In);
                            Push(_stage.Out, _iterator.Next());
                        }
                    }
                    else
                        Push(_stage.Out, _iterator.Next());
                }
            }
        }

        #endregion

        private readonly Func<TIn, IEnumerator<TOut>> _extrapolate;

        /// <summary>
        /// Creates a stage that uses an iterator supplied for each input to produce output elements while waiting for newer input.
        /// </summary>
        /// <param name="extrapolate">The function that supplies an output iterator for an input; the iterator may be replaced when the next input arrives before all its values are emitted.</param>
        public Expand(Func<TIn, IEnumerator<TOut>> extrapolate)
        {
            _extrapolate = extrapolate;

            Shape = new FlowShape<TIn, TOut>(In, Out);
        }

        /// <summary>
        /// The default attributes for the expand stage.
        /// </summary>
        protected override Attributes InitialAttributes => DefaultAttributes.Expand;

        /// <summary>
        /// The inlet that accepts elements to expand.
        /// </summary>
        public Inlet<TIn> In { get; } = new("expand.in");

        /// <summary>
        /// The outlet that emits elements produced by the expansion function.
        /// </summary>
        public Outlet<TOut> Out { get; } = new("expand.out");

        /// <summary>
        /// The flow shape connecting input elements to expanded output elements.
        /// </summary>
        public override FlowShape<TIn, TOut> Shape { get; }

        /// <summary>
        /// Creates the logic that emits iterator elements for each input.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The logic that expands input elements into output elements.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "Expand";
    }
    
    #nullable enable

    public sealed class NotYetThereSentinel : Exception
    {
        public static readonly NotYetThereSentinel Instance = new();
    }

    public readonly struct SlimResult<T>
    {
        public readonly Exception Error;
        public readonly T Result;

        public static readonly SlimResult<T> NotYetReady =
            new SlimResult<T>(NotYetThereSentinel.Instance, default!);
        public static SlimResult<T> FromTask(Task<T> task)
        {
            return task.IsCanceled || task.IsFaulted
                ? new SlimResult<T>(task.Exception!, default!)
                : new SlimResult<T>(default!, task.Result);
        }
        
        public SlimResult(Exception errorOrSentinel, T result)
        {
            if (result == null)
            {
                Error = errorOrSentinel ?? ReactiveStreamsCompliance
                    .ElementMustNotBeNullException;
                Result = default!;
            }
            else
            {
                Result = result;
                Error = default!;
            }
        }

        public bool IsSuccess()
        {
            return Error == null;
        }

        public bool IsDone()
        {
            return Error != NotYetThereSentinel.Instance;
        }
    }
    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="TIn">TBD</typeparam>
    /// <typeparam name="TOut">TBD</typeparam>
    [InternalApi]
    public sealed class
        SelectValueTaskAsync<TIn, TOut> : GraphStage<FlowShape<TIn, TOut>>
    {
        #region internal classes

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private sealed class Holder<T>
            {
                public SlimResult<T> Element { get; private set; }
                private readonly Action<Holder<T>> _callback;
                private ValueTask<T> _pending;

                /*private static readonly Action<object> OnCompletedAction =
                    CompletionActionVt;

                private static readonly Action<Task<T>, object>
                    TaskCompletedAction = (Task<T> t, object o) =>
                    {
                        var ca = (Holder<T>)o;
                        if (t.IsFaulted)
                        {
                            var exception =
                                t.Exception?.InnerExceptions != null &&
                                t.Exception.InnerExceptions.Count == 1
                                    ? t.Exception.InnerExceptions[0]
                                    : t.Exception;
                            ca.Invoke(Result.Failure<T>(exception!));
                        }
                        else
                        {
                            ca.Invoke(Result.Success(t.Result));
                        }
                    };
                */
                private readonly Action TaskCompletedAction;
                /*
                private static void CompletionActionVt(object discard)
                {
                    var inst = (Holder<T>)discard;
                    var vtCapture = inst._pending;
                    inst._pending = default;
                    if (vtCapture.IsCompletedSuccessfully)
                    {
                        inst.Invoke(Result.Success(vtCapture.Result));
                    }
                    else if (vtCapture.IsCanceled == false)
                    {
                        inst.VTCompletionError(vtCapture);
                    }
                }*/

                private void VTCompletionError(ValueTask<T> vtCapture)
                {
                    var t = vtCapture.AsTask();
                    //We only care about faulted, not canceled.
                    if (t.IsFaulted)
                    {
                        var exception = t.Exception?.InnerExceptions != null &&
                                        t.Exception.InnerExceptions.Count == 1
                            ? t.Exception.InnerExceptions[0]
                            : t.Exception;

                        Invoke(new SlimResult<T>(exception!,default!));
                    }
                    else
                    {
                        // TODO: Incorrect condition, Throw?
                    }
                }

                public Holder(SlimResult<T> element, Action<Holder<T>> callback)
                {
                    _callback = callback;
                    Element = element;
                    TaskCompletedAction = () =>
                    {
                        var inst = this._pending;
                        this._pending = default;
                        if (inst.IsCompletedSuccessfully)
                        {
                            this.Invoke(new SlimResult<T>(default!,inst.Result));
                        }
                        else
                        {
                            this.VTCompletionError(inst);
                        }
                    };
                }

                public void SetElement(SlimResult<T> result)
                {
                    Element = result;
                }

                public void SetContinuation(ValueTask<T> vt)
                {
/*<<<<<<< HEAD
                    var valueTask = vt;
                    var peeker =
                        Unsafe.As<ValueTask<T>, ValueTaskCheatingPeeker<T>>(
                            ref valueTask);
                    if (peeker._obj == null)
                    {
                        Invoke(Result.Success(peeker._result!));
                    }
                    else if (peeker._obj is Task<T> asTask)
                    {
                        asTask.ContinueWith(TaskCompletedAction, this,
                            TaskContinuationOptions.NotOnCanceled);
                    }
                    else
                    {
                        _pending = vt;
                        var source =
                            Unsafe.As<IValueTaskSource<T>>(peeker._obj);
                        source.OnCompleted(OnCompletedAction, this,
                            peeker._token,
                            ValueTaskSourceOnCompletedFlags.None);
                    }
=======*/
                    _pending = vt;
                    vt.ConfigureAwait(true).GetAwaiter()
                        .OnCompleted(TaskCompletedAction);
                }

                public void Invoke(SlimResult<T> result)
                {
                    SetElement(result);
                    _callback(this);
                }
            }

            private static readonly SlimResult<TOut> NotYetThere =
                SlimResult<TOut>.NotYetReady;

            private readonly SelectValueTaskAsync<TIn, TOut> _stage;
            private readonly Decider _decider;
            private IBuffer<Holder<TOut>> _buffer = null!;
            private readonly Action<Holder<TOut>> _taskCallback;

            //Use this to hold on to reused holders.
            private readonly ConcurrentQueue<Holder<TOut>> _holderReuseQueue;
            
            public Logic(Attributes inheritedAttributes,
                SelectValueTaskAsync<TIn, TOut> stage) : base(stage.Shape)
            {
                _stage = stage;
                var attr = inheritedAttributes
                    .GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                _decider = attr != null
                    ? attr.Decider
                    : Deciders.StoppingDecider;

                _taskCallback =
                    GetAsyncCallback<Holder<TOut>>(hc =>
                        HolderCompleted(hc));
                _holderReuseQueue =
                    new ConcurrentQueue<
                        Holder<TOut>>();
                SetHandlers(stage.In, stage.Out, this);
            }

            private Holder<TOut> RentOrGet()
            {
                if (_holderReuseQueue.TryDequeue(out var item))
                {
                    return item;
                }
                else
                {
                    return new Holder<TOut>(NotYetThere, _taskCallback);
                }
            }

            public override void OnPush()
            {
                var message = Grab(_stage.In);
                try
                {
                    var task = _stage._mapFunc(message);
                    var holder = RentOrGet();
                    _buffer.Enqueue(holder);
                    // We dispatch the task if it's ready to optimize away
                    // scheduling it to an execution context
                    if (task.IsCompletedSuccessfully)
                    {
                        holder.SetElement(new SlimResult<TOut>(null!,task.Result));
                        HolderCompleted(holder);
                    }
                    else
                        holder.SetContinuation(task);
                }
                catch (Exception e)
                {
                    onPushErrorDecider(e, message);
                }

                if (Todo < _stage._parallelism && !HasBeenPulled(_stage.In))
                    TryPull(_stage.In);
            }

            private void onPushErrorDecider(Exception e, TIn message)
            {
                var strategy = _decider(e);
                Log.Error(e,
                    "An exception occured inside SelectValueTaskAsync while processing message [{0}]. Supervision strategy: {1}",
                    message, strategy);
                switch (strategy)
                {
                    case Directive.Stop:
                        FailStage(e);
                        break;

                    case Directive.Resume:
                    case Directive.Restart:
                        break;

                    default:
                        throw new AggregateException(
                            $"Unknown SupervisionStrategy directive: {strategy}",
                            e);
                }
            }

            public override void OnUpstreamFinish()
            {
                if (Todo == 0)
                    CompleteStage();
            }

            public override void OnPull() => PushOne();

            private int Todo => _buffer.Used;

            public override void PreStart() =>
                _buffer =
                    Buffer.Create<Holder<TOut>>(_stage._parallelism,
                        Materializer);

            private void PushOne()
            {
                var inlet = _stage.In;
                while (true)
                {
                    if (_buffer.IsEmpty)
                    {
                        if (IsClosed(inlet))
                        {
                            CompleteStage();
                        }
                        else if (!HasBeenPulled(inlet))
                        {
                            Pull(inlet);
                        }
                    }
                    else if (_buffer.Peek()!.Element.IsDone() == false) // Shebang is fine, we checked that the buffer is not empty
                    {
                        if (Todo < _stage._parallelism && !HasBeenPulled(inlet))
                        {
                            TryPull(inlet);
                        }
                    }
                    else
                    {
                        var dequeued = _buffer.Dequeue();
                        var result = dequeued!.Element;
                        dequeued.SetElement(NotYetThere);
                        _holderReuseQueue.Enqueue(dequeued);
                        if (!result.IsSuccess())
                            continue;
                        Push(_stage.Out, result.Result);

                        if (Todo < _stage._parallelism && !HasBeenPulled(inlet))
                            TryPull(inlet);
                    }

                    break;
                }
            }

            private void HolderCompleted(Holder<TOut> holder)
            {
                var element = holder.Element;
                if (element.IsSuccess())
                {
                    if (IsAvailable(_stage.Out))
                        PushOne();
                    return;
                }

                var exception = element.Error;
                var strategy = _decider(exception);
                Log.Error(exception,
                    "An exception occured inside SelectValueTaskAsync while executing Task. Supervision strategy: {0}",
                    strategy);
                switch (strategy)
                {
                    case Directive.Stop:
                        FailStage(exception);
                        break;

                    case Directive.Resume:
                    case Directive.Restart:
                        if (IsAvailable(_stage.Out))
                            PushOne();
                        break;

                    default:
                        throw new AggregateException(
                            $"Unknown SupervisionStrategy directive: {strategy}",
                            exception);
                }
            }

            public override string ToString() =>
                $"SelectValueTaskAsync.Logic(buffer={_buffer})";
        }

        #endregion

        private readonly int _parallelism;
        private readonly Func<TIn, ValueTask<TOut>> _mapFunc;

        /// <summary>
        /// TBD
        /// </summary>
        public readonly Inlet<TIn> In = new("SelectValueTaskAsync.in");

        /// <summary>
        /// TBD
        /// </summary>
        public readonly Outlet<TOut> Out = new("SelectValueTaskAsync.out");

        /// <summary>
        /// TBD
        /// </summary>
        /// <param name="parallelism">TBD</param>
        /// <param name="mapFunc">TBD</param>
        public SelectValueTaskAsync(int parallelism,
            Func<TIn, ValueTask<TOut>> mapFunc)
        {
            _parallelism = parallelism;
            _mapFunc = mapFunc;
            Shape = new FlowShape<TIn, TOut>(In, Out);
        }

        /// <summary>
        /// TBD
        /// </summary>
        protected override Attributes InitialAttributes { get; } =
            Attributes.CreateName("selectValueTaskAsync");

        /// <summary>
        /// TBD
        /// </summary>
        public override FlowShape<TIn, TOut> Shape { get; }

        /// <summary>
        /// TBD
        /// </summary>
        /// <param name="inheritedAttributes">TBD</param>
        /// <returns>TBD</returns>
        protected override GraphStageLogic CreateLogic(
            Attributes inheritedAttributes)
            => new Logic(inheritedAttributes, this);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    #nullable enable
    [InternalApi]
    public sealed class SelectAsync<TIn, TOut> : GraphStage<FlowShape<TIn, TOut>>
    {
        #region internal classes

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private sealed class Holder<T>(object? message, Result<T> element)
            {
                public object? Message { get; } = message;
                
                public Result<T> Element { get; private set; } = element;

                public void SetElement(Result<T> result)
                {
                    Element = result.IsSuccess && result.Value == null
                        ? Result.Failure<T>(ReactiveStreamsCompliance.ElementMustNotBeNullException)
                        : result;
                }
            }

            private static readonly Exception NotYetThereException = new Exception();
            private static readonly Result<TOut> NotYetThere = Result.Failure<TOut>(NotYetThereSentinel.Instance);

            private readonly SelectAsync<TIn, TOut> _stage;
            private readonly Decider _decider;

            private IBuffer<Holder<TOut>> _buffer = null!; // gets initialized in PreStart
            private readonly Action<(Holder<TOut> holder, Result<TOut> result)> _taskCallback;

            public Logic(Attributes inheritedAttributes, SelectAsync<TIn, TOut> stage) : base(stage.Shape)
            {
                _stage = stage;
                var attr = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>();
                _decider = attr != null ? attr.Decider : Deciders.StoppingDecider;

                _taskCallback = GetAsyncCallback<(Holder<TOut> holder, Result<TOut> result)>(t => HolderCompleted(t.holder, t.result));

                SetHandlers(stage.In, stage.Out, this);
            }

            public override void OnPush()
            {
                var message = Grab(_stage.In);
                Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                Debug.Assert(message != null, nameof(message) + " != null");
                Task<TOut> task;
                bool isCompleted;
                try
                {
                    task = _stage._mapFunc(message);
                    isCompleted = task.IsCompleted; // inside the try block, as the function may return null
                }
                catch (Exception e)
                {
                    var strategy = _decider(e);
                    Log.Error(e, "An exception occured inside SelectAsync while processing message [{0}]. Supervision strategy: {1}", message, strategy);
                    switch (strategy)
                    {
                        case Directive.Stop:
                            FailStage(e);
                            break;
                        
                        case Directive.Resume:
                        case Directive.Restart:
                            break;
                        
                        default:
                            throw new ArgumentOutOfRangeException($"Unknown SupervisionStrategy directive: {strategy}", e);
                    }

                    PullIfNeeded();
                    return;
                }

                var holder = new Holder<TOut>(message, NotYetThere);
                _buffer!.Enqueue(holder);

                // We dispatch the task if it's ready to optimize away
                // scheduling it to an execution context.
                // This is outside the try block above, so that an exception thrown by the decider fails the stage
                // instead of being passed to the decider again.
                if (isCompleted)
                {
                    HolderCompleted(holder, Result.FromTask(task));
                }
                else
                {
                    async Task WaitForTask()
                    {
                        Result<TOut> result;
                        try
                        {
                            result = Result.Success(await task);
                        }
                        catch
                        {
                            // Await throws only the first fault. Read the completed task to preserve all faults.
                            result = Result.FromTask(task);
                        }

                        _taskCallback((holder, result));
                    }

                    _ = WaitForTask();
                }

                PullIfNeeded();
            }

            public override void OnUpstreamFinish() => PushOne();

            public override void OnPull() => PushOne();

            public override void PreStart() => _buffer = Buffer.Create<Holder<TOut>>(_stage._parallelism, Materializer);

            private void PushOne()
            {
                Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                // an unfinished element at the head blocks the ones behind it, to keep the order
                while (!_buffer!.IsEmpty && _buffer.Peek()!.Element.Exception != NotYetThereException)
                {
                    // Keep failed tasks in the buffer while upstream is open so that they count toward
                    // parallelism. After upstream closes, drop them without demand so the stage can complete.
                    var result = _buffer.Peek()!.Element;
                    if (!IsAvailable(_stage.Out) && (result.IsSuccess || !IsClosed(_stage.In)))
                        break;

                    _buffer.Dequeue();

                    // A failure only gets here if the supervision strategy, applied in HolderCompleted, was to drop it
                    if (result.IsSuccess)
                        Push(_stage.Out!, result.Value);
                }

                PullIfNeeded();
            }

            private void PullIfNeeded()
            {
                if(IsClosed(_stage.In) && _buffer!.IsEmpty)
                    CompleteStage();
                else if(_buffer!.Used < _stage._parallelism && !HasBeenPulled(_stage.In))
                    TryPull(_stage.In);
                // else already pulled and waiting for next element
            }

            private void HolderCompleted(Holder<TOut> holder, Result<TOut> result)
            {
                // we may not be at the front of the line right now, so save the result for later
                holder.SetElement(result);

                // not the result itself, as the holder turns a null value into a failure
                if (holder.Element.IsSuccess)
                {
                    PushOne();
                    return;
                }
                
                var exception = holder.Element.Exception;
                var strategy = _decider(exception);
                Log.Error(exception, "An exception occured inside SelectAsync while executing Task. Supervision strategy: {0}", strategy);
                switch (strategy)
                {
                    case Directive.Stop:
                        FailStage(exception);
                        break;
                    
                    case Directive.Resume:
                    case Directive.Restart:
                        PushOne();
                        break;
                    
                    default:
                        throw new ArgumentOutOfRangeException($"Unknown SupervisionStrategy directive: {strategy}", exception);
                }
            }

            public override string ToString() => $"SelectAsync.Logic(buffer={_buffer})";
        }

        #endregion

        private readonly int _parallelism;
        private readonly Func<TIn, Task<TOut>> _mapFunc;
        
        public readonly Inlet<TIn> In = new("SelectAsync.in");

        public readonly Outlet<TOut> Out = new("SelectAsync.out");
        
        public SelectAsync(int parallelism, Func<TIn, Task<TOut>> mapFunc)
        {
            _parallelism = parallelism;
            _mapFunc = mapFunc;
            Shape = new FlowShape<TIn, TOut>(In, Out);
        }

        /// <summary>
        /// The default attributes for the ordered asynchronous-select stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = Attributes.CreateName("selectAsync");

        /// <summary>
        /// The flow shape connecting mapped input elements to ordered asynchronous results.
        /// </summary>
        public override FlowShape<TIn, TOut> Shape { get; }

        /// <summary>
        /// Creates logic that runs mapping tasks concurrently and emits results in input order.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>The logic that limits in-flight tasks to the configured parallelism and preserves result order.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(inheritedAttributes, this);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    [InternalApi]
    public sealed class SelectAsyncUnordered<TIn, TOut> : GraphStage<FlowShape<TIn, TOut>>
    {
        #region internal classes

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly SelectAsyncUnordered<TIn, TOut> _stage;
            private readonly Decider _decider;
            private IBuffer<TOut>? _buffer;
            private readonly Action<Result<TOut>> _taskCallback;
            private int _inFlight;

            public Logic(Attributes inheritedAttributes, SelectAsyncUnordered<TIn, TOut> stage) : base(stage.Shape)
            {
                _stage = stage;
                var attr = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>();
                _decider = attr != null ? attr.Decider : Deciders.StoppingDecider;

                _taskCallback = GetAsyncCallback<Result<TOut>>(TaskCompleted);

                SetHandler(_stage.In, this);
                SetHandler(_stage.Out, this);
            }

            public override void OnPush()
            {
                try
                {
                    var task = _stage._mapFunc(Grab(_stage.In));
                    _inFlight++;

                    if (task.IsCompleted)
                        TaskCompleted(Result.FromTask(task));
                    else
                    {
                        // use an async local function to await the task and then run the task callback
                        _ = RunTask(task);
                    }
                }
                catch (Exception e)
                {
                    if (_decider(e) == Directive.Stop)
                        FailStage(e);
                }

                if (Todo < _stage._parallelism && !HasBeenPulled(_stage.In))
                    TryPull(_stage.In);
                return;

                async Task RunTask(Task<TOut> task)
                {
                    Result<TOut> result;
                    try
                    {
                        result = Result.Success(await task);
                    }
                    catch
                    {
                        // Await throws only the first fault. Read the completed task to preserve all faults.
                        result = Result.FromTask(task);
                    }

                    _taskCallback(result);
                }
            }

            public override void OnUpstreamFinish()
            {
                if (Todo == 0)
                    CompleteStage();
            }

            public override void OnPull()
            {
                Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                var inlet = _stage.In;
                if (!_buffer!.IsEmpty)
                    Push(_stage.Out, _buffer.Dequeue());
                else if (IsClosed(inlet) && Todo == 0)
                    CompleteStage();

                if (Todo < _stage._parallelism && !HasBeenPulled(inlet))
                    TryPull(inlet);
            }

            private void TaskCompleted(Result<TOut> result)
            {
                Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                _inFlight--;
                if (result.IsSuccess && result.Value != null)
                {
                    if (IsAvailable(_stage.Out))
                    {
                        if (!HasBeenPulled(_stage.In))
                            TryPull(_stage.In);
                        Push(_stage.Out, result.Value);
                    }
                    else
                        _buffer!.Enqueue(result.Value);
                }
                else
                {
                    var ex = !result.IsSuccess
                        ? result.Exception
                        : ReactiveStreamsCompliance.ElementMustNotBeNullException;
                    if (_decider(ex) == Directive.Stop)
                        FailStage(ex);
                    else if (IsClosed(_stage.In) && Todo == 0)
                        CompleteStage();
                    else if (!HasBeenPulled(_stage.In))
                        TryPull(_stage.In);
                }
            }

            private int Todo
            {
                get
                {
                    Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                    
                    return _inFlight + _buffer!.Used;
                }
            }

            public override void PreStart() => _buffer = Buffer.Create<TOut>(_stage._parallelism, Materializer);

            public override string ToString() => $"SelectAsyncUnordered.Logic(InFlight={_inFlight}, buffer= {_buffer}";
        }

        #endregion

        private readonly int _parallelism;
        private readonly Func<TIn, Task<TOut>> _mapFunc;

        public readonly Inlet<TIn> In = new("SelectAsyncUnordered.in");

        public readonly Outlet<TOut> Out = new("SelectAsyncUnordered.out");
        
        public SelectAsyncUnordered(int parallelism, Func<TIn, Task<TOut>> mapFunc)
        {
            _parallelism = parallelism;
            _mapFunc = mapFunc;
            Shape = new FlowShape<TIn, TOut>(In, Out);
        }
        
        protected override Attributes InitialAttributes { get; } = Attributes.CreateName("selectAsyncUnordered");
        
        public override FlowShape<TIn, TOut> Shape { get; }
        
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(inheritedAttributes, this);
    }

    #nullable restore


    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements passed through the logging stage.</typeparam>
    [InternalApi]
    public sealed class Log<T> : SimpleLinearGraphStage<T>
    {
        private static readonly Attributes.LogLevels DefaultLogLevels = new(
            onElement: LogLevel.DebugLevel,
            onFinish: LogLevel.DebugLevel,
            onFailure: LogLevel.ErrorLevel);

        #region Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly Log<T> _stage;
            private readonly Attributes _inheritedAttributes;
            private readonly Decider _decider;
            private Attributes.LogLevels _logLevels;
            private ILoggingAdapter _log;

            protected override object LogSource => Akka.Event.LogSource.Create(_stage._name);

            public Logic(Log<T> stage, Attributes inheritedAttributes) : base(stage.Shape)
            {
                _stage = stage;
                _inheritedAttributes = inheritedAttributes;
                _decider =
                    inheritedAttributes.GetAttribute(new ActorAttributes.SupervisionStrategy(Deciders.StoppingDecider))
                        .Decider;

                SetHandler(stage.Inlet, this);
                SetHandler(stage.Outlet, this);
            }

            public override void OnPush()
            {
                try
                {
                    var element = Grab(_stage.Inlet);
                    if (IsEnabled(_logLevels.OnElement))
                        _log.Log(_logLevels.OnElement, $"[{_stage._name}] Element: {_stage._extract(element)}");

                    Push(_stage.Outlet, element);
                }
                catch (Exception ex)
                {
                    if (_decider(ex) == Directive.Stop)
                        FailStage(ex);
                    else
                        Pull(_stage.Inlet);
                }
            }

            public override void OnUpstreamFinish()
            {
                if (IsEnabled(_logLevels.OnFinish))
                    _log.Log(_logLevels.OnFinish, $"[{_stage._name}] Upstream finished.");

                CompleteStage();
            }

            public override void OnUpstreamFailure(Exception ex)
            {
                if (IsEnabled(_logLevels.OnFailure))
                {
                    if (_logLevels.OnFailure == LogLevel.ErrorLevel)
                        _log.Error(ex, $"[{_stage._name}] Upstream failed.");
                    else
                        _log.Log(_logLevels.OnFailure,
                            $"[{_stage._name}] Upstream failed, cause: {ex.GetType()} {ex.Message}");
                }

                FailStage(ex);
            }

            public override void OnPull() => Pull(_stage.Inlet);

            public override void OnDownstreamFinish(Exception cause)
            {
                if (IsEnabled(_logLevels.OnFinish))
                    _log.Log(
                        _logLevels.OnFinish,
                        null,
                        "[{0}] Downstream finished. cause: {1}: {2}.",
                        _stage._name,
                        Logging.SimpleName(cause.GetType()),
                        cause.Message);

                InternalOnDownstreamFinish(cause);
            }

            public override void PreStart()
            {
                if (_inheritedAttributes.Contains<Attributes.LogLevels>())
                {
                    _logLevels = _inheritedAttributes.GetAttribute(DefaultLogLevels);
                }
                else
                {
                    _logLevels = new Attributes.LogLevels(_stage._defaultLogLevel, _stage._defaultLogLevel, LogLevel.ErrorLevel);
                }
                if (_stage._adapter != null)
                    _log = _stage._adapter;
                else
                {
                    _log = Log;
                }
            }

            private bool IsEnabled(LogLevel level) =>
                level != Attributes.LogLevels.Off && (level != LogLevel.TraceLevel || _log.IsTraceEnabled());
        }

        #endregion

        private readonly string _name;
        private readonly Func<T, object> _extract;
        private readonly ILoggingAdapter _adapter;
        private readonly LogLevel _defaultLogLevel;

        public Log(string name, Func<T, object> extract, ILoggingAdapter adapter, LogLevel defaultLogLevel)
        {
            _name = name;
            _extract = extract;
            _adapter = adapter;
            _defaultLogLevel = defaultLogLevel;
        }

        // TODO more optimisations can be done here - prepare logOnPush function etc
        /// <summary>
        /// Creates logging logic using the stage name, extractor, adapter, and inherited log and supervision attributes.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including log levels and its supervision strategy.</param>
        /// <returns>The logic that logs configured stream events and forwards elements unchanged.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes)
            => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "Log";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    internal enum TimerKeys
    {
        /// <summary>
        /// Timer key used by the take-within stage.
        /// </summary>
        TakeWithin,
        /// <summary>
        /// Timer key used by the drop-within stage.
        /// </summary>
        DropWithin,
        /// <summary>
        /// Timer key used by the grouped-within stage.
        /// </summary>
        GroupedWithin
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements collected into weighted or time-based groups.</typeparam>
    [InternalApi]
    public sealed class GroupedWeightedWithin<T> : GraphStage<FlowShape<T, IEnumerable<T>>>
    {
        #region Logic

        private sealed class Logic : TimerGraphStageLogic, IInHandler, IOutHandler
        {
            private const string GroupedWeightedWithinTimer = "GroupedWeightedWithinTimer";

            private readonly GroupedWeightedWithin<T> _stage;

            private readonly List<T> _buffer = new();
            private List<System.Diagnostics.ActivityContext> _bufferContexts;
            private T _pending = default;
            private long _pendingWeight = 0L;
            private System.Diagnostics.ActivityContext? _pendingContext;
            // True if:
            // - buf is nonEmpty
            //       AND
            // - (timer fired
            //        OR
            //    totalWeight >= maxWeight
            //        OR
            //    pending != null
            //        OR
            //    upstream completed)
            private bool _pushEagerly;
            private bool _groupEmitted = true;
            private bool _finished;
            private long _totalWeight = 0L;
            private int _totalNumber = 0;
            private bool _hasElements;

            public Logic(GroupedWeightedWithin<T> stage)
                : base(stage.Shape)
            {
                _stage = stage;

                SetHandler(_stage._in, this);
                SetHandler(_stage._out, this);
            }

            public override void PreStart()
            {
                ScheduleRepeatedly(GroupedWeightedWithinTimer, _stage._interval);
                Pull(_stage._in);
            }

            private void NextElement(T element, System.Diagnostics.ActivityContext? elementContext)
            {
                _groupEmitted = false;
                var cost = _stage._costFn(element);
                if (cost < 0L)
                    FailStage(new ArgumentException($"Negative weight [{cost}] for element [{element}] is not allowed"));
                else
                {
                    _hasElements = true;
                    // if there is place (both weight and number) for `elem` in the current group
                    if (_totalWeight + cost <= _stage._maxWeight && _totalNumber + 1 <= _stage._maxNumber)
                    {
                        _buffer.Add(element);
                        if (elementContext.HasValue) (_bufferContexts ??= new List<System.Diagnostics.ActivityContext>()).Add(elementContext.Value);
                        _totalWeight += cost;
                        _totalNumber += 1;

                        // if potentially there is a place (both weight and number) for one more element in the current group
                        if (_totalWeight < _stage._maxWeight && _totalNumber < _stage._maxNumber)
                            Pull(_stage._in);
                        else
                        {
                            // `totalWeight >= maxWeight` which means that downstream can get the next group.
                            if (!IsAvailable(_stage._out))
                            {
                                // we should emit group when downstream becomes available
                                _pushEagerly = true;
                                // we want to pull anyway, since we allow for zero weight elements
                                // but since `emitGroup()` will pull internally (by calling `startNewGroup()`)
                                // we also have to pull if downstream hasn't yet requested an element.
                                Pull(_stage._in);
                            }
                            else
                            {
                                ScheduleRepeatedly(GroupedWeightedWithinTimer, _stage._interval);
                                EmitGroup();
                            }
                        }
                    }
                    else
                    {
                        // if there is a single heavy element that weighs more than the limit
                        if (_totalWeight == 0L && _totalNumber == 0)
                        {
                            _buffer.Add(element);
                            if (elementContext.HasValue) (_bufferContexts ??= new List<System.Diagnostics.ActivityContext>()).Add(elementContext.Value);
                            _totalWeight += cost;
                            _totalNumber += 1;
                            _pushEagerly = true;
                        }
                        else
                        {
                            _pending = element;
                            _pendingWeight = cost;
                            _pendingContext = elementContext;
                        }
                        ScheduleRepeatedly(GroupedWeightedWithinTimer, _stage._interval);
                        TryCloseGroup();
                    }
                }
            }

            private void TryCloseGroup()
            {
                if (IsAvailable(_stage._out)) EmitGroup();
                else if (!EqualityComparer<T>.Default.Equals(_pending, default) || _finished) _pushEagerly = true;
            }

            private void EmitGroup()
            {
                _groupEmitted = true;
                EmitBufferContextsAsFanInLinks();
                Push(_stage._out, _buffer.ToList());
                _buffer.Clear();
                _bufferContexts?.Clear();
                if (!_finished)
                    StartNewGroup();
                else if (!EqualityComparer<T>.Default.Equals(_pending, default))
                {
                    // The trailing pending element also needs to carry its trace context forward
                    // so the downstream sink sees a single-element group with the right parent.
                    if (_pendingContext.HasValue)
                        SetFanInTraceContext(_stage._out, _pendingContext.Value, null);
                    var trailing = _pending;
                    _pending = default;
                    _pendingContext = null;
                    Emit(_stage._out, new List<T> { trailing }, () => CompleteStage());
                }
                else
                    CompleteStage();
            }

            private void EmitBufferContextsAsFanInLinks()
            {
                StreamsDiagnostics.EmitFanInTraceContexts(this, _stage._out, _bufferContexts);
            }

            private void StartNewGroup()
            {
                if (!EqualityComparer<T>.Default.Equals(_pending, default))
                {
                    _totalWeight = _pendingWeight;
                    _totalNumber = 1;
                    _pendingWeight = 0L;
                    _buffer.Add(_pending);
                    if (_pendingContext.HasValue) (_bufferContexts ??= new List<System.Diagnostics.ActivityContext>()).Add(_pendingContext.Value);
                    _pending = default;
                    _pendingContext = null;
                    _groupEmitted = false;
                }
                else
                {
                    _totalWeight = 0L;
                    _totalNumber = 0;
                    _hasElements = false;
                }
                _pushEagerly = false;
                if (IsAvailable(_stage._in))
                {
                    var ctx = CurrentInletTraceContext(_stage._in);
                    NextElement(Grab(_stage._in), ctx);
                }
                else if (!HasBeenPulled(_stage._in)) Pull(_stage._in);
            }

            public void OnPush()
            {
                if (EqualityComparer<T>.Default.Equals(_pending, default))
                {
                    var ctx = CurrentInletTraceContext(_stage._in);
                    NextElement(Grab(_stage._in), ctx); // otherwise keep the element for next round
                }
            }

            public void OnPull()
            {
                if (_pushEagerly) EmitGroup();
            }

            public void OnUpstreamFinish()
            {
                _finished = true;
                if (_groupEmitted) CompleteStage();
                else TryCloseGroup();
            }

            public void OnUpstreamFailure(Exception e) => FailStage(e);

            public void OnDownstreamFinish(Exception cause) => InternalOnDownstreamFinish(cause);

            protected internal override void OnTimer(object timerKey)
            {
                if (_hasElements)
                {
                    if (IsAvailable(_stage._out)) EmitGroup();
                    else _pushEagerly = true;
                }
            }
        }

        #endregion

        private readonly Inlet<T> _in = new("in");
        private readonly Outlet<IEnumerable<T>> _out = new("out");
        private readonly long _maxWeight;
        private readonly int _maxNumber;
        private readonly Func<T, long> _costFn;
        private readonly TimeSpan _interval;

        protected override Attributes InitialAttributes { get; } = DefaultAttributes.GroupedWeightedWithin;

        public override FlowShape<T, IEnumerable<T>> Shape { get; }

        public GroupedWeightedWithin(long maxWeight, int maxNumber,  Func<T, long> costFn, TimeSpan interval)
        {
            if (maxWeight <= 0) throw new ArgumentException("must be greater than 0", nameof(maxWeight));
            if (maxNumber <= 0) throw new ArgumentException("must be greater than 0", nameof(maxNumber));
            if (interval <= TimeSpan.Zero) throw new ArgumentException("must be greater than zero", nameof(interval));

            _maxWeight = maxWeight;
            _maxNumber = maxNumber;
            _costFn = costFn;
            _interval = interval;

            Shape = new FlowShape<T, IEnumerable<T>>(_in, _out);
        }

        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements delayed by this stage.</typeparam>
    #nullable enable
    [InternalApi]
    public sealed class Delay<T> : SimpleLinearGraphStage<T>
    {
        #region internal classes

        private sealed class Logic : TimerGraphStageLogic, IInHandler, IOutHandler
        {
            private const string TimerName = "DelayedTimer";
            private readonly Delay<T> _stage;
            private IBuffer<(long, T)>? _buffer; // buffer has pairs timestamp with upstream element
            private readonly int _size;
            private readonly Action _onPushWhenBufferFull;

            public Logic(Attributes inheritedAttributes, Delay<T> stage) : base(stage.Shape)
            {
                var inputBuffer = inheritedAttributes.GetAttribute<Attributes.InputBuffer>(null);
                if (inputBuffer == null)
                    throw new IllegalStateException($"Couldn't find InputBuffer Attribute for {this}");

                _stage = stage;
                _size = inputBuffer.Max;
                _onPushWhenBufferFull = OnPushStrategy(_stage._strategy);

                SetHandler(_stage.Inlet, this);
                SetHandler(_stage.Outlet, this);
            }

            public void OnPush()
            {
                Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                if (_buffer!.IsFull)
                    _onPushWhenBufferFull();
                else
                {
                    GrabAndPull();
                    if (!IsTimerActive(TimerName))
                        ScheduleOnce(TimerName, _stage._delay);
                }
            }

            public void OnUpstreamFinish() => CompleteIfReady();

            public void OnUpstreamFailure(Exception e) => FailStage(e);

            public void OnPull()
            {
                Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                if (!IsTimerActive(TimerName) && !_buffer!.IsEmpty && NextElementWaitTime < 0)
                    Push(_stage.Outlet, _buffer.Dequeue().Item2);

                if (!IsClosed(_stage.Inlet) && !HasBeenPulled(_stage.Inlet) && PullCondition)
                    Pull(_stage.Inlet);

                CompleteIfReady();
            }

            public void OnDownstreamFinish(Exception cause) => InternalOnDownstreamFinish(cause);

            private long NextElementWaitTime
            {
                get
                {
                    Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                    return (long)_stage._delay.TotalMilliseconds - (DateTime.UtcNow.Ticks - _buffer!.Peek().Item1) * 1000 * 10;
                }
            }

            public override void PreStart() => _buffer = Buffer.Create<(long, T)>(_size, Materializer);

            private void CompleteIfReady()
            {
                Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                if (IsClosed(_stage.Inlet) && _buffer!.IsEmpty)
                    CompleteStage();
            }

            protected internal override void OnTimer(object timerKey)
            {
                Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                if (IsAvailable(_stage.Outlet))
                    Push(_stage.Outlet, _buffer!.Dequeue().Item2);

                if (!_buffer!.IsEmpty)
                {
                    var waitTime = NextElementWaitTime;
                    if (waitTime > 10)
                        ScheduleOnce(TimerName, new TimeSpan(waitTime));
                }

                CompleteIfReady();
            }

            private bool PullCondition
            {
                get
                {
                    Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                    
                    return _stage._strategy != DelayOverflowStrategy.Backpressure || _buffer!.Used < _size;
                }
            }

            private void GrabAndPull()
            {
                Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                _buffer!.Enqueue((DateTime.UtcNow.Ticks, Grab(_stage.Inlet)));
                if (PullCondition)
                    Pull(_stage.Inlet);
            }

            private Action OnPushStrategy(DelayOverflowStrategy strategy)
            {
                switch (strategy)
                {
                    case DelayOverflowStrategy.EmitEarly:
                        return () =>
                        {
                            Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                            if (!IsTimerActive(TimerName))
                                Push(_stage.Outlet, _buffer!.Dequeue().Item2);
                            else
                            {
                                CancelTimer(TimerName);
                                OnTimer(TimerName);
                            }
                        };
                    case DelayOverflowStrategy.DropHead:
                        return () =>
                        {
                            Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                            _buffer!.DropHead();
                            GrabAndPull();
                        };
                    case DelayOverflowStrategy.DropTail:
                        return () =>
                        {
                            Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                            _buffer!.DropTail();
                            GrabAndPull();
                        };
                    case DelayOverflowStrategy.DropNew:
                        return () =>
                        {
                            Grab(_stage.Inlet);
                            if (!IsTimerActive(TimerName))
                                ScheduleOnce(TimerName, _stage._delay);
                        };
                    case DelayOverflowStrategy.DropBuffer:
                        return () =>
                        {
                            Debug.Assert(_buffer != null, nameof(_buffer) + " != null");
                
                            _buffer!.Clear();
                            GrabAndPull();
                        };
                    case DelayOverflowStrategy.Fail:
                        return () => { FailStage(new BufferOverflowException($"Buffer overflow for Delay combinator (max capacity was: {_size})!")); };
                    default:
                        return () => { throw new IllegalStateException($"Delay buffer must never overflow in {strategy} mode"); };
                }
            }
        }

        #endregion

        private readonly TimeSpan _delay;
        private readonly DelayOverflowStrategy _strategy;

        /// <summary>
        /// Creates a stage that delays each buffered element before emitting it.
        /// </summary>
        /// <param name="delay">The configured wait before a buffered element can be emitted; <see cref="DelayOverflowStrategy.EmitEarly"/> may emit the oldest element sooner when the buffer is full.</param>
        /// <param name="strategy">The action to take if the stage's input buffer is full.</param>
        public Delay(TimeSpan delay, DelayOverflowStrategy strategy)
        {
            _delay = delay;
            _strategy = strategy;
        }

        /// <summary>
        /// The default attributes for the delay stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.Delay;

        /// <summary>
        /// Creates timer-based logic that delays elements and applies the configured overflow strategy.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its input-buffer configuration.</param>
        /// <returns>The logic that buffers and emits delayed elements.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(inheritedAttributes, this);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "Delay";
    }
    #nullable restore

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of elements passed through before the timeout.</typeparam>
    [InternalApi]
    public sealed class TakeWithin<T> : SimpleLinearGraphStage<T>
    {
        #region internal class

        private sealed class Logic : TimerGraphStageLogic, IInHandler, IOutHandler
        {
            private readonly TakeWithin<T> _stage;

            public Logic(TakeWithin<T> stage) : base(stage.Shape)
            {
                _stage = stage;

                SetHandler(stage.Inlet, this);
                SetHandler(stage.Outlet, this);
            }

            public void OnPush() => Push(_stage.Outlet, Grab(_stage.Inlet));

            public void OnUpstreamFinish() => CompleteStage();

            public void OnUpstreamFailure(Exception e) => FailStage(e);

            public void OnPull() => Pull(_stage.Inlet);

            public void OnDownstreamFinish(Exception cause) => InternalOnDownstreamFinish(cause);

            protected internal override void OnTimer(object timerKey) => CompleteStage();

            public override void PreStart() => ScheduleOnce("TakeWithinTimer", _stage._timeout);
        }

        #endregion

        private readonly TimeSpan _timeout;

        /// <summary>
        /// Creates a stage that completes after the specified duration.
        /// </summary>
        /// <param name="timeout">The time allowed for the stage to emit input elements.</param>
        public TakeWithin(TimeSpan timeout)
        {
            _timeout = timeout;
        }

        /// <summary>
        /// Creates logic that schedules the completion timeout.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The logic that passes through elements until the timeout or upstream completion.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of input and output elements.</typeparam>
    [InternalApi]
    public sealed class SkipWithin<T> : SimpleLinearGraphStage<T>
    {
        private readonly TimeSpan _timeout;

        #region internal classes

        private sealed class Logic : TimerGraphStageLogic, IInHandler, IOutHandler
        {
            private readonly SkipWithin<T> _stage;
            private bool _allow;

            public Logic(SkipWithin<T> stage) : base(stage.Shape)
            {
                _stage = stage;

                SetHandler(stage.Inlet, this);
                SetHandler(stage.Outlet, this);
            }

            public void OnPush()
            {
                if (_allow)
                    Push(_stage.Outlet, Grab(_stage.Inlet));
                else
                    Pull(_stage.Inlet);
            }

            public void OnUpstreamFinish() => CompleteStage();

            public void OnUpstreamFailure(Exception e) => FailStage(e);

            public void OnPull() => Pull(_stage.Inlet);

            public void OnDownstreamFinish(Exception cause) => InternalOnDownstreamFinish(cause);

            public override void PreStart() => ScheduleOnce("DropWithinTimer", _stage._timeout);

            protected internal override void OnTimer(object timerKey) => _allow = true;
        }

        #endregion

        /// <summary>
        /// Creates a stage that discards elements until the specified duration elapses.
        /// </summary>
        /// <param name="timeout">The duration for which incoming elements are discarded.</param>
        public SkipWithin(TimeSpan timeout)
        {
            _timeout = timeout;
        }

        /// <summary>
        /// Creates logic that schedules when the stage starts passing through elements.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The logic that discards elements before the timeout and forwards later elements.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of input values and the reduction result.</typeparam>
    [InternalApi]
    public sealed class Sum<T> : SimpleLinearGraphStage<T>
    {
        #region internal classes

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly Sum<T> _stage;
            private readonly Decider _decider;
            private T _aggregator;

            public Logic(Sum<T> stage, Attributes inheritedAttributes) : base(stage.Shape)
            {
                _stage = stage;

                var attr = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>(null);
                _decider = attr != null ? attr.Decider : Deciders.StoppingDecider;

                SetInitialInHandler();
                SetHandler(stage.Outlet, this);
            }

            private void SetInitialInHandler()
            {
                SetHandler(_stage.Inlet, onPush: () =>
                {
                    _aggregator = Grab(_stage.Inlet);
                    Pull(_stage.Inlet);
                    SetHandler(_stage.Inlet, this);
                }, onUpstreamFinish: () => FailStage(new NoSuchElementException("Sum over empty stream")));
            }

            public override void OnPush()
            {
                try
                {
                    _aggregator = _stage._reduce(_aggregator, Grab(_stage.Inlet));
                }
                catch (Exception ex)
                {
                    var strategy = _decider(ex);
                    if (strategy == Directive.Stop)
                        FailStage(ex);
                    else if (strategy == Directive.Restart)
                    {
                        _aggregator = default(T);
                        SetInitialInHandler();
                    }
                }
                finally
                {
                    if (!IsClosed(_stage.Inlet))
                        Pull(_stage.Inlet);
                }
            }

            public override void OnPull() => Pull(_stage.Inlet);

            public override void OnUpstreamFinish()
            {
                Push(_stage.Outlet, _aggregator);
                CompleteStage();
            }

            public override string ToString() => $"Sum.Logic(aggregator={_aggregator}";
        }

        #endregion

        private readonly Func<T, T, T> _reduce;

        /// <summary>
        /// Creates a stage that reduces a nonempty input stream to one value and fails if the stream is empty.
        /// </summary>
        /// <param name="reduce">The function that combines the accumulated value with the next element.</param>
        public Sum(Func<T, T, T> reduce)
        {
            _reduce = reduce;
        }

        /// <summary>
        /// The default attributes for the sum stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.Sum;

        /// <summary>
        /// Creates logic that reduces elements under the inherited supervision strategy and fails if upstream completes before the first element.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>The logic that emits the reduction of a nonempty input stream.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "Sum";
    }

    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="TOut">The element type emitted by the original and replacement sources.</typeparam>
    /// <typeparam name="TMat">The materialized value type of a replacement source graph.</typeparam>
    [InternalApi]
    public sealed class RecoverWith<TOut, TMat> : SimpleLinearGraphStage<TOut>
    {
        #region internal classes

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private const int InfiniteRetries = -1;
            private readonly RecoverWith<TOut, TMat> _stage;
            private int _attempt;

            public Logic(RecoverWith<TOut, TMat> stage) : base(stage.Shape)
            {
                _stage = stage;

                SetHandler(stage.Outlet, this);
                SetHandler(stage.Inlet, this);
            }

            public override void OnPush() => Push(_stage.Outlet, Grab(_stage.Inlet));

            public override void OnUpstreamFailure(Exception e) => OnFailure(e);

            public override void OnPull() => Pull(_stage.Inlet);

            private void OnFailure(Exception ex)
            {
                var result = _stage._partialFunction(ex);
                if (result != null &&
                    (_stage._maximumRetries == InfiniteRetries || _attempt < _stage._maximumRetries))
                {
                    SwitchTo(result);
                    _attempt++;
                }
                else
                    FailStage(ex);
            }

            private void SwitchTo(IGraph<SourceShape<TOut>, TMat> source)
            {
                var sinkIn = new SubSinkInlet<TOut>(this, "RecoverWithSink");
                sinkIn.SetHandler(new LambdaInHandler(onPush: () =>
                {
                    if (IsAvailable(_stage.Outlet))
                    {
                        Push(_stage.Outlet, sinkIn.Grab());
                        sinkIn.Pull();
                    }
                }, onUpstreamFinish: () =>
                {
                    if (!sinkIn.IsAvailable)
                        CompleteStage();
                }, onUpstreamFailure: OnFailure));

                void PushOut()
                {
                    Push(_stage.Outlet, sinkIn.Grab());
                    if (!sinkIn.IsClosed)
                        sinkIn.Pull();
                    else
                        CompleteStage();
                }

                var outHandler = new LambdaOutHandler(onPull: () =>
                {
                    if (sinkIn.IsAvailable)
                        PushOut();
                }, onDownstreamFinish: cause => sinkIn.Cancel(cause));

                Source.FromGraph(source).RunWith(sinkIn.Sink, Interpreter.SubFusingMaterializer);
                SetHandler(_stage.Outlet, outHandler);
                sinkIn.Pull();
            }
        }

        #endregion

        private readonly Func<Exception, IGraph<SourceShape<TOut>, TMat>> _partialFunction;
        private readonly int _maximumRetries;

        /// <summary>
        /// Creates a stage that switches to a replacement source when the upstream fails.
        /// </summary>
        /// <param name="partialFunction">Maps an upstream failure to a replacement source, or returns <see langword="null"/> when the failure is not handled.</param>
        /// <param name="maximumRetries">The maximum number of replacement sources to use; use -1 for unlimited retries and 0 to disable retries.</param>
        /// <exception cref="ArgumentException">
        /// Thrown when <paramref name="maximumRetries"/> is less than -1.
        /// </exception>
        public RecoverWith(Func<Exception, IGraph<SourceShape<TOut>, TMat>> partialFunction, int maximumRetries)
        {
            if (maximumRetries < -1)
                throw new ArgumentException("number of retries must be non-negative or equal to -1", nameof(maximumRetries));

            _partialFunction = partialFunction;
            _maximumRetries = maximumRetries;
        }

        /// <summary>
        /// The default attributes for the recover-with stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.RecoverWith;

        /// <summary>
        /// Creates the logic that forwards elements and switches to replacement sources after handled failures.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The graph stage logic.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "RecoverWith";
    }
    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="T">The type of IAsyncEnumerable.</typeparam>
    /// 
    //https://github.com/Horusiath/Akka.Persistence.Pulsar/blob/master/Akka.Persistence.Pulsar/AsyncEnumerableSource.cs
    [InternalApi]
    public sealed class AsyncEnumerable<T> : GraphStage<SourceShape<T>>
    {
        #region internal classes

        private sealed class Logic : OutGraphStageLogic
        {
            private readonly IAsyncEnumerable<T> _enumerable;
            private readonly Outlet<T> _outlet;
            private readonly Action<T> _onSuccess;
            private readonly Action<Exception> _onFailure;
            private readonly Action _onComplete;
            private readonly CancellationTokenSource _completionCts;
            
            private IAsyncEnumerator<T> _enumerator;
            private Task _inFlightMove;

            public Logic(SourceShape<T> shape, IAsyncEnumerable<T> enumerable) : base(shape)
            {
                
                _enumerable = enumerable;
                _outlet = shape.Outlet;
                _onSuccess = GetAsyncCallback<T>(OnSuccess);
                _onFailure = GetAsyncCallback<Exception>(OnFailure);
                _onComplete = GetAsyncCallback(OnComplete);
                _completionCts = new CancellationTokenSource();
                SetHandler(_outlet, this);
            }
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void OnComplete() => CompleteStage();

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void OnFailure(Exception exception) => FailStage(exception);

            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            private void OnSuccess(T element) => Push(_outlet, element);

            public override void PreStart()
            {
                base.PreStart();
                _enumerator = _enumerable.GetAsyncEnumerator(_completionCts.Token);
            }
            
            public override void PostStop()
            {
                try
                {
                    _completionCts.Cancel();
                }
                catch(Exception ex)
                {
                    // This should never happen
                    Log.Debug(ex, "AsyncEnumerable threw while cancelling CancellationTokenSource");
                }

                try
                {
#pragma warning disable CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
                    // Intentionally creating a detached cleanup task
                    CleanupAsync(_inFlightMove);
#pragma warning restore CS4014 // Because this call is not awaited, execution of the current method continues before the call is completed
                }
                catch(Exception ex)
                {
                    Log.Debug(ex, "Underlying async enumerator threw an exception while being disposed.");
                }
                base.PostStop();
                return;

                async Task CleanupAsync(Task inFlightMove)
                {
                    // Wait for any in-flight MoveNextAsync to finish before disposing: IAsyncEnumerator
                    // forbids overlapping MoveNextAsync/DisposeAsync calls. No timeout is used here:
                    // a stuck non-cooperative enumerator can leak this materialization, but a bounded
                    // wait would reintroduce the concurrent DisposeAsync race from #7381.
                    try
                    {
                        if (inFlightMove != null)
                            await inFlightMove.ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        Log.Debug(ex, "In-flight MoveNextAsync faulted before disposal.");
                    }

                    try
                    {
                        if (_enumerator != null)
                            await _enumerator.DisposeAsync().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        // This is best effort exception logging, this log will never appear if the ActorSystem
                        // was shut down before we reach this code (BusEvent was not emitting new logs anymore)
                        Log.Debug(ex, "Underlying async enumerator threw an exception while being disposed.");
                    }
                    finally
                    {
                        _completionCts.Dispose();
                    }
                }
            }

            public override void OnPull()
            {
                var vtask = _enumerator.MoveNextAsync();
                if (vtask.IsCompletedSuccessfully)
                {
                    // When MoveNextAsync returned immediately, we don't need to await.
                    // We can use fast path instead.
                    if (vtask.Result)
                    {
                        // if result is true, it means we got an element. Push it downstream.
                        Push(_outlet, _enumerator.Current);
                    }
                    else
                    {
                        // if result is false, it means enumerator was closed. Complete stage in that case.
                        CompleteStage();
                    }
                }
                else
                {
                    //We immediately fall into wait case.
                    //Unlike Task, we don't have a 'status' Enum to switch off easily,
                    //And Error cases can just live with the small cost of async callback.
                    async Task ProcessTask()
                    {
                        // Since this Action is used as task continuation, we cannot safely call corresponding
                        // OnSuccess/OnFailure/OnComplete methods directly. We need to do that via async callbacks.
                        try
                        {
                            var completed = await vtask.ConfigureAwait(false);
                            if (completed)
                                _onSuccess(_enumerator.Current);
                            else
                                _onComplete();
                        }
                        catch (Exception ex)
                        {
                            _onFailure(ex);
                        }
                    }

                    _inFlightMove = ProcessTask();
                }
            }

            public override void OnDownstreamFinish(Exception cause)
            {
                CompleteStage();
                base.OnDownstreamFinish(cause);
            }

        }

        #endregion
        private readonly Outlet<T> _outlet = new("EnumerableSource.out");
        private readonly Func<IAsyncEnumerable<T>> _factory;

        public AsyncEnumerable(Func<IAsyncEnumerable<T>>  factory)
        {
            _factory = factory;
            Shape = new SourceShape<T>(_outlet);
        }

        public override SourceShape<T> Shape { get; }
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(Shape, _factory());

        protected override Attributes InitialAttributes { get; } = DefaultAttributes.EnumerableSource;

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "EnumerableSource";
    }
    /// <summary>
    /// INTERNAL API
    /// </summary>
    /// <typeparam name="TIn">The type of input elements.</typeparam>
    /// <typeparam name="TOut">The type of elements produced for each input.</typeparam>
    [InternalApi]
    public sealed class StatefulSelectMany<TIn, TOut> : GraphStage<FlowShape<TIn, TOut>>
    {
        #region internal classes

        private sealed class Logic : InAndOutGraphStageLogic
        {
            private readonly StatefulSelectMany<TIn, TOut> _stage;
            private IteratorAdapter<TOut> _currentIterator;
            private readonly Decider _decider;
            private Func<TIn, IEnumerable<TOut>> _plainConcat;

            public Logic(StatefulSelectMany<TIn, TOut> stage, Attributes inheritedAttributes) : base(stage.Shape)
            {
                _stage = stage;
                _decider = inheritedAttributes.GetAttribute(new ActorAttributes.SupervisionStrategy(Deciders.StoppingDecider)).Decider;
                _plainConcat = stage._concatFactory();

                SetHandler(stage._in, this);
                SetHandler(stage._out, this);
            }

            public override void OnPush()
            {
                try
                {
                    _currentIterator = new IteratorAdapter<TOut>(_plainConcat(Grab(_stage._in)).GetEnumerator());
                    PushPull();
                }
                catch (Exception ex)
                {
                    var directive = _decider(ex);
                    switch (directive)
                    {
                        case Directive.Stop:
                            FailStage(ex);
                            break;
                        case Directive.Resume:
                            if (!HasBeenPulled(_stage._in))
                                Pull(_stage._in);
                            break;
                        case Directive.Restart:
                            RestartState();
                            if (!HasBeenPulled(_stage._in))
                                Pull(_stage._in);
                            break;
                        default:
                            throw new ArgumentOutOfRangeException();
                    }
                }
            }

            public override void OnUpstreamFinish()
            {
                if (!HasNext)
                    CompleteStage();
            }

            public override void OnPull() => PushPull();

            private void RestartState()
            {
                _plainConcat = _stage._concatFactory();
                _currentIterator = null;
            }

            private bool HasNext => _currentIterator != null && _currentIterator.HasNext();

            private void PushPull()
            {
                if (HasNext)
                {
                    Push(_stage._out, _currentIterator.Next());
                    if (!HasNext && IsClosed(_stage._in))
                        CompleteStage();
                }
                else if (!IsClosed(_stage._in))
                    Pull(_stage._in);
                else
                    CompleteStage();
            }
        }

        #endregion

        private readonly Func<Func<TIn, IEnumerable<TOut>>> _concatFactory;

        private readonly Inlet<TIn> _in = new("StatefulSelectMany.in");
        private readonly Outlet<TOut> _out = new("StatefulSelectMany.out");

        /// <summary>
        /// Creates a stage that maps each input to zero or more output elements using a stateful mapper.
        /// </summary>
        /// <param name="concatFactory">Creates the mapper used for this materialization; the mapper is called once for each input element.</param>
        public StatefulSelectMany(Func<Func<TIn, IEnumerable<TOut>>> concatFactory)
        {
            _concatFactory = concatFactory;

            Shape = new FlowShape<TIn, TOut>(_in, _out);
        }

        /// <summary>
        /// The default attributes for the stateful select-many stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.StatefulSelectMany;

        /// <summary>
        /// The flow shape connecting the input and output ports.
        /// </summary>
        public override FlowShape<TIn, TOut> Shape { get; }

        /// <summary>
        /// Creates logic that applies the stateful mapper to each input under the inherited supervision strategy.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage, including its supervision strategy.</param>
        /// <returns>The graph stage logic.</returns>
        protected override GraphStageLogic CreateLogic(Attributes inheritedAttributes) => new Logic(this, inheritedAttributes);

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        /// <returns>
        /// A <see cref="string" /> that represents this instance.
        /// </returns>
        public override string ToString() => "StatefulSelectMany";
    }

    [InternalApi]
    public sealed class LazyFlow<TIn, TOut, TMat> : GraphStageWithMaterializedValue<FlowShape<TIn, TOut>, Task<Option<TMat>>>
    {
        #region Internal Logic

        private sealed class Logic : InAndOutGraphStageLogic
        {
#nullable enable
            private readonly LazyFlow<TIn, TOut, TMat> _stage;
            private readonly TaskCompletionSource<Option<TMat>> _promise;
            private readonly Attributes _inheritedAttributes;
            private bool _switching;

            public Logic(LazyFlow<TIn, TOut, TMat> stage, TaskCompletionSource<Option<TMat>> promise,
                Attributes inheritedAttributes)
                : base(stage.Shape)
            {
                _stage = stage;
                _promise = promise;
                _inheritedAttributes = inheritedAttributes;

                SetHandler(stage.In, this);
                SetHandler(stage.Out, this);
            }
#nullable restore

            public override void OnPush()
            {
                var element = Grab(_stage.In);
                _switching = true;

                var cb = GetAsyncCallback<Result<Flow<TIn, TOut, TMat>>>(result =>
                {
                    if (result.IsSuccess && result.Value != null)
                    {
                        // check if the stage is still in need for the lazy flow
                        // (there could have been an OnUpstreamFailure or OnDownstreamFinish in the meantime that has completed the promise)
                        if (!_promise.Task.IsCompleted)
                        {
                            try
                            {
                                var mat = SwitchTo(result.Value, element);
                                _promise.TrySetResult(mat);
                            }
                            catch (Exception ex)
                            {
                                if (_promise.TrySetException(ex))
                                {
                                    // The materialized task may be discarded; observe the fault to avoid a later UnobservedTaskException.
                                    _ = _promise.Task.Exception;
                                }
                                FailStage(ex);
                            }
                        }
                    }
                    else
                    {
                        if (_promise.TrySetException(result.Exception))
                        {
                            // The materialized task may be discarded; observe the fault to avoid a later UnobservedTaskException.
                            _ = _promise.Task.Exception;
                        }
                        FailStage(result.Exception);
                    }
                });

                try
                {
                    _stage._flowFactory(element)
                        .ContinueWith(t => cb(Result.FromTask(t)), TaskContinuationOptions.ExecuteSynchronously);
                }
                catch (Exception ex)
                {
                    if (_promise.TrySetException(ex))
                    {
                        // The materialized task may be discarded; observe the fault to avoid a later UnobservedTaskException.
                        _ = _promise.Task.Exception;
                    }
                    FailStage(ex);
                }
            }

            public override void OnPull() => Pull(_stage.In);

            public override void OnUpstreamFinish()
            {
                // ignore OnUpstreamFinish while the stage is switching but SetKeepGoing
                if (_switching)
                    SetKeepGoing(true);
                else
                {
                    _promise.TrySetResult(Option<TMat>.None);
                    base.OnUpstreamFinish();
                }
            }

            public override void OnUpstreamFailure(Exception ex)
            {
                if (_promise.TrySetException(ex))
                {
                    // The materialized task may be discarded; observe the fault to avoid a later UnobservedTaskException.
                    _ = _promise.Task.Exception;
                }
                base.OnUpstreamFailure(ex);
            }

            public override void OnDownstreamFinish(Exception cause)
            {
                _promise.TrySetResult(Option<TMat>.None);
                base.OnDownstreamFinish(cause);
            }

            private TMat SwitchTo(Flow<TIn, TOut, TMat> flow, TIn firstElement)
            {
                var firstElementPushed = false;

                //
                // ports are wired in the following way:
                //
                // in ~> subOutlet ~> lazyFlow ~> subInlet ~> out
                //

                var subInlet = new SubSinkInlet<TOut>(this, "LazyFlowSubSink");
                var subOutlet = new SubSourceOutlet<TIn>(this, "LazyFlowSubSource");

                // The lazily materialized flow may be constructed from a sink and a source. Therefore termination
                // signals (completion, cancellation, and errors) are not guaranteed to pass through the flow. This
                // means that this stage must not be completed as soon as one side of the flow is finished.
                //
                // Invariant: IsClosed(Out) == subInlet.IsClosed after each event because termination signals (i.e.
                // completion, cancellation, and failure) between these two ports are always forwarded.
                //
                // However, IsClosed(In) and subOutlet.IsClosed may be different. This happens if upstream completes before
                // the cached element was pushed.
                void MaybeCompleteStage()
                {
                    if (IsClosed(_stage.In) && subOutlet.IsClosed && IsClosed(_stage.Out))
                        CompleteStage();
                }

                var runnable = Source.FromGraph(subOutlet.Source)
                    .ViaMaterialized(flow, Keep.Right)
                    .ToMaterialized(subInlet.Sink, Keep.Left);
                var matVal = Interpreter.SubFusingMaterializer.Materialize(runnable, _inheritedAttributes);

                // The stage must not be shut down automatically; it is completed when MaybeCompleteStage decides
                SetKeepGoing(true);

                SetHandler(_stage.In, new LambdaInHandler(
                    () => subOutlet.Push(Grab(_stage.In)),
                    () =>
                    {
                        if (firstElementPushed)
                        {
                            subOutlet.Complete();
                            MaybeCompleteStage();
                        }
                    },
                    ex =>
                    {
                        // propagate exception irrespective if the cached element has been pushed or not
                        subOutlet.Fail(ex);
                        MaybeCompleteStage();
                    }));

                SetHandler(_stage.Out, new LambdaOutHandler(
                    () => subInlet.Pull(),
                    cause =>
                    {
                        subInlet.Cancel(cause);
                        MaybeCompleteStage();
                    }));

                subOutlet.SetHandler(new LambdaOutHandler(
                    () =>
                    {
                        if (firstElementPushed)
                            Pull(_stage.In);
                        else
                        {
                            // the demand can be satisfied right away by the cached element
                            firstElementPushed = true;
                            subOutlet.Push(firstElement);
                            // In.OnUpstreamFinished was not propagated if it arrived before the cached element was pushed
                            // -> check if the completion must be propagated now
                            if (IsClosed(_stage.In))
                            {
                                subOutlet.Complete();
                                MaybeCompleteStage();
                            }
                        }
                    },
                    cause =>
                    {
                        if (!IsClosed(_stage.In)) Cancel(_stage.In, cause);
                        MaybeCompleteStage();
                    }));

                subInlet.SetHandler(new LambdaInHandler(
                    () => Push(_stage.Out, subInlet.Grab()),
                    () =>
                    {
                        Complete(_stage.Out);
                        MaybeCompleteStage();
                    },
                    ex =>
                    {
                        Fail(_stage.Out, ex);
                        MaybeCompleteStage();
                    }));

                if (IsClosed(_stage.Out))
                {
                    // downstream may have been canceled while the stage was switching
                    subInlet.Cancel();
                }
                else
                {
                    subInlet.Pull();
                }

                return matVal;
            }
        }

        #endregion

        private readonly Func<TIn, Task<Flow<TIn, TOut, TMat>>> _flowFactory;

        public LazyFlow(Func<TIn, Task<Flow<TIn, TOut, TMat>>> flowFactory)
        {
            _flowFactory = flowFactory;
            Shape = new FlowShape<TIn, TOut>(In, Out);
        }

        /// <summary>
        /// The inlet that receives elements for the lazily selected flow.
        /// </summary>
        public Inlet<TIn> In { get; } = new("lazySink.In");

        /// <summary>
        /// The outlet that emits elements produced by the selected flow.
        /// </summary>
        public Outlet<TOut> Out { get; } = new("lazySink.Out");

        /// <summary>
        /// The default attributes for the lazy-flow stage.
        /// </summary>
        protected override Attributes InitialAttributes { get; } = DefaultAttributes.LazyFlow;

        /// <summary>
        /// The flow shape connecting the input and output ports.
        /// </summary>
        public override FlowShape<TIn, TOut> Shape { get; }

        /// <summary>
        /// Creates the stage logic and a task for the selected flow's materialized value.
        /// The task contains the selected flow's materialized value, completes with <see cref="Option{T}.None"/> if upstream completes normally before selection starts or downstream cancels before the selected flow is materialized, and faults if upstream or flow creation fails while the task is unresolved.
        /// </summary>
        /// <param name="inheritedAttributes">Attributes inherited by this stage.</param>
        /// <returns>The stage logic and a task containing the optional materialized value of the selected flow.</returns>
        public override ILogicAndMaterializedValue<Task<Option<TMat>>> CreateLogicAndMaterializedValue(Attributes inheritedAttributes)
        {
            var promise = TaskEx.NonBlockingTaskCompletionSource<Option<TMat>>();
            var stageLogic = new Logic(this, promise, inheritedAttributes);
            return new LogicAndMaterializedValue<Task<Option<TMat>>>(stageLogic, promise.Task);
        }

        /// <summary>
        /// Returns a <see cref="string" /> that represents this instance.
        /// </summary>
        public override string ToString() => "LazyFlow";
    }
}

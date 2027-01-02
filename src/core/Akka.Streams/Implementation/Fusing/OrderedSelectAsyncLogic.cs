//-----------------------------------------------------------------------
// <copyright file="OrderedSelectAsyncLogic.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Akka.Event;
using Akka.Streams.Stage;
using Akka.Streams.Supervision;

#nullable enable

namespace Akka.Streams.Implementation.Fusing;

/// <summary>
/// INTERNAL API
///
/// The ordered buffer and supervision of <see cref="SelectAsync{TIn,TOut}"/> and
/// <see cref="SelectValueTaskAsync{TIn,TOut}"/>, which only differ in how they call the mapping function.
/// </summary>
/// <typeparam name="TIn">The type of incoming elements.</typeparam>
/// <typeparam name="TOut">The type of mapped elements.</typeparam>
internal abstract class OrderedSelectAsyncLogic<TIn, TOut> : InAndOutGraphStageLogic
{
    /// <summary>
    /// A slot in the output buffer, which is also the reusable continuation of the task that fills it.
    /// </summary>
    private sealed class Holder
    {
        private readonly OrderedSelectAsyncLogic<TIn, TOut> _logic;
        private readonly Action _continuation;
        private ValueTask<TOut> _pending;
        private SlimResult<TOut> _completed;

        public Holder(OrderedSelectAsyncLogic<TIn, TOut> logic)
        {
            _logic = logic;
            _continuation = OnTaskCompleted;
            Element = SlimResult<TOut>.NotYetReady;
        }

        /// <summary>
        /// The outcome as seen by the stage. Only the stage itself may read or write it.
        /// </summary>
        public SlimResult<TOut> Element { get; set; }

        public void SetContinuation(ValueTask<TOut> task)
        {
            _pending = task;
            task.GetAwaiter().OnCompleted(_continuation);
        }

        // Runs on whichever thread completes the task, so it must not touch Element: the stage could be
        // looking at it. The async callback hands _completed over to the stage.
        private void OnTaskCompleted()
        {
            var task = _pending;
            _pending = default;
            _completed = _logic.GetCompleted(task);
            _logic._taskCallback(this);
        }

        public SlimResult<TOut> TakeCompleted()
        {
            var completed = _completed;
            _completed = default;
            return completed;
        }
    }

    private readonly Inlet<TIn> _in;
    private readonly Outlet<TOut> _out;
    private readonly int _parallelism;
    private readonly string _operatorName;
    private readonly Decider _decider;
    private readonly Action<Holder> _taskCallback;
    private IBuffer<Holder> _buffer = null!; // gets initialized in PreStart

    // Holders that left the buffer, ready to be used again. Never more than the parallelism.
    private readonly Stack<Holder> _freeHolders = new();

    /// <param name="shape">The shape of the stage.</param>
    /// <param name="parallelism">The maximum number of tasks that run at the same time.</param>
    /// <param name="inheritedAttributes">The attributes used to select the supervision strategy.</param>
    /// <param name="operatorName">The name of the operator, for log messages.</param>
    protected OrderedSelectAsyncLogic(FlowShape<TIn, TOut> shape, int parallelism, Attributes inheritedAttributes, string operatorName)
        : base(shape)
    {
        _in = shape.Inlet;
        _out = shape.Outlet;
        _parallelism = parallelism;
        _operatorName = operatorName;
        var attr = inheritedAttributes.GetAttribute<ActorAttributes.SupervisionStrategy>();
        _decider = attr != null ? attr.Decider : Deciders.StoppingDecider;

        _taskCallback = GetAsyncCallback<Holder>(holder => HolderCompleted(holder, holder.TakeCompleted()));

        SetHandlers(_in, _out, this);
    }

    /// <summary>
    /// Calls the mapping function. Anything it throws is passed to the supervision strategy.
    /// </summary>
    protected abstract ValueTask<TOut> Invoke(TIn message);

    /// <summary>
    /// Consumes a completed task. Called exactly once for each task that <see cref="Invoke"/> returned, either right
    /// away or once the task has completed. In the second case it runs on the thread that completed the task, so it
    /// must not touch the state of the stage.
    /// </summary>
    protected virtual SlimResult<TOut> GetCompleted(ValueTask<TOut> task) => SlimResult<TOut>.FromValueTask(task);

    private Holder RentHolder() => _freeHolders.TryPop(out var holder) ? holder : new Holder(this);

    public override void OnPush()
    {
        var message = Grab(_in);
        ValueTask<TOut> task;
        try
        {
            task = Invoke(message);
        }
        catch (Exception e)
        {
            var strategy = _decider(e);
            Log.Error(e, "An exception occured inside {0} while processing message [{1}]. Supervision strategy: {2}", _operatorName, message, strategy);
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

        var holder = RentHolder();
        _buffer.Enqueue(holder);

        // We dispatch the task if it's ready to optimize away
        // scheduling it to an execution context.
        // This is outside the try block above, so that an exception thrown by the decider fails the stage
        // instead of being passed to the decider again.
        if (task.IsCompleted)
            HolderCompleted(holder, GetCompleted(task));
        else
            holder.SetContinuation(task);

        PullIfNeeded();
    }

    public override void OnUpstreamFinish() => PushOne();

    public override void OnPull() => PushOne();

    public override void PreStart() => _buffer = Buffer.Create<Holder>(_parallelism, Materializer);

    private void PushOne()
    {
        // an unfinished element at the head blocks the ones behind it, to keep the order
        while (!_buffer.IsEmpty && _buffer.Peek()!.Element.IsDone())
        {
            // Keep failed tasks in the buffer while upstream is open so that they count toward
            // parallelism. After upstream closes, drop them without demand so the stage can complete.
            var result = _buffer.Peek()!.Element;
            if (!IsAvailable(_out) && (result.IsSuccess() || !IsClosed(_in)))
                break;

            var holder = _buffer.Dequeue()!;

            // The holder's task has completed and its callback has run, so nothing else refers to it
            holder.Element = SlimResult<TOut>.NotYetReady;
            _freeHolders.Push(holder);

            // A failure only gets here if the supervision strategy, applied in HolderCompleted, was to drop it
            if (result.IsSuccess())
                Push(_out, result.Result);
        }

        PullIfNeeded();
    }

    private void PullIfNeeded()
    {
        if (IsClosed(_in) && _buffer.IsEmpty)
            CompleteStage();
        else if (_buffer.Used < _parallelism && !HasBeenPulled(_in))
            TryPull(_in);
        // else already pulled and waiting for next element
    }

    private void HolderCompleted(Holder holder, SlimResult<TOut> result)
    {
        // we may not be at the front of the line right now, so save the result for later
        holder.Element = result;
        if (!result.IsSuccess())
        {
            var exception = result.Error!;
            var strategy = _decider(exception);
            Log.Error(exception, "An exception occured inside {0} while executing Task. Supervision strategy: {1}", _operatorName, strategy);
            switch (strategy)
            {
                case Directive.Stop:
                    FailStage(exception);
                    return;

                case Directive.Resume:
                case Directive.Restart:
                    break;

                default:
                    throw new ArgumentOutOfRangeException($"Unknown SupervisionStrategy directive: {strategy}", exception);
            }
        }

        PushOne();
    }

    public override string ToString() => $"{_operatorName}.Logic(buffer={_buffer})";
}

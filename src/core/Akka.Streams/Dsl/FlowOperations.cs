//-----------------------------------------------------------------------
// <copyright file="FlowOperations.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using Akka.IO;
using Akka.Streams.Dsl.Internal;
using Akka.Streams.Stage;
using Akka.Streams.Util;
using Akka.Util;

// ReSharper disable UnusedMember.Global

namespace Akka.Streams.Dsl
{
    /// <summary>
    /// The set of DSL methods for composing <see cref="Flow{TIn,TOut,TMat}"/> stages together.
    /// </summary>
    public static class FlowOperations
    {
        /// <summary>
        /// Recover allows to send last element on failure and gracefully complete the stream
        /// Since the underlying failure signal onError arrives out-of-band, it might jump over existing elements.
        /// This stage can recover the failure signal, but not the skipped elements, which will be dropped.        
        /// <para/>
        /// Throwing an exception inside Recover will be logged on ERROR level automatically.
        /// <para>
        /// Emits when element is available from the upstream or upstream is failed and pf returns an element
        /// </para>
        /// <para>
        /// Backpressures when downstream backpressures
        /// </para>
        /// <para>
        /// Completes when upstream completes or upstream failed with exception pf can handle
        /// </para>
        /// Cancels when downstream cancels 
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose failure may be recovered.</param>
        /// <param name="partialFunc">Maps a handled failure to a final output element; return <see cref="Option{TOut}.None"/> to propagate the original failure.</param>
        public static Flow<TIn, TOut, TMat> Recover<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, Func<Exception, Option<TOut>> partialFunc)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.Recover(flow, partialFunc);
        }

        /// <summary>
        /// RecoverWith allows to switch to alternative Source on flow failure. It will stay in effect after
        /// a failure has been recovered so that each time there is a failure it is fed into the <paramref name="partialFunc"/> and a new
        /// Source may be materialized.
        /// <para>
        /// Since the underlying failure signal onError arrives out-of-band, it might jump over existing elements.
        /// This stage can recover the failure signal, but not the skipped elements, which will be dropped.
        /// </para>
        /// Throwing an exception inside RecoverWith will be logged on ERROR level automatically.
        /// <para>
        /// Emits when element is available from the upstream or upstream is failed and element is available from alternative Source
        /// </para>
        /// <para>
        /// Backpressures when downstream backpressures
        /// </para>
        /// <para>
        /// Completes when upstream completes or upstream failed with exception pf can handle
        /// </para>
        /// Cancels when downstream cancels 
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose failures may be recovered with another source.</param>
        /// <param name="partialFunc">Selects an alternative source for a handled failure.</param>
        [Obsolete("Use RecoverWithRetries instead. [1.1.2]")]
        public static Flow<TIn, TOut, TMat> RecoverWith<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow,
            Func<Exception, IGraph<SourceShape<TOut>, TMat>> partialFunc)
        {
            return RecoverWithRetries(flow, partialFunc, -1);
        }

        /// <summary>
        /// RecoverWithRetries  allows to switch to alternative Source on flow failure. It will stay in effect after
        /// a failure has been recovered up to <paramref name="attempts"/> number of times so that each time there is a failure it is fed into the <paramref name="partialFunc"/> and a new
        /// Source may be materialized. Note that if you pass in 0, this won't attempt to recover at all. Passing in -1 will behave exactly the same as  <see cref="RecoverWithRetries{TIn,TOut,TMat}"/>.
        /// <para>
        /// Since the underlying failure signal onError arrives out-of-band, it might jump over existing elements.
        /// This stage can recover the failure signal, but not the skipped elements, which will be dropped.
        /// </para>
        /// Throwing an exception inside RecoverWithRetries will be logged on ERROR level automatically.
        /// <para>
        /// Emits when element is available from the upstream or upstream is failed and element is available from alternative Source
        /// </para>
        /// <para>
        /// Backpressures when downstream backpressures
        /// </para>
        /// <para>
        /// Completes when upstream completes or upstream failed with exception <paramref name="partialFunc"/> can handle
        /// </para>
        /// Cancels when downstream cancels 
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The output element type of the original and alternative sources.</typeparam>
        /// <typeparam name="TMat">The flow and alternative source materialized value type.</typeparam>
        /// <param name="flow">The flow whose failures may be recovered with another source.</param>
        /// <param name="partialFunc">Receives the failure cause and returns the new Source to be materialized if any</param>
        /// <param name="attempts">Maximum number of retries or -1 to retry indefinitely</param>
        /// <exception cref="ArgumentException">if <paramref name="attempts"/> is a negative number other than -1</exception>
        public static Flow<TIn, TOut, TMat> RecoverWithRetries<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow,
            Func<Exception, IGraph<SourceShape<TOut>, TMat>> partialFunc, int attempts)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.RecoverWithRetries(flow, partialFunc, attempts);
        }

        /// <summary>
        /// While similar to <see cref="Recover{TIn,TOut,TMat}"/> this stage can be used to transform an error signal to a different one without logging
        /// it as an error in the process. So in that sense it is NOT exactly equivalent to Recover(e => throw e2) since Recover
        /// would log the e2 error. 
        /// <para>
        /// Since the underlying failure signal onError arrives out-of-band, it might jump over existing elements.
        /// This stage can recover the failure signal, but not the skipped elements, which will be dropped.
        /// </para>
        /// Similarily to <see cref="Recover{TIn,TOut,TMat}"/> throwing an exception inside SelectError will be logged.
        /// <para>
        /// Emits when element is available from the upstream or upstream is failed and <paramref name="selector"/> returns an element
        /// </para>
        /// <para>
        /// Backpressures when downstream backpressures
        /// </para>
        /// <para>
        /// Completes when upstream completes or upstream failed with exception returned by the <paramref name="selector"/>
        /// </para>
        /// Cancels when downstream cancels 
        /// </summary>
        /// <param name="flow">The flow whose upstream failures are transformed.</param>
        /// <param name="selector">Receives the failure cause and returns the new cause, return the original exception if no other should be applied</param>
        public static Flow<TIn, TOut, TMat> SelectError<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, Func<Exception, Exception> selector)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.SelectError(flow, selector);
        }

        /// <summary>
        /// Transform this stream by applying the given function <paramref name="mapper"/> to each of the elements
        /// as they pass through this processing step.
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// <para>
        /// Emits when the mapping function <paramref name="mapper"/> returns an element
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// <para>
        /// Cancels when downstream cancels
        /// </para>
        /// </summary>
        /// <typeparam name="T">The element type entering the flow.</typeparam>
        /// <typeparam name="TIn">The current flow output type and mapper input type.</typeparam>
        /// <typeparam name="TOut">The element type returned by <paramref name="mapper"/>.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are mapped.</param>
        /// <param name="mapper">Maps each flow output element to a new output element.</param>
        public static Flow<T, TOut, TMat> Select<T, TIn, TOut, TMat>(this Flow<T, TIn, TMat> flow, Func<TIn, TOut> mapper)
        {
            return (Flow<T, TOut, TMat>)InternalFlowOperations.Select(flow, mapper);
        }

        /// <summary>
        /// This is a simplified version of <seealso cref="WireTap{T}"/> that takes only a simple procedure.
        /// Elements will be passed into this "side channel" delegate, and any of its results will be ignored.
        /// <para>
        /// If the wire-tap operation is slow (it backpressures), elements that would've been sent to it will be dropped instead.
        /// </para>
        /// <para>
        /// This operation is useful for inspecting the passed through element, usually by means of side-effecting
        /// operations (such as `Log`, or emitting metrics), for each element without having to modify it.
        /// </para>
        /// <para>
        /// For logging signals (elements, completion, error) consider using the <see cref="Log{TIn,TOut,TMat}"/> stage instead,
        /// along with appropriate <see cref="Attributes.LogLevels"/>.
        /// </para>
        /// <para>
        /// Emits when upstream emits an element; the same element will be passed to the attached function,
        /// as well as to the downstream stage
        /// </para>
        /// <para>Backpressures when downstream backpressures</para>
        /// <para>Completes when upstream completes</para>
        /// <para>Cancels when downstream cancels</para>
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type observed by the action.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements pass through the wire tap.</param>
        /// <param name="action">Performs a side effect for each output element that reaches the tap.</param>
        public static Flow<TIn, TOut, TMat> WireTap<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, Action<TOut> action) =>
            (Flow<TIn, TOut, TMat>)InternalFlowOperations.WireTap(flow, action);

        /// <summary>
        /// Transform each input element into a sequence of output elements that is
        /// then flattened into the output stream.
        /// 
        /// The returned sequence MUST NOT contain null values,
        /// as they are illegal as stream elements - according to the Reactive Streams specification.
        /// <para>
        /// Emits when the mapping function <paramref name="mapConcater"/> returns an element or there are still remaining elements
        /// from the previously calculated collection
        /// </para>
        /// <para>
        /// Backpressures when downstream backpressures or there are still remaining elements from the
        /// previously calculated collection
        /// </para>
        /// <para>
        /// Completes when upstream completes and all remaining elements has been emitted
        /// </para>
        /// <para>
        /// Cancels when downstream cancels
        /// </para>
        /// </summary>
        /// <typeparam name="T">The element type entering the flow.</typeparam>
        /// <typeparam name="TIn">The current flow output type and mapping-function input type.</typeparam>
        /// <typeparam name="TOut">The element type produced by the mapping function.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are expanded.</param>
        /// <param name="mapConcater">Maps each output element to a sequence that is emitted in order.</param>
        public static Flow<T, TOut, TMat> SelectMany<T, TIn, TOut, TMat>(this Flow<T, TIn, TMat> flow, Func<TIn, IEnumerable<TOut>> mapConcater)
        {
            return (Flow<T, TOut, TMat>)InternalFlowOperations.SelectMany(flow, mapConcater);
        }

        /// <summary>
        /// Transform each input element into an Enumerable of output elements that is
        /// then flattened into the output stream. The transformation is meant to be stateful,
        /// which is enabled by creating the transformation function <paramref name="mapConcaterFactory"/> a new for every materialization —
        /// the returned function will typically close over mutable objects to store state between
        /// invocations. For the stateless variant see <see cref="SelectMany{T,TIn,TOut,TMat}"/>.
        /// 
        /// The returned Enumerable MUST NOT contain null values,
        /// as they are illegal as stream elements - according to the Reactive Streams specification.
        /// <para>
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// Emits when the mapping function returns an element or there are still remaining elements
        /// from the previously calculated collection
        /// </para>
        /// <para>
        /// Backpressures when downstream backpressures or there are still remaining elements from the
        /// previously calculated collection
        /// </para>
        /// <para>
        /// Completes when upstream completes and all remaining elements has been emitted
        /// </para>
        /// <para>
        /// Cancels when downstream cancels
        /// </para>
        /// See also <see cref="SelectMany{T,TIn,TOut,TMat}"/>
        /// </summary>
        /// <typeparam name="T">The element type entering the flow.</typeparam>
        /// <typeparam name="TIn">The current flow output type and mapping-function input type.</typeparam>
        /// <typeparam name="TOut">The element type produced by the stateful mapping function.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are expanded.</param>
        /// <param name="mapConcaterFactory">Creates the mapping function for each materialization.</param>
        public static Flow<T, TOut, TMat> StatefulSelectMany<T, TIn, TOut, TMat>(this Flow<T, TIn, TMat> flow,
            Func<Func<TIn, IEnumerable<TOut>>> mapConcaterFactory)
        {
            return (Flow<T, TOut, TMat>) InternalFlowOperations.StatefulSelectMany(flow, mapConcaterFactory);
        }

        /// <summary>
        /// Transform this stream by applying the given function <paramref name="asyncMapper"/> to each of the elements
        /// as they pass through this processing step. The function returns a <see cref="Task{TOut}"/> and the
        /// value of that task will be emitted downstream. The number of tasks
        /// that shall run in parallel is given as the first argument to <see cref="SelectAsync{T,TIn,TOut,TMat}"/>.
        /// These tasks may complete in any order, but the elements that
        /// are emitted downstream are in the same order as received from upstream.
        /// 
        /// If the group by function <paramref name="asyncMapper"/> throws an exception or if the <see cref="Task"/> is completed
        /// with failure and the supervision decision is <see cref="Supervision.Directive.Stop"/>
        /// the stream will be completed with failure.
        /// 
        /// If the group by function <paramref name="asyncMapper"/> throws an exception or if the <see cref="Task"/> is completed
        /// with failure and the supervision decision is <see cref="Supervision.Directive.Resume"/> or
        /// <see cref="Supervision.Directive.Restart"/> the element is dropped and the stream continues.
        /// <para>
        /// Emits when the task returned by the provided function finishes for the next element in sequence
        /// </para>
        /// <para>
        /// Backpressures when the number of tasks reaches the configured parallelism and the downstream
        /// backpressures or the first task is not completed
        /// </para>
        /// <para>
        /// Completes when upstream completes and all tasks has been completed and all elements has been emitted
        /// </para>
        /// <para>
        /// Cancels when downstream cancels
        /// </para>
        /// </summary>
        /// <seealso cref="SelectAsyncUnordered{T,TIn,TOut,TMat}"/>
        public static Flow<T, TOut, TMat> SelectAsync<T, TIn, TOut, TMat>(this Flow<T, TIn, TMat> flow, int parallelism, Func<TIn, Task<TOut>> asyncMapper)
        {
            return (Flow<T, TOut, TMat>)InternalFlowOperations.SelectAsync(flow, parallelism, asyncMapper);
        }

        /// <summary>
        /// Same as <see cref="SelectAsync{T,TIn,TOut,TMat}"/>, but takes a function that returns a <see cref="ValueTask{TResult}"/>.
        /// Prefer it when <paramref name="asyncMapper"/> often completes synchronously or is backed by pooled value tasks.
        /// Elements are emitted in the order they were received, and failed or cancelled tasks are handled by the
        /// supervision strategy just like in <see cref="SelectAsync{T,TIn,TOut,TMat}"/>. The strategy sees the exception that
        /// awaiting the value task throws. This only differs from <see cref="SelectAsync{T,TIn,TOut,TMat}"/> for a <see cref="Task"/> that holds
        /// several exceptions, which that operator reports as an <see cref="AggregateException"/>.
        /// <para>
        /// Emits when the task returned by the provided function finishes for the next element in sequence
        /// </para>
        /// <para>
        /// Backpressures when the number of tasks reaches the configured parallelism and the downstream
        /// backpressures or the first task is not completed
        /// </para>
        /// <para>
        /// Completes when upstream completes and all tasks has been completed and all elements has been emitted
        /// </para>
        /// <para>
        /// Cancels when downstream cancels
        /// </para>
        /// </summary>
        /// <typeparam name="T">The type of elements that the flow accepts.</typeparam>
        /// <typeparam name="TIn">The type of incoming elements.</typeparam>
        /// <typeparam name="TOut">The type of mapped elements.</typeparam>
        /// <typeparam name="TMat">The type of the materialized value.</typeparam>
        /// <param name="flow">The flow to extend.</param>
        /// <param name="parallelism">The maximum number of tasks that run at the same time.</param>
        /// <param name="asyncMapper">Maps one element.</param>
        /// <returns>The flow with mapped elements.</returns>
        public static Flow<T, TOut, TMat> SelectValueTaskAsync<T, TIn, TOut, TMat>(this Flow<T, TIn, TMat> flow, int parallelism, Func<TIn, ValueTask<TOut>> asyncMapper)
        {
            return (Flow<T, TOut, TMat>)InternalFlowOperations.SelectValueTaskAsync(flow, parallelism, asyncMapper);
        }

        /// <summary>
        /// Transform this stream by applying the given function <paramref name="asyncMapper"/> to each of the elements
        /// as they pass through this processing step. The function returns a <see cref="Task"/> and the
        /// value of that task will be emitted downstream. The number of tasks that shall run in parallel is given as
        /// the first argument to <see cref="SelectAsyncUnordered{T,TIn,TOut,TMat}"/>. Each processed element will be emitted dowstream
        /// as soon as it is ready, i.e. it is possible that the elements are not emitted downstream
        /// in the same order as received from upstream.
        /// 
        /// If the group by function <paramref name="asyncMapper"/> throws an exception or if the <see cref="Task"/> is completed
        /// with failure and the supervision decision is <see cref="Supervision.Directive.Stop"/>
        /// the stream will be completed with failure.
        /// 
        /// If the group by function <paramref name="asyncMapper"/> throws an exception or if the<see cref="Task"/> is completed
        /// with failure and the supervision decision is <see cref="Supervision.Directive.Resume"/> or
        /// <see cref="Supervision.Directive.Restart"/> the element is dropped and the stream continues.
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// <para>
        /// Emits when any of the tasks returned by the provided function complete
        /// </para>
        /// <para>
        /// Backpressures when the number of tasks reaches the configured parallelism and the downstream backpressures
        /// </para>
        /// <para>
        /// Completes when upstream completes and all tasks has been completed and all elements has been emitted
        /// </para>
        /// <para>
        /// Cancels when downstream cancels
        /// </para>
        /// </summary>
        /// <seealso cref="SelectAsync{T,TIn,TOut,TMat}"/>
        public static Flow<T, TOut, TMat> SelectAsyncUnordered<T, TIn, TOut, TMat>(this Flow<T, TIn, TMat> flow, int parallelism, Func<TIn, Task<TOut>> asyncMapper)
        {
            return (Flow<T, TOut, TMat>)InternalFlowOperations.SelectAsyncUnordered(flow, parallelism, asyncMapper);
        }

        /// <summary>
        /// Only pass on those elements that satisfy the given <paramref name="predicate"/>.
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// <para>
        /// Emits when the given <paramref name="predicate"/> returns true for the element
        /// </para>
        /// <para>
        /// Backpressures when the given <paramref name="predicate"/> returns true for the element and downstream backpressures
        /// </para>
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        public static Flow<TIn, TOut, TMat> Where<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, Predicate<TOut> predicate)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.Where(flow, predicate);
        }

        /// <summary>
        /// Only pass on those elements that NOT satisfy the given <paramref name="predicate"/>.
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// <para>
        /// Emits when the given <paramref name="predicate"/> returns true for the element
        /// </para>
        /// <para>
        /// Backpressures when the given <paramref name="predicate"/> returns true for the element and downstream backpressures
        /// </para>
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        public static Flow<TIn, TOut, TMat> WhereNot<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, Predicate<TOut> predicate)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.WhereNot(flow, predicate);
        }

        /// <summary>
        /// Terminate processing (and cancel the upstream publisher) after <paramref name="predicate"/>
        /// returns false for the first time, including the first failed element iff inclusive is true
        /// Due to input buffering some elements may have been requested from upstream publishers
        /// that will then not be processed downstream of this step.
        /// 
        /// The stream will be completed without producing any elements if <paramref name="predicate"/> is false for
        /// the first stream element.
        /// <para>
        /// Emits when the <paramref name="predicate"/> is true
        /// </para>
        /// <para>
        /// Backpressures when downstream backpressures
        /// </para>
        /// <para>
        /// Completes when <paramref name="predicate"/> returned false (or 1 after predicate returns false if <paramref name="inclusive"/>) or upstream completes
        /// </para>
        /// <para>
        /// Cancels when <paramref name="predicate"/> returned false or downstream cancels
        /// </para>
        /// <seealso cref="Limit{TIn,TOut,TMat}"/> <seealso cref="LimitWeighted{TIn,TOut,TMat}"/> 
        /// </summary>
        public static Flow<TIn, TOut, TMat> TakeWhile<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, Predicate<TOut> predicate, bool inclusive = false)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.TakeWhile(flow, predicate, inclusive);
        }

        /// <summary>
        /// Discard elements at the beginning of the stream while <paramref name="predicate"/> is true.
        /// All elements will be taken after <paramref name="predicate"/> returns false first time.
        /// <para>
        /// Emits when <paramref name="predicate"/> returned false and for all following stream elements
        /// </para>
        /// Backpressures when <paramref name="predicate"/> returned false and downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        public static Flow<TIn, TOut, TMat> SkipWhile<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, Predicate<TOut> predicate)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.SkipWhile(flow, predicate);
        }

        /// <summary>
        /// Transform this stream by applying the given function <paramref name="collector"/> to each of the elements
        /// on which the function is defined (read: returns not null) as they pass through this processing step.
        /// Non-matching elements are filtered out.
        /// <para>
        /// Emits when the provided function <paramref name="collector"/> is defined for the element
        /// </para>
        /// Backpressures when the function <paramref name="collector"/> is defined for the element and downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The input element type entering the flow.</typeparam>
        /// <typeparam name="TOut1">The current output type and collector input type.</typeparam>
        /// <typeparam name="TOut2">The type returned by the collector for matching elements.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are collected and filtered.</param>
        /// <param name="collector">Maps each output element to an emitted value; null results are filtered out.</param>
        [Obsolete("Deprecated. Please use Collect(isDefined, collector) instead")]
        public static Flow<TIn, TOut2, TMat> Collect<TIn, TOut1, TOut2, TMat>(this Flow<TIn, TOut1, TMat> flow, Func<TOut1, TOut2> collector)
        {
            return (Flow<TIn, TOut2, TMat>)InternalFlowOperations.Collect(flow, collector);
        }

        /// <summary>
        /// Transform this stream by applying the given function <paramref name="collector"/> to each of the elements
        /// on which the function is defined (read: <paramref name="isDefined"/> returns true) as they pass through this processing step.
        /// Non-matching elements are filtered out.
        /// <para>
        /// Emits when the provided function <paramref name="collector"/> is defined for the element
        /// </para>
        /// Backpressures when the function <paramref name="collector"/> is defined for the element and downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The input element type entering the flow.</typeparam>
        /// <typeparam name="TOut1">The current output type and predicate/collector input type.</typeparam>
        /// <typeparam name="TOut2">The type returned by the collector for elements accepted by the predicate.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are collected and filtered.</param>
        /// <param name="isDefined">Selects output elements for which <paramref name="collector"/> is invoked.</param>
        /// <param name="collector">Maps each selected output element to an emitted value.</param>
        public static Flow<TIn, TOut2, TMat> Collect<TIn, TOut1, TOut2, TMat>(
            this Flow<TIn, TOut1, TMat> flow,
            Func<TOut1, bool> isDefined,
            Func<TOut1, TOut2> collector)
        {
            return (Flow<TIn, TOut2, TMat>)InternalFlowOperations.Collect(flow, isDefined, collector);
        }

        /// <summary>
        /// Chunk up this stream into groups of the given size, with the last group
        /// possibly smaller than requested due to end-of-stream.
        /// <paramref name="n"/> must be positive, otherwise <see cref="ArgumentException"/> is thrown.
        /// <para>
        /// Emits when the specified number of elements has been accumulated or upstream completed
        /// </para>
        /// Backpressures when a group has been assembled and downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type grouped into each sequence.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are grouped.</param>
        /// <param name="n">The maximum number of elements in each group.</param>
        /// <exception cref="ArgumentException">Thrown, if <paramref name="n"/> is less than or equal zero.</exception>
        public static Flow<TIn, IEnumerable<TOut>, TMat> Grouped<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, int n)
        {
            return (Flow<TIn, IEnumerable<TOut>, TMat>)InternalFlowOperations.Grouped(flow, n);
        }

        /// <summary>
        /// Ensure stream boundedness by limiting the number of elements from upstream.
        /// If the number of incoming elements exceeds <paramref name="max"/>, it will signal
        /// upstream failure <see cref="StreamLimitReachedException"/> downstream.
        /// 
        /// Due to input buffering some elements may have been
        /// requested from upstream publishers that will then not be processed downstream
        /// of this step.
        /// 
        /// The stream will be completed without producing any elements if <paramref name="max"/> is zero
        /// or negative.
        /// <para>
        /// Emits when the specified number of elements to take has not yet been reached
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when the defined number of elements has been taken or upstream completes
        /// </para>
        /// Cancels when the defined number of elements has been taken or downstream cancels
        /// </summary>
        /// <seealso cref="Take{TIn,TOut,TMat}"/>
        /// <seealso cref="TakeWithin{TIn,TOut,TMat}"/>
        /// <seealso cref="TakeWhile{TIn,TOut,TMat}"/>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow to limit.</param>
        /// <param name="max">The maximum cumulative number of output elements allowed through the stage.</param>
        public static Flow<TIn, TOut, TMat> Limit<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, long max)
        {
            return LimitWeighted(flow, max, _ => 1L);
        }

        /// <summary>
        /// Ensure stream boundedness by evaluating the cost of incoming elements
        /// using a cost function. Exactly how many elements will be allowed to travel downstream depends on the
        /// evaluated cost of each element. If the accumulated cost exceeds <paramref name="max"/>, it will signal
        /// upstream failure <see cref="StreamLimitReachedException"/> downstream.
        /// 
        /// Due to input buffering some elements may have been
        /// requested from upstream publishers that will then not be processed downstream
        /// of this step.
        /// 
        /// The stream will be completed without producing any elements if <paramref name="max"/> is zero
        /// or negative.
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// <para>
        /// Emits when the specified number of elements to take has not yet been reached
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when the defined number of elements has been taken or upstream completes
        /// </para>
        /// Cancels when the defined number of elements has been taken or downstream cancels
        /// </summary>
        /// <seealso cref="Take{TIn,TOut,TMat}"/>
        /// <seealso cref="TakeWithin{TIn,TOut,TMat}"/>
        /// <seealso cref="TakeWhile{TIn,TOut,TMat}"/>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow to limit by cumulative output cost.</param>
        /// <param name="max">The maximum cumulative cost allowed through the stage.</param>
        /// <param name="costFunc">Returns the cost charged for each flow output element.</param>
        public static Flow<TIn, TOut, TMat> LimitWeighted<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, long max, Func<TOut, long> costFunc)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.LimitWeighted(flow, max, costFunc);
        }

        /// <summary>
        /// Apply a sliding window over the stream and return the windows as groups of elements, with the last group
        /// possibly smaller than requested due to end-of-stream.
        /// 
        /// <paramref name="n"/> must be positive, otherwise IllegalArgumentException is thrown.
        /// <paramref name="step"/> must be positive, otherwise IllegalArgumentException is thrown.
        /// <para>
        /// Emits when enough elements have been collected within the window or upstream completed
        /// </para>
        /// Backpressures when a window has been assembled and downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type contained in each window.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are divided into sliding windows.</param>
        /// <param name="n">The maximum number of elements in a window.</param>
        /// <param name="step">The number of elements by which each successive window advances.</param>
        /// <exception cref="ArgumentException">Thrown when <paramref name="n"/> or <paramref name="step"/> is less than or equal zero.</exception>
        public static Flow<TIn, IEnumerable<TOut>, TMat> Sliding<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, int n, int step = 1)
        {
            return (Flow<TIn, IEnumerable<TOut>, TMat>)InternalFlowOperations.Sliding(flow, n, step);
        }

        /// <summary>
        /// Similar to <see cref="Aggregate{TIn,TOut1,TOut2,TMat}"/> but is not a terminal operation,
        /// emits its current value which starts at <paramref name="zero"/> and then
        /// applies the current and next value to the given function <paramref name="scan"/>,
        /// emitting the next current value.
        /// 
        /// If the function <paramref name="scan"/> throws an exception and the supervision decision is
        /// <see cref="Supervision.Directive.Restart"/> current value starts at <paramref name="zero"/> again
        /// the stream will continue.
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// <para>
        /// Emits when the function scanning the element returns a new element
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut1">The current flow output type consumed by the scan.</typeparam>
        /// <typeparam name="TOut2">The accumulator and emitted element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are scanned.</param>
        /// <param name="zero">The initial accumulator value emitted before processing output elements.</param>
        /// <param name="scan">Combines the current accumulator with each flow output to produce the next accumulator.</param>
        public static Flow<TIn, TOut2, TMat> Scan<TIn, TOut1, TOut2, TMat>(this Flow<TIn, TOut1, TMat> flow, TOut2 zero, Func<TOut2, TOut1, TOut2> scan)
        {
            return (Flow<TIn, TOut2, TMat>)InternalFlowOperations.Scan(flow, zero, scan);
        }

        /// <summary>
        /// Similar to <see cref="Scan{TIn,TOut1,TOut2,TMat}"/> but with a asynchronous function,
        /// emits its current value which starts at <paramref name="zero"/> and then
        /// applies the current and next value to the given function <paramref name="scan"/>
        /// emitting a <see cref="Task{TOut}"/> that resolves to the next current value.
        /// 
        /// If the function <paramref name="scan"/> throws an exception and the supervision decision is
        /// <see cref="Supervision.Directive.Restart"/> current value starts at <paramref name="zero"/> again
        /// the stream will continue.
        /// 
        /// If the function <paramref name="scan"/> throws an exception and the supervision decision is
        /// <see cref="Supervision.Directive.Resume"/> current value starts at the previous
        /// current value, or zero when it doesn't have one, and the stream will continue.
        /// <para>
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// Emits the <see cref="Task{TOut}"/> returned by <paramref name="scan"/> completes
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes upstream completes and the last task returned by <paramref name="scan"/> completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut1">The current flow output type consumed by the asynchronous scan.</typeparam>
        /// <typeparam name="TOut2">The accumulator and emitted element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are scanned asynchronously.</param>
        /// <param name="zero">The initial accumulator value emitted before processing output elements.</param>
        /// <param name="scan">Asynchronously combines the current accumulator with each flow output.</param>
        public static Flow<TIn, TOut2, TMat> ScanAsync<TIn, TOut1, TOut2, TMat>(this Flow<TIn, TOut1, TMat> flow, TOut2 zero, Func<TOut2, TOut1, Task<TOut2>> scan)
        {
            return (Flow<TIn, TOut2, TMat>)InternalFlowOperations.ScanAsync(flow, zero, scan);
        }

        /// <summary>
        /// Similar to <see cref="Scan{TIn,TOut1,TOut2,TMat}"/> but only emits its result when the upstream completes,
        /// after which it also completes. Applies the given function <paramref name="fold"/> towards its current and next value,
        /// yielding the next current value.
        /// 
        /// If the function <paramref name="fold"/> throws an exception and the supervision decision is
        /// <see cref="Supervision.Directive.Restart"/> current value starts at <paramref name="zero"/> again
        /// the stream will continue.
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// <para>
        /// Emits when upstream completes
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut1">The current flow output type consumed by the fold.</typeparam>
        /// <typeparam name="TOut2">The accumulator and final result type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are folded.</param>
        /// <param name="zero">The initial accumulator value.</param>
        /// <param name="fold">Combines the current accumulator with each flow output to produce the next accumulator.</param>
        public static Flow<TIn, TOut2, TMat> Aggregate<TIn, TOut1, TOut2, TMat>(this Flow<TIn, TOut1, TMat> flow, TOut2 zero, Func<TOut2, TOut1, TOut2> fold)
        {
            return (Flow<TIn, TOut2, TMat>)InternalFlowOperations.Aggregate(flow, zero, fold);
        }

        /// <summary>
        /// Similar to <see cref="Aggregate{TIn,TOut1,TOut2,TMat}"/> but with an asynchronous function.
        /// Applies the given function towards its current and next value,
        /// yielding the next current value.
        /// 
        /// If the function <paramref name="fold"/> returns a failure and the supervision decision is
        /// <see cref="Supervision.Directive.Restart"/> current value starts at <paramref name="zero"/> again
        /// the stream will continue.
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// <para>
        /// Emits when upstream completes
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// 
        /// <seealso cref="Aggregate{TIn,TOut1,TOut2,TMat}"/>
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut1">The current flow output type consumed by the asynchronous fold.</typeparam>
        /// <typeparam name="TOut2">The accumulator and final result type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are folded asynchronously.</param>
        /// <param name="zero">The initial accumulator value.</param>
        /// <param name="fold">Asynchronously combines the current accumulator with each flow output.</param>
        public static Flow<TIn, TOut2, TMat> AggregateAsync<TIn, TOut1, TOut2, TMat>(this Flow<TIn, TOut1, TMat> flow, TOut2 zero,
            Func<TOut2, TOut1, Task<TOut2>> fold)
        {
            return (Flow<TIn, TOut2, TMat>)InternalFlowOperations.AggregateAsync(flow, zero, fold);
        }

        /// <summary>
        /// Similar to <see cref="Aggregate{TIn,TOut1,TOut2,TMat}"/> but uses first element as zero element.
        /// Applies the given function <paramref name="reduce"/> towards its current and next value,
        /// yielding the next current value. 
        /// 
        /// If the stream is empty (i.e. completes before signaling any elements),
        /// the sum stage will fail its downstream with a <see cref="NoSuchElementException"/>,
        /// which is semantically in-line with that standard library collections do in such situations.
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// <para>
        /// Emits when upstream completes
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output and reduction result type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are reduced.</param>
        /// <param name="reduce">Combines the current result with the next flow output.</param>
        public static Flow<TIn, TOut, TMat> Sum<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, Func<TOut, TOut, TOut> reduce)
        {
            return (Flow<TIn, TOut, TMat>) InternalFlowOperations.Sum(flow, reduce);
        }

        /// <summary>
        /// Intersperses stream with provided element, similar to how <see cref="string.Join(string,string[])"/>
        /// injects a separator between a collection's elements.
        /// 
        /// Additionally can inject start and end marker elements to stream.
        /// 
        /// In case you want to only prepend or only append an element (yet still use the intercept feature
        /// to inject a separator between elements, you may want to use the following pattern instead of the 3-argument
        /// version of intersperse (See <see cref="Concat{TIn,TOut}"/> for semantics details). 
        /// <para>
        /// Emits when upstream emits (or before with the <paramref name="start"/> element if provided)
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output and separator type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are interspersed.</param>
        /// <param name="start">The element emitted before the flow's output elements.</param>
        /// <param name="inject">The element inserted between consecutive flow output elements.</param>
        /// <param name="end">The element emitted after upstream completion.</param>
        /// <exception cref="ArgumentNullException">Thrown when any of the <paramref name="start"/>, <paramref name="inject"/> or <paramref name="end"/> is undefined.</exception>
        public static Flow<TIn, TOut, TMat> Intersperse<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, TOut start, TOut inject, TOut end)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.Intersperse(flow, start, inject, end);
        }

        /// <summary>
        /// Intersperses stream with provided element, similar to how <see cref="string.Join(string,string[])"/>
        /// injects a separator between a collection's elements.
        /// 
        /// Additionally can inject start and end marker elements to stream.
        /// 
        /// In case you want to only prepend or only append an element (yet still use the intercept feature
        /// to inject a separator between elements, you may want to use the following pattern instead of the 3-argument
        /// version of intersperse (See <see cref="Concat{TIn,TOut}"/> for semantics details). 
        /// <para>
        /// Emits when upstream emits (or before with the <paramref name="inject"/> element if provided)
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output and separator type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are interspersed.</param>
        /// <param name="inject">The element inserted between consecutive flow output elements.</param>
        /// <exception cref="ArgumentNullException">Thrown when <paramref name="inject"/> is undefined.</exception>
        public static Flow<TIn, TOut, TMat> Intersperse<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, TOut inject)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.Intersperse(flow, inject);
        }

        /// <summary>
        /// Chunk up this stream into groups of elements received within a time window,
        /// or limited by the given number of elements, whatever happens first.
        /// Empty groups will not be emitted if no elements are received from upstream.
        /// The last group before end-of-stream will contain the buffered elements
        /// since the previously emitted group.
        /// 
        /// <paramref name="n"/> must be positive, and <paramref name="timeout"/> must be greater than 0 seconds, otherwise
        /// <see cref="ArgumentException"/> is thrown.
        /// <para>
        /// Emits when the configured time elapses since the last group has been emitted
        /// </para>
        /// Backpressures when the configured time elapses since the last group has been emitted
        /// <para>
        /// Completes when upstream completes (emits last group)
        /// </para>
        /// Cancels when downstream completes
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type contained in each group.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are grouped.</param>
        /// <param name="n">The maximum number of elements in a group.</param>
        /// <param name="timeout">The maximum time to wait before emitting a non-empty group.</param>
        /// <exception cref="ArgumentException">Thrown if <paramref name="n"/> is less than or equal zero or <paramref name="timeout"/> is <see cref="TimeSpan.Zero"/>.</exception>
        public static Flow<TIn, IEnumerable<TOut>, TMat> GroupedWithin<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, int n, TimeSpan timeout) =>
            (Flow<TIn, IEnumerable<TOut>, TMat>)InternalFlowOperations.GroupedWithin(flow, n, timeout);

        /// <summary>
        /// Chunk up this stream into groups of elements received within a time window,
        /// or limited by the weight and number of the elements, whatever happens first.
        /// Empty groups will not be emitted if no elements are received from upstream.
        /// The last group before end-of-stream will contain the buffered elements
        /// since the previously emitted group.
        /// <para>
        /// <paramref name="maxWeight"/> must be positive, <paramref name="maxNumber"/> must be positive, and <paramref name="interval"/> must be greater than 0 seconds, 
        /// otherwise <see cref="ArgumentException"/>  is thrown.
        /// </para>
        /// <para>Emits when the configured time elapses since the last group has been emitted or weight limit reached</para>
        /// <para>Backpressures when downstream backpressures, and buffered group(+ pending element) weighs more than `maxWeight` or has more than `maxNumber` elements</para>
        /// A single element whose weight exceeds <paramref name="maxWeight"/> can still be emitted in its own group.
        /// <para>Completes when upstream completes(emits last group)</para>
        /// <para>Cancels when downstream completes</para>
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type contained in each group.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are grouped by weight and time.</param>
        /// <param name="maxWeight">The group weight threshold; a single element heavier than this threshold is emitted in its own group.</param>
        /// <param name="maxNumber">The maximum number of elements buffered in a group.</param>
        /// <param name="costFn">Returns the weight charged for each flow output element.</param>
        /// <param name="interval">The maximum time to wait before emitting a non-empty group.</param>
        public static Flow<TIn, IEnumerable<TOut>, TMat> GroupedWeightedWithin<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, long maxWeight, int maxNumber, TimeSpan interval, Func<TOut, long> costFn) =>
            (Flow<TIn, IEnumerable<TOut>, TMat>)InternalFlowOperations.GroupedWeightedWithin(flow, maxWeight, maxNumber, interval, costFn);

        /// <summary>
        /// Chunk up this stream into groups of elements received within a time window,
        /// or limited by the weight of the elements, whatever happens first.
        /// Empty groups will not be emitted if no elements are received from upstream.
        /// The last group before end-of-stream will contain the buffered elements
        /// since the previously emitted group.
        /// <para>
        /// <paramref name="maxWeight" /> must be positive, and <paramref name="interval"/> must be greater than 0 seconds, 
        /// otherwise <see cref="ArgumentException"/> is thrown.
        /// </para>
        /// A single element whose weight exceeds <paramref name="maxWeight"/> can still be emitted in its own group.
        /// <para>Emits when the configured time elapses since the last group has been emitted or weight limit reached</para>
        /// <para>Backpressures when downstream backpressures, and buffered group(+ pending element) weighs more than `maxWeight`</para>
        /// <para>Completes when upstream completes(emits last group)</para>
        /// <para>Cancels when downstream completes</para>
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type contained in each group.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are grouped by weight and time.</param>
        /// <param name="maxWeight">The group weight threshold; a single element heavier than this threshold is emitted in its own group.</param>
        /// <param name="interval">The maximum time to wait before emitting a non-empty group.</param>
        /// <param name="costFn">Returns the weight charged for each flow output element.</param>
        public static Flow<TIn, IEnumerable<TOut>, TMat> GroupedWeightedWithin<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, long maxWeight, TimeSpan interval, Func<TOut, long> costFn) =>
            (Flow<TIn, IEnumerable<TOut>, TMat>)InternalFlowOperations.GroupedWeightedWithin(flow, maxWeight, interval, costFn);

        /// <summary>
        /// Shifts elements emission in time by a specified amount. It allows to store elements
        /// in internal buffer while waiting for next element to be emitted. Depending on the defined
        /// <see cref="DelayOverflowStrategy"/> it might drop elements or backpressure the upstream if
        /// there is no space available in the buffer.
        /// 
        /// Delay precision is 10ms to avoid unnecessary timer scheduling cycles
        /// 
        /// Internal buffer has default capacity 16. You can set buffer size by calling <see cref="Attributes.CreateInputBuffer"/>
        /// <para>
        /// Emits when there is a pending element in the buffer and configured time for this element elapsed
        ///  <para/> * EmitEarly - strategy do not wait to emit element if buffer is full
        /// </para>
        /// Backpressures when depending on OverflowStrategy
        ///  <para/> * Backpressure - backpressures when buffer is full
        ///  <para/> * DropHead, DropTail, DropBuffer - never backpressures
        ///  <para/> * Fail - fails the stream if buffer gets full
        /// <para>
        /// Completes when upstream completes and buffered elements has been drained
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are delayed.</param>
        /// <param name="of">Time to shift all messages.</param>
        /// <param name="strategy">Strategy that is used when incoming elements cannot fit inside the buffer</param>
        public static Flow<TIn, TOut, TMat> Delay<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, TimeSpan of, DelayOverflowStrategy? strategy = null)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.Delay(flow, of, strategy);
        }

        /// <summary>
        /// Discard the given number of elements at the beginning of the stream.
        /// No elements will be dropped if <paramref name="n"/> is zero or negative.
        /// <para>
        /// Emits when the specified number of elements has been dropped already
        /// </para>
        /// Backpressures when the specified number of elements has been dropped and downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose initial output elements are discarded.</param>
        /// <param name="n">The number of initial output elements to discard.</param>
        public static Flow<TIn, TOut, TMat> Skip<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, long n)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.Skip(flow, n);
        }

        /// <summary>
        /// Discard the elements received within the given duration at beginning of the stream.
        /// <para>
        /// Emits when the specified time elapsed and a new upstream element arrives
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose initial output elements are discarded.</param>
        /// <param name="duration">The time after materialization during which arriving output elements are discarded.</param>
        public static Flow<TIn, TOut, TMat> SkipWithin<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, TimeSpan duration)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.SkipWithin(flow, duration);
        }

        /// <summary>
        /// Terminate processing (and cancel the upstream publisher) after the given
        /// number of elements. Due to input buffering some elements may have been
        /// requested from upstream publishers that will then not be processed downstream
        /// of this step.
        /// 
        /// The stream will be completed without producing any elements if <paramref name="n"/> is zero
        /// or negative.
        /// <para>
        /// Emits when the specified number of elements to take has not yet been reached
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when the defined number of elements has been taken or upstream completes
        /// </para>
        /// Cancels when the defined number of elements has been taken or downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow to limit.</param>
        /// <param name="n">The maximum number of output elements allowed through the stage.</param>
        public static Flow<TIn, TOut, TMat> Take<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, long n)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.Take(flow, n);
        }

        /// <summary>
        /// Terminate processing (and cancel the upstream publisher) after the given
        /// duration. Due to input buffering some elements may have been
        /// requested from upstream publishers that will then not be processed downstream
        /// of this step.
        /// 
        /// Note that this can be combined with <see cref="Take{TIn,TOut,TMat}"/> to limit the number of elements
        /// within the duration.
        /// <para>
        /// Emits when an upstream element arrives
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes or timer fires
        /// </para>
        /// Cancels when downstream cancels or timer fires
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow to limit by duration.</param>
        /// <param name="duration">The duration after materialization during which output elements may pass downstream.</param>
        public static Flow<TIn, TOut, TMat> TakeWithin<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, TimeSpan duration)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.TakeWithin(flow, duration);
        }

        /// <summary>
        /// Allows a faster upstream to progress independently of a slower subscriber by conflating elements into a summary
        /// until the subscriber is ready to accept them. For example a conflate step might average incoming numbers if the
        /// upstream publisher is faster.
        /// 
        /// This version of conflate allows to derive a seed from the first element and change the aggregated type to
        /// be different than the input type. See <see cref="Conflate{TIn,TOut,TMat}"/> for a simpler version that does not change types.
        /// 
        /// This element only rolls up elements if the upstream is faster, but if the downstream is faster it will not
        /// duplicate elements.
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// <para>
        /// Emits when downstream stops backpressuring and there is a conflated element available
        /// </para>
        /// Backpressures when never
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The current flow output type being conflated.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <typeparam name="TSeed">The accumulator type emitted downstream.</typeparam>
        /// <param name="flow">The flow whose output elements are conflated during downstream backpressure.</param>
        /// <param name="seed">Provides the first state for a conflated value using the first unconsumed element as a start</param> 
        /// <param name="aggregate">Takes the currently aggregated value and the current pending element to produce a new aggregate</param>
        public static Flow<TIn, TSeed, TMat> ConflateWithSeed<TIn, TOut, TMat, TSeed>(this Flow<TIn, TOut, TMat> flow, Func<TOut, TSeed> seed, Func<TSeed, TOut, TSeed> aggregate)
        {
            return (Flow<TIn, TSeed, TMat>)InternalFlowOperations.ConflateWithSeed(flow, seed, aggregate);
        }

        /// <summary>
        /// Allows a faster upstream to progress independently of a slower subscriber by conflating elements into a summary
        /// until the subscriber is ready to accept them. For example a conflate step might average incoming numbers if the
        /// upstream publisher is faster.
        /// 
        /// This version of conflate does not change the output type of the stream. See <see cref="ConflateWithSeed{TIn,TOut,TMat,TSeed}"/>
        /// for a more flexible version that can take a seed function and transform elements while rolling up.
        /// 
        /// This element only rolls up elements if the upstream is faster, but if the downstream is faster it will not
        /// duplicate elements.
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// <para>
        /// Emits when downstream stops backpressuring and there is a conflated element available
        /// </para>
        /// Backpressures when never
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output and conflated accumulator type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are conflated during downstream backpressure.</param>
        /// <param name="aggregate">Takes the currently aggregated value and the current pending element to produce a new aggregate</param>
        public static Flow<TIn, TOut, TMat> Conflate<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, Func<TOut, TOut, TOut> aggregate)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.Conflate(flow, aggregate);
        }

        /// <summary>
        /// Allows a faster upstream to progress independently of a slower subscriber by aggregating elements into batches
        /// until the subscriber is ready to accept them.For example a batch step might store received elements in
        /// an array up to the allowed max limit if the upstream publisher is faster.
        ///
        /// This only rolls up elements if the upstream is faster, but if the downstream is faster it will not
        /// duplicate elements.
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// <para>
        /// Emits when downstream stops backpressuring and there is an aggregated element available
        /// </para>
        /// <para>
        /// Backpressures when there are <paramref name="max"/> batched elements and 1 pending element and downstream backpressures
        /// </para>
        /// <para>
        /// Completes when upstream completes and there is no batched/pending element waiting
        /// </para>
        /// <para>
        /// Cancels when downstream cancels
        /// </para>
        /// See also <seealso cref="ConflateWithSeed{TIn,TOut,TMat,TSeed}"/>, <seealso cref="BatchWeighted{TIn,TOut,TOut2,TMat}"/>
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The current flow output type being accumulated.</typeparam>
        /// <typeparam name="TOut2">The batch accumulator type emitted downstream.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are accumulated into batches during downstream backpressure.</param>
        /// <param name="max">maximum number of elements to batch before backpressuring upstream (must be positive non-zero)</param>
        /// <param name="seed">Provides the first state for a batched value using the first unconsumed element as a start</param>
        /// <param name="aggregate">Takes the currently batched value and the current pending element to produce a new aggregate</param>
        public static Flow<TIn,TOut2, TMat> Batch<TIn, TOut, TOut2, TMat>(this Flow<TIn, TOut, TMat> flow, long max,
            Func<TOut, TOut2> seed, Func<TOut2, TOut, TOut2> aggregate)
        {
            return (Flow<TIn, TOut2, TMat>)InternalFlowOperations.Batch(flow, max, seed, aggregate);
        }

        ///  <summary>
        /// Allows a faster upstream to progress independently of a slower subscriber by aggregating elements into batches
        /// until the subscriber is ready to accept them.For example a batch step might concatenate <c>ReadOnlyMemory&lt;byte&gt;</c>
        /// elements up to the allowed max limit if the upstream publisher is faster.
        ///
        /// This element only rolls up elements if the upstream is faster, but if the downstream is faster it will not
        /// duplicate elements.
        ///
        /// Batching will apply for all elements, even if a single element cost is greater than the total allowed limit.
        /// In this case, previous batched elements will be emitted, then the "heavy" element will be emitted (after
        /// being applied with the <paramref name="seed"/> function) without batching further elements with it, and then the rest of the
        /// incoming elements are batched.
        ///
        /// Emits when downstream stops backpressuring and there is a batched element available
        ///
        /// Backpressures when there are <paramref name="max"/> weighted batched elements + 1 pending element and downstream backpressures
        ///
        /// Completes when upstream completes and there is no batched/pending element waiting
        ///
        /// Cancels when downstream cancels
        ///
        /// See also <seealso cref="ConflateWithSeed{TIn,TOut,TMat,TSeed}"/>, <seealso cref="Batch{TIn,TOut,TOut2,TMat}"/>
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The current flow output type being accumulated.</typeparam>
        /// <typeparam name="TOut2">The weighted batch accumulator type emitted downstream.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are accumulated into weighted batches during downstream backpressure.</param>
        /// <param name="max">maximum weight of elements to batch before backpressuring upstream (must be positive non-zero)</param>
        /// <param name="costFunction">a function to compute a single element weight</param>
        /// <param name="seed">Provides the first state for a batched value using the first unconsumed element as a start</param>
        /// <param name="aggregate">Takes the currently batched value and the current pending element to produce a new aggregate</param>
        public static Flow<TIn, TOut2, TMat> BatchWeighted<TIn, TOut, TOut2, TMat>(this Flow<TIn, TOut, TMat> flow, long max, Func<TOut, long> costFunction,
            Func<TOut, TOut2> seed, Func<TOut2, TOut, TOut2> aggregate)
        {
            return (Flow<TIn, TOut2, TMat>)InternalFlowOperations.BatchWeighted(flow, max, costFunction, seed, aggregate);
        }

        /// <summary>
        /// Allows a faster downstream to progress independently of a slower publisher by extrapolating elements from an older
        /// element until new element comes from the upstream. For example an expand step might repeat the last element for
        /// the subscriber until it receives an update from upstream.
        /// 
        /// This element will never "drop" upstream elements as all elements go through at least one extrapolation step.
        /// This means that if the upstream is actually faster than the upstream it will be backpressured by the downstream
        /// subscriber.
        /// 
        /// Expand does not support <see cref="Supervision.Directive.Restart"/> and <see cref="Supervision.Directive.Resume"/>.
        /// Exceptions from the <paramref name="extrapolate"/> function will complete the stream with failure.
        /// <para>
        /// Emits when downstream stops backpressuring
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut1">The current flow output type used as extrapolation state.</typeparam>
        /// <typeparam name="TOut2">The element type emitted by the extrapolator.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements seed successive extrapolation sequences.</param>
        /// <param name="extrapolate">Takes the current extrapolation state to produce an output element and the next extrapolation state.</param>
        public static Flow<TIn, TOut2, TMat> Expand<TIn, TOut1, TOut2, TMat>(this Flow<TIn, TOut1, TMat> flow, Func<TOut1, IEnumerator<TOut2>> extrapolate)
        {
            return (Flow<TIn, TOut2, TMat>)InternalFlowOperations.Expand(flow, extrapolate);
        }

        /// <summary>
        /// Adds a fixed size buffer in the flow that allows to store elements from a faster upstream until it becomes full.
        /// Depending on the defined <see cref="OverflowStrategy"/> it might drop elements or backpressure the upstream if
        /// there is no space available
        /// <para>
        /// Emits when downstream stops backpressuring and there is a pending element in the buffer
        /// </para>
        /// Backpressures when downstream backpressures or depending on OverflowStrategy:
        /// <para/> * Backpressure - backpressures when buffer is full
        /// <para/> * DropHead, DropTail, DropBuffer - never backpressures
        /// <para/> * Fail - fails the stream if buffer gets full
        /// <para>
        /// Completes when upstream completes and buffered elements has been drained
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are buffered.</param>
        /// <param name="size">The size of the buffer in element count</param>
        /// <param name="strategy">Strategy that is used when incoming elements cannot fit inside the buffer</param>
        public static Flow<TIn, TOut, TMat> Buffer<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, int size, OverflowStrategy strategy)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.Buffer(flow, size, strategy);
        }

        /// <summary>
        /// Generic transformation of a stream with a custom processing <see cref="IStage{TIn, TOut}"/>.
        /// This operator makes it possible to extend the <see cref="Flow"/> API when there is no specialized
        /// operator that performs the transformation.
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut1">The current flow output type accepted by the stage.</typeparam>
        /// <typeparam name="TOut2">The element type emitted by the stage.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow to transform.</param>
        /// <param name="stageFactory">Creates the legacy stage used to process flow outputs when this operation is materialized.</param>
        [Obsolete("Use Via(GraphStage) instead. [1.1.2]")]
        public static Flow<TIn, TOut2, TMat> Transform<TIn, TOut1, TOut2, TMat>(this Flow<TIn, TOut1, TMat> flow, Func<IStage<TOut1, TOut2>> stageFactory)
        {
            return (Flow<TIn, TOut2, TMat>)InternalFlowOperations.Transform(flow, stageFactory);
        }

        /// <summary>
        /// Takes up to <paramref name="n"/> elements from the stream and returns a pair containing a strict sequence of the taken element
        /// and a stream representing the remaining elements. If <paramref name="n"/> is zero or negative, then this will return a pair
        /// of an empty collection and a stream containing the whole upstream unchanged.
        /// <para>
        /// Emits when the configured number of prefix elements are available. Emits this prefix, and the rest
        /// as a substream
        /// </para>
        /// Backpressures when downstream backpressures or substream backpressures
        /// <para>
        /// Completes when prefix elements has been consumed and substream has been consumed
        /// </para>
        /// Cancels when downstream cancels or substream cancels
        /// </summary> 
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type in the strict prefix and remaining source.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output is split into a strict prefix and a tail source.</param>
        /// <param name="n">The maximum number of elements placed in the strict prefix.</param>
        public static Flow<TIn, (IImmutableList<TOut>, Source<TOut, NotUsed>), TMat> PrefixAndTail<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, int n)
        {
            return (Flow<TIn, (IImmutableList<TOut>, Source<TOut, NotUsed>), TMat>)InternalFlowOperations.PrefixAndTail(flow, n);
        }

        /// <summary>
        /// This operation demultiplexes the incoming stream into separate output
        /// streams, one for each element key. The key is computed for each element
        /// using the given function. When a new key is encountered for the first time
        /// a new substream is opened and subsequently fed with all elements belonging to
        /// that key.
        /// <para>
        /// WARNING: If <paramref name="allowClosedSubstreamRecreation"/> is set to false (default behavior) the operator 
        /// keeps track of all keys of streams that have already been closed. If you expect an infinite number of keys this 
        /// can cause memory issues. Elements belonging to those keys are drained directly and not send to the substream.
        /// </para>
        /// <para>
        /// Note: If <paramref name="allowClosedSubstreamRecreation"/> is set to true substream completion and incoming 
        /// elements are subject to race-conditions. If elements arrive for a stream that is in the process of closing 
        /// these elements might get lost.
        /// </para>
        /// <para>
        /// The object returned from this method is not a normal <see cref="Flow"/>, it is a 
        /// <see cref="SubFlow{TOut, TMat, TClosed}"/>. This means that after this operator 
        /// all transformations are applied to all encountered substreams in the same fashion. 
        /// Substream mode is exited either by closing the substream (i.e. connecting it to a <see cref="Sink"/>)
        /// or by merging the substreams back together; see the <see cref="SubFlow{TOut,TMat,TClosed}.To{TMat2}"/> and <see cref="SubFlowOperations.MergeToFlow{TIn,TOut,TMat}"/> methods
        /// on <see cref="SubFlow{TOut, TMat, TClosed}"/> for more information.
        /// </para>
        /// <para>
        /// It is important to note that the substreams also propagate back-pressure as any other stream, which means 
        /// that blocking one substream will block the <c>GroupBy</c> operator itself —and thereby all substreams— once all 
        /// internal or explicit buffers are filled.
        /// </para>
        /// <para>
        /// If the group by function <paramref name="groupingFunc"/> throws an exception and the supervision decision
        /// is <see cref="Supervision.Directive.Stop"/> the stream and substreams will be completed with failure.
        /// </para>
        /// <para>
        /// If the group by <paramref name="groupingFunc"/> throws an exception and the supervision decision
        /// is <see cref="Supervision.Directive.Resume"/> or <see cref="Supervision.Directive.Restart"/>
        /// the element is dropped and the stream and substreams continue.
        /// </para>
        /// <para>
        /// Function <paramref name="groupingFunc"/> MUST NOT return <c>null</c>. This will throw exception and trigger supervision decision mechanism.
        /// </para>
        /// <para>**Emits when** an element for which the grouping function returns a group that has not yet been created. Emits the new group.</para>
        /// <para>**Backpressures when** there is an element pending for a group whose substream backpressures</para>
        /// <para>**Completes when** upstream completes</para>
        /// <para>**Cancels when** downstream cancels and all substreams cancel</para>
        /// </summary> 
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type distributed to keyed substreams.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <typeparam name="TKey">The key type returned by <paramref name="groupingFunc"/>.</typeparam>
        /// <param name="flow">The flow whose output is demultiplexed by key.</param>
        /// <param name="maxSubstreams">Configures the maximum number of substreams (keys) that are supported; if more distinct keys are encountered then the stream fails. Set to -1 for infinite substreams.</param>
        /// <param name="groupingFunc">Computes a substream key for each output element.</param>
        /// <param name="allowClosedSubstreamRecreation">Enables recreation of already closed substreams if elements with their corresponding keys arrive after completion</param>
        public static SubFlow<TOut, TMat, Sink<TIn, TMat>> GroupBy<TIn, TOut, TMat, TKey>(this Flow<TIn, TOut, TMat> flow, int maxSubstreams, Func<TOut, TKey> groupingFunc, bool allowClosedSubstreamRecreation) =>
            flow.GroupBy(maxSubstreams, groupingFunc, (f, s) => ((Flow<TIn, Source<TOut, NotUsed>, TMat>)f).To(s), allowClosedSubstreamRecreation);

        /// <summary>
        /// This operation demultiplexes the incoming stream into separate output
        /// streams, one for each element key. The key is computed for each element
        /// using the given function. When a new key is encountered for the first time
        /// a new substream is opened and subsequently fed with all elements belonging to
        /// that key.
        /// <para>
        /// WARNING: If <paramref name="allowClosedSubstreamRecreation"/> is set to false (default behavior) the operator 
        /// keeps track of all keys of streams that have already been closed. If you expect an infinite number of keys this 
        /// can cause memory issues. Elements belonging to those keys are drained directly and not send to the substream.
        /// </para>
        /// <para>
        /// Note: If <paramref name="allowClosedSubstreamRecreation"/> is set to true substream completion and incoming 
        /// elements are subject to race-conditions. If elements arrive for a stream that is in the process of closing 
        /// these elements might get lost.
        /// </para>
        /// <para>
        /// The object returned from this method is not a normal <see cref="Flow"/>, it is a 
        /// <see cref="SubFlow{TOut, TMat, TClosed}"/>. This means that after this operator 
        /// all transformations are applied to all encountered substreams in the same fashion. 
        /// Substream mode is exited either by closing the substream (i.e. connecting it to a <see cref="Sink"/>)
        /// or by merging the substreams back together; see the <see cref="SubFlow{TOut,TMat,TClosed}.To{TMat2}"/> and <see cref="SubFlowOperations.MergeToFlow{TIn,TOut,TMat}"/> methods
        /// on <see cref="SubFlow{TOut, TMat, TClosed}"/> for more information.
        /// </para>
        /// <para>
        /// It is important to note that the substreams also propagate back-pressure as any other stream, which means 
        /// that blocking one substream will block the <c>GroupBy</c> operator itself —and thereby all substreams— once all 
        /// internal or explicit buffers are filled.
        /// </para>
        /// <para>
        /// If the group by function <paramref name="groupingFunc"/> throws an exception and the supervision decision
        /// is <see cref="Supervision.Directive.Stop"/> the stream and substreams will be completed with failure.
        /// </para>
        /// <para>
        /// If the group by <paramref name="groupingFunc"/> throws an exception and the supervision decision
        /// is <see cref="Supervision.Directive.Resume"/> or <see cref="Supervision.Directive.Restart"/>
        /// the element is dropped and the stream and substreams continue.
        /// </para>
        /// <para>
        /// Function <paramref name="groupingFunc"/> MUST NOT return <c>null</c>. This will throw exception and trigger supervision decision mechanism.
        /// </para>
        /// <para>**Emits when** an element for which the grouping function returns a group that has not yet been created. Emits the new group.</para>
        /// <para>**Backpressures when** there is an element pending for a group whose substream backpressures</para>
        /// <para>**Completes when** upstream completes</para>
        /// <para>**Cancels when** downstream cancels and all substreams cancel</para>
        /// </summary> 
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type distributed to keyed substreams.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <typeparam name="TKey">The key type returned by <paramref name="groupingFunc"/>.</typeparam>
        /// <param name="flow">The flow whose output is demultiplexed by key.</param>
        /// <param name="groupingFunc">Computes a substream key for each output element.</param>
        /// <param name="allowClosedSubstreamRecreation">Enables recreation of already closed substreams if elements with their corresponding keys arrive after completion</param>
        public static SubFlow<TOut, TMat, Sink<TIn, TMat>> GroupBy<TIn, TOut, TMat, TKey>(this Flow<TIn, TOut, TMat> flow, Func<TOut, TKey> groupingFunc, bool allowClosedSubstreamRecreation) =>
            flow.GroupBy(-1, groupingFunc, (f, s) => ((Flow<TIn, Source<TOut, NotUsed>, TMat>)f).To(s), allowClosedSubstreamRecreation);

        /// <summary>
        /// This operation demultiplexes the incoming stream into separate output
        /// streams, one for each element key. The key is computed for each element
        /// using the given function. When a new key is encountered for the first time
        /// a new substream is opened and subsequently fed with all elements belonging to
        /// that key.
        /// <para>
        /// WARNING: The stage keeps track of all keys of streams that have already been closed.
        /// If you expect an infinite number of keys this can cause memory issues. Elements belonging
        /// to those keys are drained directly and not send to the substream.
        /// </para>
        /// See <seealso cref="GroupBy{TIn, TOut, TMat, TKey}(Flow{TIn, TOut, TMat}, int, Func{TOut, TKey}, bool)"/>
        /// </summary> 
        /// <remarks>
        /// Use <see cref="SubFlowOperations.MergeToFlow{TIn,TOut,TMat}"/> to merge the substreams back into a <see cref="Flow{TIn,TOut,TMat}"/>.
        /// </remarks>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type distributed to keyed substreams.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <typeparam name="TKey">The key type returned by <paramref name="groupingFunc"/>.</typeparam>
        /// <param name="flow">The flow whose output is demultiplexed by key.</param>
        /// <param name="maxSubstreams">Configures the maximum number of substreams (keys) that are supported; if more distinct keys are encountered then the stream fails. Set to -1 for infinite substreams.</param>
        /// <param name="groupingFunc">Computes a substream key for each output element.</param>
        public static SubFlow<TOut, TMat, Sink<TIn, TMat>> GroupBy<TIn, TOut, TMat, TKey>(this Flow<TIn, TOut, TMat> flow, int maxSubstreams, Func<TOut, TKey> groupingFunc) =>
            flow.GroupBy(maxSubstreams, groupingFunc, (f, s) => ((Flow<TIn, Source<TOut, NotUsed>, TMat>)f).To(s), false);

        /// <summary>
        /// This operation demultiplexes the incoming stream into separate output
        /// streams, one for each element key. The key is computed for each element
        /// using the given function. When a new key is encountered for the first time
        /// a new substream is opened and subsequently fed with all elements belonging to
        /// that key.
        /// <para>
        /// WARNING: The stage keeps track of all keys of streams that have already been closed.
        /// If you expect an infinite number of keys this can cause memory issues. Elements belonging
        /// to those keys are drained directly and not send to the substream.
        /// </para>
        /// See <seealso cref="GroupBy{TIn, TOut, TMat, TKey}(Flow{TIn, TOut, TMat}, int, Func{TOut, TKey}, bool)"/>
        /// </summary> 
        /// <remarks>
        /// Use <see cref="SubFlowOperations.MergeToFlow{TIn,TOut,TMat}"/> to merge the substreams back into a <see cref="Flow{TIn,TOut,TMat}"/>.
        /// </remarks>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type distributed to keyed substreams.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <typeparam name="TKey">The key type returned by <paramref name="groupingFunc"/>.</typeparam>
        /// <param name="flow">The flow whose output is demultiplexed by key.</param>
        /// <param name="groupingFunc">Computes a substream key for each output element.</param>
        public static SubFlow<TOut, TMat, Sink<TIn, TMat>> GroupBy<TIn, TOut, TMat, TKey>(this Flow<TIn, TOut, TMat> flow, Func<TOut, TKey> groupingFunc) =>
            flow.GroupBy(-1, groupingFunc, (f, s) => ((Flow<TIn, Source<TOut, NotUsed>, TMat>)f).To(s), false);

        /// <summary>
        /// This operation applies the given predicate to all incoming elements and
        /// emits them to a stream of output streams, always beginning a new one with
        /// the current element if the given predicate returns true for it. This means
        /// that for the following series of predicate values, three substreams will
        /// be produced with lengths 1, 2, and 3:
        /// 
        /// {{{
        /// false,             // element goes into first substream
        /// true, false,       // elements go into second substream
        /// true, false, false // elements go into third substream
        /// }}}
        /// 
        /// In case the * first * element of the stream matches the predicate, the first
        /// substream emitted by splitWhen will start from that element. For example:
        /// 
        /// {{{
        /// true, false, false // first substream starts from the split-by element
        /// true, false        // subsequent substreams operate the same way
        /// }}}
        /// 
        /// The object returned from this method is not a normal <see cref="Source{TOut,TMat}"/> or <see cref="Flow{TIn,TOut,TMat}"/>,
        /// it is a <see cref="SubFlow{TOut,TMat,TClosed}"/>. This means that after this combinator all transformations
        /// are applied to all encountered substreams in the same fashion. Substream mode
        /// is exited either by closing the substream (i.e. connecting it to a <see cref="Sink{TIn,TMat}"/>)
        /// or by merging the substreams back together; see the <see cref="SubFlow{TOut,TMat,TClosed}.To{TMat2}"/> and 
        /// <see cref="SubFlowOperations.MergeToFlow{TIn,TOut,TMat}"/> methods
        /// on <see cref="SubFlow{TOut,TMat,TClosed}"/> for more information.
        /// 
        /// It is important to note that the substreams also propagate back-pressure as
        /// any other stream, which means that blocking one substream will block the <see cref="SplitWhen{TIn,TOut,TMat}(Flow{TIn,TOut,TMat},SubstreamCancelStrategy,Func{TOut,bool})"/>
        /// operator itself—and thereby all substreams—once all internal or
        /// explicit buffers are filled.
        /// 
        /// If the split <paramref name="predicate"/> throws an exception and the supervision decision
        /// is <see cref="Supervision.Directive.Stop"/> the stream and substreams will be completed
        /// with failure.
        /// 
        /// If the split <paramref name="predicate"/> throws an exception and the supervision decision
        /// is <see cref="Supervision.Directive.Resume"/> or <see cref="Supervision.Directive.Restart"/>
        /// the element is dropped and the stream and substreams continue.
        /// <para>
        /// Emits when an element for which the provided predicate is true, opening and emitting
        /// a new substream for subsequent element
        /// </para>
        /// Backpressures when there is an element pending for the next substream, but the previous
        /// is not fully consumed yet, or the substream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels and substreams cancel
        /// </summary>
        /// <seealso cref="SplitAfter{TIn,TOut,TMat}(Flow{TIn,TOut,TMat},SubstreamCancelStrategy,Func{TOut,bool})"/> 
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type distributed among substreams.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output is split into substreams.</param>
        /// <param name="substreamCancelStrategy">Controls whether substream cancellation drains or propagates to the parent stream.</param>
        /// <param name="predicate">Starts a new substream when it returns true; that element begins the new substream.</param>
        public static SubFlow<TOut, TMat, Sink<TIn, TMat>> SplitWhen<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, SubstreamCancelStrategy substreamCancelStrategy, Func<TOut, bool> predicate)
        {
            return flow.SplitWhen(substreamCancelStrategy, predicate, (f, s) => ((Flow<TIn, Source<TOut, NotUsed>, TMat>) f).To(s));
        }

        /// <summary>
        /// This operation applies the given predicate to all incoming elements and
        /// emits them to a stream of output streams, always beginning a new one with
        /// the current element if the given predicate returns true for it.
        /// </summary>
        /// <remarks>
        /// Use <see cref="SubFlowOperations.MergeToFlow{TIn,TOut,TMat}"/> to merge the substreams back into a <see cref="Flow{TIn,TOut,TMat}"/>.
        /// </remarks>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type distributed among substreams.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output is split into substreams.</param>
        /// <param name="predicate">Starts a new substream when it returns true; that element begins the new substream.</param>
        public static SubFlow<TOut, TMat, Sink<TIn, TMat>> SplitWhen<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, Func<TOut, bool> predicate)
        {
            return SplitWhen(flow, SubstreamCancelStrategy.Drain, predicate);
        }

        /// <summary>
        /// This operation applies the given predicate to all incoming elements and
        /// emits them to a stream of output streams.It * ends * the current substream when the
        /// predicate is true. This means that for the following series of predicate values,
        /// three substreams will be produced with lengths 2, 2, and 3:
        ///
        /// {{{
        /// false, true,        // elements go into first substream
        /// false, true,        // elements go into second substream
        /// false, false, true  // elements go into third substream
        /// }}}
        ///
        /// The object returned from this method is not a normal <see cref="Source"/> or <see cref="Flow"/>,
        /// it is a <see cref="SubFlow{TOut,TMat,TClosed}"/>. This means that after this combinator all transformations
        /// are applied to all encountered substreams in the same fashion. Substream mode
        /// is exited either by closing the substream (i.e.connecting it to a <see cref="Sink"/>)
        /// or by merging the substreams back together; see the <see cref="SubFlow{TOut,TMat,TClosed}.To{TMat2}"/> and <see cref="SubFlowOperations.MergeToFlow{TIn,TOut,TMat}"/> methods
        /// on <see cref="SubFlow{TOut,TMat,TClosed}"/> for more information.
        ///
        /// It is important to note that the substreams also propagate back-pressure as
        /// any other stream, which means that blocking one substream will block the <see cref="SplitAfter{TIn,TOut,TMat}(Flow{TIn,TOut,TMat},SubstreamCancelStrategy,Func{TOut,bool})"/>
        /// operator itself—and thereby all substreams—once all internal or
        /// explicit buffers are filled.
        ///
        /// If the split <paramref name="predicate"/> throws an exception and the supervision decision
        /// is <see cref="Supervision.Directive.Stop"/> the stream and substreams will be completed
        /// with failure.
        ///
        /// If the split <paramref name="predicate"/> throws an exception and the supervision decision
        /// is <see cref="Supervision.Directive.Resume"/> or <see cref="Supervision.Directive.Restart"/>
        /// the element is dropped and the stream and substreams continue.
        /// <para>
        /// Emits when an element passes through.When the provided predicate is true it emits the element
        /// and opens a new substream for subsequent element
        /// </para>
        /// Backpressures when there is an element pending for the next substream, but the previous
        /// is not fully consumed yet, or the substream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels and substreams cancel
        /// </summary>
        /// <seealso cref="SplitWhen{TIn,TOut,TMat}(Flow{TIn,TOut,TMat},SubstreamCancelStrategy,Func{TOut,bool})"/> 
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type distributed among substreams.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output is split into substreams.</param>
        /// <param name="substreamCancelStrategy">Controls whether substream cancellation drains or propagates to the parent stream.</param>
        /// <param name="predicate">Ends the current substream after the element for which it returns true.</param>
        public static SubFlow<TOut, TMat, Sink<TIn, TMat>> SplitAfter<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, SubstreamCancelStrategy substreamCancelStrategy, Func<TOut, bool> predicate)
        {
            return flow.SplitAfter(substreamCancelStrategy, predicate, (f, s) => ((Flow<TIn, Source<TOut, NotUsed>, TMat>) f).To(s));
        }

        /// <summary>
        /// This operation applies the given predicate to all incoming elements and
        /// emits them to a stream of output streams. It *ends* the current substream when the
        /// predicate is true.
        /// </summary>
        /// <remarks>
        /// Use <see cref="SubFlowOperations.MergeToFlow{TIn,TOut,TMat}"/> to merge the substreams back into a <see cref="Flow{TIn,TOut,TMat}"/>.
        /// </remarks>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type distributed among substreams.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output is split into substreams.</param>
        /// <param name="predicate">Ends the current substream after the element for which it returns true.</param>
        public static SubFlow<TOut, TMat, Sink<TIn, TMat>> SplitAfter<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, Func<TOut, bool> predicate)
        {
            return SplitAfter(flow, SubstreamCancelStrategy.Drain, predicate);
        }

        /// <summary>
        /// Transform each input element into a <see cref="Source{TOut,TMat}"/> of output elements that is
        /// then flattened into the output stream by concatenation,
        /// fully consuming one Source after the other.
        /// <para>
        /// Emits when a currently consumed substream has an element available
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes and all consumed substreams complete
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut1">The current flow output type used to create each inner source.</typeparam>
        /// <typeparam name="TOut2">The element type emitted by the inner sources.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements select inner sources.</param>
        /// <param name="flatten">Creates an inner source for each output; inner sources are consumed sequentially.</param>
        public static Flow<TIn, TOut2, TMat> ConcatMany<TIn, TOut1, TOut2, TMat>(this Flow<TIn, TOut1, TMat> flow, Func<TOut1, IGraph<SourceShape<TOut2>, TMat>> flatten)
        {
            return (Flow<TIn, TOut2, TMat>)InternalFlowOperations.ConcatMany(flow, flatten);
        }

        /// <summary>
        /// Transform each input element into a <see cref="Source{TOut,TMat}"/> of output elements that is
        /// then flattened into the output stream by merging, where at most <paramref name="breadth"/>
        /// substreams are being consumed at any given time.
        /// <para>
        /// Emits when a currently consumed substream has an element available
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes and all consumed substreams complete
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut1">The current flow output type used to create each inner source.</typeparam>
        /// <typeparam name="TOut2">The element type emitted by the inner sources.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements select inner sources.</param>
        /// <param name="breadth">The maximum number of inner sources consumed concurrently.</param>
        /// <param name="flatten">Creates an inner source for each output element.</param>
        public static Flow<TIn, TOut2, TMat> MergeMany<TIn, TOut1, TOut2, TMat>(this Flow<TIn, TOut1, TMat> flow, int breadth, Func<TOut1, IGraph<SourceShape<TOut2>, TMat>> flatten)
        {
            return (Flow<TIn, TOut2, TMat>)InternalFlowOperations.MergeMany(flow, breadth, flatten);
        }

        /// <summary>
        /// Combine the elements of current flow into a stream of tuples consisting
        /// of all elements paired with their index. Indices start at 0.
        /// 
        /// <para/>
        /// Emits when upstream emits an element and is paired with their index
        /// <para/>
        /// Backpressures when downstream backpressures
        /// <para/>
        /// Completes when upstream completes
        /// <para/>
        /// Cancels when downstream cancels
        /// </summary>
        public static Flow<TIn, (TOut, long), TMat> ZipWithIndex<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow)
        {
            return (Flow<TIn, (TOut, long), TMat>)InternalFlowOperations.ZipWithIndex(flow);
        }

        /// <summary>
        /// If the first element has not passed through this stage before the provided timeout, the stream is failed
        /// with a <see cref="TimeoutException"/>.
        /// <para>
        /// Emits when upstream emits an element
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes or fails if timeout elapses before first element arrives
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow monitored for its first output element.</param>
        /// <param name="timeout">The maximum time to wait for the first output element before failing.</param>
        public static Flow<TIn, TOut, TMat> InitialTimeout<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, TimeSpan timeout)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.InitialTimeout(flow, timeout);
        }

        /// <summary>
        /// If the completion of the stream does not happen until the provided timeout, the stream is failed
        /// with a <see cref="TimeoutException"/>.
        /// <para>
        /// Emits when upstream emits an element
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes or fails if timeout elapses before upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow monitored for completion.</param>
        /// <param name="timeout">The maximum time allowed for the flow to complete.</param>
        public static Flow<TIn, TOut, TMat> CompletionTimeout<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, TimeSpan timeout)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.CompletionTimeout(flow, timeout);
        }

        /// <summary>
        /// If the time between two processed elements exceed the provided timeout, the stream is failed
        /// with a <see cref="TimeoutException"/>. 
        /// The timeout is checked periodically, so the resolution of the check is one period (equals to timeout value).
        /// <para>
        /// Emits when upstream emits an element
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes or fails if the timeout elapses before the first element or between processed elements.
        /// </para>
        /// Cancels when downstream cancels
        /// The initial timeout interval starts when the stage is materialized, so the flow can fail before its first element;
        /// each processed element starts a new interval.
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow monitored for inactivity, starting at materialization and resetting for each element.</param>
        /// <param name="timeout">The interval allowed from stage start or the previous element before failing.</param>
        public static Flow<TIn, TOut, TMat> IdleTimeout<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, TimeSpan timeout)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.IdleTimeout(flow, timeout);
        }

        /// <summary>
        /// If the time between the emission of an element and the following downstream demand exceeds the provided timeout,
        /// the stream is failed with a <see cref="TimeoutException"/>. The timeout is checked periodically,
        /// so the resolution of the check is one period (equals to timeout value).
        /// The initial interval starts when the stage is materialized, so the flow can fail before an element is emitted if no downstream
        /// demand arrives; after each emission, a new interval waits for the next downstream demand.
        /// <para>
        /// Emits when upstream emits an element
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes or fails if timeout elapses between element emission and downstream demand.
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow monitored for an interval without downstream demand.</param>
        /// <param name="timeout">The interval allowed without demand, beginning at stage start and resetting after each emission.</param>
        public static Flow<TIn, TOut, TMat> BackpressureTimeout<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, TimeSpan timeout)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.BackpressureTimeout(flow, timeout);
        }

        /// <summary>
        /// Injects additional elements if the upstream does not emit for a configured amount of time. In other words, this
        /// stage attempts to maintains a base rate of emitted elements towards the downstream.
        /// 
        /// If the downstream backpressures then no element is injected until downstream demand arrives. Injected elements
        /// do not accumulate during this period.
        /// 
        /// Upstream elements are always preferred over injected elements.
        /// <para>
        /// Emits when upstream emits an element or if the upstream was idle for the configured period
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The current flow output type, which must be assignable to <typeparamref name="TInjected"/>.</typeparam>
        /// <typeparam name="TInjected">The common type of flow output and injected elements.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow that may receive injected output elements during idle periods.</param>
        /// <param name="timeout">The idle interval after which an element may be injected.</param>
        /// <param name="injectElement">Creates an element to emit when the upstream is idle and downstream demand is available.</param>
        public static Flow<TIn, TInjected, TMat> KeepAlive<TIn, TOut, TInjected, TMat>(this Flow<TIn, TOut, TMat> flow, TimeSpan timeout, Func<TInjected> injectElement) where TOut : TInjected
        {
            return (Flow<TIn, TInjected, TMat>)InternalFlowOperations.KeepAlive(flow, timeout, injectElement);
        }

        /// <summary>
        /// Sends elements downstream with speed limited to <paramref name="elements"/>/<paramref name="per"/>. In other words, this stage set the maximum rate
        /// for emitting messages. This combinator works for streams where all elements have the same cost or length.
        /// 
        /// Throttle implements the token bucket model. There is a bucket with a given token capacity (burst size or maximumBurst).
        /// Tokens drops into the bucket at a given rate and can be "spared" for later use up to bucket capacity
        /// to allow some burstiness. Whenever stream wants to send an element, it takes as many
        /// tokens from the bucket as number of elements. If there isn't any, throttle waits until the
        /// bucket accumulates enough tokens.
        /// 
        /// Parameter <paramref name="mode"/> manages behaviour when upstream is faster than throttle rate:
        /// <para/> - <see cref="ThrottleMode.Shaping"/> makes pauses before emitting messages to meet throttle rate
        /// <para/> - <see cref="ThrottleMode.Enforcing"/> fails with exception when upstream is faster than throttle rate. Enforcing
        ///  cannot emit elements that cost more than the maximumBurst
        /// <para>
        /// Emits when upstream emits an element and configured time per each element elapsed
        /// </para>
        /// Backpressures when downstream backpressures or the incoming rate is higher than the speed limit
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose output rate is limited.</param>
        /// <param name="elements">The number of element tokens replenished during each <paramref name="per"/> interval.</param>
        /// <param name="per">The interval over which <paramref name="elements"/> tokens are replenished.</param>
        /// <param name="maximumBurst">The maximum token bucket capacity, which controls burst size.</param>
        /// <param name="mode">Controls whether excess upstream rate is delayed or causes the stream to fail.</param>
        /// <exception cref="ArgumentException">Thrown when <paramref name="elements"/> is less than or equal zero, 
        /// or <paramref name="per"/> timeout is equal <see cref="TimeSpan.Zero"/> 
        /// or <paramref name="maximumBurst"/> is less than or equal zero in in <see cref="ThrottleMode.Enforcing"/> <paramref name="mode"/>.</exception>
        public static Flow<TIn, TOut, TMat> Throttle<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, int elements, TimeSpan per, int maximumBurst, ThrottleMode mode)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.Throttle(flow, elements, per, maximumBurst, mode);
        }

        /// <summary>
        /// Sends elements downstream with speed limited to <paramref name="cost"/>/<paramref name="per"/>`. Cost is
        /// calculating for each element individually by calling <paramref name="calculateCost"/> function.
        /// This combinator works for streams when elements have different cost(length).
        /// Streams of <c>ReadOnlyMemory&lt;byte&gt;</c> for example.
        /// 
        /// Throttle implements the token bucket model. There is a bucket with a given token capacity (burst size or maximumBurst).
        /// Tokens drops into the bucket at a given rate and can be spared for later use up to bucket capacity
        /// to allow some burstiness. Whenever stream wants to send an element, it takes as many
        /// tokens from the bucket as element cost. If there isn't any, throttle waits until the
        /// bucket accumulates enough tokens. Elements that costs more than the allowed burst will be delayed proportionally
        /// to their cost minus available tokens, meeting the target rate.
        /// 
        /// Parameter <paramref name="mode"/> manages behaviour when upstream is faster than throttle rate:
        /// <para/> - <see cref="ThrottleMode.Shaping"/> makes pauses before emitting messages to meet throttle rate
        /// <para/> - <see cref="ThrottleMode.Enforcing"/> fails with exception when upstream is faster than throttle rate. Enforcing
        ///  cannot emit elements that cost more than the maximumBurst
        /// <para>
        /// Emits when upstream emits an element and configured time per each element elapsed
        /// </para>
        /// Backpressures when downstream backpressures or the incoming rate is higher than the speed limit
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose weighted output rate is limited.</param>
        /// <param name="cost">The token budget replenished during each <paramref name="per"/> interval.</param>
        /// <param name="per">The interval over which <paramref name="cost"/> tokens are replenished.</param>
        /// <param name="maximumBurst">The maximum token bucket capacity.</param>
        /// <param name="calculateCost">Returns the token cost of each output element.</param>
        /// <param name="mode">Controls whether excess upstream rate is delayed or causes the stream to fail.</param>
        public static Flow<TIn, TOut, TMat> Throttle<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, int cost, TimeSpan per, int maximumBurst, Func<TOut, int> calculateCost, ThrottleMode mode)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.Throttle(flow, cost, per, maximumBurst, calculateCost, mode);
        }

        /// <summary>
        /// Attaches the given <seealso cref="Sink{TIn,TMat}"/> to this <see cref="Flow{TIn,TOut,TMat}"/>, meaning that elements that passes
        /// through will also be sent to the <seealso cref="Sink{TIn,TMat}"/>.
        /// 
        /// @see <seealso cref="AlsoTo{TIn,TOut,TMat}(Flow{TIn, TOut, TMat}, IGraph{SinkShape{TOut}, TMat})"/>
        /// 
        /// It is recommended to use the internally optimized <seealso cref="Keep.Left{TLeft,TRight}"/> and <seealso cref="Keep.Right{TLeft,TRight}"/> combiners
        /// where appropriate instead of manually writing functions that pass through one of the values.
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The output element type sent both downstream and to the attached sink.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <typeparam name="TMat2">The attached sink materialized value type.</typeparam>
        /// <typeparam name="TMat3">The combined materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are also sent to the attached sink.</param>
        /// <param name="that">The sink that receives a copy of each output element.</param>
        /// <param name="materializerFunction">Combines the flow and sink materialized values, in that order.</param>
        public static Flow<TIn, TOut, TMat3> AlsoToMaterialized<TIn, TOut, TMat, TMat2, TMat3>(
            this Flow<TIn, TOut, TMat> flow, IGraph<SinkShape<TOut>, TMat2> that,
            Func<TMat, TMat2, TMat3> materializerFunction)
        {
            return (Flow<TIn, TOut, TMat3>)InternalFlowOperations.AlsoToMaterialized(flow, that, materializerFunction, false);
        }

        /// <summary>
        /// Attaches the given <seealso cref="Sink{TIn,TMat}"/> to this <see cref="Flow{TIn,TOut,TMat}"/>, meaning that elements that passes
        /// through will also be sent to the <seealso cref="Sink{TIn,TMat}"/>.
        /// 
        /// @see <seealso cref="AlsoTo{TIn,TOut,TMat}(Flow{TIn, TOut, TMat}, IGraph{SinkShape{TOut}, TMat}, bool)"/>
        /// 
        /// It is recommended to use the internally optimized <seealso cref="Keep.Left{TLeft,TRight}"/> and <seealso cref="Keep.Right{TLeft,TRight}"/> combiners
        /// where appropriate instead of manually writing functions that pass through one of the values.
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The output element type sent both downstream and to the attached sink.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <typeparam name="TMat2">The attached sink materialized value type.</typeparam>
        /// <typeparam name="TMat3">The combined materialized value type.</typeparam>
        /// <param name="flow">The flow whose output elements are also sent to the attached sink.</param>
        /// <param name="that">The sink that receives a copy of each output element.</param>
        /// <param name="materializerFunction">Combines the flow and sink materialized values, in that order.</param>
        /// <param name="propagateFailure">Propagate downstream failures and cancels parent stream</param>
        public static Flow<TIn, TOut, TMat3> AlsoToMaterialized<TIn, TOut, TMat, TMat2, TMat3>(
            this Flow<TIn, TOut, TMat> flow, 
            IGraph<SinkShape<TOut>, TMat2> that,
            Func<TMat, TMat2, TMat3> materializerFunction, 
            bool propagateFailure)
        {
            return (Flow<TIn, TOut, TMat3>)InternalFlowOperations.AlsoToMaterialized(flow, that, materializerFunction, propagateFailure);
        }

        /// <summary>
        /// Attaches the given <seealso cref="Sink{TIn,TMat}"/> to this <seealso cref="Flow{TIn,TOut,TMat}"/>, meaning that elements that passes
        /// through will also be sent to the <seealso cref="Sink{TIn,TMat}"/>.
        /// 
        /// Emits when element is available and demand exists both from the Sink and the downstream.
        ///
        /// Backpressures when downstream or Sink backpressures
        ///
        /// Completes when upstream completes
        ///
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The output element type sent both downstream and to the attached sink.</typeparam>
        /// <typeparam name="TMat">The shared materialized value type of the flow and sink graph.</typeparam>
        /// <param name="flow">The flow whose output elements are also sent to the attached sink.</param>
        /// <param name="that">The sink that receives a copy of each output element.</param>
        public static Flow<TIn, TOut, TMat> AlsoTo<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, IGraph<SinkShape<TOut>, TMat> that)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.AlsoTo(flow, that, false);
        }

        /// <summary>
        /// Attaches the given <seealso cref="Sink{TIn,TMat}"/> to this <seealso cref="Flow{TIn,TOut,TMat}"/>, meaning that elements that passes
        /// through will also be sent to the <seealso cref="Sink{TIn,TMat}"/>.
        /// 
        /// Emits when element is available and demand exists both from the Sink and the downstream.
        /// 
        /// Backpressures when downstream or Sink backpressures
        /// 
        /// Completes when upstream completes
        /// 
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The output element type sent both downstream and to the attached sink.</typeparam>
        /// <typeparam name="TMat">The shared materialized value type of the flow and sink graph.</typeparam>
        /// <param name="flow">The flow whose output elements are also sent to the attached sink.</param>
        /// <param name="that">The sink that receives a copy of each output element.</param>
        /// <param name="propagateFailure">Propagate downstream failures and cancels parent stream</param>
        public static Flow<TIn, TOut, TMat> AlsoTo<TIn, TOut, TMat>(
            this Flow<TIn, TOut, TMat> flow,
            IGraph<SinkShape<TOut>, TMat> that,
            bool propagateFailure)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.AlsoTo(flow, that, propagateFailure);
        }

        /// <summary>
        /// <para>
        /// Attaches the given <seealso cref="Sink{TIn,TMat}"/> to this <see cref="IFlow{TOut,TMat}"/>, as a wire tap, meaning that elements that pass
        /// through will also be sent to the wire-tap Sink, without the latter affecting the mainline flow.
        /// If the wire-tap Sink backpressures, elements that would've been sent to it will be dropped instead.
        /// </para>
        /// <para>Emits when element is available and demand exists from the downstream; the element will also be sent to the wire-tap Sink if there is demand.</para>
        /// <para>Backpressures when downstream ackpressures</para>
        /// <para>Completes when upstream completes</para>
        /// <para>Cancels when downstream cancels</para>
        /// </summary>
        public static Flow<TIn, TOut, TMat> WireTap<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, IGraph<SinkShape<TOut>, TMat> that) =>
            (Flow<TIn, TOut, TMat>)InternalFlowOperations.WireTap(flow, that);

        /// <summary>
        /// Attaches the given <seealso cref="Sink{TIn,TMat}"/> to this <see cref="IFlow{TOut,TMat}"/>, as a wire tap, meaning that elements that pass
        /// through will also be sent to the wire-tap Sink, without the latter affecting the mainline flow.
        /// If the wire-tap Sink backpressures, elements that would've been sent to it will be dropped instead..
        /// 
        /// It is recommended to use the internally optimized <seealso cref="Keep.Left{TLeft,TRight}"/> and <seealso cref="Keep.Right{TLeft,TRight}"/> combiners
        /// where appropriate instead of manually writing functions that pass through one of the values.
        /// </summary>
        public static Flow<TIn, TOut, TMat3> WireTapMaterialized<TIn, TOut, TMat, TMat2, TMat3>(this Flow<TIn, TOut, TMat> flow, IGraph<SinkShape<TOut>, TMat2> that, Func<TMat, TMat2, TMat3> materializerFunction) =>
            (Flow<TIn, TOut, TMat3>)InternalFlowOperations.WireTapMaterialized(flow, that, materializerFunction);

        /// <summary>
        /// Attaches the given <seealso cref="Sink{TIn,TMat}"/> to this <see cref="Flow{TIn,TOut,TMat}"/>, meaning that elements 
        /// will be sent to the <seealso cref="Sink{TIn,TMat}"/> instead of being passed through if the predicate `when` returns `true`.
        /// 
        /// <para>@see <seealso cref="DivertTo{TIn,TOut,TMat}"/></para>
        /// 
        /// It is recommended to use the internally optimized <seealso cref="Keep.Left{TLeft,TRight}"/> and <seealso cref="Keep.Right{TLeft,TRight}"/> combiners
        /// where appropriate instead of manually writing functions that pass through one of the values.
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <typeparam name="TMat2">The diverted sink materialized value type.</typeparam>
        /// <typeparam name="TMat3">The combined materialized value type.</typeparam>
        /// <param name="flow">The flow whose selected output elements are diverted.</param>
        /// <param name="that">The sink that receives elements selected by <paramref name="when"/>.</param>
        /// <param name="when">Selects elements sent to the sink; nonmatching elements continue downstream.</param>
        /// <param name="materializerFunction">Combines the flow and sink materialized values, in that order.</param>
        public static Flow<TIn, TOut, TMat3> DivertToMaterialized<TIn, TOut, TMat, TMat2, TMat3>(
            this Flow<TIn, TOut, TMat> flow,
            IGraph<SinkShape<TOut>, TMat2> that,
            Func<TOut, bool> when,
            Func<TMat, TMat2, TMat3> materializerFunction) => (Flow<TIn, TOut, TMat3>)InternalFlowOperations.DivertToMaterialized(flow, that, when, materializerFunction);

        /// <summary>
        /// Attaches the given <seealso cref="Sink{TIn,TMat}"/> to this <see cref="Flow{TIn,TOut,TMat}"/>, meaning that elements 
        /// will be sent to the <seealso cref="Sink{TIn,TMat}"/> instead of being passed through if the predicate `when` returns `true`.
        /// 
        /// <para>Emits when an element is available from the input and the chosen output has demand</para>
        /// <para>Backpressures when the currently chosen output back-pressures</para>
        /// <para>Completes when upstream completes and no output is pending</para>
        /// <para>Cancels when when all downstreams cancel</para>
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The shared materialized value type of the flow and sink graph.</typeparam>
        /// <param name="flow">The flow whose selected output elements are diverted.</param>
        /// <param name="that">The sink that receives elements selected by <paramref name="when"/>.</param>
        /// <param name="when">Selects elements sent to the sink; nonmatching elements continue downstream.</param>
        public static Flow<TIn, TOut, TMat> DivertTo<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, IGraph<SinkShape<TOut>, TMat> that, Func<TOut, bool> when) =>
            (Flow<TIn, TOut, TMat>)InternalFlowOperations.DivertTo(flow, that, when);

        ///<summary>
        /// Materializes to <see cref="Task{NotUsed}"/> that completes on getting termination message.
        /// The task completes with success when received complete message from upstream or cancel
        /// from downstream. It fails with the same error when received error message from
        /// downstream.
        ///
        /// It is recommended to use the internally optimized <see cref="Keep.Left{TLeft,TRight}"/> and <see cref="Keep.Right{TLeft,TRight}"/> combiners
        /// where appropriate instead of manually writing functions that pass through one of the values.
        ///</summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <typeparam name="TMat2">The materialized value type returned by <paramref name="materializerFunction"/>.</typeparam>
        /// <param name="flow">The flow whose termination is observed.</param>
        /// <param name="materializerFunction">Combines the flow materialized value with a task that completes when the flow terminates.</param>
        public static Flow<TIn, TOut, TMat2> WatchTermination<TIn, TOut, TMat, TMat2>(this Flow<TIn, TOut, TMat> flow, Func<TMat, Task<Done>, TMat2> materializerFunction) =>
            (Flow<TIn, TOut, TMat2>)InternalFlowOperations.WatchTermination(flow, materializerFunction);

        /// <summary>
        /// Materializes to <see cref="IFlowMonitor"/> that allows monitoring of the the current flow. All events are propagated
        /// by the monitor unchanged. Note that the monitor inserts a memory barrier every time it processes an
        /// event, and may therefor affect performance.
        /// The <paramref name="combine"/> function is used to combine the <see cref="IFlowMonitor"/> with this flow's materialized value.
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type observed by the monitor.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <typeparam name="TMat2">The materialized value type returned by <paramref name="combine"/>.</typeparam>
        /// <param name="flow">The flow whose events are monitored.</param>
        /// <param name="combine">Combines the flow materialized value and monitor, in that order.</param>
        public static Flow<TIn, TOut, TMat2> Monitor<TIn, TOut, TMat, TMat2>(this Flow<TIn, TOut, TMat> flow,
            Func<TMat, IFlowMonitor, TMat2> combine)
        {
            return (Flow<TIn, TOut, TMat2>) InternalFlowOperations.Monitor(flow, combine);
        }

        /// <summary>
        /// Detaches upstream demand from downstream demand without detaching the
        /// stream rates; in other words acts like a buffer of size 1.
        ///
        /// Emits when upstream emits an element
        ///
        /// Backpressures when downstream backpressures
        ///
        /// Completes when upstream completes
        ///
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow separated from downstream demand by a one-element buffer.</param>
        public static Flow<TIn, TOut, TMat> Detach<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.Detach(flow);
        }

        /// <summary>
        /// Delays the initial element by the specified duration.
        /// <para>
        /// Emits when upstream emits an element if the initial delay is already elapsed
        /// </para>
        /// Backpressures when downstream backpressures or initial delay is not yet elapsed
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The flow output element type.</typeparam>
        /// <typeparam name="TMat">The flow materialized value type.</typeparam>
        /// <param name="flow">The flow whose initial output element is delayed.</param>
        /// <param name="delay">The duration to wait before allowing the initial output element to pass.</param>
        public static Flow<TIn, TOut, TMat> InitialDelay<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, TimeSpan delay)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.InitialDelay(flow, delay);
        }

        /// <summary>
        /// Logs elements flowing through the stream as well as completion and erroring.
        /// 
        /// By default element and completion signals are logged on debug level, and errors are logged on Error level.
        /// This can be adjusted according to your needs by providing a custom <see cref="Attributes.LogLevels"/> attribute on the given Flow.
        /// <para>
        /// Adheres to the <see cref="ActorAttributes.SupervisionStrategy"/> attribute.
        /// </para>
        /// <para>
        /// Emits when the mapping function returns an element
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The input type</typeparam>
        /// <typeparam name="TOut">The output type</typeparam>
        /// <typeparam name="TMat">The materialized type</typeparam>
        /// <param name="flow">The underlying graph</param>
        /// <param name="name">The name of the <see cref="LogSource"/></param>
        /// <param name="extract">Optional. Extract the content that will be captured by the logger</param>
        /// <param name="log">Optional. Use an external logging adapter</param>
        /// <param name="logLevel">Optional. The log level being logged. Defaults to <see cref="LogLevel.DebugLevel"/></param>
        public static Flow<TIn, TOut, TMat> Log<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, string name, Func<TOut, object> extract = null, ILoggingAdapter log = null, LogLevel logLevel = LogLevel.DebugLevel)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.Log(flow, name, extract, log, logLevel);
        }

        /// <summary>
        /// Combine the elements of current flow and the given <see cref="Source{TOut,TMat}"/> into a stream of tuples.
        /// <para>
        /// Emits when all of the inputs has an element available
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when any upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="T1">The current flow output element type.</typeparam>
        /// <typeparam name="T2">The element type emitted by <paramref name="other"/> and used in the output tuple.</typeparam>
        /// <typeparam name="TMat">The materialized value type preserved from this flow.</typeparam>
        /// <param name="flow">The first input to zip.</param>
        /// <param name="other">The second input to zip.</param>
        public static Flow<TIn, (T1, T2), TMat> Zip<TIn, T1, T2, TMat>(this Flow<TIn, T1, TMat> flow, IGraph<SourceShape<T2>, TMat> other)
        {
            return (Flow<TIn, (T1, T2), TMat>)InternalFlowOperations.Zip(flow, other);
        }

        /// <summary>
        /// Put together the elements of current flow and the given <see cref="Source{TOut,TMat}"/>
        /// into a stream of combined elements using a combiner function.
        /// <para>
        /// Emits when all of the inputs has an element available
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when any upstream completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="T1">The current flow output element type.</typeparam>
        /// <typeparam name="T2">The element type emitted by <paramref name="other"/>.</typeparam>
        /// <typeparam name="T3">The element type returned by <paramref name="combine"/>.</typeparam>
        /// <typeparam name="TMat">The materialized value type preserved from this flow.</typeparam>
        /// <param name="flow">The first input to zip.</param>
        /// <param name="other">The second input to zip.</param>
        /// <param name="combine">Combines one corresponding element from each input into an output element.</param>
        public static Flow<TIn, T3, TMat> ZipWith<TIn, T1, T2, T3, TMat>(this Flow<TIn, T1, TMat> flow, IGraph<SourceShape<T2>, TMat> other, Func<T1, T2, T3> combine)
        {
            return (Flow<TIn, T3, TMat>)InternalFlowOperations.ZipWith(flow, other, combine);
        }

        /// <summary>
        /// Interleave is a deterministic merge of the given <see cref="Source{TOut,TMat}"/> with elements of this <see cref="Flow{TIn,TOut,TMat}"/>.
        /// It first emits <paramref name="segmentSize"/> number of elements from this flow to downstream, then - same amount for <paramref name="other"/>
        /// source, then repeat process.
        ///  
        /// After one of upstreams is complete than all the rest elements will be emitted from the second one
        /// 
        /// If it gets error from one of upstreams - stream completes with failure.
        /// <para>
        /// Emits when element is available from the currently consumed upstream
        /// </para>
        /// Backpressures when downstream backpressures. Signal to current
        /// upstream, switch to next upstream when received <paramref name="segmentSize"/> elements
        /// <para>
        /// Completes when the <see cref="Flow{TIn,TOut,TMat}"/> and given <see cref="Source{TOut,TMat}"/> completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <example>
        /// <code>
        /// Source(List(1, 2, 3)).Interleave(List(4, 5, 6, 7), 2) // 1, 2, 4, 5, 3, 6, 7
        /// </code>
        /// </example>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="T1">The current flow output element type.</typeparam>
        /// <typeparam name="T2">The common output element type.</typeparam>
        /// <typeparam name="TMat">The materialized value type preserved from this flow.</typeparam>
        /// <param name="flow">The first input in the interleave sequence.</param>
        /// <param name="other">The second input in the interleave sequence.</param>
        /// <param name="segmentSize">The number of elements taken from each input before switching.</param>
        public static Flow<TIn, T2, TMat> Interleave<TIn, T1, T2, TMat>(this Flow<TIn, T1, TMat> flow, IGraph<SourceShape<T2>, TMat> other, int segmentSize) where T1 : T2
        {
            return (Flow<TIn, T2, TMat>)InternalFlowOperations.Interleave(flow, other, segmentSize);
        }

        /// <summary>
        /// Interleave is a deterministic merge of the given <see cref="Source{TOut,TMat}"/> with elements of this <see cref="IFlow{T,TMat}"/>.
        /// It first emits <paramref name="segmentSize"/> number of elements from this flow to downstream, then - same amount for <paramref name="graph"/> source,
        /// then repeat process.
        ///
        /// After one of upstreams is complete than all the rest elements will be emitted from the second one
        ///
        /// If it gets error from one of upstreams - stream completes with failure.
        ///
        /// @see<see cref="Interleave{TIn,TOut}"/>.
        ///
        /// It is recommended to use the internally optimized <see cref="Keep.Left{TLeft,TRight}"/> and <see cref="Keep.Right{TLeft,TRight}"/> combiners
        /// where appropriate instead of manually writing functions that pass through one of the values.
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="T1">The current flow output element type.</typeparam>
        /// <typeparam name="T2">The common output element type.</typeparam>
        /// <typeparam name="TMat">This flow's materialized value type.</typeparam>
        /// <typeparam name="TMat2">The other source's materialized value type.</typeparam>
        /// <typeparam name="TMat3">The combined materialized value type.</typeparam>
        /// <param name="flow">The first input in the interleave sequence.</param>
        /// <param name="graph">The second input in the interleave sequence.</param>
        /// <param name="segmentSize">The number of elements taken from each input before switching.</param>
        /// <param name="combine">Combines the flow and source materialized values, in that order.</param>
        public static Flow<TIn, T2, TMat3> InterleaveMaterialized<TIn, T1, T2, TMat, TMat2, TMat3>(this Flow<TIn, T1, TMat> flow,
            IGraph<SourceShape<T2>, TMat2> graph, int segmentSize, Func<TMat, TMat2, TMat3> combine) where T1 : T2
        {
            return (Flow<TIn, T2, TMat3>)InternalFlowOperations.InterleaveMaterialized(flow, graph, segmentSize, combine);
        }

        /// <summary>
        /// Merge the given <see cref="Source{TOut,TMat}"/> to this <see cref="Flow{TIn,TOut,TMat}"/>, taking elements as they arrive from input streams,
        /// picking randomly when several elements ready.
        /// <para>
        /// Emits when one of the inputs has an element available
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when all upstreams complete
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut1">The current flow output element type.</typeparam>
        /// <typeparam name="TOut2">The common output element type.</typeparam>
        /// <typeparam name="TMat">The materialized value type preserved from this flow.</typeparam>
        /// <param name="flow">The first input to merge.</param>
        /// <param name="other">The second input to merge.</param>
        /// <param name="eagerComplete">When true, complete when either input completes; otherwise wait for both inputs to complete.</param>
        public static Flow<TIn, TOut2, TMat> Merge<TIn, TOut1, TOut2, TMat>(this Flow<TIn, TOut1, TMat> flow, IGraph<SourceShape<TOut2>, TMat> other, bool eagerComplete = false) where TOut1 : TOut2
        {
            return (Flow<TIn, TOut2, TMat>)InternalFlowOperations.Merge(flow, other, eagerComplete);
        }

        /// <summary>
        /// Merge the given <see cref="Source{TOut,TMat}"/> to this <see cref="Flow{TIn,TOut,TMat}"/>, taking elements as they arrive from input streams,
        /// picking randomly when several elements ready.
        /// 
        /// @see <see cref="Merge{TIn,TOut1,TOut2,TMat}"/>
        /// 
        /// It is recommended to use the internally optimized <see cref="Keep.Left{TLeft,TRight}"/> and <see cref="Keep.Right{TLeft,TRight}"/> combiners
        /// where appropriate instead of manually writing functions that pass through one of the values.
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut1">The current flow output element type.</typeparam>
        /// <typeparam name="TOut2">The common output element type.</typeparam>
        /// <typeparam name="TMat">This flow's materialized value type.</typeparam>
        /// <typeparam name="TMat2">The other source's materialized value type.</typeparam>
        /// <typeparam name="TMat3">The combined materialized value type.</typeparam>
        /// <param name="flow">The first input to merge.</param>
        /// <param name="that">The second input to merge.</param>
        /// <param name="combine">Combines the flow and source materialized values, in that order.</param>
        public static Flow<TIn, TOut2, TMat3> MergeMaterialized<TIn, TOut1, TOut2, TMat, TMat2, TMat3>(this Flow<TIn, TOut1, TMat> flow,
            IGraph<SourceShape<TOut2>, TMat2> that, Func<TMat, TMat2, TMat3> combine)
            where TOut1 : TOut2
        {
            return (Flow<TIn, TOut2, TMat3>)InternalFlowOperations.MergeMaterialized(flow, that, combine);
        }

        /// <summary>
        /// Merge the given <see cref="Source{TOut,TMat}"/> to this <see cref="Flow{TIn,TOut,TMat}"/>, taking elements as they arrive from input streams,
        /// picking always the smallest of the available elements(waiting for one element from each side
        /// to be available). This means that possible contiguity of the input streams is not exploited to avoid
        /// waiting for elements, this merge will block when one of the inputs does not have more elements(and
        /// does not complete).
        /// <para>
        /// Emits when one of the inputs has an element available
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when all upstreams complete
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The element type emitted by both inputs.</typeparam>
        /// <typeparam name="TMat">The materialized value type preserved from this flow.</typeparam>
        /// <param name="flow">The first input to merge in comparator order.</param>
        /// <param name="other">The second input to merge in comparator order.</param>
        /// <param name="orderFunc">Compares the available head elements and selects which is emitted next.</param>
        public static Flow<TIn, TOut, TMat> MergeSorted<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, IGraph<SourceShape<TOut>, TMat> other, Func<TOut, TOut, int> orderFunc)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.MergeSorted(flow, other, orderFunc);
        }

        /// <summary>
        /// Merge the given <see cref="Source{TOut,TMat}"/> to this <see cref="Flow{TIn,TOut,TMat}"/>, taking elements as they arrive from input streams,
        /// picking always the smallest of the available elements(waiting for one element from each side
        /// to be available). This means that possible contiguity of the input streams is not exploited to avoid
        /// waiting for elements, this merge will block when one of the inputs does not have more elements(and
        /// does not complete).
        /// <para>
        /// Emits when one of the inputs has an element available
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when all upstreams complete
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The element type emitted by both inputs.</typeparam>
        /// <typeparam name="TMat">The materialized value type preserved from this flow.</typeparam>
        /// <param name="flow">The first input to merge in natural comparison order.</param>
        /// <param name="other">The second input to merge in natural comparison order.</param>
        public static Flow<TIn,TOut, TMat> MergeSorted<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, IGraph<SourceShape<TOut>, TMat> other)
            where TOut : IComparable<TOut>
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.MergeSorted(flow, other);
        }

        /// <summary>
        /// Merge the given <see cref="Source{TOut,TMat}"/> to this <see cref="Flow{TIn,TOut,TMat}"/>, taking elements as they arrive from input streams,
        /// picking always the smallest of the available elements(waiting for one element from each side
        /// to be available). This means that possible contiguity of the input streams is not exploited to avoid
        /// waiting for elements, this merge will block when one of the inputs does not have more elements(and
        /// does not complete).
        /// <para>
        /// Emits when one of the inputs has an element available
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when all upstreams complete
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The element type emitted by both inputs.</typeparam>
        /// <typeparam name="TMat">The materialized value type preserved from this flow.</typeparam>
        /// <param name="flow">The first input to merge in comparator order.</param>
        /// <param name="other">The second input to merge in comparator order.</param>
        /// <param name="comparer">Compares available head elements and selects which is emitted next.</param>
        public static Flow<TIn, TOut, TMat> MergeSorted<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, IGraph<SourceShape<TOut>, TMat> other, IComparer<TOut> comparer)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.MergeSorted(flow, other, comparer);
        }

        /// <summary>
        /// Concatenate the given <see cref="Source{TOut,TMat}"/> to this <see cref="Flow{TIn,TOut,TMat}"/>, meaning that once this
        /// Flow’s input is exhausted and all result elements have been generated,
        /// the Source’s elements will be produced.
        /// 
        /// Note that the <see cref="Source{TOut,TMat}"/> is materialized together with this <see cref="Flow{TIn,TOut,TMat}"/> and just kept
        /// from producing elements by asserting back-pressure until its time comes.
        /// 
        /// If this <see cref="Flow{TIn,TOut,TMat}"/> gets upstream error - no elements from the given <see cref="Source{TOut,TMat}"/> will be pulled.
        /// <para>
        /// Emits when element is available from current stream or from the given <see cref="Source{TOut,TMat}"/> when current is completed
        /// </para>
        /// Backpressures when downstream backpressures
        /// <para>
        /// Completes when given <see cref="Source{TOut,TMat}"/> completes
        /// </para>
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut">The element type emitted by this flow and the appended source.</typeparam>
        /// <typeparam name="TMat">The materialized value type preserved from this flow.</typeparam>
        /// <param name="flow">The flow whose output elements are emitted first.</param>
        /// <param name="other">The source emitted after this flow's upstream completes.</param>
        public static Flow<TIn, TOut, TMat> Concat<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, IGraph<SourceShape<TOut>, TMat> other)
        {
            return (Flow<TIn, TOut, TMat>)InternalFlowOperations.Concat(flow, other);
        }

        /// <summary>
        /// Prepend the given <see cref="Source{TOut,TMat}"/> to this <see cref="Flow{TIn,TOut,TMat}"/>, meaning that before elements
        /// are generated from this <see cref="Flow{TIn,TOut,TMat}"/>, the Source's elements will be produced until it
        /// is exhausted, at which point Flow elements will start being produced.
        ///
        /// Note that this <see cref="Flow{TIn,TOut,TMat}"/> will be materialized together with the <see cref="Source{TOut,TMat}"/> and just kept
        /// from producing elements by asserting back-pressure until its time comes.
        ///
        /// If the given <see cref="Source{TOut,TMat}"/> gets upstream error - no elements from this <see cref="Flow{TIn,TOut,TMat}"/> will be pulled.
        ///
        /// Emits when element is available from the given <see cref="Source{TOut,TMat}"/> or from current stream when the <see cref="Source{TOut,TMat}"/> is completed
        ///
        /// Backpressures when downstream backpressures
        ///
        /// Completes when this <see cref="Flow{TIn,TOut,TMat}"/> completes
        ///
        /// Cancels when downstream cancels
        /// </summary>
        /// <typeparam name="TIn">The flow input element type.</typeparam>
        /// <typeparam name="TOut1">This flow's output element type.</typeparam>
        /// <typeparam name="TOut2">The common output type emitted downstream.</typeparam>
        /// <typeparam name="TMat">The materialized value type preserved from this flow.</typeparam>
        /// <param name="flow">The flow whose output follows the prepended source.</param>
        /// <param name="that">The source emitted before this flow's output.</param>
        public static Flow<TIn, TOut2, TMat> Prepend<TIn, TOut1, TOut2, TMat>(this Flow<TIn, TOut1, TMat> flow,
            IGraph<SourceShape<TOut2>, TMat> that) where TOut1 : TOut2
        {
            return (Flow<TIn, TOut2, TMat>) InternalFlowOperations.Prepend(flow, that);
        }


        /// <summary>
        /// Provides a secondary source that will be consumed if this stream completes without any
        /// elements passing by. As soon as the first element comes through this stream, the alternative
        /// will be cancelled.
        ///
        /// Note that this Flow will be materialized together with the <see cref="Source{TOut,TMat}"/> and just kept
        /// from producing elements by asserting back-pressure until its time comes or it gets
        /// cancelled.
        ///
        /// On errors the stage is failed regardless of source of the error.
        ///
        /// '''Emits when''' element is available from first stream or first stream closed without emitting any elements and an element
        ///                  is available from the second stream
        ///
        /// '''Backpressures when''' downstream backpressures
        ///
        /// '''Completes when''' the primary stream completes after emitting at least one element, when the primary stream completes
        ///                      without emitting and the secondary stream already has completed or when the secondary stream completes
        ///
        /// '''Cancels when''' downstream cancels and additionally the alternative is cancelled as soon as an element passes
        ///                    by from this stream.
        /// </summary>
        /// <typeparam name="T">The flow input and output element type.</typeparam>
        /// <typeparam name="TMat">The materialized value type preserved from the primary flow.</typeparam>
        /// <param name="flow">The primary flow, whose output takes precedence if it emits an element.</param>
        /// <param name="secondary">The fallback source used if the primary flow completes without emitting an element.</param>
        public static Flow<T, T, TMat> OrElse<T, TMat>(this Flow<T, T, TMat> flow, IGraph<SourceShape<T>, TMat> secondary)
            => (Flow<T, T, TMat>) InternalFlowOperations.OrElse(flow, secondary);


        /// <summary>
        /// Provides a secondary source that will be consumed if this source completes without any
        /// elements passing by. As soon as the first element comes through this stream, the alternative
        /// will be cancelled.
        ///
        /// It is recommended to use the internally optimized <see cref="Keep.Left{TLeft,TRight}"/> and <see cref="Keep.Right{TLeft,TRight}"/> combiners
        /// where appropriate instead of manually writing functions that pass through one of the values.
        /// 
        /// <seealso cref="OrElse{T,TMat}"/>
        /// </summary>
        /// <typeparam name="T">The flow input and output element type.</typeparam>
        /// <typeparam name="TMat">The primary flow materialized value type.</typeparam>
        /// <typeparam name="TMat2">The fallback source materialized value type.</typeparam>
        /// <typeparam name="TMat3">The combined materialized value type.</typeparam>
        /// <param name="flow">The primary flow, whose output takes precedence if it emits an element.</param>
        /// <param name="secondary">The fallback source used if the primary flow completes without emitting an element.</param>
        /// <param name="materializedFunction">Combines the primary flow and fallback source materialized values, in that order.</param>
        public static Flow<T, T, TMat3> OrElseMaterialized<T, TMat, TMat2, TMat3>(this Flow<T, T, TMat> flow, IGraph<SourceShape<T>, TMat2> secondary, Func<TMat, TMat2, TMat3> materializedFunction)
            => (Flow<T, T, TMat3>)InternalFlowOperations.OrElseMaterialized(flow, secondary, materializedFunction);

        /// <summary>
        /// The operator fails with an <see cref="WatchedActorTerminatedException"/> if the target actor is terminated.
        /// 
        /// '''Emits when''' upstream emits 
        /// '''Backpressures when''' downstream backpressures 
        /// '''Completes when''' upstream completes 
        /// '''Fails when''' the watched actor terminates 
        /// '''Cancels when''' downstream cancels
        /// </summary>
        public static Flow<T, T, TMat> Watch<T, TMat>(this Flow<T, T, TMat> flow, IActorRef actorRef) =>
            (Flow<T, T, TMat>)InternalFlowOperations.Watch(flow, actorRef);

        /// <summary>
        /// Turns a Flow into a FlowWithContext which manages a context per element along a stream.
        /// </summary>
        /// <param name="flow">Flow to convert</param>
        /// <param name="collapseContext">Turn each incoming pair of element and context value into an element of passed Flow</param>
        /// <param name="extractContext">Turn each outgoing element of passed Flow into an outgoing context value</param>
        /// <typeparam name="TIn">New flow incoming elements type</typeparam>
        /// <typeparam name="TCtxIn">New flow incoming elements context</typeparam>
        /// <typeparam name="TOut">Out elements type</typeparam>
        /// <typeparam name="TCtxOut">Resulting context type</typeparam>
        /// <typeparam name="TMat">Materialized value type</typeparam>
        /// <typeparam name="TIn2">Type of passed flow elements</typeparam>
        public static FlowWithContext<TIn, TCtxIn, TOut, TCtxOut, TMat> AsFlowWithContext<TIn, TCtxIn, TOut, TCtxOut, TMat, TIn2>(
            this Flow<TIn2, TOut, TMat> flow,
            Func<TIn, TCtxIn, TIn2> collapseContext,
            Func<TOut, TCtxOut> extractContext)
        {
            var flowWithTuples = Flow.Create<(TIn, TCtxIn)>()
                .Select(pair => collapseContext(pair.Item1, pair.Item2))
                .ViaMaterialized(flow, Keep.Right)
                .Select(e => (e, extractContext(e)));

            return FlowWithContext.From(flowWithTuples);
        }
        
        /// <summary>
        /// Repeats the previous element from upstream until it's replaced by a new value.
        /// </summary>
        /// <param name="flow">The previous Flow stage in this stream.</param>
        /// <typeparam name="TIn">The input type.</typeparam>
        /// <typeparam name="TOut">The output type.</typeparam>
        /// <typeparam name="TMat">The materialization type.</typeparam>
        /// <remarks>
        /// This is designed to allow fan-in stages where output from one of the sources is intermittent / infrequent
        /// and users just want the previous value to be reused.
        /// </remarks>
        public static Flow<TIn, TOut, TMat> RepeatPrevious<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow)
        {
            return flow.Via(new ReuseLatest<TOut>());
        }

        /// <summary>
        /// Repeats the previous element from upstream until it's replaced by a new value.
        /// </summary>
        /// <param name="flow">The previous Flow stage in this stream.</param>
        /// <param name="onItemChanged">A <see cref="Action{TOut, TOut}"/> function that allows the stage to perform clean-up operations when the previously repeated
        /// value is being replaced.
        /// 
        /// This is used for things like calling <see cref="IDisposable.Dispose"/> on the previous value.
        /// </param>
        /// <typeparam name="TIn">The input type.</typeparam>
        /// <typeparam name="TOut">The output type.</typeparam>
        /// <typeparam name="TMat">The materialization type.</typeparam>
        /// <remarks>
        /// This is designed to allow fan-in stages where output from one of the sources is intermittent / infrequent
        /// and users just want the previous value to be reused.
        /// </remarks>
        public static Flow<TIn, TOut, TMat> RepeatPrevious<TIn, TOut, TMat>(this Flow<TIn, TOut, TMat> flow, Action<TOut, TOut> onItemChanged)
        {
            return flow.Via(new ReuseLatest<TOut>(onItemChanged));
        }
    }
}

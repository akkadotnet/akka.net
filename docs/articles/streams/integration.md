---
uid: streams-integration
title: Integration
---

# Integration

## Integrating with Actors

For piping the elements of a stream as messages to an ordinary actor, you can use ``Ask`` in a
``SelectAsync`` or use ``Sink.ActorRefWithAck``.

Messages can be sent to a stream with ``Source.Queue`` or via the ``IActorRef`` that is
materialized by ``Source.ActorRef``.

### SelectAsync + Ask

A nice way to delegate some processing of elements in a stream to an actor is to use ``Ask``
in ``SelectAsync``. The back-pressure of the stream is maintained by the ``Task`` of the ``Ask``,
and the mailbox of the actor will not be filled with more messages than the given
``parallelism`` of the ``SelectAsync`` stage.

```csharp
var words = Source.From(new [] { "hello", "hi" });
words
    .SelectAsync(5, elem => _actorRef.Ask(elem, TimeSpan.FromSeconds(5)))
    .Select(elem => (string)elem)
    .Select(elem => elem.ToLower())
    .RunWith(Sink.Ignore<string>(), _actorMaterializer);
```

Note that the messages received in the actor will be in the same order as the stream elements;
i.e., the `parallelism` does not change the ordering of the messages. There is a performance
advantage of using parallelism > 1 even though the actor will only process one message at a time,
because then there is already a message in the mailbox when the actor has completed previous message.

The actor must reply to the `Sender` for each message from the stream. That reply completes
the `Task` returned by `Ask`, and it's the element that `SelectAsync` emits downstream.

```csharp
public class Translator : ReceiveActor
{
    public Translator()
    {
        Receive<string>(word => {
            // ... process message
            string reply = word.ToUpper();
            // reply to the ask
            Sender.Tell(reply, Self);
        });
    }
}
```

The stream can be completed with failure by sending `Akka.Actor.Status.Failure` as reply from the actor.

If the `Ask` times out, the stream fails with an `AskTimeoutException`. If you'd rather keep the
stream running, catch the exception inside the `SelectAsync` function and return a fallback value.

If you do not care about the replies, you can use `Sink.Ignore` after the `SelectAsync` stage
and then the actor is effectively a sink of the stream.

The same pattern can be used with [Actor routers](xref:routers). Then you can use
`SelectAsyncUnordered` for better efficiency, if you do not care about the order of the emitted
downstream elements (the replies).

### Sink.ActorRefWithAck

The sink sends the elements of the stream to the given `IActorRef` that sends back back-pressure signal.
The first element is always `OnInitMessage`; then the stream is waiting for the given acknowledgement message
from the given actor, which means that it is ready to process elements.
It also requires the given acknowledgement message after each stream element to make back-pressure work.

If the target actor terminates, the stream will be cancelled. When the stream is completed successfully,
the  given `OnCompleteMessage` will be sent to the destination actor. When the stream
is completed with failure, an `Akka.Actor.Status.Failure` message will be sent to the destination actor.

> [!NOTE]
>Using `Sink.ActorRef` or the ordinary `Tell` from a `Select` or `ForEach` stage means that there is
>no back-pressure signal from the destination actor; i.e., if the actor is not consuming the messages
>fast enough the mailbox of the actor will grow, unless you use a bounded mailbox with zero
>`mailbox-push-timeout-time` or use a rate limiting stage in front.
>It is often better to use `Sink.ActorRefWithAck` or `Ask` in `SelectAsync`, though.

### Source.Queue

`Source.Queue` can be used for emitting elements to a stream from an actor (or from anything running
outside the stream). The elements will be buffered until the stream can process them. You can `Offer`
elements to  the queue and they will be emitted to the stream if there is demand from downstream;
otherwise, they will be buffered until request for demand is received.

Use overflow strategy `Akka.Streams.OverflowStrategy.Backpressure` to avoid dropping of elements
if the  buffer is full.

`ISourceQueueWithComplete.OfferAsync` returns `Task<IQueueOfferResult>`
which completes with `QueueOfferResult.Enqueued` if the element was added to the buffer or sent downstream.
It completes with `QueueOfferResult.Dropped` if the element was dropped. It can also complete with
`QueueOfferResult.Failure` when the stream failed or `QueueOfferResult.QueueClosed`
when downstream processing is completed.

When used from an actor, you typically `PipeTo` the result of the `Task` back to the actor
to continue processing.

In `OverflowStrategy.Backpressure` mode the queue holds at most one pending offer, meaning an offer that's
waiting for buffer space or downstream demand.
Wait for each `OfferAsync` to finish before you offer the next element. A second offer made while the first is
still pending fails with an `IllegalStateException`. If several threads need to write into the same stream,
use [`Source.Channel`](xref:streams-channels-async-enumerable#letting-several-producers-write-into-a-stream) instead.

#### Giving Up on a Pending Offer

A backpressured offer can wait as long as the stream stays busy. In request-handling code you usually want a
deadline: if the stream can't take the element within two seconds, reject the request instead of holding the
caller. `OfferAsync(T, CancellationToken)` does that. This stream holds one element at a time and runs it
through slow downstream work:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/SourceQueueDocTests.cs?name=source-queue-materialize)]

And this helper gives each offer a deadline:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Streams/SourceQueueDocTests.cs?name=source-queue-offer-cancellation)]

Cancelling the token while the offer is still pending removes it from the queue, and the returned task ends as
cancelled, so awaiting it throws an `OperationCanceledException` that carries your token. The guarantee that
matters: a cancelled element is never emitted into the stream, so retrying it or reporting it as rejected can't
produce a duplicate. After the cancellation the queue accepts a new offer right away.

Cancellation only affects an offer that hasn't been resolved yet. If the element was already enqueued, dropped,
or rejected because the queue closed, cancelling the token does nothing and the task keeps that result. The same
is true once `Complete()` has been called: offers pending at that point are still delivered.

The cancellable overload is available since v1.5.69.

### Source.ActorRef

Messages sent to the actor that is materialized by ``Source.ActorRef`` will be emitted to the
stream if there is demand from downstream; otherwise, they will be buffered until request for
demand is received.

Depending on the defined `OverflowStrategy`, it might drop elements if there is no space
available in the buffer. The strategy ``OverflowStrategy.Backpressure`` is not supported
for this Source type; i.e., elements will be dropped if the buffer is filled by sending
at a rate that is faster than the stream can consume. You should consider using ``Source.Queue``
if you want a backpressured actor interface.

The stream can be completed successfully by sending `Akka.Actor.Status.Success` to the actor reference.

The stream can be completed with failure by sending ``Akka.Actor.Status.Failure`` to the
actor reference.

The actor will be stopped when the stream is completed, failed, or cancelled from downstream;
i.e., you can watch it to get notified when that happens.

## Integrating with Channels and IAsyncEnumerable

Outside of actors, most .NET code hands data around as a `System.Threading.Channels.Channel<T>` or an
`IAsyncEnumerable<T>`. Akka.Streams has built-in stages for both directions, and backpressure carries across
them as long as the channel is bounded:

| Direction | API |
|---|---|
| `ChannelReader<T>` into a stream | `ChannelSource.FromReader(reader)` |
| Concurrent writers into a stream | `Source.Channel<T>(bufferSize)`, which materializes a `ChannelWriter<T>` |
| Stream into a new `ChannelReader<T>` | `ChannelSink.AsReader<T>(bufferSize)` |
| Stream into an existing `ChannelWriter<T>` | `ChannelSink.FromWriter(writer, isOwner)`, also available as `Sink.FromWriter` |
| `IAsyncEnumerable<T>` into a stream | `Source.From(() => asyncEnumerable)` |
| Stream into `await foreach` | `source.RunAsAsyncEnumerable(materializer)` or `RunAsAsyncEnumerableBuffer` |

The details that bite in production (who completes a channel through `isOwner`, how cancellation reaches an
async iterator, and why each `await foreach` runs the stream again) are covered on
[Channels and IAsyncEnumerable](xref:streams-channels-async-enumerable).

## Integrating with External Services

Stream transformations and side effects involving external non-stream-based services can be
performed with ``SelectAsync`` or ``SelectAsyncUnordered``.

For example, sending emails to the authors of selected tweets using an external
email service:

```csharp
Task<int> Send(Email mail)
```

We start with the tweet stream of authors:

```csharp
var authors = tweets
    .Where(t => t.HashTags.Contains("Akka.Net"))
    .Select(t => t.Author);
```

Assume that we can look up their email address using:

```csharp
Task<string> LookUpEmail(string handle)
```

Transforming the stream of authors to a stream of email addresses by using the ``LookUpEmail``
service can be done with ``SelectAsync``:

```csharp
var emailAddresses = authors
    .SelectAsync(4, author => AddressSystem.LookUpEmail(author.Handle))
    .Collect(s => string.IsNullOrWhiteSpace(s) ? null : s);
```

Finally, sending the emails:

```csharp
var sendEmails = emailAddresses.SelectAsync(4, address =>
    EmailServer.Send(
        new Email(to: address, title: "Akka.Net", body: "I like your tweet"))
    )
    .To(Sink.Ignore<int>());

sendEmails.Run(materializer);
```

``SelectAsync`` is applying the given function that is calling out to the external service to
each of the elements as they pass through this processing step. The function returns a `Task`,
and the value of that task will be emitted downstream. The number of Tasks
that shall run in parallel is given as the first argument to ``SelectAsync``.
These Tasks may complete in any order, but the elements that are emitted
downstream are in the same order as received from upstream.

That means that back-pressure works as expected. For example, if the ``EmailServer.Send``
is the bottleneck, it will limit the rate at which incoming tweets are retrieved and
email addresses looked up.

The final piece of this pipeline is to generate the demand that pulls the tweet
authors information through the emailing pipeline: we attach a ``Sink.Ignore``
which makes it all run. If our email process would return some interesting data
for further transformation, then we would of course not ignore it but send that
result stream onwards for further processing or storage.

Note that ``SelectAsync`` preserves the order of the stream elements. In this example the order
is not important and then we can use the more efficient ``SelectAsyncUnordered``:

```csharp
var authors = tweets
    .Where(t => t.HashTags.Contains("Akka.Net"))
    .Select(t => t.Author);
    
var emailAddresses = authors
    .SelectAsyncUnordered(4, author => AddressSystem.LookUpEmail(author.Handle))
    .Collect(s => string.IsNullOrWhiteSpace(s) ? null : s);
    
var sendEmails = emailAddresses.SelectAsyncUnordered(4, address =>
    EmailServer.Send(
        new Email(to: address, title: "Akka.Net", body: "I like your tweet"))
    )
    .To(Sink.Ignore<int>());

sendEmails.Run(materializer);
```

In the above example the services conveniently returned a `Task` of the result.
If that is not the case, you need to wrap the call in a `Task`.

For a service that is exposed as an actor, or if an actor is used as a gateway in front of an
external service, you can use ``Ask``:

```csharp
var akkaTweets = tweets.Where(t => t.HashTags.Contains("Akka.Net"));

var saveTweets = akkaTweets
    .SelectAsync(4, tweet => database.Ask<DbResult>(new Save(tweet), TimeSpan.FromSeconds(3)))
    .To(Sink.Ignore<DbResult>());
```

Note that if the ``Ask`` is not completed within the given timeout the stream is completed with failure.
If that is not the desired outcome, you can use ``Recover`` on the ``Ask`` `Task`.

### Illustrating Ordering and Parallelism

Let us look at another example to get a better understanding of the ordering
and parallelism characteristics of ``SelectAsync`` and ``SelectAsyncUnordered``.

Several ``SelectAsync`` and ``SelectAsyncUnordered`` tasks may run concurrently.
The number of concurrent tasks is limited by the downstream demand.
For example, if 5 elements have been requested by downstream, there will be at most 5
tasks in progress.

``SelectAsync`` emits the task results in the same order as the input elements
were received. That means that completed results are only emitted downstream
when earlier results have been completed and emitted. One slow call will therefore
delay the results of all successive calls, even though they are completed before
the slow call.

``SelectAsyncUnordered`` emits the task results as soon as they are completed; i.e.,
it is possible that the elements are not emitted downstream in the same order as
received from upstream. One slow call will therefore not delay the results of faster
successive calls as long as there is downstream demand of several elements.

Here is a fictive service that we can use to illustrate these aspects.

```csharp
public class SometimesSlowService
{
    private readonly AtomicCounter runningCount = new AtomicCounter();
  
    public Task<string> Convert(string s)
    {
        Console.WriteLine($"running {s} {runningCount.IncrementAndGet()}");
  
        return Task.Run(() =>
        {
            if(s != "" && char.IsLower(s[0]))
                Thread.Sleep(500);
            else
                Thread.Sleep(20);
            Console.WriteLine($"completed {s} {runningCount.GetAndDecrement()}");
  
            return s.ToUpper();
        });
    }
}
```

Elements starting with a lower-case character are simulated to take longer time to process.

Here is how we can use it with ``SelectAsync``:

```csharp
var service = new SometimesSlowService();
var settings = ActorMaterializerSettings.Create(sys).WithInputBuffer(4, 4);
var materializer = sys.Materializer(settings);

Source.From(new[] {"a", "B", "C", "D", "e", "F", "g", "H", "i", "J"})
    .Select(x =>
    {
        Console.WriteLine($"before {x}");
        return x;
    })
    .SelectAsync(4, service.Convert)
    .RunForeach(x => Console.WriteLine($"after: {x}"), materializer);
```

The output may look like this:

```text
before: a
before: B
before: C
before: D
running: a (1)
running: B (2)
before: e
running: C (3)
before: F
running: D (4)
before: g
before: H
completed: C (3)
completed: B (2)
completed: D (1)
completed: a (0)
after: A
after: B
running: e (1)
after: C
after: D
running: F (2)
before: i
before: J
running: g (3)
running: H (4)
completed: H (2)
completed: F (3)
completed: e (1)
completed: g (0)
after: E
after: F
running: i (1)
after: G
after: H
running: J (2)
completed: J (1)
completed: i (0)
after: I
after: J
```

Note that the ``after`` lines are in the same order as the ``before`` lines, even
though elements are ``completed`` in a different order. For example, ``H``
is ``completed`` before ``g``, but still emitted afterwards.

The numbers in parenthesis illustrates how many calls that are in progress at
the same time. Here, the downstream demand and therefore the number of concurrent
calls is limited by the buffer size (4) of the `ActorMaterializerSettings`.

Here is how we can use the same service with ``SelectAsyncUnordered``:

```csharp
var service = new SometimesSlowService(_output);
var settings = ActorMaterializerSettings.Create(sys).WithInputBuffer(4, 4);
var materializer = sys.Materializer(settings);

var result = Source.From(new[] {"a", "B", "C", "D", "e", "F", "g", "H", "i", "J"})
    .Select(x =>
    {
        Console.WriteLine($"before {x}");
        return x;
    })
    .SelectAsyncUnordered(4, service.Convert)
    .RunForeach(x => Console.WriteLine($"after: {x}"), materializer);
```

The output may look like this:

```text
before: a
before: B
before: C
before: D
running: a (1)
running: B (2)
before: e
running: C (3)
before: F
running: D (4)
before: g
before: H
completed: B (3)
completed: C (1)
completed: D (2)
after: B
after: D
running: e (2)
after: C
running: F (3)
before: i
before: J
completed: F (2)
after: F
running: g (3)
running: H (4)
completed: H (3)
after: H
completed: a (2)
after: A
running: i (3)
running: J (4)
completed: J (3)
after: J
completed: e (2)
after: E
completed: g (1)
after: G
completed: i (0)
after: I
```

Note that the ``after`` lines are not in the same order as the ``before`` lines. For example, ``H`` overtakes the slow ``G``.

The numbers in parenthesis illustrates how many calls that are in progress at
the same time. Here, the downstream demand and therefore the number of concurrent
calls is limited by the buffer size (4) of the `ActorMaterializerSettings`.

### Integrating with Observables

Akka.Streams can use an `IObservable<T>` as a source and expose a stream as an observable. To expose a runnable graph as an observable, use `Sink.AsObservable<T>`:

```csharp
IObservable<int> observable = Source.From(new []{ 1, 2, 3 })
    .RunWith(Sink.AsObservable<int>(), materializer);
```

To use an observable as the input of a graph, use `Source.FromObservable<T>`:

```csharp
await Source.FromObservable(observable, maxBufferCapacity: 128, overflowStrategy: OverflowStrategy.DropHead)
    .RunForEach(Console.WriteLine, materializer);
```

You may notice two extra parameters here. One of the advantages of Akka.Streams (and reactive streams in general) over Reactive Extensions is the notion of backpressure - absent in Rx.NET. This puts a constraint of limiting the rate of incoming events from upstream. If an observable will be producing events faster than downstream is able to consume them, the source stage will start to buffer them up to a provided `maxBufferCapacity` limit. Once that limit is reached, an overflow strategy will be applied. There are several different overflow strategies to choose from:

* `OverflowStrategy.DropHead` (default) will drop the oldest element. In this mode, the source works in circular buffer fashion.
* `OverflowStrategy.DropTail` will cause a current element to replace one set previously in a buffer.
* `OverflowStrategy.DropNew` will cause a current element to be dropped. This effectively will cause dropping any new incoming elements until a buffer gets some free space.
* `OverflowStrategy.Fail` will cause a `BufferOverflowException` to be sent as an error signal.
* `OverflowStrategy.DropBuffer` will cause a whole buffer to be cleared once its limit has been reached.

Any other `OverflowStrategy` option is not supported by `Source.FromObservable` stage.

### Integrating with Event Handlers

C# events can also be used as a potential source of an Akka.NET stream. This is possible using `Source.FromEvent` methods. Example:

```csharp
Source.FromEvent<RoutedEventArgs>(
    addHandler: h => button.Click += h, 
    removeHandler: h => button.Click -= h,
    maxBufferCapacity: 128,
    overflowStrategy: OverflowStrategy.DropHead)
    .RunForEach(e => Console.WriteLine($"Captured click from {e.Source}"), materializer);

// using custom delegate adapter
Source.FromEvent<EventHandler<RoutedEventArgs>, RoutedEventArgs>(
    conversion: onNext => (sender, eventArgs) => onNext(eventArgs),
    addHandler: h => button.Click += h, 
    removeHandler: h => button.Click -= h)
    .RunForEach(e => Console.WriteLine($"Captured click from {e.Source}"), materializer);
```

Just like in case of `Source.FromObservable`, `Source.FromEvents` can take optional parameters used to configure the buffering strategy applied for incoming events.

### Integrating with Reactive Streams

`Reactive Streams` defines a standard for asynchronous stream processing with non-blocking
backpressure. It makes it possible to plug together stream libraries that adhere to the standard.
Akka.Streams is one such library.

* Reactive Streams: <http://reactive-streams.org/>

The two most important interfaces in Reactive Streams are the `IPublisher` and `ISubscriber`.

```csharp
Reactive.Streams.IPublisher
Reactive.Streams.ISubscriber
```

Let us assume that a library provides a publisher of tweets:

```csharp
IPublisher<Tweet> Tweets
```

and another library knows how to store author handles in a database:

```csharp
ISubscriber<Author> Storage
```

Using an Akka.Streams `Flow`, we can transform the stream and connect those:

```csharp
var authors = Flow.Create<Tweet>()
    .Where(t => t.HashTags.Contains("Akka.net"))
    .Select(t => t.Author);

Source.FromPublisher(tweets)
    .Via(authors)
    .To(Sink.FromSubscriber(storage))
    .Run(materializer);
```

The `Publisher` is used as an input `Source` to the flow and the
`Subscriber` is used as an output `Sink`.

A `Flow` can also be also converted to a `RunnableGraph<IProcessor<In, Out>>` which
materializes to a `IProcessor` when ``Run()`` is called. ``Run()`` itself can be called multiple
times, resulting in a new `Processor` instance each time.

```csharp
var processor = authors.ToProcessor().Run(materializer);
tweets.Subscribe(processor);
processor.Subscribe(storage);
```

A publisher can be connected to a subscriber with the ``Subscribe`` method.

It is also possible to expose a `Source` as a `Publisher`
by using the Publisher-`Sink`:

```csharp
var authorPublisher = Source.FromPublisher(tweets)
    .Via(authors)
    .RunWith(Sink.AsPublisher<Author>(fanout: false), materializer);

authorPublisher.Subscribe(storage);
```

A publisher that is created with ``Sink.AsPublisher(fanout = false)`` supports only a single subscription.
Additional subscription attempts will be rejected with an `IllegalStateException`.

A publisher that supports multiple subscribers using fan-out/broadcasting is created as follows:

```csharp
ISubscriber<Author> Storage
ISubscriber<Author> Alert
```

```csharp
var authorPublisher = Source.FromPublisher(tweets)
    .Via(authors)
    .RunWith(Sink.AsPublisher<Author>(fanout: true), materializer);

authorPublisher.Subscribe(storage);
authorPublisher.Subscribe(alert);
```

The input buffer size of the stage controls how far apart the slowest subscriber can be from the fastest subscriber
before slowing down the stream.

To make the picture complete, it is also possible to expose a `Sink` as a `Subscriber`
by using the Subscriber-`Source`:

```csharp
var tweetSubscriber = authors.To(Sink.FromSubscriber(storage))
    .RunWith(Source.AsSubscriber<Tweet>(), materializer);

tweets.Subscribe(tweetSubscriber);
```

It is also possible to use re-wrap `Processor` instances as a `Flow` by
passing a factory function that will create the `Processor` instances:

```csharp
Func<IMaterializer, IProcessor<int, int>> createProcessor = 
    mat => Flow.Create<int>().ToProcessor().Run(mat);

var flow = Flow.FromProcessor(()=> createProcessor(materializer));
```

Please note that a factory is necessary to achieve reusability of the resulting `Flow`.

### Implementing Reactive Streams Publisher or Subscriber

Any Akka.Streams `Source` can be exposed as a Reactive Streams `IPublisher`, and any `Sink` as an `ISubscriber`,
so you don't need to implement either interface yourself. Build the integration from built-in stages, or write a
[custom stage](xref:custom-stream-processing) when no built-in stage fits.

### Legacy: ActorPublisher and ActorSubscriber

`ActorPublisher<T>` and `ActorSubscriber` (in `Akka.Streams.Actors`) are legacy APIs that make you track demand
by hand, and they deadlock with remote actors if a `Request` signal is lost. Use these replacements instead:

1. To push elements from an actor into a stream, use [`Source.Queue`](#sourcequeue) with
   `OverflowStrategy.Backpressure`, or [`Source.Channel`](xref:streams-channels-async-enumerable#letting-several-producers-write-into-a-stream)
   when there are several producers;
2. To deliver stream elements to an actor with backpressure, use [`SelectAsync` with `Ask`](#selectasync--ask)
   or [`Sink.ActorRefWithAck`](#sinkactorrefwithack); and
3. For anything else, write a [custom `GraphStage`](xref:custom-stream-processing).

## Further Reading

1. [Channels and IAsyncEnumerable](xref:streams-channels-async-enumerable) covers the `System.Threading.Channels` and `IAsyncEnumerable<T>` stages in depth.
2. [Dynamic Stream Handling](xref:streams-dynamic-handling) covers kill switches and the hubs for attaching producers and consumers at runtime.
3. [Custom Stream Processing](xref:custom-stream-processing) shows how to write your own `GraphStage`.
4. ["Solving Major Database Contention Problems with Throttling and Akka.NET Streams"](https://petabridge.com/blog/db-contention-akka-streams/) uses `Source.Queue` with backpressure in front of a database.
5. ["Introduction to Akka.Streams"](https://petabridge.com/blog/introduction-akkadotnet-streams/) introduces sources, flows, sinks and backpressure.

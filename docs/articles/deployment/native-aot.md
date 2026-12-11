---
uid: native-aot
title: Native AOT and Trimming
---
# Native AOT and Trimming

Akka.NET core can boot a local `ActorSystem` under .NET Native AOT. So can an Akka.Hosting
application, with dependency injection, a custom extension, and health checks. This page describes
what that covers, how to turn it on, and what is still missing. Progress is tracked in
[#7246](https://github.com/akkadotnet/akka.net/issues/7246).

The mechanism is one feature switch, `Akka.DynamicTypeLoading`. It is **on** by default, so nothing
about an ordinary build changes. When it is off, every place core would have resolved a HOCON type
name with `Type.GetType` instead reads a built-in table, and the trimmer removes the reflection
fallback entirely.

## What Works Today

* A local `ActorSystem`, from the default config or through a `BootstrapSetup`.
* `UntypedActor`, `ReceiveActor`, `Props`, `Ask`, the scheduler, `EventStream` and coordinated
  shutdown.
* Every type name core's own `akka.conf` ships: the loggers under `akka.loggers`, the stdout logger
  and log formatter, the scheduler, the five built-in mailbox types and their message-queue
  semantics, the `bytes` serializer and its binding, the built-in routers under
  `akka.actor.router.type-mapping`, the guardian supervisor strategy, and the dispatcher and executor
  types.
* `akka.actor.provider = local`, plus the `remote` and `cluster` selections as far as core is
  concerned - see [Not Supported Yet](#not-supported-yet) for what those two actually need.
* An Akka.Hosting application built with `AddAkka`: dependency injection through
  Akka.DependencyInjection, a custom extension registered with `WithExtension`, log output routed
  through `Microsoft.Extensions.Logging`, and the built-in `ActorSystem` liveness health check.
* Akka.TestKit and Akka.Hosting.TestKit with the switch off, for suites that run on a trimmed
  runtime or use the switch as a strict mode. They register `TestEventListener` and the calling-thread
  dispatcher in code, so a TestKit-based test needs no extra setup.
* Four `Setup` types that take an instance or factory instead of a HOCON type name: `LoggerSetup`
  (custom loggers and log formatter), `SerializationSetup` (custom serializers and bindings),
  `ExtensionsSetup` (custom or third-party extensions) and `BootstrapSetup`. Combine them with
  `ActorSystemSetup` and pass the result to `ActorSystem.Create`. Persistence has no setup of its own to
  write: use the Akka.Persistence.Hosting builders, see [Persistence Plugins](#persistence-plugins).
* Akka.Persistence through the Akka.Persistence.Hosting builders: journals, snapshot stores, event
  adapters and read journals - see [Persistence Plugins](#persistence-plugins).
* Serializer names for Akka.Remote, Akka.Cluster, Akka.Cluster.Tools, Akka.Cluster.Sharding,
  Akka.Cluster.Metrics, Akka.DistributedData, Akka.Persistence and Akka.Streams: each resolves its
  own `reference.conf` serializer rows from a built-in table instead of `Type.GetType`, the same as
  core's.
* A first-party table for `akka.extensions`: `DistributedDataProvider`,
  `DistributedPubSubExtensionProvider`, `ClusterClientReceptionistExtensionProvider` and
  `ClusterMetricsExtensionProvider` resolve by name when their assembly is present. Anything else -
  your own extension, or any other third-party one - needs `ExtensionsSetup`.

`src/aot/Akka.AOT.App`, `src/aot/Akka.Hosting.AOT.App` and `src/aot/Akka.Persistence.AOT.App` in the
repository are the reference applications, for core, Akka.Hosting and Akka.Persistence. All three
publish under Native AOT, fail the run if anything logs a `Warning` or `Error` during startup, and
run in CI on every pull request, each checked against its own warning baseline
(`src/aot/*/aot-warnings.baseline.txt`).

## Turning It On

If you reference the `Akka` NuGet package, nothing to do. The package ships an MSBuild `.targets`
file that turns the switch off whenever your project publishes with Native AOT or trimming:

```xml
<PropertyGroup>
  <PublishAot>true</PublishAot>
</PropertyGroup>
```

`PublishTrimmed` works the same way. To keep reflection alive - because you have rooted a type by
hand and want `Type.GetType` to keep finding it - declare the option yourself with `true`, and your
value wins over the package's:

```xml
<ItemGroup>
  <RuntimeHostConfigurationOption Include="Akka.DynamicTypeLoading" Value="true" />
</ItemGroup>
```

Turning the switch back on this way keeps every reflection fallback reachable, so the
`IL2026`/`IL3050` trim warnings at those call sites come back too, and you take on rooting whatever
type you need HOCON to resolve.

Setting it to `false` the same way turns the trimming-safe paths on for an ordinary, untrimmed build,
which is a useful way to test them. Either value may be declared anywhere MSBuild reads - the
project file, `Directory.Build.props`, `Directory.Build.targets`, a publish profile or `-p` on the
command line - because the package applies its default from inside a target, after every file has
been evaluated.

**Reading the warnings.** Add `<TrimmerSingleWarn>false</TrimmerSingleWarn>` to see every call site
instead of one per assembly. A local-only app that references just core should get none of them from
Akka; one that shows up from Akka.Remote, Akka.Cluster or Akka.Persistence marks a call site likely
to fail at runtime - see [Not Supported Yet](#not-supported-yet).

## What Changes With the Switch Off

Only the names in the built-in tables resolve. Nearly anything else throws a `ConfigurationException`
naming the HOCON setting, the value it could not resolve, and the switch, so a misconfiguration fails
loudly at startup instead of producing a half-built actor system. Two settings behave differently:
`akka.io.dns.inet-address.provider-object` logs a warning and carries on with the built-in provider,
and a message type with no serializer throws `SerializationException` when you send it rather than at
startup.

Serialization is the case worth planning for. With the switch off core does not register the
reflection-driven `json` serializer, nor the `System.Object` binding that points at it, so a message
type with no `serialization-bindings` entry of its own has no fallback and throws when serialized.
Register a serializer for your own message types through a `SerializationSetup`. This is a
consequence of the switch, not of trimming - the same thing happens on the JIT if you turn the
switch off there.

If your own serializer writes a manifest - a `SerializerWithStringManifest`, or a plain `Serializer`
that sets `IncludeManifest` - map that manifest back to a `Type` yourself: override
`FromBinary(byte[], string)`, or derive from `SerializerWithStringManifest` and implement it there.
With the switch off, the base `Serializer.FromBinary(byte[], string)` throws a `SerializationException`
for a manifest it has not already cached (#8697). Persistence's `PersistentFSM.PersistentFSMSnapshot<>`
stays on that base fallback today, because it is generic.

## Registering Protobuf Messages

`Akka.Remote.Serialization.ProtobufSerializer` uses generated parsers for messages registered through
`ProtobufSerializerSetup`. Register each message type the actor system receives, using its generated
descriptor:

```csharp
var setup = ProtobufSerializerSetup.Create(OrderPlaced.Descriptor, OrderShipped.Descriptor);
var system = ActorSystem.Create("orders", BootstrapSetup.Create().And(setup));
```

With Akka.Remote.Hosting, add the same descriptors to the builder:

```csharp
builder.WithRemoting()
    .WithProtobufSerializer(OrderPlaced.Descriptor, OrderShipped.Descriptor);
```

Registration applies to that actor system and does not automatically register other messages from the
same `.proto` file. With `Akka.DynamicTypeLoading` off, an unregistered message fails with a
`SerializationException` pointing to `ProtobufSerializerSetup`. With the switch on, unregistered
messages keep the existing reflection fallback. Serializer ID 2 and CLR type manifests stay unchanged.

This removes reflection from registered message deserialization; transport support under Native AOT
is a separate requirement described below. The registration path can also be tested on the JIT by
turning dynamic type loading off.

## Akka.Streams Under Native AOT

The Streams DSL works with the switch off: sources, flows and sinks, `.Async()` island boundaries,
`Sink.AsPublisher` and `Source.FromPublisher`, `Source.ActorPublisher`, and your own `IPublisher<T>`,
`ISubscriber<T>` and `IProcessor<TIn, TOut>` implementations passed in through `Source.FromPublisher`,
`Sink.FromSubscriber` and `Flow.FromProcessor`. Elements crossing a boundary can be value types or
reference types. The materializer builds every boundary type from code that already knows the element
type, so no `TrimmerRootDescriptor` is needed (#8731).

With the switch off, these do not work:

* **Bare stream refs received over remoting.** A stream ref that is a field of a source-generated
  message works with the switch off, see
  [Formatter Defaults on a Message](xref:source-generated-serialization#formatter-defaults-on-a-message).
  A ref sent on its own (`Tell(sourceRef)`) or inside a Newtonsoft, Hyperion or `object` field still
  needs it. See the stream refs entry under [Not Supported Yet](#not-supported-yet) (#8673).
* **Your own ports or untyped wrappers.** A subclass of `Inlet` or `Outlet` other than `Inlet<T>` and
  `Outlet<T>`, or your own `IUntypedPublisher` or `IUntypedSubscriber` handed to the materializer
  through a custom `MaterializerSession` or `SinkModule`. The materializer cannot learn their element
  type without reflection, so it throws a `NotSupportedException` that names the switch.
* **The obsolete reflection helpers.** `Construct.Instantiate` builds a generic type at runtime, which
  Native AOT does not guarantee, and `TypeExtensions.GetSubscribedType`/`GetPublishedType` read a
  type's interfaces through reflection. Akka.Streams no longer calls them; they are obsolete since
  v1.6.0 and will be removed in 1.7.

## Persistence Plugins

Akka.Persistence reads the type of every journal and snapshot store from the `class` setting of its
HOCON section, and it reads event adapters, event adapter bindings and the stash overflow strategy the
same way. Akka.Persistence.Query does the same for read journals. Reflection is off the table under
Native AOT, so use the Akka.Persistence.Hosting builders. They write the HOCON you always had and also
hand core the plugins, adapters and read journals as code, so nothing needs a `class` string. Your code
does not change between the JIT and Native AOT.

```csharp
services.AddAkka("app", builder => builder
    .WithJournalAndSnapshot(new MyJournalOptions(), new MySnapshotOptions(),
        configureJournal: journal => journal.AddWriteEventAdapter<MyTagger>("tagger", new[] { typeof(MyEvent) }),
        configureSnapshot: null)
    .WithInMemoryJournal(_ => { }, journalId: "scratch", isDefaultPlugin: false)
    .WithCustomSerializer("app", new[] { typeof(MyEvent) }, system => new MySerializer(system)));
```

The plugin's options class names the journal, the snapshot store and the plugin's default read journal in
code (see [Making Your Persistence Plugin Native AOT Ready](xref:custom-persistent-provider)), so
`WithJournal` and `WithSnapshot` register all three. The read journal needs no call of its own.

Call the builders as often as you like, for as many plugin ids as you have. Akka.Persistence.Hosting keeps
one registration list for the actor system. For one plugin id the later call wins, and the event
adapters you add to a journal pile up across calls, whichever call configures the journal first.

`AddEventAdapter<TAdapter>`, `AddReadEventAdapter<TAdapter>` and `AddWriteEventAdapter<TAdapter>` name the
adapter type in code, so they work under Native AOT: core builds the adapter with the constructor that takes
the `ExtendedActorSystem`, or the parameterless one, as it does for HOCON. The obsolete
`JournalOptions.Adapters` property is removed in 1.6; use these methods.

The order in which core looks a plugin up depends on the switch.

* **Switch on (the default).** HOCON decides, as it always did. For journals, snapshot stores and read
  journals, the `class` setting names the type, and Akka.Persistence.Hosting's registration is used only when
  HOCON has no `class` for that plugin id. For a read journal "HOCON" includes the `DefaultConfiguration` of the
  journal type, which is still found by reflection. An adapter that HOCON names is built from HOCON, and a
  registered adapter is added only when HOCON does not name it. The stash overflow strategy is read from
  HOCON by reflection, as it always was.
* **Switch off.** The registration for the plugin id comes first, then the plugins Akka.Persistence ships
  (`MemoryJournal`, `SharedMemoryJournal`, `MemorySnapshotStore`, `LocalSnapshotStore`, `NoSnapshotStore`,
  `PersistencePluginProxy`, and the `ThrowExceptionConfigurator` and `DiscardConfigurator` stash overflow
  strategies). A plugin that is in neither throws a `ConfigurationException` when it starts. The message
  names the HOCON setting and the switch, and points to Akka.Persistence.Hosting (`WithJournal` or
  `WithSnapshot` with options derived from `JournalOptions<TJournal>` or `SnapshotOptions<TSnapshotStore>`).
  A HOCON `class` that names a different type than the registration also fails at start, for journals,
  snapshot stores and read journals, and the message names both types. Remove the `class` override, or
  register options for the type it names.

A plugin package makes its plugin AOT-safe in one place, the options class its users already pass to
`WithJournal` or `WithSnapshot`. If you write a plugin, follow
[Making Your Persistence Plugin Native AOT Ready](xref:custom-persistent-provider). The Hosting builders that need no plugin package are `WithInMemoryJournal` and `WithInMemorySnapshotStore`.
A read journal's default HOCON is not found by reflection with the switch off, so it has to be in the HOCON;
plugin Hosting packages already add it (Akka.Persistence.Sql adds `DefaultQueryConfig`). The stash overflow strategy needs no registration: with the switch off use `ThrowExceptionConfigurator`
or `DiscardConfigurator`, which resolve without reflection, or override `InternalStashOverflowStrategy` on the
persistent actor.

HOCON adapters in a journal section still work on the JIT. With the switch off an adapter has to come from
`AddEventAdapter`, `AddReadEventAdapter` or `AddWriteEventAdapter`. A HOCON binding that only repeats a binding
those methods registered is harmless; a hand-written binding of any other type fails at start. `WithClusterShardingJournalMigrationAdapter` registers its adapter too: Akka.Persistence.Hosting
does not reference Akka.Cluster.Sharding, so it names the adapter and the event type by compile-time literals,
the way core names its first-party extensions, and registers nothing when Akka.Cluster.Sharding is absent.

## Artery TCP and Cluster

The Hosting canary runs two hosted Cluster nodes over experimental Artery TCP
(`akka.remote.artery.enabled = on`) with `Akka.DynamicTypeLoading` off. They join with the default
split-brain resolver and failure detectors, exchange generated messages, and observe remote actor
termination. One node writes legacy Cluster messages and the other writes V2 Cluster messages.

With dynamic type loading off, Cluster recognizes the built-in `SplitBrainResolverProvider`,
`NoDowning` and `AutoDowning` types. Remote and Cluster recognize the built-in
`DeadlineFailureDetector` and `PhiAccrualFailureDetector`. Use source-generated serializers for
application messages and register them in code.

## Not Supported Yet

* **Akka.Remote with classic DotNetty remoting.** Transport and adapter classes still load from
  HOCON by `Type.GetType`. Native AOT startup can fail with
  `Cannot instantiate transport [...TcpTransport,Akka.Remote]`.
* **Cluster tools and custom Cluster providers.** The codecs for Cluster Metrics, Singleton, and
  PubSub have a native serialization check. The DData durable store, custom sharding state stores,
  and custom downing and lease providers that load by type name still require dynamic type loading.
* **Remote deployment.** Not supported with the switch off: the receiving node would have to resolve
  the actor type by name and construct it by reflection. The deploying node logs an error and does not
  send the request; a receiving node logs an error and drops any request it gets, even if the node
  that sent it has the switch on. Nothing throws. `ActorOf` still returns an ordinary-looking
  `IActorRef`, and the parent only finds out through `Terminated`; the reason is in the deploying
  node's log. A cluster pool tries again on each membership event and logs once per attempt, and a
  `RemoteRouterConfig` pool with a resizer tries again on each resize. Create the actor on the node
  where it runs and message it instead. `Props.TypeName` and the `Props` surrogate are a related but
  separate path: what a serializer such as the default JSON one uses whenever it has to carry a
  `Props` value directly.
* **Custom mailboxes and dispatchers.** With the switch off these can only be the built-in ones.
  Unlike loggers and extensions - see [What Works Today](#what-works-today) - there is no `Setup` API
  yet for supplying a custom mailbox or dispatcher as a factory delegate instead of a type name.
* **Bare stream refs with the switch off.** `SerializationTools.TypeFromString` has no built-in table for
  a stream ref's element type - it is generic over any type the application chooses - so it throws:
  "stream refs need Akka.DynamicTypeLoading enabled at publish time" (#8673). This applies to refs sent
  on their own or inside Newtonsoft, Hyperion or `object` fields. Stream refs that are fields of
  source-generated messages do not use that path, see
  [Formatter Defaults on a Message](xref:source-generated-serialization#formatter-defaults-on-a-message).
* **The default JSON serializer.** Core does not register `json` or its `System.Object` binding when
  the switch is off, so message types need serializers you register yourself. Newtonsoft.Json is
  then trimmed away as a result - that is the consequence, not the cause.
  [Source-generated MessagePack serialization](xref:source-generated-serialization) is built for
  trimming and Native AOT instead - no reflection, registration through a generated
  `CreateSerializerDetails(system)`/`SerializationSetup.Create`. The Hosting canary registers and
  exercises application codecs through Akka.Hosting.

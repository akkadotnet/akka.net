# Akka.Hosting.AOT.App

Native AOT canary for Akka.Hosting, the counterpart to `src/aot/Akka.AOT.App` for plain core. Boots
through `Host.CreateApplicationBuilder` + `AddAkka(...)` and proves, against a real unrooted
publish: a custom `WithExtension<T>` was registered by boot, not lazily created; a plain actor and a
DI-constructed one both round-trip through `Ask`; `WithActorSystemLivenessCheck()` reports through
`Microsoft.Extensions.Diagnostics.HealthChecks`; `ConfigureLoggers`'s `AddLoggerFactory` actually
routes Akka's logs through `Microsoft.Extensions.Logging`; `Watch`/`Terminated` (DeathWatch)
works; and Akka.Streams graphs that cross island boundaries run (`StreamsScenarios.cs`: `.Async()`,
`Sink.AsPublisher` into `Source.FromPublisher`, a fan-out publisher, `Source.ActorPublisher` and a
graph that reads its own materialized value, each with an `int` and a `string` element). The streams part needs no `TrimmerRootDescriptor`; if Akka.Streams ever
builds a boundary type reflectively again, the run fails with `MissingMethodException` (#8731). A
`WatchdogLoggerProvider` fails the run on any Warning/Error logged anywhere in the host.

The same binary checks both reader IDs and exact wire bytes for Cluster, Metrics gossip, PubSub, Cluster Client,
Singleton, Reliable Delivery, the miscellaneous remoting protocol, and stream refs. The system-message scenario reads frozen Protobuf and
MessagePack records and verifies the selected writer. Local actor systems exercise defaults, the V2 opt-in, and
explicit legacy bindings for PubSub, Cluster Client, Reliable Delivery and system messages. The client fixtures cover
heartbeat, contact discovery and a Send command with a nested payload. They use
`akka.cluster.client.use-legacy-serialization = off` to select the built-in serializers. The typed stream-ref scenario runs both materialized ends, and the
bare-ref fixtures reach the legacy dynamic-type-loading guard.
The remote deployment fixtures
verify that both serializer IDs resolve and reject actor type loading with the switch off.
The miscellaneous protocol also round-trips remote router destinations, pool options, and a
resizer through the selected writer.

The Artery TCP scenario starts two hosted cluster nodes on loopback with different write bindings.
It loads the default Cluster.Metrics supervision strategy and samples the local node with the
default collector while dynamic type loading is disabled.
Both nodes observe the pair as `Up` and exchange generated requests and replies over TCP. They
exercise wildcard actor selections with opposite serializer bindings across four inbound lanes and
verify remote DeathWatch in both directions by stopping a live remote actor on each node. Both members
leave before their hosts shut down the TCP transports. Artery's experimental transport warning remains visible in the log.

`Resources/Canary.cs.resx` supplies the `cs` satellite assembly for the MAUI detection regression
check (#8782). Under `InvariantGlobalization`, `Assembly.GetName()` throws
`CultureNotFoundException` for satellites, and `FullName` also throws on Native AOT. `Program.cs`
checks for the satellite before `AddAkka`. On the JIT it loads the satellite explicitly. Native AOT
already enumerates compiled-in satellites, so `NATIVE_AOT` excludes the explicit load from that build.

The app terminates itself once every assertion passes (`OK`, exit 0) instead of waiting on
`host.WaitForShutdownAsync()`, so CI gets a deterministic exit.

## Run

```bash
rm -rf src/aot/Akka.Hosting.AOT.App/bin src/aot/Akka.Hosting.AOT.App/obj
dotnet publish src/aot/Akka.Hosting.AOT.App -r linux-x64 -c Release
./src/aot/Akka.Hosting.AOT.App/bin/Release/*/linux-x64/publish/Akka.Hosting.AOT.App
```

Pass condition: exit `0` and `[canary-hosting] OK` on stdout. On the JIT
(`dotnet run --project src/aot/Akka.Hosting.AOT.App -c Release`) the same pass condition must hold
with the AOT switch off.

## Warning baseline

`aot-warnings.baseline.txt` tracks known `IL2xxx`/`IL3xxx` warnings in Hosting, DependencyInjection,
Streams, Remote, Cluster, Cluster.Tools, Cluster.Metrics, and Coordination. The rooted Core publish watches
`src/core/Akka/`. The Hosting steps of the `AotCanary` job in `build-system/pr-validation.yaml`
check the scope and document how to reproduce the check locally.

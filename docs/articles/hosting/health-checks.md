---
uid: hosting-health-checks
title: Health Checks
---

# Health Checks

Kubernetes, Azure App Service, and every load balancer in front of your Akka.NET nodes need answers to two questions: is this process alive, and should it receive traffic right now? Get the first one wrong and the orchestrator restarts healthy nodes. Get the second one wrong and requests land on a node that hasn't joined the cluster yet.

Akka.Hosting answers both through `Microsoft.Extensions.Diagnostics.HealthChecks`, the same health check system ASP.NET Core and Entity Framework Core use. Akka.NET checks are registered on the `AkkaConfigurationBuilder`, show up in the same `HealthCheckService` as the rest of your application's checks, and are exposed through the same endpoints.

> [!NOTE]
> The standalone Akka.HealthCheck packages are deprecated and replaced by the checks on this page. Uninstall them before you add these: the two registrations conflict and the application fails at startup.

## What Akka.Hosting Provides

Three packages ship built-in checks, and all of them are opt-in. None of them run until you call the method in the first column.

| Method | Package | Check Name | Default Tags | Reports |
|---|---|---|---|---|
| `WithActorSystemLivenessCheck()` | Akka.Hosting | `akka.actorsystem` | `akka`, `liveness` | `Unhealthy` once the `ActorSystem` has terminated |
| `WithAkkaClusterReadinessCheck()` | Akka.Cluster.Hosting | `akka.cluster.join` | `akka`, `ready`, `akka.cluster` | `Unhealthy` until this node reaches `Up` or `WeaklyUp` |
| `WithHealthCheck()` on a journal builder | Akka.Persistence.Hosting | `akka.persistence.journal.<id>` | `akka`, `persistence`, `journal` | The journal plugin's own health status |
| `WithHealthCheck()` on a snapshot store builder | Akka.Persistence.Hosting | `akka.persistence.snapshot-store.<id>` | `akka`, `persistence`, `snapshot-store` | The snapshot store plugin's own health status |

Every check registered through Akka.Hosting, including your own, also gets the `akka` tag, so you can filter all Akka.NET checks onto one endpoint.

On top of the built-in checks, `WithHealthCheck` lets you write your own, either as a delegate or as an `IAkkaHealthCheck` class resolved from dependency injection. See [Writing Your Own Checks](#writing-your-own-checks).

## Install

The health check API is part of Akka.Hosting. Add the module packages for the checks you want:

```shell
dotnet add package Akka.Hosting
dotnet add package Akka.Cluster.Hosting      # cluster readiness check
dotnet add package Akka.Persistence.Hosting  # journal and snapshot store checks
```

Akka.Hosting already depends on `Microsoft.Extensions.Diagnostics.HealthChecks`. ASP.NET Core applications get `MapHealthChecks` from the shared framework, so there's nothing else to install.

## Turning On the Built-In Checks

Here's a clustered service with Akka.Persistence that turns on all three kinds of built-in check:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ObservabilitySamples.cs?name=health-checks-setup)]

Two things to note.

1. `services.AddHealthChecks()` is required. It registers `HealthCheckService`, and Akka.Hosting adds its registrations to that service's options. Akka.Hosting doesn't call it for you, so without it nothing runs and `MapHealthChecks` throws at startup.
2. The persistence checks hang off the journal and snapshot store builders, not the `AkkaConfigurationBuilder`. `WithJournal`, `WithSnapshot`, `WithJournalAndSnapshot`, and `WithInMemoryJournal` all take a builder callback, and production plugins such as Akka.Persistence.Sql.Hosting pass the same builder through their own extension methods.

`WithOrderProcessor()` is this application's own extension method, which starts an actor and registers a custom check for it. It's covered in [Writing Your Own Checks](#writing-your-own-checks).

All of the built-in methods accept a `failureStatus` and `tags` if the defaults don't suit you. Passing `tags` replaces the defaults instead of adding to them (only the `akka` tag is always added), so include `liveness` or `ready` yourself if your endpoints filter on them.

## What Each Check Reports

### ActorSystem Liveness

`akka.actorsystem` returns `Healthy` while the `ActorSystem` is running and its failure status (default `Unhealthy`) once `ActorSystem.WhenTerminated` has completed. It doesn't message any actors, so it's cheap enough to call every few seconds.

When the `ActorSystem` terminates, Akka.Hosting also stops the host, so in most cases the process exits on its own shortly after this check starts failing. The liveness check covers the window where it doesn't, such as a shutdown hook that hangs.

### Cluster Readiness

`akka.cluster.join` returns its failure status (default `Unhealthy`) until this node's own membership status is `Up` or `WeaklyUp`, then `Healthy`. The description includes how long the join took, as observed by the check. Setting `ClusterReadyCheck = true` on the `ClusterOptions` you pass to `WithClustering` registers the same check with its defaults, so you don't need both.

Once the check has seen a successful join, it reports `Healthy` for the rest of the process's life. It doesn't turn unhealthy when the node becomes unreachable, leaves, or is downed. That's deliberate: reachability flaps during network partitions, and the [Split Brain Resolver](../clustering/split-brain-resolver.md) is the component responsible for deciding which nodes leave. A downed node's `ActorSystem` terminates, which the liveness check does report.

### Journal and Snapshot Store

The persistence checks ask the plugin for its own health and report:

* `Healthy` when the plugin is working;
* `Degraded` when the plugin's circuit breaker is open or half-open, which is what the default implementations in `AsyncWriteJournal` and `SnapshotStore` report after repeated failures; and
* the `unHealthyStatus` you passed to `WithHealthCheck()`, `Degraded` by default, when the plugin reports itself unhealthy or the check can't get an answer from the plugin at all.

Plugins can override their health check to probe their database directly. Pass `HealthStatus.Unhealthy` as `unHealthyStatus` when an unhealthy journal should take the node out of rotation.

The persistence checks have no timeout of their own. They ask the plugin actor with `akka.actor.ask-timeout`, which is infinite by default, so a stuck plugin makes the health endpoint wait until the caller gives up.

## Writing Your Own Checks

The built-in checks know about Akka.NET infrastructure. They don't know whether your actors are keeping up. For that, register your own checks with `WithHealthCheck`.

The lowest-ceremony version is a delegate that receives the `ActorSystem`, the `ActorRegistry`, and a `CancellationToken`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ObservabilitySamples.cs?name=health-check-delegate)]

Every actor answers `Identify` automatically, which makes it a cheap way to confirm an actor is still alive and processing its mailbox. `Identify` sent to a stopped actor comes back with a `null` subject, which `IsNobody()` catches.

When the check needs services from DI, such as settings, a repository, or an `ILogger`, implement `IAkkaHealthCheck` instead:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ObservabilitySamples.cs?name=health-check-di)]

Register it with the generic `WithHealthCheck<T>`. A good place for that is the same `AkkaConfigurationBuilder` extension method that starts the actor it checks, so the actor and its check can't get out of sync:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ObservabilitySamples.cs?name=health-check-registration)]

Akka.Hosting resolves `OrderBacklogHealthCheck` from the container each time the check runs, or creates it with `ActivatorUtilities` if it isn't registered, so you don't have to add it to the `IServiceCollection` yourself.

A few rules for custom checks:

1. Always pass a `timeout`. The `CancellationToken` your check receives comes from `HealthCheckService`, and without a timeout it never fires on its own. `ActorRegistry.GetAsync<T>` waits until the actor is registered, and `Ask` waits for a reply, so an unregistered or wedged actor would otherwise hold the request open;
2. Let exceptions escape. `HealthCheckService` turns an exception or a timeout into the registration's `failureStatus`, so you only need to return results for the cases you can describe;
3. Use `Degraded` for "working, but someone should look at this" and `Unhealthy` for "this node shouldn't get traffic". ASP.NET Core returns HTTP 200 for both `Healthy` and `Degraded` by default; and
4. Give each check a unique name. Registrations are keyed by name, and registering a second check under an existing name silently replaces the first.

Values you put in the result's `data` dictionary appear in the health report, which is useful for dashboards and for writing a JSON response.

## Liveness or Readiness: Which Checks Go Where?

Kubernetes, and most other orchestrators, act differently on each probe:

* Liveness asks "is this process broken beyond repair?" A failing liveness probe gets the container killed and restarted.
* Readiness asks "should this node get traffic right now?" A failing readiness probe removes the pod from its Service's endpoints, but leaves it running.

That difference decides where each check belongs:

| Check | Liveness | Readiness | Why |
|---|---|---|---|
| `akka.actorsystem` | Yes | No | A terminated `ActorSystem` won't recover without a restart. |
| `akka.cluster.join` | No | Yes | A node that hasn't joined can't serve cluster traffic, but restarting it only delays the join. |
| Journal and snapshot store | No | Usually no | Every node shares the same database, so a database outage fails all of them at once and leaves the Service with zero endpoints. Alert on these instead. |
| Your own checks | Rarely | Usually | Use readiness for "this node can't do its job right now". |

Keep the liveness probe to the `ActorSystem` check. Restarting a node because it can't see the rest of the cluster turns a network partition into a crash loop, and it fights the Split Brain Resolver while it tries to settle the partition.

The tags make this easy to express as predicates:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ObservabilitySamples.cs?name=health-check-predicates)]

If you do want a persistence check to gate readiness, pass `tags` that include `ready` to its `WithHealthCheck` call. Keep in mind that an open circuit breaker reports `Degraded`, which ASP.NET Core maps to HTTP 200 unless you change `ResultStatusCodes` for that endpoint.

## Exposing the Checks Over HTTP

In an ASP.NET Core application, map one endpoint per probe with `MapHealthChecks` and pass each predicate as `HealthCheckOptions.Predicate`:

1. `/healthz/live` with `Predicate = HealthCheckPredicates.Liveness`, for the liveness probe;
2. `/healthz/ready` with `Predicate = HealthCheckPredicates.Readiness`, for the readiness probe; and
3. `/healthz` with no predicate, which runs every check (Akka.NET, Entity Framework Core, and anything else you've registered) for dashboards and humans.

By default each endpoint returns HTTP 200 for `Healthy` and `Degraded` and HTTP 503 for `Unhealthy`, with the overall status as a plain-text body. `HealthCheckOptions.ResultStatusCodes` changes the status code mapping, and `HealthCheckOptions.ResponseWriter` lets you write the full report, including each check's description and `data`, as JSON. See the ASP.NET Core [health checks documentation](https://learn.microsoft.com/en-us/aspnet/core/host-and-deploy/health-checks) for both.

Headless services built on the generic host don't have an HTTP server. You have two options:

1. Switch the host to `WebApplication` and map the endpoints above. This is the simplest option anywhere an orchestrator expects HTTP probes; or
2. Implement an `IHealthCheckPublisher`, which `HealthCheckService` calls on a timer with the latest report, and push the results wherever your platform reads them.

## Kubernetes Probes

Point the probes at the endpoints from the previous section:

```yaml
livenessProbe:
  httpGet:
    path: /healthz/live
    port: 8080
  initialDelaySeconds: 15
  periodSeconds: 20
  timeoutSeconds: 5
  failureThreshold: 3
readinessProbe:
  httpGet:
    path: /healthz/ready
    port: 8080
  initialDelaySeconds: 10
  periodSeconds: 10
  timeoutSeconds: 5
  failureThreshold: 3
```

The readiness probe runs every 10 seconds because it controls traffic. The liveness probe runs every 20 seconds and needs 3 consecutive failures, a full minute, before Kubernetes restarts the container. That's long enough to ride out a garbage collection pause or a slow node without a restart.

Two more settings matter for Akka.Cluster:

1. Set `publishNotReadyAddresses: true` on the Service your nodes use to find each other. Kubernetes only publishes ready pods by default, and with the cluster readiness check in place a pod isn't ready until it joins the cluster. Without this setting, no node can find a peer to join, so none of them ever become ready; and
2. Give pods enough `terminationGracePeriodSeconds` for [coordinated shutdown](../actors/coordinated-shutdown.md) to hand off shards and leave the cluster before Kubernetes sends `SIGKILL`. 35 seconds is a reasonable starting point for a sharded application.

For discovery and cluster formation in Kubernetes without static seed nodes, see [Akka.Management](../discovery/akka-management.md).

## Testing Your Health Checks

Your health check configuration is code, so put it under test coverage. With [Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md), the test host runs your real `AkkaConfigurationBuilder` extension methods, and you can resolve `HealthCheckService` and run the same predicates your endpoints use:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Hosting/ObservabilitySamples.cs?name=health-check-test)]

These tests catch the mistakes that otherwise only show up in a cluster: a check missing from an endpoint because of a tag, a DI-resolved check that can't be constructed, or an actor that was never registered. Leave the cluster readiness check out of unit tests, because it needs a real cluster to turn healthy.

## What Can Go Wrong

1. The endpoints throw at startup, or report no Akka.NET checks. `services.AddHealthChecks()` is missing.
2. Pods restart in a loop during a network partition or a rolling deployment. The cluster readiness check, or another check that depends on other nodes, is on the liveness endpoint. Move it to readiness.
3. A new deployment never becomes ready. The cluster readiness check is on the readiness probe, and the Service used for discovery doesn't set `publishNotReadyAddresses: true`.
4. A check disappears from an endpoint after you customize it. You passed `tags`, which replaced the defaults, and the endpoint's predicate filters on a tag that's no longer there.
5. The health endpoint hangs until the probe times out. A custom check has no `timeout` and is waiting on an actor that was never registered or never replies, or a persistence plugin is stuck.
6. A failing check never fails the probe. It reports `Degraded`, which ASP.NET Core maps to HTTP 200. Return `Unhealthy`, set `failureStatus: HealthStatus.Unhealthy`, or change `ResultStatusCodes`.

## Further Reading

1. For the guided version of configuring an application with Akka.Hosting, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/).
2. [Testing with Akka.Hosting.TestKit](../testing/akka-hosting-testkit.md) covers the test host used above.
3. [Split Brain Resolver](../clustering/split-brain-resolver.md) explains what happens to unreachable nodes, and why liveness probes shouldn't try to decide that.
4. [Coordinated Shutdown](../actors/coordinated-shutdown.md) covers what happens between `SIGTERM` and process exit.
5. [Automatic Cluster Formation with Akka.Management](../discovery/akka-management.md) covers cluster formation in Kubernetes.
6. [OpenTelemetry Trace Correlation](opentelemetry.md) covers the other half of production visibility: traces and logs.
7. ["You Don't Need to Use Akka.HealthChecks Anymore"](https://petabridge.com/blog/you-dont-need-akka-healthchecks-anymore/) explains why these checks replaced Akka.HealthCheck, with a JSON response writer example.
8. ["Akka.NET + Kubernetes: Everything You Need to Know"](https://petabridge.com/blog/akkadotnet-guide-to-kubernetes/) covers probes, RBAC, discovery, and graceful shutdown in one deployment.

---
uid: coordinated-shutdown
title: Coordinated Shutdown
---
# Coordinated Shutdown

Stopping an Akka.NET node safely takes several steps in a fixed order. Stop taking new requests, finish the ones in flight, hand off this node's shards and singletons, leave the cluster, and only then terminate the `ActorSystem`. If you terminate the `ActorSystem` first, in-flight work is lost and the rest of the cluster has to notice the node is unreachable and down it, roughly 25 seconds with default settings, before its shards move anywhere else.

`CoordinatedShutdown` is the `ActorSystem` extension that runs those steps. It executes shutdown tasks in an ordered set of phases, and it runs the same way no matter what started the shutdown: a `SIGTERM`, a cluster leave, a split brain resolver decision, or your own code.

If you use Akka.Hosting, you don't start `CoordinatedShutdown` yourself: the host runs it when it stops, and stops itself when the `ActorSystem` terminates. [Akka.Hosting Lifecycle and Shutdown](xref:hosting-lifecycle) covers that integration and how long shutdown takes. This page covers the phases, registering your own tasks, shutdown reasons, and the exit codes your process supervisor sees.

## What Starts Coordinated Shutdown?

Each trigger passes a `CoordinatedShutdown.Reason` to `CoordinatedShutdown.Run`. There are 5 ways a shutdown starts:

1. The process is told to stop. Akka.Hosting runs `CoordinatedShutdown` with `ClrExitReason` when the host stops on Ctrl+C, `SIGTERM` or `StopApplication()`. Without Akka.Hosting, the process exit hook (`run-by-clr-shutdown-hook = on`) does the same;
2. Your code calls `ActorSystem.Terminate()`, which runs it with `ActorSystemTerminateReason` (`run-by-actor-system-terminate = on`);
3. Akka.Cluster changes this node's membership. Leaving the cluster runs it with `ClusterLeavingReason`, being downed runs it with `ClusterDowningReason` (`akka.cluster.run-coordinated-shutdown-when-down = on`), and failing to join any seed node within `akka.cluster.shutdown-after-unsuccessful-join-seed-nodes` (off by default) runs it with `ClusterJoinUnsuccessfulReason`;
4. Akka.Remote fails an outbound TLS handshake because of this node's own certificate or TLS settings. No connection from this node can succeed, so it shuts down; and
5. Your code calls `CoordinatedShutdown.Get(system).Run(reason)`.

Only the first call to `Run` does anything. Later calls return the same `Task<Done>`, and `CoordinatedShutdown.ShutdownReason` keeps the first reason. If a `SIGTERM` starts the shutdown and the node then leaves the cluster as part of it, the reason stays `ClrExitReason`.

Every run logs its reason and that reason's exit code at `INFO` level (available since v1.5.59):

```text
CoordinatedShutdown invoked due to [Reason:Akka.Actor.CoordinatedShutdown+ClusterDowningReason]. Exiting with [ExitCode:3].
```

Search your logs for `CoordinatedShutdown invoked due to` when a node disappears and you need to know why. The exit code in that line is the reason's `ExitCode` property. Whether the process actually exits with it depends on how your process ends, as [Exit Codes](#exit-codes) explains.

## Phases

`CoordinatedShutdown` runs its phases in dependency order. The defaults are defined under `akka.coordinated-shutdown`:

[!code-hocon[akka.conf](../../../src/core/Akka/Configuration/akka.conf#L1061-L1167)]

Most of the built-in phases belong to Akka.NET modules: Cluster Sharding hands off regions in `cluster-sharding-shutdown-region`, Akka.Cluster leaves in `cluster-leave` and `cluster-exiting`, and the `ActorSystem` terminates in `actor-system-terminate`. The phases meant for your own tasks are `before-service-unbind`, `service-unbind`, `service-requests-done`, `service-stop`, `before-cluster-shutdown` and `before-actor-system-terminate`. Put tasks that need cluster membership, such as draining work to other nodes, in `before-cluster-shutdown` or earlier.

Each phase supports 3 settings:

1. `depends-on` - the phases that must finish before this one starts;
2. `timeout` - how long this phase's tasks get before the phase gives up on them. Defaults to `default-phase-timeout` (5 seconds); and
3. `recover` - what happens when a task fails or the phase times out. With `on`, the default, `CoordinatedShutdown` logs a warning and moves on to the next phase. With `off`, the shutdown stops there and no later phase runs.

Leave `recover` on unless skipping the remaining phases is safer than running them. A phase with `recover = off` that fails before `actor-system-terminate` leaves the `ActorSystem` running.

### Adding Your Own Phase

`depends-on` turns the phases into a directed acyclic graph, which `CoordinatedShutdown` sorts topologically. To add a phase, define it under `akka.coordinated-shutdown.phases` and make an existing phase depend on it:

```hocon
akka.coordinated-shutdown.phases {
  drain-work-queues {
    depends-on = [service-stop]
    timeout = 15s
  }
  # before-cluster-shutdown now waits for the new phase as well
  before-cluster-shutdown.depends-on = [service-stop, drain-work-queues]
}
```

Most applications don't need a custom phase. A task in one of the built-in application phases runs at the same point in the sequence.

## Registering Tasks

A task is a function that returns `Task<Done>`, added to a phase by name. With Akka.Hosting, register tasks from `AddStartup`, which runs after every `WithActors` delegate, so the actors your task talks to already exist:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/CoordinatedShutdownExitCodeSamples.cs?name=shutdown-add-task)]

`AddTask(phase, taskName, task)` stores the function and calls it when the phase starts. Two things to note:

1. Tasks in the same phase run in parallel, in no particular order. The phase ends when all of them complete or its timeout expires, whichever comes first; and
2. A task that outlives its phase isn't cancelled, but the next phase starts without it. Give any `Ask` inside a task a timeout shorter than the phase timeout, as the sample does, so a stuck actor shows up as a failed task in the logs instead of a silent wait.

Register tasks at startup. A task added after the shutdown has started might not run.

## Running Coordinated Shutdown Yourself

`CoordinatedShutdown.Run(reason)` returns a `Task<Done>` that completes once every phase has run, or once a phase with `recover = off` fails. It's safe to call more than once.

Pass a reason that says why. The built-in reasons cover the cases Akka.NET starts on its own. For an application decision, subclass `CoordinatedShutdown.Reason` and give it an exit code:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/CoordinatedShutdownExitCodeSamples.cs?name=shutdown-custom-reason)]

Then run it where the decision is made. Here, an actor shuts the node down when it can't load the data the node needs to serve requests:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/CoordinatedShutdownExitCodeSamples.cs?name=shutdown-run-custom-reason)]

The actor calls `Run` and returns without awaiting it, because shutdown stops this actor along with everything else. Tasks can read the reason from `CoordinatedShutdown.Get(system).ShutdownReason` if they need to behave differently, such as skipping a final flush when the database is the thing that's down.

Choose exit codes from 5 to 63 for your own reasons. Akka.NET uses 0, 1, 3, 4 and 79, shells use 2 for incorrect usage, 64 through 78 have conventional meanings in `sysexits.h`, and shells reserve 126 and above (128 plus the signal number when a signal kills the process).

## Exit Codes

Each reason carries an exit code in its `ExitCode` property (available since v1.5.43):

| Reason | Raised when | `ExitCode` |
|---|---|---|
| `ClrExitReason` | The host stopped, or the process received `SIGTERM` | 0 |
| `ActorSystemTerminateReason` | Your code called `ActorSystem.Terminate()` | 0 |
| `ClusterLeavingReason` | This node left the cluster | 0 |
| `UnknownReason` | Not raised by Akka.NET; kept for compatibility | 1 |
| `ClusterDowningReason` | This node was downed, by the split brain resolver or by hand | 3 |
| `ClusterJoinUnsuccessfulReason` | This node gave up joining after `shutdown-after-unsuccessful-join-seed-nodes` | 4 |
| TLS handshake failure (internal type) | An outbound TLS handshake failed because of this node's certificate or TLS settings | 79 |
| Your own subclass | Whenever your code runs it | Whatever `ExitCode` returns |

An exit code is a property of the reason. The code your process supervisor sees depends on which of the two setups below you use.

### With Akka.Hosting

The process exits when the host finishes stopping. If `Main` returns `void` or `Task`, the exit code is `Environment.ExitCode`. Since v1.5.77, Akka.Hosting sets `Environment.ExitCode` to the reason's exit code when the `ActorSystem` terminates, so the process exits with the codes in the table: 3 for a downed node, 4 for a failed join, 79 for a TLS failure, and whatever your own reason returns. A reason whose exit code is 0, such as a `SIGTERM` or a node that left the cluster, leaves `Environment.ExitCode` alone, so an exit code your application set itself stays in place.

Before v1.5.77, Akka.Hosting set `Environment.ExitCode` to -1 (255 on Linux) for `ClusterDowningReason` and `ClusterLeavingReason` only, and left it at 0 for every other reason, including join failures, TLS failures and your own reasons.

If `Main` returns an `int`, that value replaces `Environment.ExitCode`. Return the reason's exit code, which also gives you the codes in the table on versions before v1.5.77:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Actors/CoordinatedShutdownExitCodeSamples.cs?name=shutdown-exit-code)]

`WaitForShutdownAsync` returns after the host has stopped, which includes the whole `CoordinatedShutdown` run, whether a signal or the `ActorSystem` started it. A `SIGTERM` still exits with 0. A downed node exits with 3, a node that gave up joining exits with 4, and the inventory service above exits with 10 when its database is unreachable. A node that left the cluster exits with 0. Without this sample, Akka.Hosting before v1.5.77 exited with 255 there, which matters for systemd's `Restart=on-failure`, covered [below](#linux-services).

Leave `akka.coordinated-shutdown.exit-clr` off with Akka.Hosting. The host already ends the process, and an `Environment.Exit` call from inside `CoordinatedShutdown` cuts the host's own shutdown short.

### Without Akka.Hosting

If you create the `ActorSystem` yourself, nothing ends the process when the `ActorSystem` terminates. A downed node keeps running with no `ActorSystem`, and an orchestrator that only restarts exited processes never replaces it. Make `Main` wait on `system.WhenTerminated`, then return `CoordinatedShutdown.Get(system).ShutdownReason?.ExitCode ?? 0`.

`akka.coordinated-shutdown.exit-clr = on` (off by default) is the alternative: it calls `Environment.Exit` with the reason's exit code in the `actor-system-terminate` phase, so the process ends even if `Main` is blocked elsewhere.

> [!NOTE]
> Before v1.5.77, `exit-clr = on` combined with the default `terminate-actor-system = on` called `Environment.Exit(0)` once the `ActorSystem` terminated, whatever the reason. The reason's exit code was only used when termination overran the `actor-system-terminate` phase timeout (10 seconds) or when `terminate-actor-system = off`. On those versions, return the exit code from `Main` yourself as described above.

## Restart Policies

Exit codes decide two things in production: whether the process supervisor restarts the process, and what you see when you look into why it stopped.

### Kubernetes

Pods managed by a Deployment or StatefulSet must use `restartPolicy: Always`, so the kubelet restarts the container whatever its exit code, 0 included. The exit code doesn't change whether a cluster node comes back. It tells you why it went down: `kubectl describe pod` shows it under `Last State: Terminated`, next to the restart count, and most monitoring stacks can alert on it.

What to look for:

1. 3 - the split brain resolver or an operator downed this node. Check the other nodes' logs for the partition that caused it;
2. 4 - the node couldn't reach any seed node in time. Check service discovery and network policies;
3. 79 - TLS is misconfigured on this node. Restarting won't fix it until the certificate or its settings change;
4. 137 - the container was killed with `SIGKILL`. Either it ran out of memory (`OOMKilled`), or shutdown took longer than `terminationGracePeriodSeconds`. The second case means the node never finished leaving the cluster, so raise the grace period as described in [How Long Shutdown Takes](xref:hosting-lifecycle#how-long-shutdown-takes); and
5. 255 or 0 from Akka.Hosting before v1.5.77. 255 means the node was downed or left the cluster, and 0 covers everything else, failed joins and TLS errors included. Upgrade, or return the reason's code from `Main`, to tell them apart.

Kubernetes Jobs are different: they retry only pods that exit with a non-zero code, up to `backoffLimit`. With `restartPolicy: Never`, a `podFailurePolicy` can also match specific exit codes, for example to fail the Job immediately on 79 instead of retrying a TLS error until `backoffLimit` runs out.

### Linux Services

On Linux, systemd only restarts a service when its `Restart=` setting says to. `Restart=on-failure` restarts on a non-zero exit code, a fatal signal or a timeout, and never after exit code 0. Here's a unit that works with the exit codes in the table above:

```ini
[Service]
ExecStart=/usr/bin/dotnet /opt/inventory/Inventory.dll
Restart=on-failure
RestartSec=5s
# a TLS configuration error won't fix itself on restart
RestartPreventExitStatus=79
# longer than HostOptions.ShutdownTimeout, so CoordinatedShutdown can finish leaving the cluster
TimeoutStopSec=90s
```

With these exit codes a downed node (3) or a failed join (4) restarts, while `systemctl stop` (a `SIGTERM`, so 0) and a node that left the cluster (0) stay down. If every node should come back no matter why it left, for example after an operator removes it from the cluster to bounce it, use `Restart=always` instead.

`TimeoutStopSec` works like Kubernetes' grace period: when it expires, systemd sends `SIGKILL` and the node never finishes leaving.

## Configuration Reference

These settings live under `akka.coordinated-shutdown`:

| Setting | Default | What it does |
|---|---|---|
| `default-phase-timeout` | `5 s` | Timeout for any phase that doesn't set its own |
| `terminate-actor-system` | `on` | Terminates the `ActorSystem` in the `actor-system-terminate` phase |
| `exit-clr` | `off` | Calls `Environment.Exit` in the `actor-system-terminate` phase. Leave off with Akka.Hosting |
| `run-by-clr-shutdown-hook` | `on` | Runs `CoordinatedShutdown` with `ClrExitReason` when the process is exiting |
| `run-by-actor-system-terminate` | `on` | Runs `CoordinatedShutdown` with `ActorSystemTerminateReason` when `ActorSystem.Terminate()` is called |

`run-by-actor-system-terminate = on` with `terminate-actor-system = off` is not a valid combination: the `ActorSystem` throws a `ConfigurationException` at startup.

Akka.Cluster adds `akka.cluster.run-coordinated-shutdown-when-down` (on by default). Turn it off only if something else stops a downed node's process. Otherwise the node keeps running outside the cluster and can't rejoin until it restarts.

## Further Reading

1. [Akka.Hosting Lifecycle and Shutdown](xref:hosting-lifecycle) - how Akka.Hosting starts and stops the `ActorSystem`, and how long shutdown takes;
2. [Health Checks](xref:hosting-health-checks) - liveness and readiness probes that track the `ActorSystem` and cluster membership;
3. [Split Brain Resolver](xref:split-brain-resolver) - the component that downs nodes during a network partition;
4. [Akka.NET + Kubernetes: Everything You Need to Know](https://petabridge.com/blog/akkadotnet-guide-to-kubernetes/) - StatefulSets, grace periods and graceful shutdown in production; and
5. [Self-Healing Akka.NET Clusters](https://petabridge.com/blog/akkadotnet-cluster-split-brain-resolver/) - how downing decisions are made and how long they take.

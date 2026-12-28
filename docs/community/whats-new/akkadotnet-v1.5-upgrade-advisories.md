---
uid: akkadotnet-v15-upgrade-advisories
title: Akka.NET v1.5 Upgrade Advisories
---

# Akka.NET v1.5 Upgrade Advisories

Most Akka.NET v1.5 releases are drop-in upgrades, because the project follows [extend-only design](https://aaronstannard.com/extend-only-design/): released APIs, wire formats and persisted data keep working, and new behavior arrives as opt-in additions. This page covers the ones that aren't: releases with a breaking API change, a changed default, or a problem bad enough that you should skip the release. Each section says what changed, who it affects and what to do. If you're jumping several versions, read every section between your current version and your target. Releases that only fixed bugs or added opt-in features aren't listed here; the [v1.5 release notes](https://github.com/akkadotnet/akka.net/blob/v1.5/RELEASE_NOTES.md) cover those.

Keep every Akka.NET package in an application on the same version, including the Akka.Hosting, TestKit and Akka.Reminders packages.

<!-- markdownlint-disable MD033 -->
<iframe width="560" height="315" src="https://www.youtube.com/embed/-UPestlIw4k" title="YouTube video player" frameborder="0" allow="accelerometer; autoplay; clipboard-write; encrypted-media; gyroscope; picture-in-picture; web-share" allowfullscreen></iframe>
<!-- markdownlint-enable MD033 -->

## Upgrading to Akka.NET v1.5.76

### Akka.Reminders: Upgrade Every Scheduler Node Before Using UntilAcknowledged

v1.5.76 lets a one-off reminder keep retrying until it's acknowledged, instead of giving up after the scheduler's `MaxDeliveryAttempts` (10 by default). You opt in per reminder by passing `ReminderRetryPolicy.UntilAcknowledged` to `ScheduleSingleReminderAsync`. The default, `UseConfiguredAttemptLimit`, keeps the bounded behavior, so existing calls don't change. The policy is stored in a new column of the reminders table.

If you don't use `UntilAcknowledged`, upgrading the packages is all you need to do. A database without the new column keeps working with bounded delivery.

If you do use it, roll it out in this order:

1. Deploy v1.5.76 or later to every node that can host the reminder scheduler, and to every node that schedules or lists reminders. An older scheduler ignores the policy and can mark opted-in reminders as failed after `MaxDeliveryAttempts`;
2. Add the column. With `AutoInitialize = true`, the storage provider adds it when it starts. With `AutoInitialize = false`, back up the database, stop every scheduler host, run the migration script for SQL Server, PostgreSQL or SQLite, then start the hosts again. A provider caches what it found in the schema, so a host that started before the script ran keeps logging a missing-column warning and rejecting `UntilAcknowledged` until it restarts; and
3. Once every scheduler host sees the column, pass `ReminderRetryPolicy.UntilAcknowledged` on the reminders that need it.

Don't roll back to an older scheduler while opted-in reminders are pending; resolve or cancel them first. [Upgrading a Table for Retry Policies](xref:reminders-storage#upgrading-a-table-for-retry-policies) covers the schema change, and the [retry-policy migration guide](https://github.com/akkadotnet/akka.net/tree/v1.5/src/contrib/reminders/docs/migrations/retry-policy) has the scripts for each database and the full rollout procedure.

### The Split Brain Resolver Downs a Node That a Member Has Quarantined

When the rest of the cluster removes a node that was frozen at the time, by a long garbage collection pause or a paused VM, the remaining members quarantine it. Before v1.5.76 that node could wake up, see every other member as unreachable and keep running as a cluster of one. Now the split brain resolver downs a node as soon as a current cluster member quarantines it, without waiting for `stable-after`. With default settings a downed node runs `CoordinatedShutdown`, and its `ActorSystem` terminates.

This is on by default for every application that uses the built-in split brain resolver, which has been the default downing provider since v1.5.2. A healthy cluster sees no difference. Make sure your process exits, or your orchestrator restarts it, when the `ActorSystem` terminates; you need that for any other `DOWN` decision anyway. To turn the new behavior off:

```hocon
akka.cluster.split-brain-resolver.down-self-when-quarantined-by-member = off
```

[Down Self When Quarantined by a Member](xref:split-brain-resolver#down-self-when-quarantined-by-a-member) explains which quarantines count.

## Upgrading to Akka.NET v1.5.75

v1.5.75 makes two TLS validators enforce checks they used to skip, and renames the Akka.Reminders packages. Read the TLS sections before you upgrade any node that uses a custom certificate validator.

### TLS Certificate Validators Now Enforce Their Checks

Two validators that were silently doing nothing now reject the certificates they were configured to reject, so a peer that connected on v1.5.74 can fail the TLS handshake on v1.5.75:

1. `CertificateValidation.ValidateHostname(expectedHostname)` used to log a warning without comparing `expectedHostname` to the certificate, so a node that used it to check inbound client certificates accepted every client certificate. It now rejects a certificate whose names don't match, by the rules of .NET's `X509Certificate2.MatchesHostname`: the name has to match a DNS or IP entry in the certificate's subject alternative names (a wildcard covers the leftmost label only), and the subject common name is consulted only when the certificate has no entry of that kind. `ValidateHostname()` without an argument is unchanged; and
2. `SslOptions.CustomValidator` in Akka.Remote.Hosting used to run only when you set `SslOptions.X509Certificate`. When the certificate came from a file path or thumbprint in `SslOptions.CertificateOptions`, the validator was ignored without a warning. It now runs in both cases. A `CustomValidator` with no certificate configured fails at startup with a `ConfigurationException`, and a file or thumbprint certificate now loads when `WithRemoting` runs, so a wrong path or password fails while the host is being built instead of when the `ActorSystem` starts.

A rejected certificate shows up in the logs as `Hostname validation failed for ...`, or as whatever your own validator logs. On the node that dialed the connection, a failed handshake also shuts the `ActorSystem` down, with `CoordinatedShutdown` exit code 79.

To upgrade safely:

1. Search your code for `ValidateHostname(` calls that pass a name, and for `CustomValidator`;
2. For each one, check that the certificates your peers present will pass. For a hostname check, the expected name has to be in the certificate's subject alternative names unless the certificate has none of that kind; and
3. Upgrade a staging environment that uses your real certificates first, and watch its logs for validation failures.

When a check fails, fix the certificate or the expected name. Don't pin v1.5.74 to keep the old behavior: it accepted exactly the certificates the check was meant to reject. <xref:network-security> covers every validator.

### Certificate Sources Check What a Certificate Is Allowed to Do

v1.5.75 also added restart-free certificate rotation through certificate sources: a certificate store look-up by common name, or a folder of certificate files. A source checks the certificate's enhanced key usage. With `require-mutual-authentication = true`, the default, the certificate must allow both client and server authentication. A source skips a certificate that doesn't, with a warning, and a node with no other usable certificate doesn't start.

Setups configured the way they were before v1.5.75, with an `X509Certificate`, a single certificate file or a thumbprint, aren't checked this way and behave as before. The check only matters when you move one of them to a source; see [Allowed for the Job](xref:tls-certificate-rotation#allowed-for-the-job) and [Changing an Existing Setup](xref:tls-certificate-rotation#changing-an-existing-setup).

### Aaron.Akka.Reminders Is Now Akka.Reminders

Akka.Reminders now ships from the Akka.NET repository, with the same version number as Akka.NET, and its packages lost the `Aaron.` prefix. Replace each `Aaron.Akka.Reminders` package reference with the matching `Akka.Reminders` package:

```shell
dotnet remove package Aaron.Akka.Reminders.SqlServer
dotnet remove package Aaron.Akka.Reminders
dotnet add package Akka.Reminders
dotnet add package Akka.Reminders.SqlServer
```

The namespaces didn't change, and there's no data to migrate: the new packages read data written by `Aaron.Akka.Reminders` 1.5.73. Reference the storage package for your database (`Akka.Reminders.SqlServer`, `Akka.Reminders.PostgreSql` or `Akka.Reminders.Sqlite`) rather than `Akka.Reminders.Sql`, a compatibility package that shipped with v1.5.75 and v1.5.76 and is no longer published. See [Choosing and Configuring Reminder Storage](xref:reminders-storage).

## Upgrading to Akka.NET v1.5.72

Go straight to v1.5.73 or later. v1.5.72 raised the minimum `Microsoft.Extensions.*` version to 10.0 for `Akka`, `Akka.DependencyInjection` and every Akka.Hosting package, and v1.5.73 put it back to 6.0 for the core packages and 9.0 for Akka.Hosting. Everything else in this section applies to v1.5.73 and later too.

### Akka.Hosting Ships With Akka.NET

Starting with v1.5.72, `Akka.Hosting`, `Akka.Remote.Hosting`, `Akka.Cluster.Hosting`, `Akka.Persistence.Hosting`, `Akka.Hosting.TestKit` and `Akka.Hosting.TestKit.Xunit2` are built and released from the Akka.NET repository, with the same version number as Akka.NET. Package IDs, namespaces and APIs didn't change.

Set your Akka.Hosting packages to the same version as your `Akka.*` packages, and upgrade them together from now on. Hosting-only patch versions such as 1.5.60.1 no longer exist; a Hosting fix ships in the next Akka.NET release. If you use Central Package Management, drive every Akka.NET `PackageVersion` from one MSBuild property. The documentation moved to <xref:akka-hosting>, and the old `akkadotnet/Akka.Hosting` repository keeps the history and release notes for versions up to 1.5.71.

### Cluster.Get() Returns Before the Cluster Has Started

Creating the `Cluster` extension used to block for up to 20 seconds while it started the cluster's internal actors. When threads were scarce, on a small dedicated dispatcher or a starved thread pool, that wait could time out with "Failed to startup Cluster" and shut down a healthy node. Since v1.5.72 startup doesn't block. `Cluster.Get(system)` returns right away, and `/system/cluster/core`, `/system/cluster/core/daemon` and `/system/cluster/heartbeatReceiver` are created afterward. Akka.Cluster no longer reads `akka.actor.creation-timeout`, although Akka.Cluster.Sharding still uses it for its own start-up.

Most code is unaffected, because every public cluster API is message-based. You're affected if you treated `Cluster.Get()` as proof that the cluster was running, or resolved one of those internal actor paths right after calling it. Wait for this node to reach `Up` instead:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Upgrades/UpgradeAdvisorySamples.cs?name=cluster-member-up)]

`RegisterOnMemberUp` runs its callback immediately if the node is already `Up`. `JoinAsync` and `JoinSeedNodesAsync` also complete once the node reaches `Up`, if your code starts the join itself. If you raised `akka.actor.creation-timeout` only to get past cluster start-up failures, and Akka.Cluster.Sharding doesn't need it, you can put it back to the default.

One related change: user commands now always go through `/system/cluster`, so calling `Leave()` or `LeaveAsync()` after the cluster extension has shut down produces a dead letter (`ClusterUserAction.Leave`). Adjust dead-letter alerts and `EventFilter.DeadLetter` assertions that don't expect it.

### Remember-Entities Writes Use the Updating-State Timeout

With `remember-entities = on`, a shard writes to the remember-entities store whenever an entity starts or stops. Those writes used to time out after `waiting-for-state-timeout` (2 seconds by default). Since v1.5.72 they use `updating-state-timeout` (5 seconds by default), which is what the reference configuration always said they used.

This affects you if you raised `waiting-for-state-timeout` to give a slow remember-entities store more time to write. That setting no longer touches writes, so set `updating-state-timeout` instead. Akka.Cluster.Hosting's sharding options don't expose it, so add it as HOCON:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Upgrades/UpgradeAdvisorySamples.cs?name=sharding-updating-state-timeout)]

Keep `waiting-for-state-timeout` raised only if reads are slow too: it still limits how long the coordinator and each shard wait for their initial state.

### Akka.TestKit.Xunit Specs That Declare InitializeAsync or DisposeAsync

`Akka.TestKit.Xunit.TestKit` now implements `InitializeAsync` and `DisposeAsync` itself, as `virtual` methods. A spec that declares its own versions, usually next to `IAsyncLifetime` in its base list, now hides the base methods. The compiler reports CS0114 on each one, which breaks the build if you treat warnings as errors. Even when the build passes, the spec either skips your teardown or never shuts its `ActorSystem` down.

To fix each spec:

1. Remove `IAsyncLifetime` from the class declaration;
2. Mark both methods `override`. Don't silence the warning with `new`;
3. Call `await base.InitializeAsync()` first thing in `InitializeAsync`; and
4. Call `await base.DisposeAsync()` last in `DisposeAsync`, inside a `finally`.

`Dispose(bool)` also stopped terminating the `ActorSystem` by itself. The public `Dispose()` and `DisposeAsync()` do it after the dispose chain has run, so don't write `Dispose(bool)` or `AfterAll` overrides that expect `Sys` to be terminated already. [Fixing CS0114 After Upgrading to v1.5.72](xref:testing-actor-systems#fixing-cs0114-after-upgrading-to-v1572) has the full explanation and a sample.

## Upgrading to Akka.NET v1.5.67

### Skip v1.5.66

v1.5.66 moved the calls to a persistence plugin's `WriteMessagesAsync` and `SaveAsync` off the journal's and snapshot store's actor thread. Plugins rely on the synchronous part of those methods running on that thread, and the change broke plugins that read `Self` there, track in-flight writes in a collection that isn't thread-safe, or touch actor state when a write completes. Akka.Persistence.Sql, Akka.Persistence.EventStore and Akka.Persistence.Redis were all affected. The usual symptoms are `NotSupportedException` and `InvalidOperationException` thrown from journal or snapshot writes.

v1.5.67 reverted the change and restored the contract plugins depend on. Don't deploy v1.5.66. If you're running it with any persistence plugin other than the in-memory ones, upgrade to v1.5.67 or later.

## Upgrading to Akka.NET v1.5.64

### FluentAssertions No Longer Comes With the TestKit

Before v1.5.64 the `Akka.TestKit.*` packages pulled FluentAssertions into your test projects transitively; the Akka.Persistence TCK packages dropped it one release earlier, in v1.5.63. After the upgrade, tests that call `.Should()` without their own reference to FluentAssertions stop compiling.

Either convert those assertions to plain xUnit `Assert` calls, or add a direct package reference to FluentAssertions. If you add the reference, pin the version you were already getting transitively (`dotnet list package --include-transitive` shows it), and check the license before moving past it: FluentAssertions 8.0 and later need a paid license for commercial use. See [What Happened to FluentAssertions?](xref:testing-actor-systems#what-happened-to-fluentassertions).

### TestKit Package Names Follow the xUnit Version

A TestKit package whose name ends in `.Xunit2` is built on xUnit 2, and the same package without the suffix is built on xUnit 3. v1.5.64 finished that split by moving `Akka.Cluster.TestKit` and `Akka.MultiNode.TestAdapter` from xUnit 2 to xUnit 3 under their existing names.

If a test project that uses either package is still on xUnit 2, switch it to `Akka.Cluster.TestKit.Xunit2` or `Akka.MultiNode.TestAdapter.Xunit2`, or move the project to xUnit 3. An xUnit 3 test project references `xunit.v3`, builds as an executable and targets .NET 8 or later, or .NET Framework 4.7.2 or later. [Choosing Between xUnit 3 and xUnit 2](xref:testing-actor-systems#choosing-between-xunit-3-and-xunit-2) has the full package list.

## Upgrading to Akka.NET v1.5.57

### Semantic Logging Is the Default Log Formatter

`akka.logger-formatter` now defaults to `Akka.Event.SemanticLogMessageFormatter` instead of `DefaultLogMessageFormatter`. Positional templates such as `"Processed {0} items"` render exactly as before. Named templates such as `"Processed {Count} items"` now render their values; the old formatter handed them to `string.Format`, which couldn't parse them.

Most applications need no changes. A few things differ at the edges:

1. A `null` value renders as `null` in a named template, and as an empty string in a positional one;
2. A named template with fewer values than placeholders leaves the unfilled placeholder in the text, instead of producing `[INVALID LOG FORMAT]`; and
3. A formatter you configured yourself still wins. If you set the Serilog formatter, or called `WithDefaultLogMessageFormatter<T>()` in Akka.Hosting, only to get named templates working, you can remove it.

Check `EventFilter` assertions that match the exact rendered text of a named template. If you need the old formatter back, add this HOCON, through `AddHocon` if you use Akka.Hosting:

```hocon
akka.logger-formatter = "Akka.Event.DefaultLogMessageFormatter, Akka"
```

[What Changed for Existing Log Statements?](xref:semantic-logging#what-changed-for-existing-log-statements) covers the differences in detail.

## Upgrading to Akka.NET v1.5.52

### Akka.Remote Requires Mutual TLS by Default

v1.5.52 fixed CVE-2025-61778: TLS-enabled Akka.Remote was supposed to authenticate both ends of a connection, but the server never checked the client. The new setting `akka.remote.dot-netty.tcp.ssl.require-mutual-authentication` defaults to `true`, so every node now has to present a certificate with a private key it can access, and refuses connections from peers that don't. A node also checks at startup that it can read its own certificate's private key, and fails to start if it can't.

This affects every application with `enable-ssl = on`. Before you upgrade, make sure the account each node runs under can read its certificate's private key, and that the certificate allows client authentication as well as server authentication. Go to v1.5.56 or later rather than v1.5.52: v1.5.53, v1.5.55 and v1.5.56 fixed TLS hostname validation, programmatic certificate validation and a shutdown caused by non-TLS traffic on a TLS port.

If you can't issue client certificates yet, set `require-mutual-authentication = false` (`SslOptions.RequireMutualAuthentication = false` in Akka.Hosting). That goes back to server-only authentication, which is what every release before v1.5.52 did. <xref:network-security> explains both modes.

## Upgrading to Akka.NET v1.5.42

v1.5.42 breaks public APIs in Akka.IO.Tcp and in the Akka.Persistence plugin API. Applications that only use Akka.Remote, Akka.Cluster and persistent actors don't need code changes, but they do need persistence plugins built for v1.5.42 or later.

### Akka.IO.Tcp API Changes

Akka.IO's TCP connection actor was redesigned. Akka.Remote and Akka.Cluster use the DotNetty transport, not Akka.IO, so this only affects code that talks to the TCP manager directly, sends `Tcp.Bind` or `Tcp.Connect`, or reads `TcpSettings`. Akka.Streams' `Tcp` runs on Akka.IO and picks up the new settings below, but its API didn't change.

These public APIs changed:

1. `Tcp.Instance` was removed. Get the TCP manager with `system.Tcp()` or `Tcp.Manager(system)`;
2. `TcpExt.BufferPool` was removed, with no replacement;
3. `TcpMessage` is now a static class, and the TCP message classes such as `Connect`, `Write` and `Close` are sealed; and
4. `TcpSettings` is now a record with `init` properties, and `ReceivedMessageSizeLimit` is obsolete in favor of `MaxFrameSizeBytes`. `Tcp.Bind` and `Tcp.Connect` gained an optional `TcpSettings` property for per-listener and per-connection overrides.

Here's the replacement for `Tcp.Instance`:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Upgrades/UpgradeAdvisorySamples.cs?name=tcp-manager-lookup)]

The `akka.io.tcp` configuration changed too. `max-received-message-size`, `selector-dispatcher`, `worker-dispatcher`, `file-io-dispatcher`, `file-io-transferTo-limit` and `windows-connection-abort-workaround-enabled` were removed, and setting them has no effect. These three settings are new:

```hocon
akka.io.tcp {
  maximum-frame-size = 4k    # the most bytes read from or written to the socket in one go
  send-buffer-size = 8k      # at least maximum-frame-size; 2x is recommended
  receive-buffer-size = 8k   # at least maximum-frame-size; 2x is recommended
}
```

If either buffer is smaller than `maximum-frame-size`, creating the `TcpSettings` throws an `ArgumentException`.

### Persistence Plugin API Changes

Akka.Persistence wraps every journal and snapshot store call in a circuit breaker. Since v1.5.42 the breaker hands the call a `CancellationToken` and cancels it when the call fails or runs past the breaker's `call-timeout`. To carry that token, these abstract methods gained a trailing `CancellationToken cancellationToken` parameter:

1. `AsyncWriteJournal.WriteMessagesAsync`, `DeleteMessagesToAsync` and `ReadHighestSequenceNrAsync`; and
2. `SnapshotStore.LoadAsync`, `SaveAsync` and both `DeleteAsync` overloads.

If you use a third-party plugin, upgrade it to a version built against Akka.Persistence v1.5.42 or later in the same deployment. An older plugin fails at runtime with a `TypeLoadException`, because its journal or snapshot store no longer implements the abstract methods.

If you maintain a plugin, add the parameter and pass the token to your database driver. Then a call that timed out stops, instead of running on after Akka.Persistence has already reported it as failed:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Upgrades/UpgradeAdvisorySamples.cs?name=journal-cancellation-token)]

`ReplayMessagesAsync` didn't change. If you call `CircuitBreaker.WithCircuitBreaker` yourself, the overloads whose delegate takes no `CancellationToken` are now obsolete, which breaks builds that treat warnings as errors. Switch to the overloads that pass one; see <xref:circuit-breaker>. <xref:custom-persistent-provider> walks through a complete plugin.

## Upgrading to Akka.NET v1.5.40

### Akka.Persistence.Sql.Common and Akka.Persistence.Query.Sql Are Deprecated

`Akka.Persistence.Sql.Common`, `Akka.Persistence.Query.Sql` and every plugin built on them, such as Akka.Persistence.SqlServer, Akka.Persistence.PostgreSql and Akka.Persistence.Sqlite, are deprecated. Move to [Akka.Persistence.Sql](https://github.com/akkadotnet/Akka.Persistence.Sql), or to `Akka.Persistence.Sql.Hosting` if you use Akka.Hosting. These resources walk through the migration:

* **Migration guide:** the steps, in the [Akka.Persistence.Sql Migration Guide](https://github.com/akkadotnet/Akka.Persistence.Sql/blob/dev/docs/articles/migration.md);
* **Migration walkthrough:** a step-by-step example, in the [Migration Walkthrough](https://github.com/akkadotnet/Akka.Persistence.Sql/blob/dev/docs/articles/migration-walkthrough.md); and
* **Migration video:** the [Akka.Persistence.Sql migration guide video](https://www.youtube.com/watch?v=gSmqUrVHPq8) on YouTube.

## Upgrading to Akka.NET v1.5.32

### ClusterSingleton.Init Is Deprecated

`ClusterSingleton.Init()` and `ClusterSingletonSettings` are deprecated and will be removed in v1.6. Akka.Hosting's `WithSingleton` doesn't use them, so Hosting users have nothing to change. If you call `ClusterSingleton.Get(system).Init(SingletonActor.Create(...))`, start the singleton manager and proxy yourself:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Upgrades/UpgradeAdvisorySamples.cs?name=singleton-manager-proxy)]

Keep the manager's actor name in the `singletonManager{singletonName}` format. That's the name `Init` used, and during a rolling upgrade, nodes running the old code and nodes running the new code only find the same singleton if the names match.

## Upgrading to Akka.NET v1.5.31

### Stash No Longer Drops Duplicate Messages

Before v1.5.31, `Stash.Prepend()` dropped a message when an identical one was already in the stash. That was a bug, and v1.5.31 fixed it. Two messages count as identical when they come from the same sender and their payloads are equal by `Equals()`: the same object reference, equal enums, primitives and other value types, or equal instances of a class that implements `IEquatable<T>`.

This affects persistent actors, which prepend the commands they receive during recovery, and code that calls `Stash.Prepend()` directly. If your code sends the same message to a recovering persistent actor more than once and relied on only one copy being processed, de-duplicate those messages yourself.

## Upgrading to Akka.NET v1.5.15

v1.5.15 introduced three major changes:

* [Akka.Analyzers, Roslyn analysis for Akka.NET](xref:akka-analyzers);
* [Faster message extraction in Akka.Cluster.Sharding, with automatic `StartEntity` and `ShardingEnvelope` handling](https://github.com/akkadotnet/akka.net/pull/6863); and
* [`ClusterClient` messages serialized with `ClusterClientMessageSerializer`](https://github.com/akkadotnet/akka.net/pull/7032).

### Akka.Analyzers

The core `Akka` NuGet package now references [Akka.Analyzers](https://github.com/akkadotnet/akka.analyzers), a set of Roslyn analyzers and code fixes. See the [full list of Akka.Analyzers rules](xref:akka-analyzers).

### Akka.Cluster.Sharding Changes

[#6863](https://github.com/akkadotnet/akka.net/pull/6863) changed the Akka.Cluster.Sharding API to make message extraction faster and simpler. To get the benefit you may need to change your code:

* [`ExtractEntityId`](xref:Akka.Cluster.Sharding.ExtractEntityId) and [`ExtractShardId`](xref:Akka.Cluster.Sharding.ExtractShardId) are deprecated. They can't be extended and can't use the v1.5.15 performance improvements, so migrate to [`HashCodeMessageExtractor`](xref:Akka.Cluster.Sharding.HashCodeMessageExtractor); and
* You no longer need to handle [`ShardRegion.StartEntity`](xref:Akka.Cluster.Sharding.ShardRegion.StartEntity) or [`ShardingEnvelope`](xref:Akka.Cluster.Sharding.ShardingEnvelope) in your `IMessageExtractor` implementations, because Akka.NET handles both internally. Akka.Analyzers rule [`AK2001`](xref:AK2001) detects those handlers and removes them for you.

### ClusterClient Serialization Changes

[#7032](https://github.com/akkadotnet/akka.net/pull/7032) fixed a long-standing problem where [`ClusterClient`](xref:Akka.Cluster.Tools.Client.ClusterClient) `Send`, `SendToAll` and `Publish` messages weren't handled by the correct internal serializer. The fix can break wire compatibility during a rolling upgrade, so it's behind a setting:

```hocon
# on = legacy serialization (the default); off = ClusterClientMessageSerializer
akka.cluster.client.use-legacy-serialization = on
```

The setting defaults to `on`, so v1.5.15 behaves like earlier versions. If you've hit `ClusterClient` serialization problems such as [#6803](https://github.com/akkadotnet/akka.net/issues/6803), set it to `off`.

## Upgrading to Akka.NET v1.5.2

v1.5.2 has two behavior changes, both originally planned for v1.5.0:

* [Akka.Persistence no longer hard-codes Newtonsoft.Json as its `object` serializer](https://github.com/akkadotnet/akka.net/issues/6389); and
* [Akka.Cluster enables the `keep-majority` split brain resolver by default](https://github.com/akkadotnet/akka.net/pull/6628).

### Akka.Persistence Changes

Before v1.5.2, Akka.Persistence used Newtonsoft.Json for `object` payloads even if you [bound a different `object` serializer, such as Hyperion](xref:serialization#complex-object-serialization-using-hyperion).

Since v1.5.2 your `object` serializer binding is respected. Data already saved with Newtonsoft.Json is still recovered with Newtonsoft.Json; only objects written after the upgrade use your serializer. If you never changed your `object` serializer, and most applications don't, this doesn't affect you.

### Akka.Cluster Split Brain Resolver Changes

Since v1.5.2 the `keep-majority` [split brain resolver](xref:split-brain-resolver) is enabled by default. If you already configured a split brain resolver, nothing changes for you. If you didn't, read the [split brain resolver documentation](xref:split-brain-resolver) before you upgrade.

`akka.cluster.auto-down-unreachable-after` is deprecated. It downs any node that stays unreachable for the configured time, and during a network partition both sides do that to each other, which can turn one cluster into two. If it's set, you'll see this warning:

```shell
The `auto-down-unreachable-after` feature has been deprecated as of Akka.NET v1.5.2 and will be removed in a future version of Akka.NET.
The `keep-majority` split brain resolver will be used instead. See https://getakka.net/articles/cluster/split-brain-resolver.html for more details.
```

#### Disabling the Default Downing Provider

To turn the downing provider off completely, which is how v1.5.1 and earlier behaved:

```hocon
akka.cluster.downing-provider-class = ""
```

Without a downing provider, an unreachable node stays in the cluster until someone downs it manually.

## Upgrading From Akka.NET v1.4 to v1.5

If you need help with the upgrade, ask on the [Akka.NET Discord](https://discord.gg/GSCfPwhbWP) or in [Akka.NET GitHub Discussions](https://github.com/akkadotnet/akka.net/discussions). Read this section first.

### Akka.Cluster.Sharding State Storage

Akka.NET v1.5 rewrote Akka.Cluster.Sharding's state storage.

> [!NOTE]
> We discussed this change in the [September 2022 Akka.NET Community Standup](https://www.youtube.com/watch?v=rTBgxeHf91M&t=359s).

v1.5 splits Akka.Cluster.Sharding's `state-store-mode` into two parts:

* the coordinator store, set by `akka.cluster.sharding.state-store-mode`; and
* the shard store, set by `akka.cluster.sharding.remember-entities-store`.

> [!IMPORTANT]
> In v1.4 all remember-entities state lived in the journal of the `PersistentShardCoordinator`, or in the CRDT used by the `DDataCoordinator`, so the `ShardCoordinator` was a bottleneck whenever `remember-entities = on` had to recover. In v1.5 the `Shard` actors remember their own entities, so remembered entities recover in parallel across all shards.

These are the possible combinations:

state-store-mode | remember-entities-store | CoordinatorStore mode | ShardStore mode
------------------ | ------------------------- | ------------------------ | ------------------
persistence (default) | - (ignored) | persistence | persistence
ddata | ddata | ddata | ddata
ddata | eventsourced (new) | ddata | persistence

Nothing breaks from the user's point of view. Only some internal messages and objects moved, and the `PersistenceId` behavior and the default persistence configuration (`akka.cluster.sharding.state-store-mode`) didn't change.

Moving `remember-entities` recovery into separate actors speeds up coordinator recovery, and it fixes major performance problems with the `ddata` mode overall. For new applications, we recommend these settings:

```hocon
akka.cluster.sharding {
  state-store-mode = ddata
  remember-entities-store = eventsourced
}
```

For backward compatibility, the defaults didn't change:

```hocon
akka.cluster.sharding {
  state-store-mode = persistence
  # remember-entities-store is not set, so it also uses Akka.Persistence
}
```

> [!WARNING]
> `state-store-mode = persistence` is deprecated, although it's still the default. Move to `state-store-mode = ddata`, as described in [Migrating to Different Sharding State Storage Modes](xref:cluster-sharding#migrating-to-different-sharding-state-storage-modes).

#### Migrating to DData From Akka.Persistence With Remember Entities

This section is for applications that run `remember-entities = on` and want the low-latency event-sourced storage. Everyone else only needs to switch to `state-store-mode = ddata`.

Switching to `remember-entities-store = eventsourced` migrates the data in the `ShardCoordinator`'s journal into separate event journals, one per shard.

> [!IMPORTANT]
> This migration can't be undone, and changing `state-store-mode` always requires a full restart of your cluster. Follow the steps below carefully.

Update your Akka.Cluster.Sharding HOCON to look like this, adjusted for your own settings:

```hocon
akka.cluster.sharding {
    remember-entities = on
    remember-entities-store = eventsourced
    state-store-mode = ddata

    # fail if the upgrade doesn't succeed
    fail-on-invalid-entity-state-transition = on
}

akka.persistence.journal.{your-journal-implementation} {
    event-adapters {
        coordinator-migration = "Akka.Cluster.Sharding.OldCoordinatorStateMigrationEventAdapter, Akka.Cluster.Sharding"
    }

    event-adapter-bindings {
        "Akka.Cluster.Sharding.ShardCoordinator+IDomainEvent, Akka.Cluster.Sharding" = coordinator-migration
    }
}
```

#### Migrating to DData From Akka.Persistence Without Remember Entities

If you're moving from `state-store-mode = persistence` to `state-store-mode = ddata` and don't use `remember-entities = on`, this is all you need:

```hocon
akka.cluster.sharding {
    state-store-mode = ddata
}
```

#### Executing Migration

> [!IMPORTANT]
> This section only applies when you change `state-store-mode` from `persistence` to `ddata`. Everyone else can upgrade to v1.5 sharding without a special deployment.

To deploy the change:

1. Take your cluster offline; and
2. Roll out the new version of Akka.NET together with the HOCON changes above.

The migration takes less than 10 seconds, and Akka.Cluster.Sharding starts normally while it runs.

> [!NOTE]
> If you don't normally run Akka.Cluster.Sharding with `remember-entities = on`, don't turn it on for the migration.

With these settings in place, the following happens:

1. The old `PersistentShardCoordinator` state is split up, and the `remember-entities = on` data goes to each `PersistentShard` actor, which uses `remember-entities-store = eventsourced` from then on;
2. The `coordinator-migration` event adapter upgrades old `Akka.Cluster.Sharding.ShardCoordinator+IDomainEvent` events to the new storage format; and
3. The `ShardCoordinator` stops persisting data. DData replicates its state instead.

If you run into trouble upgrading, [file an issue with Akka.NET](https://github.com/akkadotnet/akka.net/issues/new/choose).

### Breaking Logging Changes

v1.5 reworked `ILoggingAdapter` to make it more extensible and to cut allocations, and the logging methods became extension methods in the `Akka.Event` namespace. After you install the v1.5 packages, add `using Akka.Event;` to every source file that calls an `ILoggingAdapter`. That brings back every v1.4 `ILoggingAdapter` signature. With C# 10 `global using` directives, it's one line for a whole project or solution. In `Directory.Build.props`:

```xml
<Project>
    <ItemGroup>
        <PackageReference Include="Akka" />
        <Using Include="Akka.Event" />
    </ItemGroup>
</Project>
```

The generic logging overloads go up to 6 arguments. To log more, pass an explicit `object[]`. v1.5 dropped the `params` overloads because they allocated an array on every call and boxed every value type, even when the log level was off:

[!code-csharp[Main](../../../src/core/Akka.Docs.Tests/Upgrades/UpgradeAdvisorySamples.cs?name=log-many-arguments)]

## Further Reading

1. For the guided version of the recommended setup, see Bootcamp: ["Akka.Hosting, Routers, and Dependency Injection"](https://petabridge.com/bootcamp/lessons/unit-1/akka-hosting/).
2. <xref:akka-hosting> - configuring Akka.NET through Akka.Hosting, which now ships with every Akka.NET release.
3. <xref:testing-actor-systems> - the xUnit 3 and xUnit 2 TestKit packages, async setup and teardown, and assertions without FluentAssertions.
4. <xref:semantic-logging> - named templates and structured log properties.
5. <xref:network-security> and <xref:tls-certificate-rotation> - TLS validation, mutual TLS and certificate rotation.
6. [Akka.Reminders](xref:reminders-overview) - setting up, storing and operating durable reminders.
7. <xref:split-brain-resolver> - how Akka.Cluster decides which nodes to down.
8. ["Why We Removed FluentAssertions from Akka.NET"](https://petabridge.com/blog/why-akkadotnet-remove-fluentassertions/) on the Petabridge blog.
9. ["The Worst Security Vulnerability in Akka.NET - And How to Fix It"](https://petabridge.com/blog/akka-net-tls-vulnerability/) on the Petabridge blog, about the mutual TLS fix in v1.5.52.
10. ["Retiring Akka.Persistence.SqlServer, Postgres, Sqlite"](https://petabridge.com/blog/retiring-akka-persistence-sql-common/) on the Petabridge blog.

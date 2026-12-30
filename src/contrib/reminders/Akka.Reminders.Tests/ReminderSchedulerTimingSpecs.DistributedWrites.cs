#nullable enable

using Akka.Actor;
using Akka.Configuration;
using Akka.Hosting;
using Akka.Reminders.Sql;
using Akka.Reminders.Sql.Configuration;
using Akka.Reminders.Sqlite.Hosting;
using Akka.Reminders.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace Akka.Reminders.Tests;

public partial class ReminderSchedulerTimingSpecs
{
    [Fact(DisplayName = "Distributed writes require a supported shared store and a positive refresh interval")]
    public void Should_RejectInvalidConfiguration_When_OptingIn()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new ReminderConfigurationBuilder().WithDistributedWrites(TimeSpan.Zero));
        Assert.Throws<ConfigurationException>(() => new AkkaConfigurationBuilder(new ServiceCollection(), "test")
            .WithReminders("host", s => s.WithDistributedWrites()));

        void Reject(Action<ReminderConfigurationBuilder> configure)
        {
            var builder = new AkkaConfigurationBuilder(new ServiceCollection(), "test")
                .WithReminders("host", s => configure(s.WithDistributedWrites()));
            var setup = Assert.Single(builder.Setups.OfType<ReminderSchedulersSetup>());
            Assert.True(setup.DistributedWritesEnabled);
            Assert.Equal(TimeSpan.FromSeconds(5), setup.RefreshInterval);
            Assert.Throws<ConfigurationException>(() => setup.CreateStores(Sys, forWriter: true));
        }

        Reject(s => s.WithInMemoryStorage());
        Reject(s => s.WithSqliteStorage(SqliteConnectionString()));
        Reject(s => s.WithStorage(sys => new SqlReminderStorage(SqlReminderStorageSettings.CreateSqlite(SqliteConnectionString()), sys)));
    }

    [Theory(DisplayName = "Idle and sleeping schedulers discover a committed write even if a hint is lost")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_DiscoverExternalWrites_When_NotificationIsLost(bool sleeping)
    {
        var entity = new ReminderEntity("external", "42");
        var region = CreateTestProbe();
        _resolver.RegisterShardRegion(entity.ShardRegionName, region);
        var writer = new InMemoryReminderStorage();
        var host = new FailableReminderStorage(writer);
        var now = VirtualTime.Now;
        var key = new ReminderKey("due");
        if (sleeping)
            await host.ScheduleReminderAsync(new ScheduledReminder(entity, new ReminderKey("later"), now.AddHours(1), "later"), Ct);
        var interval = TimeSpan.FromSeconds(5);
        var settings = DedicatedSettings() with { MaxSlippage = TimeSpan.Zero };
        var scheduler = Sys.ActorOf(Props.Create(() =>
            new ReminderScheduler(settings, _resolver, host, Sys.Scheduler, null, true, interval)));
        Assert.Null(await StatusAsync(scheduler, entity, key, now));

        // Two separate commits after initialization, with no message sent to the singleton.
        for (var i = 0; i < 2; i++)
        {
            var due = VirtualTime.Now;
            var result = await writer.ScheduleReminderAsync(new ScheduledReminder(entity, key, due, "due"), Ct);
            Assert.Equal(ReminderScheduleResponseCode.Success, result.ResponseCode);
            VirtualTime.Advance(interval - TimeSpan.FromSeconds(1));
            Assert.Equal(ReminderCompletionStatus.Pending, (await StatusAsync(scheduler, entity, key, due))?.CompletionStatus);
            VirtualTime.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(due, await NextDeliveryAsync(region));
            Assert.Equal(ReminderCompletionStatus.AwaitingAck, (await StatusAsync(scheduler, entity, key, due))?.CompletionStatus);
        }
    }

    [Theory(DisplayName = "Out-of-order hints keep the earliest fetch without reloading the overview")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_FetchAtEarliestDueTime_When_HintsArriveOutOfOrder(bool alreadyKnown)
    {
        var entity = new ReminderEntity("external", "42");
        var region = CreateTestProbe();
        _resolver.RegisterShardRegion(entity.ShardRegionName, region);
        var store = new FailableReminderStorage(new InMemoryReminderStorage());
        var now = VirtualTime.Now;
        var first = new ScheduledReminder(entity, new ReminderKey("first"), now.AddSeconds(2), "first");
        var later = new ScheduledReminder(entity, new ReminderKey("later"), now.AddSeconds(4), "later");
        if (alreadyKnown)
            await store.ScheduleReminderAsync(first, Ct);

        var settings = DedicatedSettings() with { MaxSlippage = TimeSpan.Zero };
        var scheduler = Sys.ActorOf(Props.Create(() =>
            new ReminderScheduler(settings, _resolver, store, Sys.Scheduler, null, true, TimeSpan.FromHours(1))));
        Assert.Null(await StatusAsync(scheduler, entity, later.Key, later.When));

        await store.ScheduleReminderAsync(later, Ct);
        scheduler.Tell(new ReminderStoreChanged(later.When));
        if (!alreadyKnown)
        {
            await store.ScheduleReminderAsync(first, Ct);
            scheduler.Tell(new ReminderStoreChanged(first.When));
        }
        scheduler.Tell(new ReminderStoreChanged(later.When));
        // Wait for the scheduler to process the hints before advancing its clock.
        await StatusAsync(scheduler, entity, first.Key, first.When);
        VirtualTime.Advance(TimeSpan.FromSeconds(1));
        await StatusAsync(scheduler, entity, first.Key, first.When);
        Assert.Equal(1, store.OverviewReads);
        Assert.Equal(0, store.Fetches);

        VirtualTime.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(first.When, await NextDeliveryAsync(region));
        await StatusAsync(scheduler, entity, first.Key, first.When);
        VirtualTime.Advance(later.When - VirtualTime.Now);
        Assert.Equal(later.When, await NextDeliveryAsync(region));
    }

    [Fact(DisplayName = "A stale hint after cancellation causes one empty fetch and no delivery")]
    public async Task Should_ReturnToIdle_When_HintedReminderIsCancelled()
    {
        var entity = new ReminderEntity("external", "42");
        var region = CreateTestProbe();
        _resolver.RegisterShardRegion(entity.ShardRegionName, region);
        var store = new FailableReminderStorage(new InMemoryReminderStorage());
        var settings = DedicatedSettings();
        var scheduler = Sys.ActorOf(Props.Create(() =>
            new ReminderScheduler(settings, _resolver, store, Sys.Scheduler, null, true, TimeSpan.FromHours(1))));
        var key = new ReminderKey("cancelled");
        var due = VirtualTime.Now.AddSeconds(1);
        Assert.Null(await StatusAsync(scheduler, entity, key, due));

        await store.ScheduleReminderAsync(new ScheduledReminder(entity, key, due, "cancelled"), Ct);
        scheduler.Tell(new ReminderStoreChanged(due));
        await StatusAsync(scheduler, entity, key, due);
        await store.CancelReminderAsync(entity, key, Ct);

        VirtualTime.Advance(TimeSpan.FromSeconds(1));
        await StatusAsync(scheduler, entity, key, due);
        Assert.Equal(1, store.Fetches);
        VirtualTime.Advance(TimeSpan.FromMinutes(1));
        await StatusAsync(scheduler, entity, key, due);
        Assert.Equal(1, store.Fetches);
        Assert.False(region.HasMessages);
    }

    [Theory(DisplayName = "A revision conflict refetches the replacement in either write mode")]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task Should_RefetchTheWholeChunk_When_RevisionConflicts(bool distributed, bool poll)
    {
        var entity = new ReminderEntity("external", "42");
        var region = CreateTestProbe();
        _resolver.RegisterShardRegion(entity.ShardRegionName, region);
        var sizes = new List<int>();
        var store = new FailableReminderStorage(new InMemoryReminderStorage()) { OnFetch = batch => sizes.Add(batch.Value) };
        var due = VirtualTime.Now.AddSeconds(1);
        var original = new ScheduledReminder(entity, new ReminderKey("changed"), due, "original") { Revision = 1 };
        var other = new ScheduledReminder(entity, new ReminderKey("unchanged"), due, "other") { Revision = 1 };
        await store.UpsertReminderOccurrencesAsync([original, other], Ct);
        store.RejectNextCommit = true;
        store.BeforeNextCommitAsync = ct => store.ScheduleReminderAsync(original with { Message = "replacement", Revision = 2 }, ct);

        var settings = DedicatedSettings() with { MaxSlippage = TimeSpan.Zero };
        TimeSpan? interval = poll ? TimeSpan.FromHours(1) : null;
        var scheduler = Sys.ActorOf(Props.Create(() =>
            new ReminderScheduler(settings, _resolver, store, Sys.Scheduler, null, distributed, interval)));
        await StatusAsync(scheduler, entity, original.Key, due);
        VirtualTime.Advance(TimeSpan.FromSeconds(1));
        await StatusAsync(scheduler, entity, original.Key, due);
        Assert.False(region.HasMessages);
        Assert.Single(sizes);

        VirtualTime.Advance(TimeSpan.FromSeconds(1));
        var first = await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct);
        var second = await region.ExpectMsgAsync<ReminderEnvelope<string>>(ReplyTimeout, cancellationToken: Ct);
        Assert.Equal(["other", "replacement"], new[] { first.Message, second.Message }.Order());
        await StatusAsync(scheduler, entity, original.Key, due);
        Assert.Equal([settings.MaxBatchSize, settings.MaxBatchSize], sizes);
    }

    [Theory(DisplayName = "Polling preserves the write circuit for ordinary rejections and distributed storage errors")]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Should_ProbeWithOneRow_When_StorageFailsWithPollingEnabled(bool distributedWritesEnabled)
    {
        var entity = new ReminderEntity("external", "42");
        var region = CreateTestProbe();
        _resolver.RegisterShardRegion(entity.ShardRegionName, region);
        var sizes = new List<int>();
        var store = new FailableReminderStorage(new InMemoryReminderStorage()) { OnFetch = batch => sizes.Add(batch.Value) };
        var due = VirtualTime.Now.AddSeconds(1);
        var key = new ReminderKey("work");
        await store.ScheduleReminderAsync(new ScheduledReminder(entity, key, due, "work")
        {
            Revision = distributedWritesEnabled ? 1 : null
        }, Ct);
        var settings = DedicatedSettings() with { MaxSlippage = TimeSpan.Zero };
        var scheduler = Sys.ActorOf(Props.Create(() =>
            new ReminderScheduler(settings, _resolver, store, Sys.Scheduler, null, distributedWritesEnabled, TimeSpan.FromHours(1))));
        await StatusAsync(scheduler, entity, key, due);

        if (distributedWritesEnabled)
            store.BeforeNextCommitAsync = _ => Task.FromException(new TimeoutException("Storage unavailable"));
        else
            store.RejectNextCommit = true;

        await EventFilter.Warning(contains: "Write circuit OPEN").ExpectOneAsync(async () =>
        {
            VirtualTime.Advance(TimeSpan.FromSeconds(1));
            await StatusAsync(scheduler, entity, key, due);
        });
        VirtualTime.Advance(TimeSpan.FromSeconds(1));
        Assert.Equal(due, await NextDeliveryAsync(region));
        await StatusAsync(scheduler, entity, key, due);
        Assert.Equal([settings.MaxBatchSize, 1, settings.MaxBatchSize], sizes);
    }

    [Fact(DisplayName = "The default scheduler does not poll storage when distributed writes are disabled")]
    public async Task Should_RemainIdle_When_DistributedWritesAreDisabled()
    {
        var store = new InMemoryReminderStorage();
        var (scheduler, entity, region) = Setup("no-poll", store);
        var key = new ReminderKey("external");
        var due = VirtualTime.Now;
        Assert.Null(await StatusAsync(scheduler, entity, key, due));
        await store.ScheduleReminderAsync(new ScheduledReminder(entity, key, due, "external"), Ct);
        scheduler.Tell(new ReminderStoreChanged(due));
        VirtualTime.Advance(TimeSpan.FromMinutes(1));
        Assert.Equal(ReminderCompletionStatus.Pending, (await StatusAsync(scheduler, entity, key, due))?.CompletionStatus);
        await region.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), Ct);
    }

    [Fact(DisplayName = "A slow write holds the local mailbox across scheduler scopes")]
    public async Task Should_SerializeLocalWrites_When_AnotherRegionIsBusy()
    {
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstStore = new FailableReminderStorage(new InMemoryReminderStorage())
        {
            BeforeScheduleAsync = ct =>
            {
                started.TrySetResult();
                return gate.Task.WaitAsync(ct);
            }
        };
        var first = CreateTestProbe();
        var second = CreateTestProbe();
        var fallback = new ReminderWriter.Target(firstStore, first.Ref);
        var routes = new Dictionary<string, ReminderWriter.Target>
        {
            ["invoices"] = new(new InMemoryReminderStorage(), second.Ref)
        };
        var settings = DedicatedSettings();
        var writer = Sys.ActorOf(Props.Create(() => new ReminderWriter(settings, fallback, routes)));
        var key = new ReminderKey("work");
        var a = ScheduleAsync(writer, new ReminderEntity("alerts", "1"), key, VirtualTime.Now, null);
        await started.Task.WaitAsync(ReplyTimeout, Ct);
        var b = ScheduleAsync(writer, new ReminderEntity("invoices", "2"), key, VirtualTime.Now, null);
        try
        {
            await second.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), Ct);
            Assert.False(a.IsCompleted);
            Assert.False(b.IsCompleted);
        }
        finally
        {
            gate.TrySetResult();
        }
        await Task.WhenAll(a, b);
        await first.ExpectMsgAsync<ReminderStoreChanged>(ReplyTimeout, cancellationToken: Ct);
        await second.ExpectMsgAsync<ReminderStoreChanged>(ReplyTimeout, cancellationToken: Ct);
    }

    [Fact(DisplayName = "Successful schedules send due-time hints and cancellations stay silent")]
    public async Task Should_NotifyOnlyAfterSuccess_When_WritingLocally()
    {
        var entity = new ReminderEntity("external", "42");
        var key = new ReminderKey("work");
        var due = VirtualTime.Now.AddMinutes(1);
        var settings = DedicatedSettings() with { DefaultMaxDeliveryWindow = TimeSpan.FromMinutes(2) };
        var proxy = CreateTestProbe();
        var inner = new InMemoryReminderStorage();
        var store = new FailableReminderStorage(inner) { FailScheduleWrites = true };
        var target = new ReminderWriter.Target(store, proxy.Ref);
        var routes = new Dictionary<string, ReminderWriter.Target>();
        var writer = Sys.ActorOf(Props.Create(() => new ReminderWriter(settings, target, routes)));
        var command = new ReminderProtocol.ScheduleReminder(entity, key, due, "one");
        await EventFilter.Exception<TimeoutException>().ExpectOneAsync(async () =>
        {
            var failed = await writer.Ask<ReminderProtocol.ReminderScheduled>(command, ReplyTimeout, Ct);
            Assert.Equal(ReminderScheduleResponseCode.Error, failed.ResponseCode);
        });
        store.FailScheduleWrites = false;
        var invalid = command with { RepeatInterval = TimeSpan.FromMinutes(1), RetryPolicy = ReminderRetryPolicy.UntilAcknowledged };
        var rejected = await writer.Ask<ReminderProtocol.ReminderScheduled>(invalid, ReplyTimeout, Ct);
        Assert.Equal(ReminderScheduleResponseCode.Error, rejected.ResponseCode);
        Assert.Empty(await inner.GetRemindersForEntityAsync(entity, ct: Ct));
        await proxy.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), Ct);

        await ScheduleAsync(writer, entity, key, due.ToOffset(TimeSpan.FromHours(3)), null);
        var hint = await proxy.ExpectMsgAsync<ReminderStoreChanged>(ReplyTimeout, cancellationToken: Ct);
        var stored = Assert.Single(await inner.GetRemindersForEntityAsync(entity, ct: Ct));
        Assert.Equal(stored.When, hint.DueTimeUtc);
        Assert.Equal(TimeSpan.Zero, hint.DueTimeUtc.Offset);
        Assert.Equal(due + settings.DefaultMaxDeliveryWindow, stored.DeliveryDeadlineUtc);
        var cancelled = await writer.Ask<ReminderProtocol.RemindersCancelled>(
            new ReminderProtocol.CancelReminder(entity, key), ReplyTimeout, Ct);
        Assert.Equal(ReminderCancelResponseCode.Success, cancelled.ResponseCode);

        await ScheduleAsync(writer, entity, key, due.AddMinutes(1), null);
        var nextHint = await proxy.ExpectMsgAsync<ReminderStoreChanged>(ReplyTimeout, cancellationToken: Ct);
        Assert.Equal(due.AddMinutes(1), nextHint.DueTimeUtc);
        var cancelledAll = await writer.Ask<ReminderProtocol.RemindersCancelled>(
            new ReminderProtocol.CancelAllReminders(entity), ReplyTimeout, Ct);
        Assert.Equal(ReminderCancelResponseCode.Success, cancelledAll.ResponseCode);
        await proxy.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100), Ct);
    }
}

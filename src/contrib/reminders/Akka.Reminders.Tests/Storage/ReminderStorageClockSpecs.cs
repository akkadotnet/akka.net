#nullable enable

using Akka.Hosting;
using Akka.Reminders.Sqlite;
using Akka.Reminders.Sqlite.Configuration;
using Akka.Reminders.Storage;
using Akka.TestKit;
using Microsoft.Data.Sqlite;

namespace Akka.Reminders.Tests.Storage;

public sealed class ReminderStorageClockSpecs : Akka.Hosting.TestKit.TestKit
{
    public ReminderStorageClockSpecs(ITestOutputHelper output) : base(output: output)
    {
    }

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        builder.AddHocon("akka.scheduler.implementation = \"Akka.TestKit.TestScheduler, Akka.TestKit\"", HoconAddMode.Prepend);
    }

    [Fact(DisplayName = "Should_UseSchedulerTime_When_ConfiguringInMemoryStorage")]
    public async Task Should_UseSchedulerTime_When_ConfiguringInMemoryStorage()
    {
        await VerifyClockAsync(new ReminderSetup().StorageFactory(Sys));
        await VerifyClockAsync(new ReminderConfigurationBuilder().WithInMemoryStorage().Build().StorageFactory(Sys));
        await VerifyClockAsync(new LocalReminderConfigurationBuilder().GetStorageFactory()(Sys));
        await VerifyClockAsync(new LocalReminderConfigurationBuilder().WithInMemoryStorage().GetStorageFactory()(Sys));
        await VerifyClockAsync(new LocalReminderConfigurationBuilder().WithStorage<InMemoryReminderStorage>().GetStorageFactory()(Sys));
    }

    [Fact(DisplayName = "Should_UseSchedulerTime_When_ConfiguringSqliteStorage")]
    public async Task Should_UseSchedulerTime_When_ConfiguringSqliteStorage()
    {
        var connectionString = $"Data Source={Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        await using var keepAlive = new SqliteConnection(connectionString);
        await keepAlive.OpenAsync(TestContext.Current.CancellationToken);
        await VerifyClockAsync(new SqliteReminderStorage(SqliteReminderStorageSettings.Create(connectionString), Sys));
    }

    private async Task VerifyClockAsync(IReminderStorage storage)
    {
        var ct = TestContext.Current.CancellationToken;
        var clock = Assert.IsType<TestScheduler>(Sys.Scheduler);
        clock.AdvanceTo(new DateTimeOffset(clock.Now.UtcDateTime.Date.AddDays(1), TimeSpan.Zero));
        var entity = new ReminderEntity("region", "entity");
        var reminder = new ScheduledReminder(entity, new ReminderKey("key"), clock.Now, "payload",
            DeliveryDeadlineUtc: clock.Now.AddMinutes(1));
        await storage.ScheduleReminderAsync(reminder, ct);
        Assert.Single(await storage.GetRemindersForEntityAsync(entity, ct: ct));

        clock.Advance(TimeSpan.FromMinutes(2));
        Assert.Empty(await storage.GetRemindersForEntityAsync(entity, ct: ct));

        var next = new ScheduledReminder(entity, new ReminderKey("next"), clock.Now.AddMinutes(1), "payload");
        await storage.ScheduleReminderAsync(next, ct);
        clock.Advance(TimeSpan.FromSeconds(10));
        await storage.CancelReminderAsync(entity, next.Key, ct);
        var status = await storage.GetReminderOccurrenceStatusAsync(entity, next.Key, next.DueTimeUtc, ct);
        Assert.Equal(clock.Now, status?.CompletedAtUtc);
    }
}

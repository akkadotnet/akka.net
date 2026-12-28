//-----------------------------------------------------------------------
// <copyright file="ReminderTestingSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Hosting;
using Akka.Reminders;
using Akka.Reminders.Sharding;
using FluentAssertions;
using Xunit;

namespace DocsExamples.Reminders;

#region local-reminders-testkit
public class SubscriptionReminderSpecs : Akka.Hosting.TestKit.TestKit
{
    // stands in for Akka.Cluster.Sharding: maps region names to plain actors
    private readonly TestShardRegionResolver _resolver = new();

    public SubscriptionReminderSpecs(ITestOutputHelper output) : base(output: output)
    {
    }

    protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
    {
        // the scheduler runs as a plain actor: no cluster, no singleton start-up wait
        builder.WithLocalReminders(reminders => reminders
            .WithInMemoryStorage()
            .WithResolver(_ => _resolver)
            .WithSettings(new ReminderSettings
            {
                MaxSlippage = TimeSpan.FromMilliseconds(100),
                AckTimeout = TimeSpan.FromSeconds(1),
                AckTimeoutRedeliveryDelay = TimeSpan.FromMilliseconds(200)
            }));
    }
    #endregion

    #region test-reminder-delivery
    [Fact]
    public async Task Reminder_should_be_delivered_to_the_registered_region()
    {
        var region = CreateTestProbe();
        _resolver.RegisterShardRegion(SubscriptionActor.RegionName, region.Ref);
        var client = Sys.ReminderClient().CreateClient(SubscriptionActor.RegionName, "sub-1");

        var scheduled = await client.ScheduleSingleReminderAsync(
            new ReminderKey("trial-expiry"),
            DateTimeOffset.UtcNow.AddMilliseconds(200),
            new TrialExpired());
        scheduled.ResponseCode.Should().Be(ReminderScheduleResponseCode.Success);

        // TestShardRegionResolver sends the envelope itself - there's no ShardingEnvelope around it
        var envelope = await region.ExpectMsgAsync<ReminderEnvelope<TrialExpired>>(TimeSpan.FromSeconds(3));
        envelope.Entity.EntityId.Should().Be("sub-1");

        var ack = await client.AckAsync(envelope);
        ack.ResponseCode.Should().Be(ReminderAckResponseCode.Success);
    }
    #endregion

    #region test-entity-reminder
    [Fact]
    public async Task Trial_should_end_when_its_reminder_fires()
    {
        // in local mode the registered actor receives the reminder directly, so register the entity itself
        var subscription = Sys.ActorOf(Props.Create(() => new SubscriptionActor("sub-2")));
        _resolver.RegisterShardRegion(SubscriptionActor.RegionName, subscription);

        subscription.Tell(new StartTrial("sub-2", DateTimeOffset.UtcNow.AddMilliseconds(300)));
        var started = await subscription.Ask<SubscriptionStatus>(
            new GetSubscriptionStatus("sub-2"), TimeSpan.FromSeconds(3));
        started.TrialActive.Should().BeTrue();

        await AwaitAssertAsync(async () =>
        {
            var status = await subscription.Ask<SubscriptionStatus>(
                new GetSubscriptionStatus("sub-2"), TimeSpan.FromSeconds(1));
            status.TrialActive.Should().BeFalse();
        }, TimeSpan.FromSeconds(5));
    }
    #endregion

    #region test-redelivery
    [Fact]
    public async Task Unacknowledged_reminder_should_be_redelivered()
    {
        var region = CreateTestProbe();
        _resolver.RegisterShardRegion(SubscriptionActor.RegionName, region.Ref);
        var client = Sys.ReminderClient().CreateClient(SubscriptionActor.RegionName, "sub-3");

        await client.ScheduleSingleReminderAsync(
            new ReminderKey("trial-expiry"),
            DateTimeOffset.UtcNow.AddMilliseconds(200),
            new TrialExpired());

        // don't ack the first delivery - after AckTimeout plus the redelivery delay it comes back
        var first = await region.ExpectMsgAsync<ReminderEnvelope<TrialExpired>>(TimeSpan.FromSeconds(3));
        var second = await region.ExpectMsgAsync<ReminderEnvelope<TrialExpired>>(TimeSpan.FromSeconds(5));

        // same occurrence, so a handler can use DueTimeUtc to detect the duplicate
        second.DueTimeUtc.Should().Be(first.DueTimeUtc);

        var ack = await client.AckAsync(second);
        ack.ResponseCode.Should().Be(ReminderAckResponseCode.Success);
    }
    #endregion
}

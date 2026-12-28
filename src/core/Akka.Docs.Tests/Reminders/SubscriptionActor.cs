//-----------------------------------------------------------------------
// <copyright file="SubscriptionActor.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Sharding;
using Akka.Event;
using Akka.Reminders;

namespace DocsExamples.Reminders;

#region reminder-messages
public interface ISubscriptionCommand
{
    string SubscriptionId { get; }
}

public sealed record StartTrial(string SubscriptionId, DateTimeOffset TrialEndsAt) : ISubscriptionCommand;

public sealed record EnableUsageReports(string SubscriptionId) : ISubscriptionCommand;

public sealed record DisableUsageReports(string SubscriptionId) : ISubscriptionCommand;

public sealed record CancelSubscription(string SubscriptionId) : ISubscriptionCommand;

public sealed record GetSubscriptionStatus(string SubscriptionId) : ISubscriptionCommand;

public sealed record SubscriptionStatus(string SubscriptionId, bool TrialActive, int ReportsSent);

// reminder payloads are stored with the reminder, so keep them small and serializable
public sealed record TrialExpired;

public sealed record SendUsageReport;
#endregion

#region subscription-extractor
public sealed class SubscriptionMessageExtractor : HashCodeMessageExtractor
{
    public SubscriptionMessageExtractor() : base(maxNumberOfShards: 50)
    {
    }

    public override string? EntityId(object message) => message switch
    {
        ISubscriptionCommand cmd => cmd.SubscriptionId,
        _ => null
    };
}
#endregion

#region subscription-actor-setup
public sealed class SubscriptionActor : ReceiveActor
{
    // must match the type name passed to WithShardRegion
    public const string RegionName = "subscriptions";

    private static readonly ReminderKey TrialExpiryKey = new("trial-expiry");
    private static readonly ReminderKey UsageReportKey = new("usage-report");

    private readonly ILoggingAdapter _log = Context.GetLogger();
    private readonly IReminderClient _reminders;
    private readonly string _subscriptionId;

    // kept in memory for brevity - a real entity would recover this with Akka.Persistence
    private bool _trialActive;
    private int _reportsSent;

    public SubscriptionActor(string subscriptionId)
    {
        _subscriptionId = subscriptionId;

        // region name + entity id tell the scheduler where to deliver this entity's reminders
        _reminders = Context.System.ReminderClient().CreateClient(RegionName, subscriptionId);

        ReceiveAsync<StartTrial>(HandleStartTrial);
        ReceiveAsync<EnableUsageReports>(HandleEnableUsageReports);
        ReceiveAsync<DisableUsageReports>(HandleDisableUsageReports);
        ReceiveAsync<CancelSubscription>(HandleCancelSubscription);
        ReceiveAsync<ReminderEnvelope<TrialExpired>>(HandleTrialExpired);
        ReceiveAsync<ReminderEnvelope<SendUsageReport>>(HandleUsageReport);
        Receive<GetSubscriptionStatus>(_ =>
            Sender.Tell(new SubscriptionStatus(_subscriptionId, _trialActive, _reportsSent)));
    }
    #endregion

    #region schedule-single
    private async Task HandleStartTrial(StartTrial cmd)
    {
        _trialActive = true;

        // replaces any existing "trial-expiry" reminder for this subscription.
        // no maxDeliveryWindow: a trial that ends late is better than one that never ends
        var result = await _reminders.ScheduleSingleReminderAsync(
            TrialExpiryKey,
            cmd.TrialEndsAt,
            new TrialExpired());

        if (result.ResponseCode != ReminderScheduleResponseCode.Success)
        {
            // Error means "unknown", not "rejected": the reminder may still have been stored
            _log.Warning("Could not confirm trial expiry for {0}: {1} {2}",
                _subscriptionId, result.ResponseCode, result.Message);
        }
    }
    #endregion

    #region handle-reminder
    private async Task HandleTrialExpired(ReminderEnvelope<TrialExpired> envelope)
    {
        // no Deadline check here: ending the trial isn't perishable, so do it on every delivery.
        // idempotent - a redelivery after a lost ack finds the trial already over
        _trialActive = false;

        var ack = await _reminders.AckAsync(envelope);
        if (ack.ResponseCode == ReminderAckResponseCode.Error)
            _log.Warning("Ack for {0} failed, expect a redelivery: {1}", envelope.Key, ack.Message);
    }
    #endregion

    #region schedule-recurring
    private async Task HandleEnableUsageReports(EnableUsageReports cmd)
    {
        // first report at the next UTC midnight, then every 24 hours
        var nextMidnightUtc = new DateTimeOffset(DateTime.UtcNow.Date.AddDays(1), TimeSpan.Zero);

        var result = await _reminders.ScheduleRecurringReminderAsync(
            UsageReportKey,
            nextMidnightUtc,
            TimeSpan.FromDays(1),
            new SendUsageReport(),
            maxDeliveryWindow: TimeSpan.FromHours(6)); // a report that misses 06:00 UTC is skipped

        if (result.ResponseCode != ReminderScheduleResponseCode.Success)
            _log.Warning("Could not confirm usage reports for {0}: {1}", _subscriptionId, result.Message);
    }
    #endregion

    #region nack-reminder
    private async Task HandleUsageReport(ReminderEnvelope<SendUsageReport> envelope)
    {
        // a stale report is pointless: ack it so the scheduler stops retrying, but skip the side effects
        if (envelope.Deadline.IsExpired())
        {
            await _reminders.AckAsync(envelope);
            return;
        }

        try
        {
            await SendReportAsync();
        }
        catch (Exception ex)
        {
            // we can't take responsibility for this occurrence yet - retry it with backoff
            var nack = await _reminders.NackAsync(envelope, $"Report delivery failed: {ex.Message}");
            _log.Warning("Usage report for {0} failed ({1}), next attempt at {2}",
                _subscriptionId, nack.ResponseCode, nack.NextAttemptAtUtc);
            return;
        }

        _reportsSent++;
        await _reminders.AckAsync(envelope);
    }
    #endregion

    #region cancel-reminders
    private async Task HandleDisableUsageReports(DisableUsageReports cmd)
    {
        // cancels one reminder by key, including every future occurrence of a recurring one
        await _reminders.CancelReminderAsync(UsageReportKey);
    }

    private async Task HandleCancelSubscription(CancelSubscription cmd)
    {
        // cancels every reminder this entity owns
        var cancelled = await _reminders.CancelAllRemindersAsync();
        _log.Info("Cancelled {0} reminder(s) for {1}", cancelled.Keys.Count, _subscriptionId);
        _trialActive = false;
    }
    #endregion

    // stand-in for an email or HTTP call that can fail
    private static Task SendReportAsync() => Task.CompletedTask;
}

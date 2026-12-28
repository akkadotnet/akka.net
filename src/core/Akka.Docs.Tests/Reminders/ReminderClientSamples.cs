//-----------------------------------------------------------------------
// <copyright file="ReminderClientSamples.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using Akka.Hosting;
using Akka.Reminders;
using Akka.Reminders.Storage;

namespace DocsExamples.Reminders;

public sealed record ChargeInvoice(string InvoiceId);

public static class ReminderClientSamples
{
    #region list-reminders
    public static async Task LogRemindersAsync(IReminderClient reminders, ILoggingAdapter log)
    {
        // returns up to 10 active (pending or awaiting-ack) reminders for this entity
        var result = await reminders.ListRemindersAsync();
        if (result.ResponseCode != FetchRemindersResponseCode.Success)
        {
            log.Warning("Could not list reminders for {0}: {1}", reminders.Entity, result.Message);
            return;
        }

        foreach (var reminder in result.Reminders)
        {
            log.Info("{0}: next attempt {1}, repeats every {2}, {3} failed attempt(s)",
                reminder.Key.Name, reminder.When, reminder.RepeatInterval, reminder.AttemptCount);
        }
    }
    #endregion

    #region retry-until-acknowledged
    public static async Task ScheduleChargeAsync(
        IReminderClient reminders, string invoiceId, DateTimeOffset dueAt)
    {
        var scheduled = await reminders.ScheduleSingleReminderAsync(
            new ReminderKey($"charge-{invoiceId}"),
            dueAt,
            new ChargeInvoice(invoiceId),
            ReminderRetryPolicy.UntilAcknowledged);

        if (scheduled.ResponseCode != ReminderScheduleResponseCode.Success)
        {
            // acceptance is unknown - scheduling the same key again replaces the reminder
            throw new InvalidOperationException(scheduled.Message);
        }
    }
    #endregion

    #region occurrence-status
    public static async Task<bool> WasAcknowledgedAsync(IReminderClient reminders, ReminderEnvelope envelope)
    {
        // an occurrence is identified by its key and its original due time
        var response = await reminders.GetOccurrenceStatusAsync(envelope.Key, envelope.DueTimeUtc);

        return response.ResponseCode == ReminderOccurrenceStatusResponseCode.Success
               && response.Status?.CompletionStatus == ReminderCompletionStatus.Delivered;
    }
    #endregion

    #region schedule-without-client
    public static Task<ReminderProtocol.ReminderScheduled> ScheduleTrialExpiryAsync(
        ActorSystem system, string subscriptionId, DateTimeOffset trialEndsAt)
    {
        // no IReminderClient needed - useful for bulk scheduling from a background job
        return system.ReminderClient().ScheduleSingleReminderAsync(
            SubscriptionActor.RegionName,
            subscriptionId,
            new ReminderKey("trial-expiry"),
            trialEndsAt,
            new TrialExpired());
    }
    #endregion
}

#region send-command-to-entity
public sealed class TrialService
{
    private readonly IActorRef _subscriptions;

    public TrialService(IRequiredActor<SubscriptionActor> subscriptions)
    {
        _subscriptions = subscriptions.ActorRef;
    }

    // the entity schedules its own reminder when it handles the command
    public void StartTrial(string subscriptionId, TimeSpan trialLength) =>
        _subscriptions.Tell(new StartTrial(subscriptionId, DateTimeOffset.UtcNow + trialLength));
}
#endregion

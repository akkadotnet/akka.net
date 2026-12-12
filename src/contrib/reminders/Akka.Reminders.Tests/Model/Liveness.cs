#nullable enable

namespace Akka.Reminders.Tests.Model;

/// <summary>
/// What must have arrived by now. Checked after every operation; the model says what is owed.
/// With healthy storage "by now" is exact. Trouble (a failed or slow storage call, a missing shard
/// region) loosens it in one way only: what was due during the trouble is owed when the trouble is
/// over. A slow call is over when it returns. A failed call or a missing region is over
/// <see cref="ModelSettings.RecoveryTime"/> later; a stall or a slow call during that wait starts it again.
/// </summary>
public static class Liveness
{
    public static readonly (string Name, string Statement, string Source, Func<ReminderModel, History, ModelSettings, IEnumerable<string>> Broken)[] All =
    [
        ("DeliveredOnTime",
            "Every occurrence is delivered at the first moment the scheduler is awake at or after its due time (up to MaxSlippage early), unless its deadline has passed by then.",
            "docs: Scheduler tick; Scheduler lag longer than the repeat interval; Meaning of a scheduling error; Storage read failure and automatic recovery",
            DeliveredOnTime),
        ("RetriedOnTime",
            "A delivery that gets no ack within AckTimeout is sent again after the first-attempt delay or the configured backoff. A nacked delivery retries at the time the nack reply gave. Both require attempts and time remaining.",
            "docs: Ack lost or recipient crashes before acking; Negative acknowledgement handler",
            RetriedOnTime),
    ];

    private static IEnumerable<string> DeliveredOnTime(ReminderModel model, History h, ModelSettings s)
    {
        var late = new List<string>();
        // Each owed delivery is judged once, when it falls due, and then taken off the list.
        model.Owed.RemoveAll(owed =>
        {
            var (r, due) = owed;
            var slot = r.Slots[due];
            var at = slot.RequiredAt!.Value;
            var by = h.TroubleOver(r.Entity, at);
            if (by > model.Now)
                return false; // not owed yet
            var arrived = slot.Deliveries.Count > 0 && slot.Deliveries[0] <= by;
            var excused = r.InDoubt || EndedInsideSlowCall(h, r, at) ||
                          (by > at && (r.EndedAt <= by || r.Deadline(due) <= by || LostToTrouble(h, r.Entity, FirstPossibleAttempt(r, due, s), by, s))) ||
                          model.OlderCallDelivered(r, due); // not ruled: may a new schedule call deliver a due time the old one already delivered?
            if (!arrived && !excused)
                late.Add($"reminder {r.Id} (entity {r.Entity}, key {r.Key}) due {Journal.T(due)} was owed by {Journal.T(by)} and " +
                         (slot.Deliveries.Count == 0 ? "has not arrived" : $"arrived at {Journal.T(slot.Deliveries[0])}"));
            return true;
        });
        return late;
    }

    /// <summary>
    /// A slow cancel or replace: the write reached storage when the call began, the clock moved inside
    /// the call, and the reply ended the reminder when it returned. An occurrence that came due at that
    /// very instant was already gone from storage, although the trouble is over at the same instant.
    /// </summary>
    private static bool EndedInsideSlowCall(History h, Reminder r, DateTimeOffset at) =>
        r.EndedAt == at && h.Troubles.Any(t => t.Kind == FaultKind.Slow && t.At < at && t.Until == at &&
            t.Call is StorageCall.Schedule or StorageCall.Cancel or StorageCall.CancelAll or StorageCall.Overview);

    /// <summary>
    /// Trouble may cost an occurrence for good, as the design documents: each send that was committed
    /// but reported failure counts as one attempt, and so does each try to reach a missing shard region.
    /// </summary>
    private static bool LostToTrouble(History h, int entity, DateTimeOffset from, DateTimeOffset to, ModelSettings s, int observedAttempts = 0)
    {
        var during = h.Troubles.Where(t => t.Touches(entity) && t.At <= to && t.Until >= from).ToList();
        return during.Any(t => t.Region is not null) ||
               AmbiguousAttempts(h, entity, from, to) >= s.MaxAttempts - observedAttempts;
    }

    // A commit fault alone between a nack request and its immediate Error reply belongs to
    // the observed attempt the nack answers. Other landed commit faults may hide additional sends.
    private static int AmbiguousAttempts(History h, int entity, DateTimeOffset from, DateTimeOffset to) =>
        h.Troubles.Count(t => t.Touches(entity) && t.At >= from && t.At <= to &&
                             t is { Call: StorageCall.Commit, Kind: FaultKind.AppliedThenFail } &&
                             !h.Nacks.Any(n => n.Reply == ReminderNackResponseCode.Error &&
                                               n.Asked + 1 == t.Seq && n.Seq == t.Seq + 1 && n.At == t.At));

    private static int PossibleHiddenSends(History h, Reminder r, DateTimeOffset due, DateTimeOffset from, DateTimeOffset lastSent)
    {
        var lastSentSeq = h.Deliveries.LastOrDefault(d => d.Id == r.Id && d.Due == due && d.At == lastSent)?.Seq ?? long.MaxValue;
        var entity = ReminderApp.EntityOf(r.Entity);
        var key = ReminderApp.KeyOf(r.Key);
        return h.Troubles.Count(t => t.At >= from && t.At <= lastSent && t.Seq < lastSentSeq &&
            t is { Call: StorageCall.Commit, Kind: FaultKind.AppliedThenFail } &&
            t.SendTargets.Any(a => a.Entity == entity && a.Key == key && a.DueTimeUtc == due));
    }

    private static DateTimeOffset FirstPossibleAttempt(Reminder r, DateTimeOffset due, ModelSettings s) =>
        r.SavedAt > due - s.MaxSlippage ? r.SavedAt : due - s.MaxSlippage;

    private static DateTimeOffset AfterSlowCalls(History h, int entity, DateTimeOffset at)
    {
        // Storage work suspends this scheduler's mailbox. An ack timeout that elapses during a slow
        // call cannot be noticed until that call returns; the retry backoff starts when it is noticed.
        while (h.Troubles.Where(t => t.Touches(entity) && t.Kind == FaultKind.Slow && t.At <= at && t.Until > at)
                   .Select(t => (DateTimeOffset?)t.Until).Max() is { } until)
            at = until;
        return at;
    }

    private static IEnumerable<string> RetriedOnTime(ReminderModel model, History h, ModelSettings s)
    {
        // Only the newest delivered occurrence of a reminder can still be waiting for a retry.
        foreach (var r in model.Reminders.Where(r => r.Live && !r.InDoubt))
        {
            var due = r.NewestDelivered;
            if (!r.Slots.TryGetValue(due, out var slot) || slot.Acknowledgement == AcknowledgementState.AcceptanceUnknown || model.PhaseOf(r, due) != Phase.RetryOverdue)
                continue;
            var attemptStart = FirstPossibleAttempt(r, due, s);
            var lastSent = slot.Deliveries[^1];
            // A nack's promised time is already durable and does not get another delay after a stall.
            var retryAt = slot.RetryAt;
            if (retryAt is null)
            {
                // A commit that landed but reported failure may have consumed an attempt before the last send.
                // Bound the delay using both ends of the possible count because the first delay can exceed backoff.
                var observedFailures = slot.Deliveries.Count - 1;
                var hiddenAttempts = PossibleHiddenSends(h, r, due, attemptStart, lastSent);
                var observedDelay = s.TimeoutRetryDelay(observedFailures);
                var possibleDelay = s.TimeoutRetryDelay(observedFailures + hiddenAttempts);
                var noticed = AfterSlowCalls(h, r.Entity, model.FirstAwake(lastSent + s.AckTimeout));
                retryAt = noticed + (observedDelay > possibleDelay ? observedDelay : possibleDelay);
            }
            var by = h.TroubleOver(r.Entity, model.FirstAwake(retryAt.Value));
            if (by > model.Now || r.Deadline(due) <= by ||
                LostToTrouble(h, r.Entity, attemptStart, by, s, slot.Deliveries.Count))
                continue;
            yield return $"reminder {r.Id} (entity {r.Entity}, key {r.Key}) due {Journal.T(due)} was last sent at {Journal.T(lastSent)}, got no ack, and its retry owed by {Journal.T(by)} has not arrived";
        }
    }
}

#nullable enable

using Akka.Actor;
using Akka.Reminders.Storage;
using static Akka.Reminders.ReminderProtocol;

namespace Akka.Reminders;

/// <summary>One mailbox per node serializes writes across all scheduler scopes.</summary>
internal sealed class ReminderWriter : ReceiveActor
{
    internal sealed record Target(IReminderStorage Storage, IActorRef Proxy);

    private readonly ReminderSettings _settings;
    private readonly Target _fallback;
    private readonly IReadOnlyDictionary<string, Target> _byRegion;
    private readonly ILoggingAdapter _log = Context.GetLogger();

    public ReminderWriter(ReminderSettings settings, Target fallback, IReadOnlyDictionary<string, Target> byRegion)
    {
        _settings = settings;
        _fallback = fallback;
        _byRegion = byRegion;
        ReceiveAsync<ScheduleReminder>(ScheduleAsync);
        ReceiveAsync<CancelReminder>(command => CancelAsync(command.Entity, command.Key));
        ReceiveAsync<CancelAllReminders>(command => CancelAsync(command.Entity, null));
    }

    private Target Resolve(ReminderEntity entity) =>
        _byRegion.TryGetValue(entity.ShardRegionName, out var target) ? target : _fallback;

    private async Task ScheduleAsync(ScheduleReminder command)
    {
        var target = Resolve(command.Entity);
        ReminderScheduled result;
        try
        {
            using var cts = new CancellationTokenSource(_settings.StorageTimeout);
            var rejection = ReminderWrite.Validate(command, _settings, target.Storage, _log);
            if (rejection != null)
            {
                Sender.Tell(rejection, ActorRefs.NoSender);
                return;
            }

            var reminder = ReminderWrite.Create(command, _settings);
            result = await target.Storage.ScheduleReminderAsync(reminder, cts.Token);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Failed to schedule reminder {0}", command);
            result = new ReminderScheduled(command, ReminderScheduleResponseCode.Error, ex.Message);
        }

        Sender.Tell(result, ActorRefs.NoSender);
        if (result.ResponseCode == ReminderScheduleResponseCode.Success)
            Notify(target.Proxy, result.When.ToUniversalTime());
    }

    private async Task CancelAsync(ReminderEntity entity, ReminderKey? key)
    {
        var target = Resolve(entity);
        RemindersCancelled result;
        try
        {
            using var cts = new CancellationTokenSource(_settings.StorageTimeout);
            result = key.HasValue
                ? await target.Storage.CancelReminderAsync(entity, key.Value, cts.Token)
                : await target.Storage.CancelAllRemindersForEntityAsync(entity, cts.Token);
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Failed to cancel reminders for {0}", entity);
            result = new RemindersCancelled(entity, ReminderCancelResponseCode.Error,
                key.HasValue ? [key.Value] : [], ex.Message);
        }

        Sender.Tell(result, ActorRefs.NoSender);
    }

    private void Notify(IActorRef proxy, DateTimeOffset dueTimeUtc)
    {
        // The caller already has the storage result. Polling covers a dropped or failed hint.
        try
        {
            proxy.Tell(new ReminderStoreChanged(dueTimeUtc), ActorRefs.NoSender);
        }
        catch (Exception ex)
        {
            _log.Debug(ex, "Could not notify the reminder scheduler of a local write");
        }
    }
}

internal sealed record ReminderStoreChanged(DateTimeOffset DueTimeUtc) : IReminderWireMessage;

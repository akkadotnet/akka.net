#nullable enable

namespace Akka.Reminders.Sql.Shared;

internal static class ReminderKeyLimits
{
    private const int MaxKeyColumnLength = 255;

    internal static string? ValidateCharacters(string provider, ReminderEntity entity, ReminderKey key)
    {
        // A Unicode code point occupies at least one UTF-16 code unit.
        static bool Fits(string? value) => value is null || value.Length <= MaxKeyColumnLength;

        if (Fits(entity.ShardRegionName) && Fits(entity.EntityId) && Fits(key.Name))
            return null;

        var regionLength = CountCharacters(entity.ShardRegionName);
        var entityIdLength = CountCharacters(entity.EntityId);
        var keyLength = CountCharacters(key.Name);
        if (regionLength > MaxKeyColumnLength || entityIdLength > MaxKeyColumnLength || keyLength > MaxKeyColumnLength)
            return $"{provider} storage limits the shard region name, entity ID, and reminder key to {MaxKeyColumnLength} characters each. " +
                   $"Measured lengths were {DescribeLength("shard region name", regionLength)}, " +
                   $"{DescribeLength("entity ID", entityIdLength)}, and {DescribeLength("reminder key", keyLength)}.";

        return null;

        static string DescribeLength(string field, int length)
            => length > MaxKeyColumnLength ? $"{field} ({length}, over the limit)" : $"{field} ({length})";
    }

    private static int CountCharacters(string? value)
    {
        if (value is null)
            return 0;

        var count = value.Length;
        for (var i = 0; i < value.Length - 1; i++)
        {
            if (char.IsSurrogatePair(value, i))
            {
                count--;
                i++;
            }
        }

        return count;
    }
}

#nullable enable

using System.Globalization;

namespace Akka.Reminders.Sql.Shared;

// Parameter names are immutable and shared across commands. The prefix includes the
// marker only for drivers that expect it. MySQL also uses aliases in derived tables.
internal sealed class BatchParameter
{
    private readonly string[] _names;

    internal BatchParameter(string prefix, int capacity, string? alias = null)
    {
        Alias = alias ?? prefix;
        _names = new string[capacity];
        for (var i = 0; i < capacity; i++)
            _names[i] = prefix + i.ToString(CultureInfo.InvariantCulture);
    }

    internal string Alias { get; }
    internal string this[int index] => _names[index];
}

//-----------------------------------------------------------------------
// <copyright file="PublishAckBuffer.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;
using Akka.Actor;
using Akka.Remote;

namespace Akka.Cluster.Tools.PublishSubscribe.Internal;

internal sealed class PublishAckBuffer(int maxPerTopic)
{
    internal readonly record struct Entry(PublishWithAck Message, IActorRef Sender, Deadline Deadline);

    private readonly Dictionary<string, List<Entry>> _entriesByKey = new();

    public bool Contains(string key) => _entriesByKey.ContainsKey(key);

    public Entry? Add(string key, PublishWithAck message, IActorRef sender, Deadline deadline)
    {
        var entry = new Entry(message, sender, deadline);
        if (maxPerTopic <= 0)
            return entry;

        if (!_entriesByKey.TryGetValue(key, out var entries))
        {
            entries = [];
            _entriesByKey.Add(key, entries);
        }

        Entry? evicted = null;
        if (entries.Count == maxPerTopic)
        {
            evicted = entries[0];
            entries.RemoveAt(0);
        }

        entries.Add(entry);
        return evicted;
    }

    public void Retry(string key, Func<PublishWithAck, IActorRef, bool> tryDeliver)
    {
        if (!_entriesByKey.TryGetValue(key, out var entries))
            return;

        entries.RemoveAll(entry => !entry.Deadline.IsOverdue && tryDeliver(entry.Message, entry.Sender));
        if (entries.Count == 0)
            _entriesByKey.Remove(key);
    }

    public IReadOnlyList<Entry> TakeExpired()
    {
        List<Entry> expired = [];
        List<string>? emptied = null;
        foreach (var (key, entries) in _entriesByKey)
        {
            entries.RemoveAll(CollectIfExpired);
            if (entries.Count == 0)
                (emptied ??= []).Add(key);
        }

        // Remove after enumerating: .NET Framework invalidates a Dictionary enumerator on Remove.
        if (emptied is not null)
        {
            foreach (var key in emptied)
                _entriesByKey.Remove(key);
        }

        return expired;

        bool CollectIfExpired(Entry entry)
        {
            if (!entry.Deadline.IsOverdue)
                return false;

            expired.Add(entry);
            return true;
        }
    }

    public IReadOnlyList<Entry> DrainAll()
    {
        var entries = _entriesByKey.Values.SelectMany(entries => entries).ToArray();
        _entriesByKey.Clear();
        return entries;
    }
}

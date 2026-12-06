---
uid: event-tagging
title: Event Tagging
---

# Event Tagging

Tags let a read journal group events from different persistent actors so they can be consumed by `EventsByTag` or `CurrentEventsByTag`. Tagging is useful for projections that need to process every event of a particular kind, independently of its persistence ID.

Tag support and query semantics depend on the journal plugin. Check the plugin's documentation to confirm that it stores tags and supports tag queries efficiently.

## Tag events with a write event adapter

A common way to tag events is to implement `IWriteEventAdapter` and wrap matching events in `Tagged`. The following adapter tags string events with the color names they contain:

```csharp
public class MyTaggingEventAdapter : IWriteEventAdapter
{
    private ImmutableHashSet<string> colors = ImmutableHashSet.Create("green", "black", "blue");

    public string Manifest(object evt)
    {
        return string.Empty;
    }

    public object ToJournal(object evt)
    {
        var str = evt as string;
        if (str != null)
        {
            var tags = colors.Aggregate(
                ImmutableHashSet<string>.Empty,
                (acc, c) => str.Equals(c) ? acc.Add(c) : acc);
            if (tags.IsEmpty)
                return evt;
            else
                return new Tagged(evt, tags);
        }
        else
        {
            return evt;
        }
    }
}
```

Bind the adapter to the event types that should pass through it:

```hocon
akka.persistence.journal {
    <journal_identifier> {
        event-adapters {
            tagging = "<fully qualified event adapter type name with assembly>"
        }

        event-adapter-bindings {
            "<fully qualified event type name with assembly>" = tagging
        }
    }
}
```

Multiple adapters can be bound to the same event type. See [Event Adapters](xref:event-adapters) for the general adapter configuration and replay behavior.

## Query tagged events

After events have been tagged, a configured read journal can query them across persistence IDs:

```csharp
Source<EventEnvelope, NotUsed> blueThings = readJournal.EventsByTag("blue", 0L);
```

Use `CurrentEventsByTag` when the query should complete after reaching the end of the currently stored events. Offsets, ordering, and resume behavior are journal-specific; see [Persistence Query](xref:persistence-query#eventsbytag-and-currenteventsbytag) for the query API and its caveats.

> [!NOTE]
> Queries that span multiple persistence IDs, including `EventsByTag`, do not normally guarantee a stable global event order. A journal may provide stronger ordering, but that must be documented by the journal plugin.

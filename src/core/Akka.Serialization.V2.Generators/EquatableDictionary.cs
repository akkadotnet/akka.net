//-----------------------------------------------------------------------
// <copyright file="EquatableDictionary.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;

namespace Akka.Serialization.V2.Generators;

/// <summary>
/// An <see cref="ImmutableDictionary{TKey,TValue}"/> that compares by content, for the same reason as
/// <see cref="EquatableArray{T}"/>: the dictionary's own equality is by reference. Enumeration order
/// plays no part in equality or the hash code. An uninitialized value reads as empty.
/// </summary>
internal readonly struct EquatableDictionary<TKey, TValue> : IEquatable<EquatableDictionary<TKey, TValue>>, IEnumerable<KeyValuePair<TKey, TValue>>
    where TKey : IEquatable<TKey>
    where TValue : IEquatable<TValue>
{
    private readonly ImmutableDictionary<TKey, TValue>? _items;

    public EquatableDictionary(ImmutableDictionary<TKey, TValue> items)
    {
        _items = items;
    }

    public bool IsEmpty => AsImmutableDictionary().IsEmpty;

    public int Count => AsImmutableDictionary().Count;

    public IEnumerable<TKey> Keys => AsImmutableDictionary().Keys;

    public IEnumerable<TValue> Values => AsImmutableDictionary().Values;

    public TValue this[TKey key] => AsImmutableDictionary()[key];

    public bool ContainsKey(TKey key) => AsImmutableDictionary().ContainsKey(key);

    public bool TryGetValue(TKey key, out TValue value) => AsImmutableDictionary().TryGetValue(key, out value!);

    public ImmutableDictionary<TKey, TValue> AsImmutableDictionary() => _items ?? ImmutableDictionary<TKey, TValue>.Empty;

    public ImmutableDictionary<TKey, TValue>.Enumerator GetEnumerator() => AsImmutableDictionary().GetEnumerator();

    IEnumerator<KeyValuePair<TKey, TValue>> IEnumerable<KeyValuePair<TKey, TValue>>.GetEnumerator() => GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();

    public bool Equals(EquatableDictionary<TKey, TValue> other)
    {
        var left = AsImmutableDictionary();
        var right = other.AsImmutableDictionary();
        if (ReferenceEquals(left, right))
            return true;

        if (left.Count != right.Count)
            return false;

        foreach (var pair in left)
        {
            if (!right.TryGetValue(pair.Key, out var value) || !EqualityComparer<TValue>.Default.Equals(pair.Value, value))
                return false;
        }

        return true;
    }

    public override bool Equals(object? obj) => obj is EquatableDictionary<TKey, TValue> other && Equals(other);

    public override int GetHashCode()
    {
        // Addition ignores order: two equal dictionaries can enumerate differently.
        var hash = Count;
        foreach (var pair in this)
        {
            var valueHash = pair.Value is null ? 0 : EqualityComparer<TValue>.Default.GetHashCode(pair.Value);
            hash = unchecked(hash + EqualityComparer<TKey>.Default.GetHashCode(pair.Key) * 31 + valueHash);
        }

        return hash;
    }

    public static implicit operator EquatableDictionary<TKey, TValue>(ImmutableDictionary<TKey, TValue> items) => new(items);

    public static implicit operator ImmutableDictionary<TKey, TValue>(EquatableDictionary<TKey, TValue> items) => items.AsImmutableDictionary();
}

//-----------------------------------------------------------------------
// <copyright file="ReplicatedDataEquality.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;

namespace Akka.DistributedData
{
    internal static class ReplicatedDataEquality
    {
        internal static bool MapEquals<TKey, TValue>(
            IImmutableDictionary<TKey, TValue> left, IImmutableDictionary<TKey, TValue> right)
            where TKey : notnull
        {
            if (ReferenceEquals(left, right)) return true;
            if (left.Count != right.Count) return false;

            if (left is ImmutableDictionary<TKey, TValue> leftMap
                && right is ImmutableDictionary<TKey, TValue> rightMap
                && ReferenceEquals(leftMap.KeyComparer, EqualityComparer<TKey>.Default)
                && ReferenceEquals(rightMap.KeyComparer, EqualityComparer<TKey>.Default))
            {
                var valueComparer = EqualityComparer<TValue>.Default;
                foreach (var entry in leftMap)
                {
                    if (!rightMap.TryGetValue(entry.Key, out var value) || !valueComparer.Equals(entry.Value, value))
                        return false;
                }

                return true;
            }

            // A supplied map may use a different key comparer. Compare its stored entries
            // using the same default equality as the hash, including entry multiplicity.
            var entries = right.ToLookup(entry => (entry.Key, entry.Value));
            return left.GroupBy(entry => (entry.Key, entry.Value))
                .All(group => group.Count() == entries[group.Key].Count());
        }

        internal static int MapHashCode<TKey, TValue>(IImmutableDictionary<TKey, TValue> map)
        {
            unchecked
            {
                var hash = map.Count;
                foreach (var entry in map)
                {
                    var keyHash = entry.Key?.GetHashCode() ?? 0;
                    var valueHash = entry.Value?.GetHashCode() ?? 0;
                    hash += (keyHash * 397) ^ valueHash;
                }

                return hash;
            }
        }
    }
}

//-----------------------------------------------------------------------
// <copyright file="VersionVector.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Linq;
using Akka.Cluster;
using Akka.Util.Internal;

namespace Akka.DistributedData
{
    /// <summary>
    /// Representation of a Vector-based clock (counting clock), inspired by Lamport logical clocks.
    /// Based on code from <see cref="VectorClock"/>.
    /// 
    /// This class is immutable, i.e. "modifying" methods return a new instance.
    /// </summary>
    [Serializable]
    public abstract class VersionVector : IReplicatedData<VersionVector>, IReplicatedDataSerialization, IRemovedNodePruning<VersionVector>, IEquatable<VersionVector>
    {
        public enum Ordering
        {
            After,
            Before,
            Same,
            Concurrent,
            FullOrder
        }

        public static VersionVector Create(UniqueAddress node, long version) => new SingleVersionVector(node, version);

        public static VersionVector Create(ImmutableDictionary<UniqueAddress, long> versions)
        {
            if (versions.IsEmpty) return VersionVector.Empty;
            if (versions.Count == 1)
            {
                var v = versions.First();
                return new SingleVersionVector(v.Key, v.Value);
            }
            return new MultiVersionVector(versions);
        }

        protected static readonly AtomicCounterLong Counter = new(1L);

        public abstract bool IsEmpty { get; }

        public abstract int Count { get; }

        public abstract IEnumerator<KeyValuePair<UniqueAddress, long>> VersionEnumerator { get; }

        internal abstract IEnumerable<(UniqueAddress addr, long version)> InternalVersions { get; }

        public static readonly VersionVector Empty = new MultiVersionVector(ImmutableDictionary<UniqueAddress, long>.Empty);

        /// <summary>
        /// Increment the version for the node passed as argument. Returns a new VersionVector.
        /// </summary>
        public abstract VersionVector Increment(UniqueAddress node);

        public abstract long VersionAt(UniqueAddress node);

        public abstract bool Contains(UniqueAddress node);

        /// <summary>
        /// Merges this VersionVector with another VersionVector. E.g. merges its versioned history.
        /// </summary>
        public abstract VersionVector Merge(VersionVector other);

        public IReplicatedData Merge(IReplicatedData other) => Merge((VersionVector)other);

        public abstract ImmutableHashSet<UniqueAddress> ModifiedByNodes { get; }
        public abstract bool NeedPruningFrom(UniqueAddress removedNode);
        IReplicatedData IRemovedNodePruning.PruningCleanup(UniqueAddress removedNode) => PruningCleanup(removedNode);

        IReplicatedData IRemovedNodePruning.Prune(UniqueAddress removedNode, UniqueAddress collapseInto) => Prune(removedNode, collapseInto);

        public abstract VersionVector Prune(UniqueAddress removedNode, UniqueAddress collapseInto);

        public abstract VersionVector PruningCleanup(UniqueAddress removedNode);

        public bool Equals(VersionVector other)
        {
            if (ReferenceEquals(other, null)) return false;
            if (ReferenceEquals(this, other)) return true;

            return CompareOnlyTo(other, Ordering.Same) == Ordering.Same;
        }


        public override bool Equals(object obj) => obj is VersionVector vector && Equals(vector);

        public override int GetHashCode()
        {
            var hash = 373;
            foreach (var (addr, ver) in InternalVersions)
            {
                hash = hash * 31 + addr.GetHashCode();
                hash = hash * 31 + ver.GetHashCode();
            }
            return hash;
        }

        /// <summary>
        /// Returns true if this VersionVector has the same history
        /// as the <paramref name="y"/> VersionVector else false.
        /// </summary>
        public bool IsSame(VersionVector y) => CompareOnlyTo(y, Ordering.Same) == Ordering.Same;

        public bool IsConcurrent(VersionVector y) => CompareOnlyTo(y, Ordering.Concurrent) == Ordering.Concurrent;

        public bool IsBefore(VersionVector y) => CompareOnlyTo(y, Ordering.Before) == Ordering.Before;

        public bool IsAfter(VersionVector y) => CompareOnlyTo(y, Ordering.After) == Ordering.After;

        public static bool operator ==(VersionVector x, VersionVector y) => x?.Equals(y) ?? ReferenceEquals(x, y);

        /// <summary>
        /// Returns true if <paramref name="x"/> VersionVector has other 
        /// history than the <paramref name="y"/> VersionVector else false.
        /// </summary>
        public static bool operator !=(VersionVector x, VersionVector y) => !(x == y);

        /// <summary>
        /// Returns true if <paramref name="x"/> is after <paramref name="y"/> else false.
        /// </summary>
        public static bool operator >(VersionVector x, VersionVector y)
            => x.CompareOnlyTo(y, Ordering.After) == Ordering.After;

        /// <summary>
        /// Returns true if <paramref name="x"/> is before <paramref name="y"/> else false.
        /// </summary>
        public static bool operator <(VersionVector x, VersionVector y)
            => x.CompareOnlyTo(y, Ordering.Before) == Ordering.Before;

        /// <summary>
        /// Compare two version vectors. The outcome will be one of the following:
        /// 
        /// <para>Version 1 is SAME (==)       as Version 2 iff for all i c1(i) == c2(i)</para>
        /// <para>Version 1 is BEFORE (&lt;)      Version 2 iff for all i c1(i) &lt;= c2(i) and there exist a j such that c1(j) &lt; c2(j)</para>
        /// <para>Version 1 is AFTER (&gt;)       Version 2 iff for all i c1(i) &gt;= c2(i) and there exist a j such that c1(j) &gt; c2(j)</para>
        /// <para>Version 1 is CONCURRENT to Version 2 otherwise</para>
        /// </summary>
        public Ordering Compare(VersionVector other) => CompareOnlyTo(other, Ordering.FullOrder);

        /// <summary>
        /// Compares versions by node. Extra nodes or higher versions place a vector after the other.
        /// Differences in both directions make the vectors concurrent. A request for a specific
        /// before, after, or same result can stop once that result is impossible.
        /// </summary>
        private Ordering CompareOnlyTo(VersionVector other, Ordering requestedOrder)
        {
            if (ReferenceEquals(this, other)) return Ordering.Same;

            if (this is SingleVersionVector left)
                return CompareSingle(left, other);
            if (other is SingleVersionVector right)
            {
                return CompareSingle(right, this) switch
                {
                    Ordering.Before => Ordering.After,
                    Ordering.After => Ordering.Before,
                    var order => order
                };
            }

            var leftVersions = ((MultiVersionVector)this).Versions;
            var rightVersions = ((MultiVersionVector)other).Versions;
            var currentOrder = CompareVersions(leftVersions.Count, rightVersions.Count);
            var matches = 0;
            var canStopEarly = requestedOrder is not (Ordering.FullOrder or Ordering.Concurrent);

            // Compare by node identity. Dictionary enumeration order is unrelated to address order.
            foreach (var (node, version) in leftVersions)
            {
                if (canStopEarly && currentOrder != Ordering.Same && currentOrder != requestedOrder)
                    return currentOrder;

                var nodeOrder = Ordering.After;
                if (rightVersions.TryGetValue(node, out var otherVersion))
                {
                    matches++;
                    nodeOrder = CompareVersions(version, otherVersion);
                }

                currentOrder = CombineOrders(currentOrder, nodeOrder);
                if (currentOrder == Ordering.Concurrent)
                    return currentOrder;
            }

            return matches < rightVersions.Count
                ? CombineOrders(currentOrder, Ordering.Before)
                : currentOrder;
        }

        private static Ordering CompareSingle(SingleVersionVector single, VersionVector other)
        {
            if (other is SingleVersionVector otherSingle)
            {
                return single.Node == otherSingle.Node
                    ? CompareVersions(single.Version, otherSingle.Version)
                    : Ordering.Concurrent;
            }

            var versions = ((MultiVersionVector)other).Versions;
            if (versions.IsEmpty) return Ordering.After;

            if (!versions.TryGetValue(single.Node, out var otherVersion))
                return Ordering.Concurrent;

            var order = CompareVersions(single.Version, otherVersion);
            return versions.Count == 1 ? order : CombineOrders(order, Ordering.Before);
        }

        private static Ordering CompareVersions(long left, long right) =>
            left == right ? Ordering.Same : left < right ? Ordering.Before : Ordering.After;

        private static Ordering CombineOrders(Ordering current, Ordering next)
        {
            if (current == Ordering.Same) return next;
            return next == Ordering.Same || current == next ? current : Ordering.Concurrent;
        }
    }

    [DebuggerDisplay("VersionVector({Node}->{Version})")]
    public sealed class SingleVersionVector : VersionVector
    {
        private sealed class Enumerator : IEnumerator<KeyValuePair<UniqueAddress, long>>
        {
            private bool _moved = false;

            public Enumerator(UniqueAddress node, long version)
            {
                Current = new KeyValuePair<UniqueAddress, long>(node, version);
            }


            public void Dispose() { }

            public bool MoveNext()
            {
                if (!_moved)
                {
                    _moved = true;
                    return true;
                }
                else return false;
            }

            public void Reset()
            {
                _moved = false;
            }

            public KeyValuePair<UniqueAddress, long> Current { get; }

            object IEnumerator.Current => Current;
        }

        internal readonly UniqueAddress Node;
        internal readonly long Version;

        public SingleVersionVector(UniqueAddress node, long version)
        {
            Node = node;
            Version = version;
        }

        public override bool IsEmpty => false;
        public override int Count => 1;
        public override IEnumerator<KeyValuePair<UniqueAddress, long>> VersionEnumerator => new Enumerator(Node, Version);

        internal override IEnumerable<(UniqueAddress addr, long version)> InternalVersions
        {
            get
            {
                yield return (Node, Version);
            }
        }

        public override VersionVector Increment(UniqueAddress node)
        {
            var v = Counter.GetAndIncrement();
            return node == Node
                ? (VersionVector)new SingleVersionVector(Node, v)
                : new MultiVersionVector(
                    new KeyValuePair<UniqueAddress, long>(Node, Version),
                    new KeyValuePair<UniqueAddress, long>(node, v));
        }

        public override long VersionAt(UniqueAddress node) => node == Node ? Version : 0L;

        public override bool Contains(UniqueAddress node) => Node == node;

        public override VersionVector Merge(VersionVector other)
        {
            switch (other)
            {
                case MultiVersionVector vector1:
                    {
                        var v2 = vector1.Versions.GetValueOrDefault(Node, 0L);
                        var mergedVersions = v2 >= Version ? vector1.Versions : vector1.Versions.SetItem(Node, Version);
                        // Canonicalize single-entry results so logically single-dot
                        // vectors do not leak into the MVV/MVV ORSet merge path.
                        return VersionVector.Create(mergedVersions);
                    }
                case SingleVersionVector vector when Node == vector.Node:
                    return Version >= vector.Version ? this : new SingleVersionVector(vector.Node, vector.Version);
                case SingleVersionVector vector:
                    return new MultiVersionVector(
                        new KeyValuePair<UniqueAddress, long>(Node, Version),
                        new KeyValuePair<UniqueAddress, long>(vector.Node, vector.Version));
                default:
                    throw new NotSupportedException("SingleVersionVector doesn't support merge with provided version vector");
            }
        }

        public override ImmutableHashSet<UniqueAddress> ModifiedByNodes => ImmutableHashSet.Create(Node);

        public override bool NeedPruningFrom(UniqueAddress removedNode) => Node == removedNode;

        public override VersionVector Prune(UniqueAddress removedNode, UniqueAddress collapseInto) =>
            (Node == removedNode ? Empty : this).Increment(collapseInto);

        public override VersionVector PruningCleanup(UniqueAddress removedNode) =>
            Node == removedNode ? Empty : this;

        public override string ToString() => $"VersionVector({Node}->{Version})";

        public override int GetHashCode()
        {
            unchecked
            {
                return (int)(Node.GetHashCode() ^ Version);
            }
        }
    }

    [Serializable]
    public sealed class MultiVersionVector : VersionVector
    {
        internal readonly ImmutableDictionary<UniqueAddress, long> Versions;

        public MultiVersionVector(params KeyValuePair<UniqueAddress, long>[] nodeVersions)
        {
            Versions = nodeVersions.ToImmutableDictionary();
        }

        public MultiVersionVector(IEnumerable<KeyValuePair<UniqueAddress, long>> versions)
        {
            Versions = versions.ToImmutableDictionary();
        }

        public MultiVersionVector(ImmutableDictionary<UniqueAddress, long> nodeVersions)
        {
            Versions = nodeVersions;
        }

        public override bool IsEmpty => Versions.IsEmpty;
        public override int Count => Versions.Count;
        public override IEnumerator<KeyValuePair<UniqueAddress, long>> VersionEnumerator => Versions.GetEnumerator();

        internal override IEnumerable<(UniqueAddress addr, long version)> InternalVersions =>
            Versions.Select(x => (x.Key, x.Value));

        // Construct results through VersionVector.Create so single-entry
        // dictionaries canonicalize to SingleVersionVector. That keeps
        // pruning and merge rewrites from manufacturing MultiVersionVector
        // instances that route ORSet through the wrong MVV/MVV branch.
        public override VersionVector Increment(UniqueAddress node) =>
            VersionVector.Create(Versions.SetItem(node, Counter.GetAndIncrement()));

        public override long VersionAt(UniqueAddress node) => Versions.GetValueOrDefault(node, 0L);

        public override bool Contains(UniqueAddress node) => Versions.ContainsKey(node);

        public override VersionVector Merge(VersionVector other)
        {
            switch (other)
            {
                case MultiVersionVector vector1:
                    {
                        var merged = vector1.Versions.ToBuilder();
                        foreach (var pair in Versions)
                        {
                            var mergedCurrentTime = merged.GetValueOrDefault(pair.Key, 0L);
                            if (pair.Value >= mergedCurrentTime)
                                merged[pair.Key] = pair.Value;
                        }

                        return VersionVector.Create(merged.ToImmutable());
                    }
                case SingleVersionVector vector:
                    {
                        var v1 = Versions.GetValueOrDefault(vector.Node, 0L);
                        var merged = v1 >= vector.Version ? Versions : Versions.SetItem(vector.Node, vector.Version);
                        return VersionVector.Create(merged);
                    }
                default:
                    throw new NotSupportedException("MultiVersionVector doesn't support merge with provided version vector");
            }
        }

        public override ImmutableHashSet<UniqueAddress> ModifiedByNodes => Versions.Keys.ToImmutableHashSet();

        public override bool NeedPruningFrom(UniqueAddress removedNode) => Versions.ContainsKey(removedNode);

        public override VersionVector Prune(UniqueAddress removedNode, UniqueAddress collapseInto) =>
            VersionVector.Create(Versions.Remove(removedNode)).Increment(collapseInto);

        public override VersionVector PruningCleanup(UniqueAddress removedNode) =>
            VersionVector.Create(Versions.Remove(removedNode));


        public override string ToString() =>
            $"VersionVector({string.Join(";", Versions.Select(kv => $"({kv.Key}->{kv.Value})"))})";


        public override int GetHashCode()
        {
            unchecked
            {
                var seed = 17;
                foreach (var v in Versions)
                {
                    seed *= (int)(v.Key.GetHashCode() ^ v.Value);
                }

                return seed;
            }
        }
    }
}

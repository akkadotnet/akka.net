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

        /// <summary>
        /// INTERNAL API
        ///
        /// The entries of this vector in ascending <see cref="UniqueAddress"/> order. <see cref="Compare(VersionVector)"/>
        /// walks two vectors side by side and is only correct when both are in this order (JVM Akka keeps its
        /// versions in a TreeMap for the same reason). <see cref="VersionEnumerator"/> makes no ordering promise.
        /// </summary>
        internal abstract SortedEntries SortedVersions { get; }

        /// <summary>
        /// INTERNAL API
        ///
        /// Allocation-free, index-based view of a vector's entries in ascending <see cref="UniqueAddress"/> order.
        /// </summary>
        internal readonly struct SortedEntries
        {
            private readonly KeyValuePair<UniqueAddress, long>[] _entries;
            private readonly UniqueAddress _singleNode;
            private readonly long _singleVersion;

            public SortedEntries(UniqueAddress node, long version)
            {
                _entries = null;
                _singleNode = node;
                _singleVersion = version;
                Count = 1;
            }

            public SortedEntries(KeyValuePair<UniqueAddress, long>[] sortedEntries)
            {
                _entries = sortedEntries;
                _singleNode = null;
                _singleVersion = 0L;
                Count = sortedEntries.Length;
            }

            public int Count { get; }

            public UniqueAddress NodeAt(int index) => _entries is null ? _singleNode : _entries[index].Key;

            public long VersionAt(int index) => _entries is null ? _singleVersion : _entries[index].Value;
        }

        // Address.Comparer treats a missing host or port as empty or zero. Version vectors use
        // address equality for their keys, so distinct nodes must also sort distinctly.
        internal static int CompareNodes(UniqueAddress left, UniqueAddress right)
        {
            var order = left.CompareTo(right);
            if (order != 0)
                return order;

            var hostOrder = string.CompareOrdinal(left.Address.Host, right.Address.Host);
            return hostOrder != 0 ? hostOrder : Nullable.Compare(left.Address.Port, right.Address.Port);
        }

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
            var versions = SortedVersions;
            if (versions.Count == 1)
                return unchecked((int)(versions.NodeAt(0).GetHashCode() ^ versions.VersionAt(0)));

            for (var i = 0; i < versions.Count; i++)
            {
                hash = hash * 31 + versions.NodeAt(i).GetHashCode();
                hash = hash * 31 + versions.VersionAt(i).GetHashCode();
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
        /// Version vector comparison according to the semantics described by compareTo, with the ability to bail
        /// out early if the we can't reach the Ordering that we are looking for.
        /// 
        /// The ordering always starts with <see cref="Ordering.Same"/> and can then go to Same, Before or After
        /// If we're on <see cref="Ordering.After"/> we can only go to After or Concurrent
        /// If we're on <see cref="Ordering.Before"/> we can only go to Before or Concurrent
        /// If we go to <see cref="Ordering.Concurrent"/> we exit the loop immediately
        /// 
        /// If you send in the ordering <see cref="Ordering.FullOrder"/>, you will get a full comparison.
        /// </summary>
        private Ordering CompareOnlyTo(VersionVector other, Ordering order)
        {
            if (ReferenceEquals(this, other)) return Ordering.Same;

            return Compare(SortedVersions, other.SortedVersions, order == Ordering.Concurrent ? Ordering.FullOrder : order);
        }

        /// <summary>
        /// Walks two vectors side by side. Both must be in ascending <see cref="UniqueAddress"/> order,
        /// otherwise a node present in both vectors is seen as present in only one of them.
        /// </summary>
        private static Ordering Compare(in SortedEntries v1, in SortedEntries v2, Ordering requestedOrder)
        {
            var i1 = 0;
            var i2 = 0;
            var currentOrder = Ordering.Same;
            while (true)
            {
                if (requestedOrder != Ordering.FullOrder && currentOrder != Ordering.Same && currentOrder != requestedOrder) return currentOrder;

                var end1 = i1 == v1.Count;
                var end2 = i2 == v2.Count;
                if (end1 && end2) return currentOrder;
                // v1 is exhausted but v2 is not, so v1 can only be Before
                if (end1) return currentOrder == Ordering.After ? Ordering.Concurrent : Ordering.Before;
                // v2 is exhausted but v1 is not, so v1 can only be After
                if (end2) return currentOrder == Ordering.Before ? Ordering.Concurrent : Ordering.After;

                var nc = CompareNodes(v1.NodeAt(i1), v2.NodeAt(i2));
                if (nc == 0)
                {
                    // both vectors have the node, compare its versions
                    var t1 = v1.VersionAt(i1);
                    var t2 = v2.VersionAt(i2);
                    if (t1 < t2)
                    {
                        if (currentOrder == Ordering.After) return Ordering.Concurrent;
                        currentOrder = Ordering.Before;
                    }
                    else if (t1 > t2)
                    {
                        if (currentOrder == Ordering.Before) return Ordering.Concurrent;
                        currentOrder = Ordering.After;
                    }

                    i1++;
                    i2++;
                }
                else if (nc < 0)
                {
                    // the node is only in v1, so v1 can only be After
                    if (currentOrder == Ordering.Before) return Ordering.Concurrent;
                    currentOrder = Ordering.After;
                    i1++;
                }
                else
                {
                    // the node is only in v2, so v1 can only be Before
                    if (currentOrder == Ordering.After) return Ordering.Concurrent;
                    currentOrder = Ordering.Before;
                    i2++;
                }
            }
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

        internal override SortedEntries SortedVersions => new(Node, Version);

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

        // Versions enumerates in hash order, so the address-ordered view that Compare needs is built
        // on first use and cached. The instance is immutable, so a racing rebuild yields the same array.
        [NonSerialized]
        private volatile KeyValuePair<UniqueAddress, long>[] _sortedVersions;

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

        internal override SortedEntries SortedVersions => new(_sortedVersions ??= SortByNode(Versions));

        private static KeyValuePair<UniqueAddress, long>[] SortByNode(ImmutableDictionary<UniqueAddress, long> versions)
        {
            var sorted = versions.ToArray();
            if (sorted.Length > 1)
                Array.Sort(sorted, static (x, y) => CompareNodes(x.Key, y.Key));
            return sorted;
        }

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
            // A public MultiVersionVector constructor can also represent a single entry.
            if (Versions.Count == 1)
                return base.GetHashCode();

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

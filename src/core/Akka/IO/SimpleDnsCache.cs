//-----------------------------------------------------------------------
// <copyright file="SimpleDnsCache.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using Akka.Util;

namespace Akka.IO
{
    /// <summary>
    /// Interface for DNS caches that support periodic cleanup of expired entries.
    /// </summary>
    internal interface IPeriodicCacheCleanup
    {
        /// <summary>
        /// Cleans up expired entries from the cache.
        /// </summary>
        void CleanUp();
    }

    /// <summary>
    /// A simple in-memory DNS cache that stores resolved DNS entries with TTL-based expiration.
    /// </summary>
    public class SimpleDnsCache : DnsBase, IPeriodicCacheCleanup
    {
        private readonly AtomicReference<Cache> _cache;
        private readonly long _ticksBase;

        /// <summary>
        /// Initializes a new instance of the SimpleDnsCache.
        /// </summary>
        public SimpleDnsCache()
        {
            _cache = new AtomicReference<Cache>(new Cache(new SortedSet<ExpiryEntry>(ExpiryEntryComparer.Instance), new Dictionary<string, CacheEntry>(), Clock));
            _ticksBase = DateTime.Now.Ticks;
        }

        /// <summary>
        /// Gets a cached DNS resolution result for the specified hostname.
        /// </summary>
        /// <param name="name">The hostname to lookup in the cache.</param>
        /// <returns>The cached DNS resolution result, or null if not found or expired.</returns>
        public override Dns.Resolved Cached(string name)
        {
            return _cache.Value.Get(name);
        }

        /// <summary>
        /// Gets the current clock time in milliseconds since cache initialization.
        /// </summary>
        /// <returns>The current clock time in milliseconds.</returns>
        protected virtual long Clock()
        {
            var now = DateTime.Now.Ticks;
            return now - _ticksBase < 0
                ? 0
                : (now - _ticksBase) / 10000;
        }

        /// <summary>
        /// Adds a resolved DNS entry to the cache with the specified TTL.
        /// </summary>
        /// <param name="r">The resolved DNS entry to add to the cache.</param>
        /// <param name="ttl">Time-to-live in milliseconds for the entry.</param>
        internal void Put(Dns.Resolved r, long ttl)
        {
            var c = _cache.Value;
            if (!_cache.CompareAndSet(c, c.Put(r, ttl)))
                Put(r, ttl);
        }

        /// <summary>
        /// Cleans up expired entries from the cache.
        /// </summary>
        public void CleanUp()
        {
            var c = _cache.Value;
            if (!_cache.CompareAndSet(c, c.Cleanup()))
                CleanUp();
        }

#nullable enable
        private sealed class Cache
        {
            private readonly SortedSet<ExpiryEntry> _queue;
            private readonly Dictionary<string, CacheEntry> _cache;
            private readonly Func<long> _clock;

            public Cache(SortedSet<ExpiryEntry> queue, Dictionary<string, CacheEntry> cache, Func<long> clock)
            {
                _queue = queue;
                _cache = cache;
                _clock = clock;
            }

            public Dns.Resolved? Get(string name)
            {
                if (_cache.TryGetValue(name, out var e) && e.IsValid(_clock()))
                    return e.Answer;
                return null;
            }

            public Cache Put(Dns.Resolved answer, long ttl)
            {
                var until = _clock() + ttl;

                var cache = new Dictionary<string, CacheEntry>(_cache);

                cache[answer.Name] = new CacheEntry(answer, until);

                return new Cache(
                    queue: new SortedSet<ExpiryEntry>(_queue, ExpiryEntryComparer.Instance) { new(answer.Name, until) },
                    cache: cache,
                    clock: _clock); 
            }

            public Cache Cleanup()
            {
                // copy-on-write: this instance is published and read concurrently through Get, and a lost
                // CompareAndSet retries Cleanup on another instance, so never mutate this one's collections
                var now = _clock();
                if (_queue.Min is not { } earliest || earliest.IsValid(now))
                    return this; // nothing has expired

                var queue = new SortedSet<ExpiryEntry>(_queue, ExpiryEntryComparer.Instance);
                Dictionary<string, CacheEntry>? cache = null;
                while (queue.Min is { } expired && !expired.IsValid(now))
                {
                    queue.Remove(expired);

                    // the name may have been re-Put since this expiry entry was queued
                    if (_cache.TryGetValue(expired.Name, out var cacheEntry) && !cacheEntry.IsValid(now))
                    {
                        cache ??= new Dictionary<string, CacheEntry>(_cache);
                        cache.Remove(expired.Name);
                    }
                }

                // keep the unexpired expiry entries, or their names would never be swept out
                return new Cache(queue, cache ?? _cache, _clock);
            }
        }
#nullable restore

        class CacheEntry
        {
            public CacheEntry(Dns.Resolved answer, long until)
            {
                Answer = answer;
                Until = until;
            }

            public Dns.Resolved Answer { get; private set; }
            public long Until { get; private set; }

            public bool IsValid(long clock)
            {
                return clock < Until;
            }
        }

        class ExpiryEntry 
        {
            public ExpiryEntry(string name, long until)
            {
                Name = name;
                Until = until;
            }

            public string Name { get; private set; }
            public long Until { get; private set; }

            public bool IsValid(long clock)
            {
                return clock < Until;
            }
        }

        class ExpiryEntryComparer : IComparer<ExpiryEntry>
        {
            public static readonly ExpiryEntryComparer Instance = new();

            /// <inheritdoc/>
            public int Compare(ExpiryEntry x, ExpiryEntry y)
            {
                // tie-break on the name: a SortedSet drops elements that compare equal, so two names
                // expiring at the same instant would otherwise keep only one of them in the expiry queue
                var byUntil = x.Until.CompareTo(y.Until);
                return byUntil != 0 ? byUntil : string.CompareOrdinal(x.Name, y.Name);
            }
        }
    }
}

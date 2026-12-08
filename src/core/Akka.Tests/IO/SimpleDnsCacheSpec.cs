//-----------------------------------------------------------------------
// <copyright file="SimpleDnsCacheSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Akka.IO;
using Akka.TestKit;
using Xunit;

namespace Akka.Tests.IO
{

    public class SimpleDnsCacheSpec
    {
        private class SimpleDnsCacheTestDouble : SimpleDnsCache
        {
            private readonly AtomicReference<long> _clock;

            public SimpleDnsCacheTestDouble(AtomicReference<long> clock)
            {
                _clock = clock;
            }

            protected override long Clock()
            {
                return _clock.Value;
            }
        }

        [Fact]
        public async Task Cache_should_not_reply_with_expired_but_not_yet_swept_out_entries()
        {
            var localClock = new AtomicReference<long>(0);
            var cache = new SimpleDnsCacheTestDouble(localClock);
            var hostEntry = await System.Net.Dns.GetHostEntryAsync("127.0.0.1");
            var cacheEntry = Dns.Resolved.Create("test.local", hostEntry.AddressList);
            cache.Put(cacheEntry, 5000);

            cache.Cached("test.local").ShouldBe(cacheEntry);
            localClock.CompareAndSet(0, 4999);
            cache.Cached("test.local").ShouldBe(cacheEntry);
            localClock.CompareAndSet(4999, 5000);
            cache.Cached("test.local").ShouldBe(null);

        }

        [Fact]
        public async Task Cache_should_sweep_out_expired_entries_on_cleanup()
        {
            var localClock = new AtomicReference<long>(0);
            var cache = new SimpleDnsCacheTestDouble(localClock);
            var hostEntry = await System.Net.Dns.GetHostEntryAsync("127.0.0.1");
            var cacheEntry = Dns.Resolved.Create("test.local", hostEntry.AddressList);
            cache.Put(cacheEntry, 5000);

            cache.Cached("test.local").ShouldBe(cacheEntry);
            localClock.CompareAndSet(0, 5000);
            cache.Cached("test.local").ShouldBe(null);
            localClock.CompareAndSet(5000, 0);
            cache.Cached("test.local").ShouldBe(cacheEntry);
            localClock.CompareAndSet(0, 5000);
            cache.CleanUp();
            cache.Cached("test.local").ShouldBe(null);
            localClock.CompareAndSet(5000, 0);
            cache.Cached("test.local").ShouldBe(null);
           
        }

        [Fact]
        public async Task Cache_should_be_updated_with_the_latest_resolved()
        {
            var localClock = new AtomicReference<long>(0);
            var cache = new SimpleDnsCacheTestDouble(localClock);
            var hostEntry = await System.Net.Dns.GetHostEntryAsync("127.0.0.1");
            var cacheEntryOne = Dns.Resolved.Create("test.local", hostEntry.AddressList);
            var cacheEntryTwo = Dns.Resolved.Create("test.local", hostEntry.AddressList);
            long ttl = 500;
            cache.Put(cacheEntryOne, ttl);
            cache.Cached("test.local").ShouldBe(cacheEntryOne);
            cache.Put(cacheEntryTwo, ttl);
            cache.Cached("test.local").ShouldBe(cacheEntryTwo);
        }

        [Fact(DisplayName = "Should_SweepOutEntriesThatExpireLater_When_CleanupRunsMoreThanOnce")]
        public async Task Should_SweepOutEntriesThatExpireLater_When_CleanupRunsMoreThanOnce()
        {
            var localClock = new AtomicReference<long>(0);
            var cache = new SimpleDnsCacheTestDouble(localClock);
            var hostEntry = await System.Net.Dns.GetHostEntryAsync("127.0.0.1");
            var shortLived = Dns.Resolved.Create("short.local", hostEntry.AddressList);
            var longLived = Dns.Resolved.Create("long.local", hostEntry.AddressList);
            cache.Put(shortLived, 1000);
            cache.Put(longLived, 5000);

            // first sweep only expires short.local; long.local must stay queued for a later sweep
            localClock.Value = 1000;
            cache.CleanUp();
            localClock.Value = 0;
            cache.Cached("short.local").ShouldBe(null);
            cache.Cached("long.local").ShouldBe(longLived);

            localClock.Value = 5000;
            cache.CleanUp();
            // winding the clock back shows whether the entry was swept out or merely reads as expired
            localClock.Value = 0;
            cache.Cached("long.local").ShouldBe(null);
        }

        [Fact(DisplayName = "Should_SweepOutEveryEntry_When_EntriesExpireAtTheSameTime")]
        public async Task Should_SweepOutEveryEntry_When_EntriesExpireAtTheSameTime()
        {
            var localClock = new AtomicReference<long>(0);
            var cache = new SimpleDnsCacheTestDouble(localClock);
            var hostEntry = await System.Net.Dns.GetHostEntryAsync("127.0.0.1");
            var first = Dns.Resolved.Create("first.local", hostEntry.AddressList);
            var second = Dns.Resolved.Create("second.local", hostEntry.AddressList);
            cache.Put(first, 5000);
            cache.Put(second, 5000);

            localClock.Value = 5000;
            cache.CleanUp();
            localClock.Value = 0;
            cache.Cached("first.local").ShouldBe(null);
            cache.Cached("second.local").ShouldBe(null);
        }

        [Fact(DisplayName = "Should_KeepServingCachedEntries_When_CleanupRunsConcurrentlyWithLookups")]
        public async Task Should_KeepServingCachedEntries_When_CleanupRunsConcurrentlyWithLookups()
        {
            var localClock = new AtomicReference<long>(0);
            var cache = new SimpleDnsCacheTestDouble(localClock);
            var hostEntry = await System.Net.Dns.GetHostEntryAsync("127.0.0.1");
            var stable = Dns.Resolved.Create("stable.local", hostEntry.AddressList);
            cache.Put(stable, long.MaxValue / 2);

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            var writer = Task.Run(() =>
            {
                // keep putting entries that are already expired and sweeping them out
                var i = 0;
                while (!cts.IsCancellationRequested)
                {
                    cache.Put(Dns.Resolved.Create($"transient-{i++}.local", hostEntry.AddressList), 0);
                    cache.CleanUp();
                }
            });
            var reader = Task.Run(() =>
            {
                while (!cts.IsCancellationRequested)
                    cache.Cached("stable.local").ShouldBe(stable);
            });

            await Task.WhenAll(writer, reader).WaitAsync(TimeSpan.FromSeconds(10));
        }


        //This version was replaced with a new version which is restricted to reference types, 
        //therefore we use the old version here.
        private class AtomicReference<T>
        {
            /// <summary>
            /// Sets the initial value of this <see cref="AtomicReference{T}"/> to <paramref name="originalValue"/>.
            /// </summary>
            public AtomicReference(T originalValue)
            {
                atomicValue = originalValue;
            }

            /// <summary>
            /// Default constructor
            /// </summary>
            public AtomicReference()
            {
                atomicValue = default(T);
            }

            // ReSharper disable once InconsistentNaming
            protected T atomicValue;

            /// <summary>
            /// The current value of this <see cref="AtomicReference{T}"/>
            /// </summary>
            public T Value
            {
                get
                {
                    Interlocked.MemoryBarrier();
                    return atomicValue;
                }
                set
                {
                    Interlocked.MemoryBarrier();
                    atomicValue = value;
                    Interlocked.MemoryBarrier();
                }
            }

            /// <summary>
            /// If <see cref="Value"/> equals <paramref name="expected"/>, then set the Value to
            /// <paramref name="newValue"/>.
            /// </summary>
            /// <returns><c>true</c> if <paramref name="newValue"/> was set</returns>
            public bool CompareAndSet(T expected, T newValue)
            {
                //special handling for null values
                if (Value == null)
                {
                    if (expected == null)
                    {
                        Value = newValue;
                        return true;
                    }
                    return false;
                }

                if (Value.Equals(expected))
                {
                    Value = newValue;
                    return true;
                }
                return false;
            }

            #region Conversion operators

            /// <summary>
            /// Implicit conversion operator = automatically casts the <see cref="AtomicReference{T}"/> to an instance of <typeparamref name="T"/>.
            /// </summary>
            public static implicit operator T(AtomicReference<T> aRef)
            {
                return aRef.Value;
            }

            /// <summary>
            /// Implicit conversion operator = allows us to cast any type directly into a <see cref="AtomicReference{T}"/> instance.
            /// </summary>
            /// <param name="newValue"></param>
            /// <returns></returns>
            public static implicit operator AtomicReference<T>(T newValue)
            {
                return new AtomicReference<T>(newValue);
            }

            #endregion
        }
    }
}

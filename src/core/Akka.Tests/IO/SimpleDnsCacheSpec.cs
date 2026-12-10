//-----------------------------------------------------------------------
// <copyright file="SimpleDnsCacheSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Akka.IO;
using Xunit;
using IPAddress = System.Net.IPAddress;

namespace Akka.Tests.IO
{
    public class SimpleDnsCacheSpec
    {
        private sealed class SimpleDnsCacheTestDouble : SimpleDnsCache
        {
            public long Now { get; set; }

            protected override long Clock() => Now;
            }

        [Fact]
        public void Cache_should_not_reply_with_expired_but_not_yet_swept_out_entries()
            {
            var cache = new SimpleDnsCacheTestDouble();
            var entry = Resolved("test.local");
            cache.Put(entry, 5000);

            cache.Now = 4999;
            Assert.Same(entry, cache.Cached(entry.Name));
            cache.Now = 5000;
            Assert.Null(cache.Cached(entry.Name));
        }

        [Theory(DisplayName = "Should_SweepEveryExpiredRecord_When_EntriesExpireTogetherOrInDifferentSweeps")]
        [InlineData(1000)]
        [InlineData(5000)]
        public void Should_SweepEveryExpiredRecord_When_EntriesExpireTogetherOrInDifferentSweeps(int secondExpiry)
        {
            var cache = new SimpleDnsCacheTestDouble();
            var first = Resolved("first.local");
            var second = Resolved("second.local");
            cache.Put(first, 1000);
            cache.Put(second, secondExpiry);

            cache.Now = 1000;
            cache.CleanUp();
            // Rewind the test clock to distinguish physical removal from a lookup that filters expired records.
            cache.Now = 0;
            Assert.Null(cache.Cached(first.Name));
            Assert.Same(secondExpiry == 1000 ? null : second, cache.Cached(second.Name));

            cache.Now = secondExpiry;
            cache.CleanUp();
            cache.Now = 0;
            Assert.Null(cache.Cached(second.Name));
        }

        [Fact]
        public void Cache_should_be_updated_with_the_latest_resolved()
        {
            var cache = new SimpleDnsCacheTestDouble();
            var first = Resolved("test.local");
            var second = Dns.Resolved.Create(first.Name, new[] { IPAddress.IPv6Loopback });
            cache.Put(first, 1000);
            cache.Put(second, 5000);

            cache.Now = 1000;
            cache.CleanUp();
            Assert.Same(second, cache.Cached(second.Name));
        }

        [Fact(DisplayName = "Should_KeepServingCachedEntries_When_CleanupRunsConcurrentlyWithLookups")]
        public async Task Should_KeepServingCachedEntries_When_CleanupRunsConcurrentlyWithLookups()
        {
            var cache = new SimpleDnsCacheTestDouble();
            var stable = Resolved("stable.local");
            cache.Put(stable, 1000);

            using var stopReader = new CancellationTokenSource();
            var readerStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reader = Task.Run(() =>
            {
                readerStarted.SetResult();
                while (!stopReader.IsCancellationRequested)
                    Assert.Same(stable, cache.Cached(stable.Name));
            });

            try
            {
                await readerStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));
                for (var i = 0; i < 2000; i++)
                {
                    cache.Put(Resolved($"transient-{i}.local"), 0);
                    cache.CleanUp();
                }
            }
            finally
            {
                stopReader.Cancel();
                await reader.WaitAsync(TimeSpan.FromSeconds(5));
            }
        }

        private static Dns.Resolved Resolved(string name) => Dns.Resolved.Create(name, new[] { IPAddress.Loopback });
                }
            }

//-----------------------------------------------------------------------
// <copyright file="TestBarrierSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Xunit;

namespace Akka.TestKit.Tests
{
    public sealed class TestBarrierSpec : AkkaSpec
    {
        private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(100);

        public TestBarrierSpec(ITestOutputHelper output) : base(output)
        {
        }

        [Fact]
        public void Await_without_timeout_should_throw_after_the_default_timeout()
        {
            var barrier = new TestBarrier(this, 2, ShortTimeout);
            Assert.Throws<TimeoutException>(() => barrier.Await());
        }

        [Fact]
        public async Task Await_should_throw_on_timeout_and_leave_the_barrier_usable()
        {
            var barrier = CreateTestBarrier(2);
            Assert.Throws<TimeoutException>(() => barrier.Await(ShortTimeout));

            // The timed-out participant must not count towards the next attempt.
            var other = Task.Run(() => barrier.Await());
            barrier.Await();
            await other;
        }
    }
}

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
    public class TestBarrierSpec : AkkaSpec
    {
        private static readonly TimeSpan ShortTimeout = TimeSpan.FromMilliseconds(100);

        [Fact]
        public void Await_should_throw_when_not_all_participants_arrive()
        {
            var barrier = CreateTestBarrier(2);
            Assert.Throws<TimeoutException>(() => barrier.Await(ShortTimeout));
        }

        [Fact]
        public void Await_without_timeout_should_throw_after_the_default_timeout()
        {
            var barrier = new TestBarrier(this, 2, ShortTimeout);
            Assert.Throws<TimeoutException>(() => barrier.Await());
        }

        [Fact]
        public async Task Await_should_return_when_all_participants_arrive()
        {
            var barrier = CreateTestBarrier(2);
            var other = Task.Run(() => barrier.Await());
            barrier.Await();
            await other;
        }

        [Fact]
        public async Task Barrier_should_be_usable_again_after_a_timeout()
        {
            var barrier = CreateTestBarrier(2);
            Assert.Throws<TimeoutException>(() => barrier.Await(ShortTimeout));

            var other = Task.Run(() => barrier.Await());
            barrier.Await();
            await other;
        }
    }
}

//-----------------------------------------------------------------------
// <copyright file="AwaitAssertTests.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;
using Xunit.Sdk;
using static FluentAssertions.FluentActions;

namespace Akka.TestKit.Tests.TestKitBaseTests
{
    public class AwaitAssertTests : TestKit.Xunit.TestKit
    {
        public AwaitAssertTests() : base("akka.test.timefactor=2")
        {
        }

        [Fact]
        public async Task AwaitAssertAsync_must_not_throw_any_exception_when_assertion_is_valid()
        {
            await AwaitAssertAsync(() => Assert.Equal("foo", "foo"));
        }

        [Fact]
        public async Task AwaitAssertAsync_with_async_delegate_must_not_throw_any_exception_when_assertion_is_valid()
        {
            await AwaitAssertAsync(() =>
            {
                Assert.Equal("foo", "foo");
                return Task.CompletedTask;
            });
        }

        [Fact]
        public async Task AwaitAssertAsync_must_throw_exception_when_assertion_is_invalid()
        {
            await Awaiting(async () =>
                    await AwaitAssertAsync(() => Assert.Equal("foo", "bar"), TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(300)))
                .Should().ThrowAsync<EqualException>();
        }
        
        [Fact]
        public async Task AwaitAssertAsync_with_async_delegate_must_throw_exception_when_assertion_is_invalid()
        {
            await Awaiting(async () => await AwaitAssertAsync(() =>
                {
                    Assert.Equal("foo", "bar");
                    return Task.CompletedTask;
                }, TimeSpan.FromMilliseconds(500), TimeSpan.FromMilliseconds(300)))
                .Should().ThrowAsync<EqualException>();
        }

        [Fact]
        public async Task AwaitAssertAsync_must_wait_between_attempts_until_the_timeout()
        {
            // Whether the last wait ends early depends on the timer resolution, so try different timeouts
            for (var timeout = 40; timeout < 56; timeout++)
            {
                var attempts = 0;
                await Awaiting(async () => await AwaitAssertAsync(() =>
                    {
                        attempts++;
                        Assert.Equal("foo", "bar");
                    }, TimeSpan.FromMilliseconds(timeout / 2.0), TimeSpan.FromMilliseconds(20)))
                    .Should().ThrowAsync<EqualException>();
                attempts.Should().BeLessOrEqualTo(10);
            }
        }

        [Fact]
        public async Task AwaitAssertAsync_with_async_delegate_must_wait_between_attempts_until_the_timeout()
        {
            // Whether the last wait ends early depends on the timer resolution, so try different timeouts
            for (var timeout = 40; timeout < 56; timeout++)
            {
                var attempts = 0;
                await Awaiting(async () => await AwaitAssertAsync(() =>
                    {
                        attempts++;
                        Assert.Equal("foo", "bar");
                        return Task.CompletedTask;
                    }, TimeSpan.FromMilliseconds(timeout / 2.0), TimeSpan.FromMilliseconds(20)))
                    .Should().ThrowAsync<EqualException>();
                attempts.Should().BeLessOrEqualTo(10);
            }
        }
    }
}


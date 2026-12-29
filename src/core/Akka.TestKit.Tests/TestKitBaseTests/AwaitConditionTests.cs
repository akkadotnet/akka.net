//-----------------------------------------------------------------------
// <copyright file="AwaitConditionTests.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Threading.Tasks;
using FluentAssertions;
using Xunit;

namespace Akka.TestKit.Tests.TestKitBaseTests
{
    public sealed class AwaitConditionTests : TestKit.Xunit.TestKit
    {
        [Fact]
        public async Task AwaitConditionNoThrowAsync_must_wait_between_checks_until_the_timeout()
        {
            // Whether the last wait ends early depends on the timer resolution, so try different timeouts
            for (var timeout = 40; timeout < 56; timeout++)
            {
                var checks = 0;
                var fulfilled = await AwaitConditionNoThrowAsync(() =>
                    {
                        checks++;
                        return Task.FromResult(false);
                    }, TimeSpan.FromMilliseconds(timeout), TimeSpan.FromMilliseconds(20));

                fulfilled.Should().BeFalse();
                checks.Should().BeLessOrEqualTo(10);
            }
        }
    }
}

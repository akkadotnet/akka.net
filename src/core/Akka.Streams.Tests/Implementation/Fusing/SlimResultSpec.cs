//-----------------------------------------------------------------------
// <copyright file="SlimResultSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Akka.Streams.Implementation;
using Akka.Streams.Implementation.Fusing;
using FluentAssertions;
using Xunit;

namespace Akka.Streams.Tests.Implementation.Fusing;

public class SlimResultSpec
{
    [Fact]
    public void SlimResult_must_hold_the_value_of_a_successful_task()
    {
        var result = SlimResult<int>.FromValueTask(new ValueTask<int>(42));

        result.IsSuccess().Should().BeTrue();
        result.IsDone().Should().BeTrue();
        result.Result.Should().Be(42);
    }

    [Fact]
    public void SlimResult_must_treat_a_cancelled_task_as_an_error()
    {
        var result = SlimResult<int>.FromValueTask(ValueTask.FromCanceled<int>(new CancellationToken(true)));

        result.IsSuccess().Should().BeFalse();
        result.IsDone().Should().BeTrue();
        result.Error.Should().BeAssignableTo<OperationCanceledException>();
    }

    [Fact]
    public void SlimResult_must_hold_the_original_exception_of_a_failed_task()
    {
        var error = new InvalidOperationException("failed");

        SlimResult<int>.FromValueTask(ValueTask.FromException<int>(error)).Error.Should().BeSameAs(error);
    }

    [Fact]
    public void SlimResult_must_treat_a_null_value_as_an_error()
    {
        var result = SlimResult<string>.FromValueTask(new ValueTask<string>((string)null));

        result.IsSuccess().Should().BeFalse();
        result.Error.Message.Should().StartWith(ReactiveStreamsCompliance.ElementMustNotBeNullMsg);
    }

    [Fact]
    public void SlimResult_must_reject_an_unfinished_task_and_a_null_error()
    {
        var pending = new TaskCompletionSource<int>();

        FluentActions.Invoking(() => SlimResult<int>.FromValueTask(new ValueTask<int>(pending.Task))).Should().Throw<ArgumentException>();
        FluentActions.Invoking(() => SlimResult<int>.ForError(null)).Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void SlimResult_NotYetReady_must_be_neither_done_nor_successful()
    {
        SlimResult<int>.NotYetReady.IsDone().Should().BeFalse();
        SlimResult<int>.NotYetReady.IsSuccess().Should().BeFalse();
    }
}

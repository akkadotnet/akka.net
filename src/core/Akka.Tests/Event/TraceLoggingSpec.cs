//-----------------------------------------------------------------------
// <copyright file="TraceLoggingSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Akka.Event;
using Akka.TestKit;
using Xunit;

namespace Akka.Tests.Event;

public sealed class TraceLoggingSpec : AkkaSpec
{
    public TraceLoggingSpec(ITestOutputHelper output)
        : base("akka.loglevel = TRACE\nakka.stdout-loglevel = TRACE", output)
    {
    }

    [Fact(DisplayName = "Trace preserves structured arguments, context and cause and leaves Debug enabled")]
    public async Task Should_PublishStructuredEvent_When_TraceIsEnabled()
    {
        var log = Logging.GetLogger(Sys, this).WithContext("request", "abc123");
        Assert.True(log.IsEnabled(LogLevel.TraceLevel));
        Assert.True(log.IsDebugEnabled);
        Sys.EventStream.Subscribe(TestActor, typeof(TraceLogEvent));
        var cause = new InvalidOperationException("failure");
        log.Trace(cause, "Received {Count} items", 42);
        var trace = await ExpectMsgAsync<TraceLogEvent>(TimeSpan.FromSeconds(3));
        Assert.Equal(Logging.LogLevelFor<TraceLogEvent>(), trace.LogLevel());
        Assert.Equal("TRACE", trace.LogLevel().StringFor());
        Assert.Same(cause, trace.Cause);
        Assert.Equal("Received {Count} items", Assert.IsAssignableFrom<LogMessage>(trace.Message).Format);
        var rendered = trace.ToString();
        Assert.Contains("[TRACE]", rendered);
        Assert.Contains("abc123", rendered);
        Assert.Contains("Received 42 items", rendered);
    }

    [Fact(DisplayName = "TestKit matches trace events by level and by message")]
    public async Task Should_MatchTraceEvents_When_Filtering()
    {
        var log = Logging.GetLogger(Sys, this);
        await EventFilter.Trace(message: "trace only").ExpectOneAsync(() =>
        {
            log.Trace("unrelated");
            log.Trace("trace only");
            return Task.CompletedTask;
        });
        await EventFilter.ForLogLevel(LogLevel.TraceLevel, new Regex("^item 1$")).ExpectOneAsync(() =>
        {
            log.Trace("item {0}", new object[] { 1 });
            return Task.CompletedTask;
        });
    }
}

public sealed class TraceAdapterSpec
{
    [Fact(DisplayName = "Switching from Trace to Debug stops trace message allocations")]
    public void Should_SkipTrace_When_ThresholdChangesToDebug()
    {
        var bus = new LoggingBus();
        bus.SetLogLevel(LogLevel.TraceLevel);
        var log = Logging.GetLogger(bus, this);
        Assert.True(log.IsTraceEnabled());
        bus.SetLogLevel(LogLevel.DebugLevel);
        Assert.False(log.IsTraceEnabled());

        log.Trace("item {0}", 1);
        var before = GC.GetAllocatedBytesForCurrentThread();
        log.Trace("item {0}", 42);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.Equal(0, allocated);
    }

    [Fact(DisplayName = "Adapters without trace support never receive a trace event")]
    public void Should_SkipTrace_When_AdapterOnlySupportsLegacyLevels()
    {
        var log = new LegacyAdapter();
        Assert.False(log.IsEnabled(LogLevel.TraceLevel));
        log.Debug("supported");
        log.Trace("ignored");
        log.WithContext("id", 1).Trace("ignored {0}", 1);
        Assert.Equal(LogLevel.DebugLevel, Assert.Single(log.Received));
    }

    private sealed class LegacyAdapter() : LoggingAdapterBase(DefaultLogMessageFormatter.Instance)
    {
        public List<LogLevel> Received { get; } = [];

        public override bool IsDebugEnabled => true;
        public override bool IsInfoEnabled => true;
        public override bool IsWarningEnabled => true;
        public override bool IsErrorEnabled => true;

        protected override void NotifyLog(LogLevel logLevel, object message, Exception? cause = null)
            => Received.Add(logLevel);
    }
}

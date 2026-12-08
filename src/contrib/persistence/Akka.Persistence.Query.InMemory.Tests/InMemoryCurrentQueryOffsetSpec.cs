//-----------------------------------------------------------------------
// <copyright file="InMemoryCurrentQueryOffsetSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Persistence.TCK.Query;
using Akka.Streams;
using Akka.Streams.Dsl;
using FluentAssertions;
using Xunit;

namespace Akka.Persistence.Query.InMemory.Tests
{
    /// <summary>
    /// Offset handling of the in-memory current queries: they replay in batches of at most
    /// <c>max-buffer-size</c> events, must stop only after the last stored event, and must treat a
    /// resume offset as exclusive.
    /// </summary>
    public sealed class InMemoryCurrentQueryOffsetSpec : Akka.TestKit.Xunit.TestKit
    {
        private const int MaxBufferSize = 4;
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

        private sealed class Writer : UntypedPersistentActor
        {
            public Writer(string pid) => PersistenceId = pid;

            public override string PersistenceId { get; }

            protected override void OnRecover(object message)
            {
            }

            protected override void OnCommand(object message)
            {
                if (message is string s)
                {
                    var sender = Sender;
                    Persist(s, e => sender.Tell($"{e}-done"));
                }
            }
        }

        private static Config Config() => ConfigurationFactory.ParseString(
                $$"""
                akka.loglevel = INFO
                akka.persistence.query.journal.inmem.max-buffer-size = {{MaxBufferSize}}
                akka.persistence.journal.inmem {
                    event-adapters {
                      color-tagger  = "{{typeof(ColorFruitTagger).FullName}}, {{typeof(ColorFruitTagger).Assembly.GetName().Name}}"
                    }
                    event-adapter-bindings = {
                      "System.String" = color-tagger
                    }
                }
                """)
            .WithFallback(InMemoryPersistenceSpecConfig.Config);

        private readonly InMemoryReadJournal _journal;

        public InMemoryCurrentQueryOffsetSpec(ITestOutputHelper output)
            : base(Config(), nameof(InMemoryCurrentQueryOffsetSpec), output)
        {
            InMemoryPersistenceSpecConfig.EnsureThreadPoolWarmed();
            _journal = Sys.ReadJournalFor<InMemoryReadJournal>(InMemoryReadJournal.Identifier);
        }

        private async Task<string[]> WriteGreenEvents(int count)
        {
            var writer = Sys.ActorOf(Props.Create(() => new Writer("green-writer")));
            var events = Enumerable.Range(1, count).Select(i => $"green-{i}").ToArray();
            foreach (var e in events)
            {
                writer.Tell(e, TestActor);
                await ExpectMsgAsync($"{e}-done", TimeSpan.FromSeconds(5));
            }

            return events;
        }

        private async Task<string[]> Run(Source<EventEnvelope, NotUsed> source)
        {
            var events = await source.Select(e => (string)e.Event)
                .RunWith(Sink.Seq<string>(), Sys.Materializer())
                .WaitAsync(Timeout);
            return events.ToArray();
        }

        [Theory(DisplayName = "Should_emit_every_event_When_CurrentEventsByTag_replays_in_batches")]
        [InlineData(1)]
        [InlineData(MaxBufferSize - 1)]
        [InlineData(MaxBufferSize)]
        [InlineData(MaxBufferSize + 1)]
        [InlineData(2 * MaxBufferSize)]
        [InlineData(2 * MaxBufferSize + 1)]
        public async Task Should_emit_every_event_When_CurrentEventsByTag_replays_in_batches(int count)
        {
            var written = await WriteGreenEvents(count);

            var events = await Run(_journal.CurrentEventsByTag("green", NoOffset.Instance));

            events.Should().Equal(written);
        }

        [Theory(DisplayName = "Should_emit_every_event_When_CurrentAllEvents_replays_in_batches")]
        [InlineData(1)]
        [InlineData(MaxBufferSize - 1)]
        [InlineData(MaxBufferSize)]
        [InlineData(MaxBufferSize + 1)]
        [InlineData(2 * MaxBufferSize)]
        [InlineData(2 * MaxBufferSize + 1)]
        public async Task Should_emit_every_event_When_CurrentAllEvents_replays_in_batches(int count)
        {
            var written = await WriteGreenEvents(count);

            var events = await Run(_journal.CurrentAllEvents(NoOffset.Instance));

            events.Should().Equal(written);
        }

        [Fact(DisplayName = "Should_complete_empty_When_current_queries_run_on_an_empty_journal")]
        public async Task Should_complete_empty_When_current_queries_run_on_an_empty_journal()
        {
            (await Run(_journal.CurrentEventsByTag("green", NoOffset.Instance))).Should().BeEmpty();
            (await Run(_journal.CurrentAllEvents(NoOffset.Instance))).Should().BeEmpty();
        }

        [Fact(DisplayName = "Should_not_emit_first_event_again_When_CurrentEventsByTag_resumes_from_its_offset")]
        public async Task Should_not_emit_first_event_again_When_CurrentEventsByTag_resumes_from_its_offset()
        {
            var written = await WriteGreenEvents(5);
            var first = (await _journal.CurrentEventsByTag("green", NoOffset.Instance).Take(1)
                .RunWith(Sink.Seq<EventEnvelope>(), Sys.Materializer())
                .WaitAsync(Timeout)).Single();
            first.Offset.Should().Be(new Sequence(0));

            var resumed = await Run(_journal.CurrentEventsByTag("green", first.Offset));

            resumed.Should().Equal(written.Skip(1));
        }

        [Fact(DisplayName = "Should_not_emit_first_event_again_When_CurrentAllEvents_resumes_from_its_offset")]
        public async Task Should_not_emit_first_event_again_When_CurrentAllEvents_resumes_from_its_offset()
        {
            var written = await WriteGreenEvents(5);
            var first = (await _journal.CurrentAllEvents(NoOffset.Instance).Take(1)
                .RunWith(Sink.Seq<EventEnvelope>(), Sys.Materializer())
                .WaitAsync(Timeout)).Single();
            first.Offset.Should().Be(new Sequence(0));

            var resumed = await Run(_journal.CurrentAllEvents(first.Offset));

            resumed.Should().Equal(written.Skip(1));
        }
    }
}

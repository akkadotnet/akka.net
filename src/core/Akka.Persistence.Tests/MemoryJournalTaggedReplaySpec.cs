//-----------------------------------------------------------------------
// <copyright file="MemoryJournalTaggedReplaySpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System.Collections.Generic;
using Akka.Actor;
using Akka.Persistence.Journal;
using Xunit;

namespace Akka.Persistence.Tests
{
    /// <summary>
    /// The in-memory journal keeps the <see cref="Tagged"/> wrapper so tag queries work,
    /// but recovery must hand the persistent actor the event itself, as the SQL journals do.
    /// </summary>
    public class MemoryJournalTaggedReplaySpec : PersistenceSpec
    {
        private sealed class GetRecovered
        {
            public static readonly GetRecovered Instance = new();
            private GetRecovered() { }
        }

        private sealed class TaggingActor : ReceivePersistentActor
        {
            private readonly List<object> _recovered = new();

            public TaggingActor(string persistenceId)
            {
                PersistenceId = persistenceId;

                Recover<string>(evt => _recovered.Add(evt));
                Recover<Tagged>(tagged => _recovered.Add(tagged));

                Command<string>(evt => Persist(new Tagged(evt, new[] { "tag-a" }), _ => Sender.Tell(evt)));
                Command<GetRecovered>(_ => Sender.Tell(_recovered.ToArray()));
            }

            public override string PersistenceId { get; }
        }

        public MemoryJournalTaggedReplaySpec(ITestOutputHelper output)
            : base(Configuration("MemoryJournalTaggedReplaySpec", serialization: "off"), output)
        {
        }

        [Fact]
        public void Recovery_should_replay_the_event_without_its_Tagged_wrapper()
        {
            var writer = Sys.ActorOf(Props.Create(() => new TaggingActor("tagged-replay-1")));
            writer.Tell("evt-1");
            ExpectMsg("evt-1");
            writer.Tell("evt-2");
            ExpectMsg("evt-2");
            Watch(writer);
            Sys.Stop(writer);
            ExpectTerminated(writer);

            var reader = Sys.ActorOf(Props.Create(() => new TaggingActor("tagged-replay-1")));
            reader.Tell(GetRecovered.Instance);
            var recovered = ExpectMsg<object[]>();

            Assert.Equal(new object[] { "evt-1", "evt-2" }, recovered);
        }
    }
}

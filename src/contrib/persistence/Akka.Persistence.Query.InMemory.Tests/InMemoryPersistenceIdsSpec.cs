//-----------------------------------------------------------------------
// <copyright file="InMemoryPersistenceIdsSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Persistence.TCK.Query;
using Akka.Streams.TestKit;
using Xunit;

namespace Akka.Persistence.Query.InMemory.Tests
{
    public class InMemoryPersistenceIdsSpec : PersistenceIdsSpec
    {
        private static Config Config() => ConfigurationFactory.ParseString(@"
            akka.loglevel = INFO")
            .WithFallback(InMemoryPersistenceSpecConfig.Config);


        public InMemoryPersistenceIdsSpec(ITestOutputHelper output) : base(Config(), nameof(InMemoryPersistenceIdsSpec), output)
        {
            InMemoryPersistenceSpecConfig.EnsureThreadPoolWarmed();
            Persistence.Instance.Get(Sys); // Initialize persistence immediately
            ReadJournal = Sys.ReadJournalFor<InMemoryReadJournal>(InMemoryReadJournal.Identifier);
        }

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

        [Fact(DisplayName = "Should_emit_persistence_id_once_When_actor_persists_again_later")]
        public async Task Should_emit_persistence_id_once_When_actor_persists_again_later()
        {
            var writer = Sys.ActorOf(Props.Create(() => new Writer("repeat-writer")));
            writer.Tell("x-1", TestActor);
            await ExpectMsgAsync("x-1-done", TimeSpan.FromSeconds(5));

            var probe = ((InMemoryReadJournal)ReadJournal).PersistenceIds().RunWith(this.SinkProbe<string>(), Materializer);
            await probe.Request(10).ExpectNextAsync("repeat-writer");

            // the next poll (refresh-interval = 1s) sees the new write but must not emit the id again
            writer.Tell("x-2", TestActor);
            await ExpectMsgAsync("x-2-done", TimeSpan.FromSeconds(5));
            await probe.ExpectNoMsgAsync(TimeSpan.FromSeconds(3));

            // a new id is still emitted
            Sys.ActorOf(Props.Create(() => new Writer("other-writer"))).Tell("y-1", TestActor);
            await ExpectMsgAsync("y-1-done", TimeSpan.FromSeconds(5));
            await probe.ExpectNextAsync("other-writer", TimeSpan.FromSeconds(5));
            await probe.CancelAsync();
        }
    }
}

//-----------------------------------------------------------------------
// <copyright file="InMemoryPersistenceIdsSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading.Tasks;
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

        [Fact(DisplayName = "Should emit each persistence ID once across polls")]
        public async Task Should_emit_persistence_id_once_across_polls()
        {
            var timeout = TimeSpan.FromSeconds(5);
            var writer = Sys.ActorOf(InMemoryPersistenceSpecConfig.Writer.Props("repeat-writer"));
            writer.Tell("x-1", TestActor);
            await ExpectMsgAsync("x-1", timeout);

            var probe = ((IPersistenceIdsQuery)ReadJournal).PersistenceIds()
                .RunWith(this.SinkProbe<string>(), Materializer);
            await probe.Request(10).ExpectNextAsync("repeat-writer", timeout);

            writer.Tell("x-2", TestActor);
            await ExpectMsgAsync("x-2", timeout);
            Sys.ActorOf(InMemoryPersistenceSpecConfig.Writer.Props("other-writer")).Tell("y-1", TestActor);
            await ExpectMsgAsync("y-1", timeout);

            // The new ID proves the stream has polled past the repeated write.
            await probe.ExpectNextAsync("other-writer", timeout);
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
            await probe.CancelAsync();
        }
    }
}

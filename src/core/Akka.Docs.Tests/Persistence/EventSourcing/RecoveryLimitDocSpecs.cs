//-----------------------------------------------------------------------
// <copyright file="RecoveryLimitDocSpecs.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Hosting;
using Akka.Persistence;
using Akka.Persistence.Hosting;
using Xunit;
using HostingTestKit = Akka.Hosting.TestKit.TestKit;

namespace DocsExamples.Persistence.EventSourcing.RecoveryLimits
{
    public static class RecoveryLimitSetup
    {
        #region es-recovery-limit-hosting
        public static AkkaConfigurationBuilder WithJournalsAndRecoveryLimits(
            this AkkaConfigurationBuilder builder,
            JournalOptions entityJournal,
            JournalOptions auditJournal)
        {
            // the options objects come from your plugins' Akka.Hosting packages
            return builder
                .WithJournal(entityJournal)
                .WithJournal(auditJournal)
                .AddHocon(
                    $"""
                    # every journal that doesn't set its own limit gets this many permits
                    akka.persistence.max-concurrent-recoveries = 50

                    # the audit database is smaller, so fewer actors replay from it at once
                    {auditJournal.PluginId}.max-concurrent-recoveries = 10
                    """,
                    HoconAddMode.Prepend);
        }
        #endregion
    }

    public sealed class AuditLogActor : ReceivePersistentActor
    {
        private int _entries;

        public AuditLogActor(string streamId, string journalPluginId)
        {
            PersistenceId = "audit-" + streamId;
            JournalPluginId = journalPluginId;

            Recover<string>(_ => _entries++);
            Command<string>(entry => Persist(entry, _ =>
            {
                _entries++;
                Sender.Tell(_entries);
            }));
        }

        public override string PersistenceId { get; }
    }

    public sealed class RecoveryLimitDocSpecs : HostingTestKit
    {
        private readonly InMemoryJournalOptions _entityJournal = new("entities", isDefaultPlugin: true);
        private readonly InMemoryJournalOptions _auditJournal = new("audit", isDefaultPlugin: false);

        public RecoveryLimitDocSpecs(ITestOutputHelper output) : base(output: output)
        {
        }

        protected override void ConfigureAkka(AkkaConfigurationBuilder builder, IServiceProvider provider)
        {
            builder
                .WithJournalsAndRecoveryLimits(_entityJournal, _auditJournal)
                .WithInMemorySnapshotStore();
        }

        [Fact]
        public async Task Audit_journal_should_get_its_own_recovery_limit()
        {
            var config = Sys.Settings.Config;
            Assert.Equal(50, config.GetInt("akka.persistence.max-concurrent-recoveries"));
            Assert.Equal(10, config.GetInt("akka.persistence.journal.audit.max-concurrent-recoveries"));

            // no override on the entity journal: it falls back to the global limit
            Assert.False(config.HasPath("akka.persistence.journal.entities.max-concurrent-recoveries"));

            // an actor on the audit journal still writes and recovers normally
            var audit = Sys.ActorOf(Props.Create(() => new AuditLogActor("orders", _auditJournal.PluginId)));
            Assert.Equal(1, await audit.Ask<int>("order-1 created", RemainingOrDefault));

            await WatchAsync(audit);
            Sys.Stop(audit);
            await ExpectTerminatedAsync(audit);

            var revived = Sys.ActorOf(Props.Create(() => new AuditLogActor("orders", _auditJournal.PluginId)));
            Assert.Equal(2, await revived.Ask<int>("order-1 paid", RemainingOrDefault));
        }

        private sealed class InMemoryJournalOptions : JournalOptions
        {
            private static readonly Config PluginDefaults = ConfigurationFactory.ParseString("""
                class = "Akka.Persistence.Journal.MemoryJournal, Akka.Persistence"
                plugin-dispatcher = "akka.actor.default-dispatcher"
                """);

            public InMemoryJournalOptions(string identifier, bool isDefaultPlugin) : base(isDefaultPlugin)
            {
                Identifier = identifier;
            }

            public override string Identifier { get; set; }

            protected override Config InternalDefaultConfig => PluginDefaults;
        }
    }
}

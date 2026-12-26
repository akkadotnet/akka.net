//-----------------------------------------------------------------------
// <copyright file="PersistencePluginProxySpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Persistence.Tests.Serialization;
using Akka.TestKit;
using Xunit;

namespace Akka.Persistence.Tests.Journal
{
    public class PersistencePluginProxySpec : AkkaSpec
    {
        private const string TargetJournal = "akka.persistence.journal.inmem";

        // The journal protocol doesn't survive JSON, so this setup needs System.Object bound to another serializer.
        private static readonly Config Shared = Configs.Remote.WithFallback(Configs.CustomSerializers);

        // this system owns the journal and never starts a proxy
        public PersistencePluginProxySpec(ITestOutputHelper output)
            : base(Shared.WithFallback($"akka.persistence.journal.plugin = \"{TargetJournal}\""), output)
        {
        }

        [Fact(DisplayName = "PersistencePluginProxy should persist and recover through a journal on another node When unregistered types are not allowed")]
        public async Task Should_persist_and_recover_through_a_remote_journal()
        {
            Persistence.Instance.Apply(Sys).JournalFor(TargetJournal);
            var target = ((ExtendedActorSystem)Sys).Provider.DefaultAddress;
            var proxySystem = ActorSystem.Create("proxy", ConfigurationFactory.ParseString($$"""
                akka.persistence.journal.plugin = "akka.persistence.journal.proxy"
                akka.persistence.journal.proxy.target-journal-plugin = "{{TargetJournal}}"
                akka.persistence.journal.proxy.target-journal-address = "{{target}}"
                """).WithFallback(Shared));
            try
            {
                var probe = CreateTestProbe(proxySystem);
                var writer = proxySystem.ActorOf(Props.Create(() => new Echo(probe.Ref)));
                Assert.Equal("recovered", await probe.ExpectMsgAsync<string>(TimeSpan.FromSeconds(10)));

                // a module that loads later makes the system rebuild its serialization
                proxySystem.Settings.InjectTopLevelFallback("loaded-later = on");

                writer.Tell("event");
                Assert.Equal("event", await probe.ExpectMsgAsync<string>(TimeSpan.FromSeconds(10)));

                proxySystem.ActorOf(Props.Create(() => new Echo(probe.Ref)));
                Assert.Equal("event", await probe.ExpectMsgAsync<string>(TimeSpan.FromSeconds(10)));
                Assert.Equal("recovered", await probe.ExpectMsgAsync<string>(TimeSpan.FromSeconds(10)));
            }
            finally
            {
                await ShutdownAsync(proxySystem);
            }
        }

        private sealed class Echo : ReceivePersistentActor
        {
            public override string PersistenceId => "proxied";

            public Echo(IActorRef probe)
            {
                Recover<string>(e => probe.Tell(e));
                Recover<RecoveryCompleted>(_ => probe.Tell("recovered"));
                Command<string>(e => Persist(e, probe.Tell));
            }
        }
    }
}

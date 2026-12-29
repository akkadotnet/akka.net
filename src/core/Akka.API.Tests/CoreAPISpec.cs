//-----------------------------------------------------------------------
// <copyright file="CoreAPISpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System.Reflection;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster;
using Akka.Cluster.Tools.Singleton;
using Akka.Persistence;
using Akka.Remote;
using Xunit;
using Akka.Persistence.Query;
using PublicApiGenerator;
using Akka.Cluster.Sharding;
using Akka.Cluster.Metrics;
using Akka.Persistence.Embedded.Hosting;
using Akka.Persistence.Embedded.Journal;
using Akka.Persistence.Query.InMemory;
using Akka.Streams;
using Akka.TestKit;
using VerifyXunit;

namespace Akka.API.Tests
{
    public class CoreAPISpec
    {
        // Exclude compiler-generated state machine attributes from API surface.
        // These contain auto-generated type names (e.g., <MethodName>d__123) that change
        // whenever code structure changes, causing unnecessary API approval churn.
        private static readonly ApiGeneratorOptions ApiOptions = new ApiGeneratorOptions
        {
            ExcludeAttributes = new[]
            {
                "System.Runtime.CompilerServices.AsyncIteratorStateMachineAttribute",
                "System.Runtime.CompilerServices.AsyncStateMachineAttribute",
                "System.Runtime.CompilerServices.IteratorStateMachineAttribute"
            }
        };

        static Task VerifyAssembly<T>()
        {
            return Verifier.Verify(typeof(T).Assembly.GeneratePublicApi(ApiOptions));
        }

        [Fact]
        public Task ApproveCore()
        {
            return VerifyAssembly<ActorSystem>();
        }

        [Fact]
        public Task ApproveRemote()
        {
            return VerifyAssembly<RemoteSettings>();
        }

        [Fact]
        public Task ApprovePersistence()
        {
            return VerifyAssembly<Persistent>();
        }

        [Fact]
        public Task ApprovePersistenceQuery()
        {
            return VerifyAssembly<PersistenceQuery>();
        }

        [Fact]
        public Task ApprovePersistenceEmbedded()
        {
            return VerifyAssembly<SqliteWriteJournal>();
        }

        [Fact]
        public Task ApprovePersistenceEmbeddedHosting()
        {
            return VerifyAssembly<EmbeddedJournalOptions>();
        }

        [Fact]
        public Task ApprovePersistenceInMemoryQuery()
        {
            return VerifyAssembly<InMemoryReadJournal>();
        }

        [Fact]
        public Task ApproveCluster()
        {
            return VerifyAssembly<ClusterSettings>();
        }

        [Fact]
        public Task ApproveClusterTestKit()
        {
            return VerifyAssembly<Akka.Cluster.TestKit.AutoDowning>();
        }

        [Fact]
        public Task ApproveClusterTools()
        {
            return VerifyAssembly<ClusterSingletonManager>();
        }

        [Fact]
        public Task ApproveStreams()
        {
            return VerifyAssembly<Shape>();
        }

        [Fact]
        public Task ApproveClusterSharding()
        {
            return VerifyAssembly<ClusterSharding>();
        }

        [Fact]
        public Task ApproveClusterMetrics()
        {
            return VerifyAssembly<ClusterMetrics>();
        }

        [Fact]
        public Task ApproveSerializationV2()
        {
            return VerifyAssembly<Serialization.V2.AkkaSerializer>();
        }

        [Fact]
        public Task ApproveDistributedData()
        {
            return VerifyAssembly<DistributedData.DistributedData>();
        }

        [Fact]
        public Task ApproveCoordination()
        {
            return VerifyAssembly<Coordination.Lease>();
        }

        [Fact]
        public Task ApproveDiscovery()
        {
            return VerifyAssembly<Discovery.Lookup>();
        }
        
        [Fact]
        public Task ApproveTestKit()
        {
            return VerifyAssembly<TestKitBase>();
        }
        
        
        [Fact]
        public Task ApproveTestKitXunit2()
        {
            return VerifyAssembly<TestKit.Xunit2.TestKit>();
        }

        [Fact]
        public Task ApproveHosting()
        {
            return VerifyAssembly<Hosting.ActorRegistry>();
        }

        [Fact]
        public Task ApproveHostingMaui()
        {
            // the package's only public type is a static class, which cannot be a type argument
            return Verifier.Verify(typeof(Hosting.Maui.MauiAkkaHostingExtensions).Assembly.GeneratePublicApi(ApiOptions));
        }

        [Fact]
        public Task ApproveRemoteHosting()
        {
            return VerifyAssembly<Remote.Hosting.RemoteOptions>();
        }

        [Fact]
        public Task ApproveClusterHosting()
        {
            return VerifyAssembly<Cluster.Hosting.SBR.SplitBrainResolverOption>();
        }

        [Fact]
        public Task ApprovePersistenceHosting()
        {
            return VerifyAssembly<Persistence.Hosting.JournalOptions>();
        }

        [Fact]
        public Task ApproveHostingTestKit()
        {
            return VerifyAssembly<global::Akka.Hosting.TestKit.TestKit>();
        }

        [Fact]
        public Task ApproveReminders()
        {
            return VerifyAssembly<Reminders.ReminderSettings>();
        }

        [Fact]
        public Task ApproveRemindersMySql()
        {
            return VerifyAssembly<Reminders.MySql.MySqlReminderStorage>();
        }

        [Fact]
        public Task ApproveRemindersPostgreSql()
        {
            return VerifyAssembly<Reminders.PostgreSql.PostgreSqlReminderStorage>();
        }

        [Fact]
        public Task ApproveRemindersSqlite()
        {
            return VerifyAssembly<Reminders.Sqlite.SqliteReminderStorage>();
        }

        [Fact]
        public Task ApproveRemindersSqlServer()
        {
            return VerifyAssembly<Reminders.SqlServer.SqlServerReminderStorage>();
        }

        [Fact]
        public Task ApproveRemindersSqlShared()
        {
            // Every type in this package is internal, so there is no type to name here.
            var assembly = Assembly.Load("Akka.Reminders.Sql.Shared");
            return Verifier.Verify(assembly.GeneratePublicApi(ApiOptions));
        }
    }
}

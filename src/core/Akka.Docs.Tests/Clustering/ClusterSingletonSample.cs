//-----------------------------------------------------------------------
// <copyright file="ClusterSingletonSample.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Hosting;
using Akka.Cluster.Tools.Singleton;
using Akka.Hosting;
using Akka.Remote.Hosting;
using Akka.TestKit.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DocsExamples.Clustering
{
    #region singleton-actor
    public sealed class RequestJobId
    {
        public static readonly RequestJobId Instance = new();
        private RequestJobId() { }
    }

    public sealed class JobIdAssigned
    {
        public JobIdAssigned(long jobId) => JobId = jobId;
        public long JobId { get; }
    }

    // sent by the ClusterSingletonManager when the singleton has to move to another node
    public sealed class StopAllocator
    {
        public static readonly StopAllocator Instance = new();
        private StopAllocator() { }
    }

    /// <summary>
    /// Hands out job ids that are unique across the whole cluster.
    /// Only correct if exactly one instance runs at a time - a cluster singleton.
    /// </summary>
    public sealed class JobIdAllocator : ReceiveActor
    {
        // in-memory only: this resets to 0 every time the singleton moves to another node
        private long _lastJobId;

        public JobIdAllocator()
        {
            Receive<RequestJobId>(_ =>
            {
                _lastJobId++;
                Sender.Tell(new JobIdAssigned(_lastJobId));
            });

            Receive<StopAllocator>(_ =>
            {
                // flush or release external resources here before the hand-over
                Context.Stop(Self);
            });
        }
    }
    #endregion

    /// <summary>
    /// Samples for the "Cluster Singleton" article (docs/articles/clustering/cluster-singleton.md).
    /// The Hosting samples only need to compile: running them would bind a real TCP port.
    /// </summary>
    public static class ClusterSingletonSample
    {
        #region with-singleton
        public static IServiceCollection AddBackendNode(this IServiceCollection services)
        {
            return services.AddAkka("MyCluster", builder =>
            {
                builder
                    .WithRemoting(hostname: "0.0.0.0", port: 4053, publicHostname: "backend1.internal")
                    .WithClustering(new ClusterOptions
                    {
                        SeedNodes = ["akka.tcp://MyCluster@backend1.internal:4053"],
                        Roles = ["backend"]
                    })
                    // starts a ClusterSingletonManager on this node and registers a proxy
                    // in the ActorRegistry under the JobIdAllocator key
                    .WithSingleton<JobIdAllocator>(
                        singletonName: "job-ids",
                        actorProps: Props.Create<JobIdAllocator>(),
                        options: new ClusterSingletonOptions
                        {
                            Role = "backend",
                            TerminationMessage = StopAllocator.Instance
                        });
            });
        }
        #endregion

        #region with-singleton-proxy
        public static IServiceCollection AddFrontEndNode(this IServiceCollection services)
        {
            return services.AddAkka("MyCluster", builder =>
            {
                builder
                    .WithRemoting(hostname: "0.0.0.0", port: 4053, publicHostname: "web1.internal")
                    .WithClustering(new ClusterOptions
                    {
                        SeedNodes = ["akka.tcp://MyCluster@backend1.internal:4053"],
                        Roles = ["web"]
                    })
                    // no manager here: this node can talk to the singleton but never hosts it
                    .WithSingletonProxy<JobIdAllocator>(
                        singletonName: "job-ids",
                        options: new ClusterSingletonOptions { Role = "backend" });
            });
        }
        #endregion

        #region manager-proxy-props
        public static IActorRef StartWithoutHosting(ActorSystem system)
        {
            // run this on every node with the "backend" role
            system.ActorOf(
                ClusterSingletonManager.Props(
                    singletonProps: Props.Create<JobIdAllocator>(),
                    terminationMessage: StopAllocator.Instance,
                    settings: ClusterSingletonManagerSettings.Create(system)
                        .WithRole("backend")
                        .WithSingletonName("job-ids")),
                name: "job-ids");

            // run this on every node that needs to message the singleton
            return system.ActorOf(
                ClusterSingletonProxy.Props(
                    singletonManagerPath: "/user/job-ids",
                    settings: ClusterSingletonProxySettings.Create(system)
                        .WithRole("backend")
                        .WithSingletonName("job-ids")),
                name: "job-ids-proxy");
        }
        #endregion

        #region migrate-from-init
        public static AkkaConfigurationBuilder WithInitCompatibleSingleton(this AkkaConfigurationBuilder builder)
        {
            // ClusterSingleton.Init named its manager "singletonManager" + name.
            // Keep that name during a rolling upgrade so old and new nodes find the same singleton.
            return builder.WithSingleton<JobIdAllocator>(
                singletonManagerName: "singletonManagerjob-ids",
                singletonName: "job-ids",
                actorProps: Props.Create<JobIdAllocator>(),
                options: new ClusterSingletonOptions { Role = "backend" });
        }
        #endregion
    }

    #region required-actor
    public sealed class JobIdService
    {
        private readonly IRequiredActor<JobIdAllocator> _allocator;

        public JobIdService(IRequiredActor<JobIdAllocator> allocator) => _allocator = allocator;

        public async Task<long> NextJobIdAsync(CancellationToken cancellationToken)
        {
            // the registered actor is the proxy, not the singleton itself
            var proxy = await _allocator.GetAsync(cancellationToken);
            var reply = await proxy.Ask<JobIdAssigned>(
                RequestJobId.Instance, TimeSpan.FromSeconds(5), cancellationToken);
            return reply.JobId;
        }
    }
    #endregion

    #region singleton-actor-test
    public class JobIdAllocatorSpec : TestKit
    {
        [Fact]
        public async Task Should_hand_out_increasing_job_ids()
        {
            // a singleton is a plain actor - test its behavior without a cluster
            var allocator = Sys.ActorOf(Props.Create<JobIdAllocator>());

            allocator.Tell(RequestJobId.Instance);
            Assert.Equal(1L, (await ExpectMsgAsync<JobIdAssigned>()).JobId);

            allocator.Tell(RequestJobId.Instance);
            Assert.Equal(2L, (await ExpectMsgAsync<JobIdAssigned>()).JobId);
        }
    }
    #endregion
}

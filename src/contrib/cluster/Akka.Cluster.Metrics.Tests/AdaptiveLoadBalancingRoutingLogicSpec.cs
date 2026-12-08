// -----------------------------------------------------------------------
//  <copyright file="AdaptiveLoadBalancingRoutingLogicSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//      Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

#nullable enable

using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Akka.Actor;
using Akka.Cluster.Metrics.Serialization;
using Akka.Routing;
using Akka.TestKit;
using FluentAssertions;
using Xunit;
using ConfigurationFactory = Akka.Configuration.ConfigurationFactory;

namespace Akka.Cluster.Metrics.Tests;

public class AdaptiveLoadBalancingRoutingLogicSpec : AkkaSpec
{
    private const string Protocol = "akka.tcp";

    private readonly Address _a1 = new(Protocol, "sys", "a1", 2551);
    private readonly Address _b1 = new(Protocol, "sys", "b1", 2551);

    public AdaptiveLoadBalancingRoutingLogicSpec(ITestOutputHelper output)
        : base(ConfigurationFactory.ParseString("""
            akka.actor.provider = cluster
            akka.remote.dot-netty.tcp.hostname = 127.0.0.1
            akka.remote.dot-netty.tcp.port = 0
            """), output)
    {
    }

    /// <summary>
    /// Gives every node the same weight and counts how often the weights are computed.
    /// </summary>
    private sealed class CountingSelector : IMetricsSelector
    {
        private readonly IImmutableDictionary<Address, int> _weights;
        private int _calls;

        public CountingSelector(params Address[] nodes)
        {
            _weights = nodes.ToImmutableDictionary(a => a, _ => 1);
        }

        public int Calls => Volatile.Read(ref _calls);

        public IImmutableDictionary<Address, int> Weights(IImmutableSet<NodeMetrics> nodeMetrics)
        {
            Interlocked.Increment(ref _calls);
            return _weights;
        }
    }

    private Routee RouteeAt(Address address, string name) =>
        new ActorSelectionRoutee(Sys.ActorSelection(new RootActorPath(address) / "user" / name));

    [Fact(DisplayName = "Should_reuse_cached_weights_When_selecting_with_the_same_routees")]
    public void Should_reuse_cached_weights_When_selecting_with_the_same_routees()
    {
        var selector = new CountingSelector(_a1, _b1);
        var logic = new AdaptiveLoadBalancingRoutingLogic(Sys, selector);
        var routees = new[] { RouteeAt(_a1, "a"), RouteeAt(_b1, "b") };

        for (var i = 0; i < 10; i++)
        {
            // also with an equal copy of the array, as a router may hand out a new array with the same routees
            routees.Should().Contain(logic.Select("msg", i % 2 == 0 ? routees : routees.ToArray()));
        }

        selector.Calls.Should().Be(1, "the weights only need computing when the routees change");

        // a different set of routees recomputes the weights once
        var fewer = new[] { routees[0] };
        logic.Select("msg", fewer).Should().Be(routees[0]);
        logic.Select("msg", fewer).Should().Be(routees[0]);
        selector.Calls.Should().Be(2);
    }
}

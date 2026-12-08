// -----------------------------------------------------------------------
//  <copyright file="ClusterClientDiscoveryBufferSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//      Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

#nullable enable

using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.Client;
using Akka.Configuration;
using Akka.TestKit;
using Xunit;

namespace Akka.Cluster.Tools.Tests.ClusterClient;

/// <summary>
/// While <see cref="ClusterClientDiscovery"/> looks for contacts, user messages are buffered like
/// <see cref="Akka.Cluster.Tools.Client.ClusterClient"/> buffers them: at most <c>buffer-size</c>, dropping the oldest.
/// </summary>
public class ClusterClientDiscoveryBufferSpec : AkkaSpec
{
    public ClusterClientDiscoveryBufferSpec(ITestOutputHelper output) : base(ConfigurationFactory.ParseString("""
        akka.loglevel = INFO
        akka.actor.provider = remote
        akka.remote.dot-netty.tcp.hostname = 127.0.0.1
        akka.remote.dot-netty.tcp.port = 0
        akka.cluster.client {
          use-initial-contacts-discovery = true
          reconnect-timeout = 10s
          discovery {
            method = config
            # never resolves, so the client stays in discovery
            service-name = missing-service
            interval = 30s
          }
        }
        """).WithFallback(ClusterClientReceptionist.DefaultConfig()), output)
    {
    }

    [Fact(DisplayName = "Should_drop_oldest_buffered_message_When_buffer_size_is_exceeded_while_discovering_contacts")]
    public async Task Should_drop_oldest_buffered_message_When_buffer_size_is_exceeded_while_discovering_contacts()
    {
        var settings = ClusterClientSettings.Create(Sys).WithBufferSize(3);
        var client = Sys.ActorOf(Akka.Cluster.Tools.Client.ClusterClient.Props(settings), "discovering-client");

        await EventFilter.Warning(contains: "buffer is full, dropping first message").ExpectAsync(2, () =>
        {
            for (var i = 0; i < 5; i++)
                client.Tell(new Akka.Cluster.Tools.Client.ClusterClient.Send("/user/service", i));
            return Task.CompletedTask;
        });
    }

    [Fact(DisplayName = "Should_drop_messages_When_buffering_is_disabled_while_discovering_contacts")]
    public async Task Should_drop_messages_When_buffering_is_disabled_while_discovering_contacts()
    {
        var settings = ClusterClientSettings.Create(Sys).WithBufferSize(0);
        var client = Sys.ActorOf(Akka.Cluster.Tools.Client.ClusterClient.Props(settings), "unbuffered-client");

        await EventFilter.Warning(contains: "buffering is disabled, dropping message").ExpectAsync(3, () =>
        {
            client.Tell(new Akka.Cluster.Tools.Client.ClusterClient.Send("/user/service", 1));
            client.Tell(new Akka.Cluster.Tools.Client.ClusterClient.SendToAll("/user/service", 2));
            client.Tell(new Akka.Cluster.Tools.Client.ClusterClient.Publish("topic", 3));
            return Task.CompletedTask;
        });
    }
}

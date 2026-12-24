// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>

#nullable enable
using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.MultiNode.TestAdapter;
using Akka.Remote.TestKit;
using Xunit;

namespace Akka.Remote.Tests.MultiNode;

public sealed class ActorSelectionMixedBindingSpec : MultiNodeSpec
{
    private readonly SelectionConfig _config;

    public ActorSelectionMixedBindingSpec() : this(new SelectionConfig())
    {
    }

    private ActorSelectionMixedBindingSpec(SelectionConfig config)
        : base(config, typeof(ActorSelectionMixedBindingSpec))
    {
        _config = config;
    }

    protected override int InitialParticipantsValueFactory => Roles.Count;

    [MultiNodeFact(DisplayName = "Should_DeliverRemoteSelectionsInOrder_When_ProcessesUseOpposingBindings")]
    public async Task Should_DeliverRemoteSelectionsInOrder_When_ProcessesUseOpposingBindings()
    {
        var useV2 = Myself == _config.V2;
        Assert.Equal(useV2 ? 46 : 6, Sys.Serialization.FindSerializerForType(typeof(ActorSelectionMessage)).Identifier);

        Sys.ActorOf(Props.Create(() => new SelectionEcho()), "echo-target");
        Sys.ActorOf(Props.Empty, "folder");
        await EnterBarrierAsync("actors-ready");

        var peer = Node(useV2 ? _config.Legacy : _config.V2);
        var response = CreateTestProbe();
        var byName = Sys.ActorSelection(peer / "user" / "echo-target");
        var byPattern = Sys.ActorSelection(peer / "user" / "folder" / ".." / "echo-*");

        foreach (var selection in new[] { byName, byPattern })
        {
            for (var i = 0; i < 16; i++)
                selection.Tell(i, response.Ref);

            for (var i = 0; i < 16; i++)
                await response.ExpectMsgAsync(i, TimeSpan.FromSeconds(10));

            await EnterBarrierAsync(selection == byName ? "names-delivered" : "patterns-delivered");
        }
    }

    private sealed class SelectionEcho : ReceiveActor
    {
        public SelectionEcho() => Receive<int>(message => Sender.Tell(message));
    }

    private sealed class SelectionConfig : MultiNodeConfig
    {
        public SelectionConfig()
        {
            Legacy = Role("legacy");
            V2 = Role("v2");
            CommonConfig = ConfigurationFactory.ParseString("""
                akka.actor.serialization-v2 = on
                akka.remote.artery {
                    enabled = on
                    canonical.hostname = "127.0.0.1"
                    canonical.port = 0
                    advanced.inbound-lanes = 4
                }
                """);
            NodeConfig([Legacy], [ConfigurationFactory.ParseString("""
                akka.actor.serialization-bindings."Akka.Actor.ActorSelectionMessage, Akka" = akka-containers
                """)]);
        }

        public RoleName Legacy { get; }
        public RoleName V2 { get; }
    }
}

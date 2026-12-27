//-----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.MultiNode.TestAdapter;
using Akka.Remote.TestKit;
using FluentAssertions;

namespace Akka.Remote.Tests.MultiNode;

public sealed class DaemonMsgCreateV2Config : MultiNodeConfig
{
    public DaemonMsgCreateV2Config()
    {
        Legacy = Role("legacy");
        Generated = Role("generated");
        CommonConfig = ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on");
        NodeConfig([Legacy], [ConfigurationFactory.ParseString("""
            akka.actor.serialization-bindings {
                "Akka.Remote.DaemonMsgCreate, Akka.Remote" = daemon-create
            }
            """)]);
    }

    public RoleName Legacy { get; }
    public RoleName Generated { get; }
}

public sealed class DaemonMsgCreateV2Spec : MultiNodeSpec
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly DaemonMsgCreateV2Config _config;

    public DaemonMsgCreateV2Spec() : this(new DaemonMsgCreateV2Config())
    {
    }

    private DaemonMsgCreateV2Spec(DaemonMsgCreateV2Config config) : base(config, typeof(DaemonMsgCreateV2Spec))
    {
        _config = config;
    }

    protected override int InitialParticipantsValueFactory => 2;

    [MultiNodeFact(DisplayName = "Should_DeployAndWatchActorsAcrossProcesses_When_WritersSelectDifferentFormats")]
    public async Task Should_DeployAndWatchActorsAcrossProcesses_When_WritersSelectDifferentFormats()
    {
        Sys.Serialization.GetSerializerById(3).Identifier.Should().Be(3);
        Sys.Serialization.GetSerializerById(43).Identifier.Should().Be(43);
        await EnterBarrierAsync("readers-registered");

        await RunOnAsync(() => DeployAndWatchAsync(_config.Generated, 3), _config.Legacy);
        await EnterBarrierAsync("legacy-deployment-complete");

        await RunOnAsync(() => DeployAndWatchAsync(_config.Legacy, 43), _config.Generated);
        await EnterBarrierAsync("generated-deployment-complete");
    }

    private async Task DeployAndWatchAsync(RoleName destination, int serializerId)
    {
        var address = (await NodeAsync(destination)).Address;
        var props = Props.Create(() => new ReportingActor("constructed", 17))
            .WithDeploy(Deploy.None.WithScope(new RemoteScope(address)));
        var deployment = new DaemonMsgCreate(props, props.Deploy, "/remote/check", TestActor);
        Sys.Serialization.FindSerializerFor(deployment).Identifier.Should().Be(serializerId);

        var actor = Sys.ActorOf(props, "remote-child");
        actor.Should().BeOfType<RemoteActorRef>();
        actor.Path.Address.Should().Be(address);
        actor.Tell("report", TestActor);
        await ExpectMsgAsync($"constructed:17:{address}", Timeout);
        await WatchAsync(actor);
        Sys.Stop(actor);
        await ExpectTerminatedAsync(actor, Timeout);
    }

    public sealed class ReportingActor : ReceiveActor
    {
        public ReportingActor(string text, int number)
        {
            Receive<string>(_ =>
            {
                var address = ((ExtendedActorSystem)Context.System).Provider.DefaultAddress;
                Sender.Tell($"{text}:{number}:{address}");
            });
        }
    }
}

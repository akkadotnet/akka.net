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
using Xunit;

namespace Akka.Remote.Tests.MultiNode;

public sealed class MiscMessageV2Config : MultiNodeConfig
{
    public MiscMessageV2Config()
    {
        Legacy = Role("legacy");
        Generated = Role("generated");
        // Keep the writers mixed even when the multi-node runner enables V2 for the suite.
        NodeConfig([Legacy], [ConfigurationFactory.ParseString("akka.actor.serialization-v2 = off")]);
        NodeConfig([Generated], [ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on")]);
    }

    public RoleName Legacy { get; }
    public RoleName Generated { get; }
}

public sealed class MiscMessageV2Spec : MultiNodeSpec
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private readonly MiscMessageV2Config _config;

    public MiscMessageV2Spec() : this(new MiscMessageV2Config())
    {
    }

    private MiscMessageV2Spec(MiscMessageV2Config config) : base(config, typeof(MiscMessageV2Spec))
    {
        _config = config;
    }

    protected override int InitialParticipantsValueFactory => 2;

    [MultiNodeFact(DisplayName = "Should_IdentifyAndExchangeStatusAcrossProcesses_When_WritersSelectDifferentFormats")]
    public async Task Should_IdentifyAndExchangeStatusAcrossProcesses_When_WritersSelectDifferentFormats()
    {
        Sys.ActorOf(Props.Create(() => new Echo()), "echo");
        await EnterBarrierAsync("echo-started");

        await RunOnAsync(() => VerifyPeerAsync(_config.Generated, 16), _config.Legacy);
        await EnterBarrierAsync("legacy-exchange-complete");

        await RunOnAsync(() => VerifyPeerAsync(_config.Legacy, 56), _config.Generated);
        await EnterBarrierAsync("generated-exchange-complete");
    }

    private async Task VerifyPeerAsync(RoleName destination, int id)
    {
        var root = await NodeAsync(destination);
        var request = new Identify("remote-echo");
        Assert.Equal(id, Sys.Serialization.FindSerializerFor(request).Identifier);
        Sys.ActorSelection(root / "user" / "echo").Tell(request, TestActor);
        var identity = await ExpectMsgAsync<ActorIdentity>(Timeout);
        Assert.Equal(request.MessageId, identity.MessageId);
        Assert.Equal(root.Address, identity.Subject.Path.Address);

        var payload = new Status.Success(new Status.Failure(new InvalidOperationException("failed"), "state"));
        identity.Subject.Tell(payload, TestActor);
        var reply = await ExpectMsgAsync<Status.Success>(Timeout);
        var failure = Assert.IsType<Status.Failure>(reply.Status);
        Assert.Equal("state", failure.State);
        Assert.Equal("failed", Assert.IsType<RemoteException>(failure.Cause).Message);
    }

    public sealed class Echo : ReceiveActor
    {
        public Echo()
        {
            Receive<Status.Success>(message => Sender.Tell(message));
        }
    }
}

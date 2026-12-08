//-----------------------------------------------------------------------
// <copyright file="ArteryUntrustedModeSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using Akka.Actor;
using Akka.Configuration;
using Akka.Remote.Artery;
using Akka.TestKit;
using Xunit;

namespace Akka.Remote.Tests.Artery;

public sealed class ArteryUntrustedModeSpec : AkkaSpec
{
    private sealed class LocalOnlyMessage : IPossiblyHarmful { }

    public ArteryUntrustedModeSpec(ITestOutputHelper output) : base(ConfigurationFactory.ParseString("""
        akka.actor.provider = remote
        akka.remote.artery.enabled = on
        akka.remote.artery.canonical.hostname = "127.0.0.1"
        akka.remote.artery.canonical.port = 0
        akka.remote.untrusted-mode = on
        akka.remote.trusted-selection-paths = ["/user/service"]
        """), output) { }

    [Fact(DisplayName = "Should apply the delivery policy to direct messages and configured selections")]
    public void Should_ApplyDeliveryPolicy_When_UntrustedModeIsEnabled()
    {
        var provider = (RemoteActorRefProvider)((ExtendedActorSystem)Sys).Provider;
        var transport = (ArteryRemoting)provider.Transport;
        var root = provider.RootGuardian;
        var service = new SelectionPathElement[] { new SelectChildName("user"), new SelectChildName("service") };
        var selection = new ActorSelectionMessage("hello", service);
        var localOnly = new LocalOnlyMessage();

        Assert.True(transport.IsAllowedInUntrustedMode(root, "hello", 0));
        Assert.False(transport.IsAllowedInUntrustedMode(root, localOnly, 0));
        Assert.True(transport.IsAllowedInUntrustedMode(root, selection, 0));
        Assert.False(transport.IsAllowedInUntrustedMode((IInternalActorRef)TestActor, selection, 0));
        Assert.False(transport.IsAllowedInUntrustedMode(root, new ActorSelectionMessage(localOnly, service), 0));
        Assert.False(transport.IsAllowedInUntrustedMode(root, new ActorSelectionMessage("hello", [new SelectChildName("user")]), 0));
    }
}

//-----------------------------------------------------------------------
// <copyright file="ArteryNonLocalRecipientSpec.cs" company="Akka.NET Project">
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

public sealed class ArteryNonLocalRecipientSpec : AkkaSpec
{
    public ArteryNonLocalRecipientSpec(ITestOutputHelper output) : base(ConfigurationFactory.ParseString("""
        akka.actor.provider = remote
        akka.remote.artery.enabled = on
        akka.remote.artery.canonical.hostname = "127.0.0.1"
        akka.remote.artery.canonical.port = 0
        """), output) { }

    [Fact(DisplayName = "Should recognize only bound transport addresses as local destinations")]
    public void Should_RecognizeBoundAddress_When_CheckingDestination()
    {
        var provider = (RemoteActorRefProvider)((ExtendedActorSystem)Sys).Provider;
        var transport = (ArteryRemoting)provider.Transport;

        Assert.True(transport.IsAddressedToThisSystem($"{provider.DefaultAddress}/user/service"));
        Assert.False(transport.IsAddressedToThisSystem("akka://another-system/user/service"));
        Assert.False(transport.IsAddressedToThisSystem(null));
    }
}

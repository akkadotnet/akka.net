//-----------------------------------------------------------------------
// <copyright file="ClusterClientV2Spec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using Akka.Cluster.Tools.Client;
using Akka.Configuration;
using Akka.Event;
using Akka.Remote.TestKit;
using FluentAssertions;

namespace Akka.Cluster.Tools.Tests.MultiNode.Client;

/// <summary>
/// The Cluster Client scenario with Serialization V2 on for the given roles. The public client commands
/// bypass both Cluster Client serializers unless use-legacy-serialization is off, so it is off everywhere.
/// </summary>
public abstract class ClusterClientV2SpecBase : ClusterClientSpec
{
    protected ClusterClientV2SpecBase(ClusterClientAllV2SpecConfig config) : base(config)
    {
        var expected = config.IsV2(Myself) ? 55 : 15;
        // Reading the settings applies use-legacy-serialization to the bindings, as starting a client does.
        ClusterClientSettings.Create(Sys);
        foreach (var message in new object[]
                 {
                     ClusterReceptionist.GetContacts.Instance, ClusterReceptionist.Heartbeat.Instance,
                     ClusterReceptionist.HeartbeatRsp.Instance, ClusterReceptionist.ReceptionistShutdown.Instance,
                     new ClusterReceptionist.Contacts(System.Collections.Immutable.ImmutableList<string>.Empty),
                     new ClusterClient.Send("/user/a", "m"), new ClusterClient.SendToAll("/user/a", "m"), new ClusterClient.Publish("t", "m")
                 })
            Sys.Serialization.FindSerializerFor(message).Identifier.Should().Be(expected, message.GetType().Name);
        Log.Info("Cluster Client V2 interop: role [{0}], writer [{1}]", Myself.Name, expected);
    }
}

public class ClusterClientAllV2SpecConfig : ClusterClientSpecConfig
{
    public ClusterClientAllV2SpecConfig() : base(ConfigurationFactory.ParseString("""
        akka.actor.serialization-v2 = on
        akka.cluster.client.use-legacy-serialization = off
        """))
    {
    }

    public virtual bool IsV2(RoleName role) => true;
}

/// <summary>The client and half the receptionists write V2. The others write legacy.</summary>
public sealed class ClusterClientMixedV2SpecConfig : ClusterClientAllV2SpecConfig
{
    public ClusterClientMixedV2SpecConfig()
    {
        NodeConfig([Second, Fourth], [ConfigurationFactory.ParseString("akka.actor.serialization-v2 = off")]);
    }

    public override bool IsV2(RoleName role) => role.Equals(Client) || role.Equals(First) || role.Equals(Third);
}

public sealed class ClusterClientAllV2Spec : ClusterClientV2SpecBase
{
    public ClusterClientAllV2Spec() : this(new ClusterClientAllV2SpecConfig())
    {
    }

    private ClusterClientAllV2Spec(ClusterClientAllV2SpecConfig config) : base(config)
    {
    }
}

public sealed class ClusterClientMixedV2Spec : ClusterClientV2SpecBase
{
    public ClusterClientMixedV2Spec() : this(new ClusterClientMixedV2SpecConfig())
    {
    }

    private ClusterClientMixedV2Spec(ClusterClientMixedV2SpecConfig config) : base(config)
    {
    }
}

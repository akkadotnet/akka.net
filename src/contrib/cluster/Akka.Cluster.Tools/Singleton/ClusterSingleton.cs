//-----------------------------------------------------------------------
// <copyright file="ClusterSingleton.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using Akka.Actor;
using Akka.Annotations;
using Akka.Configuration;

namespace Akka.Cluster.Tools.Singleton
{
    /// <summary>
    /// This class is not intended for user extension other than for test purposes (e.g. stub implementation). 
    /// More methods may be added in the future and that may break such implementations.
    /// </summary>
    [DoNotInherit]
    public class ClusterSingleton : IExtension
    {
        /// <summary>
        /// Returns default HOCON configuration for the cluster singleton.
        /// </summary>
        public static Config DefaultConfig()
        {
            return ConfigurationFactory.FromResource<ClusterSingleton>(
                "Akka.Cluster.Tools.Singleton.reference.conf");
        }
        
        public static ClusterSingleton Get(ActorSystem system) =>
            system.WithExtension<ClusterSingleton, ClusterSingletonProvider>();

        public ClusterSingleton(ExtendedActorSystem system)
        {
            system.Settings.InjectTopLevelFallback(DefaultConfig());
        }
    }

    public class ClusterSingletonProvider : ExtensionIdProvider<ClusterSingleton>
    {
        public override ClusterSingleton CreateExtension(ExtendedActorSystem system) => new(system);
    }
}

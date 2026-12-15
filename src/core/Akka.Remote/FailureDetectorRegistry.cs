//-----------------------------------------------------------------------
// <copyright file="FailureDetectorRegistry.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using Akka.Actor;
using Akka.Annotations;
using Akka.Configuration;
using Akka.Event;
using Akka.Util;

namespace Akka.Remote
{
    /// <summary>
    /// Interface for a registry of Akka <see cref="FailureDetector"/>s. New resources are implicitly registered when heartbeat is first
    /// called with the resource given as parameter.
    /// </summary>
    /// <typeparam name="T">The type used to identify a monitored resource.</typeparam>
    public interface IFailureDetectorRegistry<in T>
    {
        /// <summary>
        /// Returns true if the resource is considered to be up and healthy, false otherwise.
        /// For unregistered resources it returns true.
        /// </summary>
        /// <param name="resource">The resource whose health is being checked.</param>
        /// <returns><c>true</c> if the resource is available or is not registered; otherwise, <c>false</c>.</returns>
        bool IsAvailable(T resource);

        /// <summary>
        /// Returns true if the failure detector has received any heartbeats and started monitoring
        /// the resource.
        /// </summary>
        /// <param name="resource">The resource whose monitoring state is being checked.</param>
        /// <returns><c>true</c> if at least one heartbeat has started monitoring the resource; otherwise, <c>false</c>.</returns>
        bool IsMonitoring(T resource);

        /// <summary>
        /// Records a heartbeat for a resource. If the resource is not yet registered (i.e. this is the first heartbeat) then
        /// is it automatically registered.
        /// </summary>
        /// <param name="resource">The resource for which to record a heartbeat.</param>
        void Heartbeat(T resource);

        /// <summary>
        /// Remove the heartbeat management for a resource
        /// </summary>
        /// <param name="resource">The resource whose failure detector should be removed.</param>
        void Remove(T resource);

        /// <summary>
        /// Removes all resources and any associated failure detector state.
        /// </summary>
        void Reset();
    }

    /// <summary>
    /// INTERNAL API
    /// 
    /// Utility class to create <see cref="FailureDetector"/> instances via reflection.
    /// </summary>
    [InternalApi]
    public static class FailureDetectorLoader
    {
        /// <summary>
        /// Loads an instantiates a given <see cref="FailureDetector"/> implementation. The class to be loaded must have a constructor
        /// that accepts a <see cref="Config"/> and an <see cref="EventStream"/> parameter. Will throw <see cref="ConfigurationException"/>
        /// if the implementation cannot be loaded.
        /// </summary>
        /// <param name="fqcn">The fully-qualified .NET assembly name of the FailureDetector implementation class to be loaded.</param>
        /// <param name="config">Configuration that will be passed to the implementation.</param>
        /// <param name="system">ActorSystem to be used for loading the implementation.</param>
        /// <exception cref="ConfigurationException">
        /// This exception is thrown when the given <paramref name="fqcn"/> could not be resolved.
        /// </exception>
        /// <returns>A configured instance of the given <see cref="FailureDetector"/> implementation.</returns>
        public static FailureDetector Load(string fqcn, Config config, ActorSystem system)
        {
            if (AkkaFeatures.IsDynamicTypeLoadingSupported)
            {
                var failureDetectorClass = Type.GetType(fqcn);
                if (failureDetectorClass == null)
                    throw new ConfigurationException($"Could not create custom FailureDetector {fqcn}");

                return (FailureDetector)Activator.CreateInstance(failureDetectorClass, config, system.EventStream);
            }

            if (Util.TypeExtensions.TrySplitTypeName(fqcn, out var name, out var assembly)
                && (assembly is null || string.Equals(assembly, "Akka.Remote", StringComparison.OrdinalIgnoreCase)))
            {
                if (name == typeof(DeadlineFailureDetector).FullName)
                    return new DeadlineFailureDetector(config, system.EventStream);
                if (name == typeof(PhiAccrualFailureDetector).FullName)
                    return new PhiAccrualFailureDetector(config, system.EventStream);
            }

            throw new ConfigurationException(AkkaFeatures.NotBuiltIn("failure-detector.implementation-class",
                fqcn, "a built-in failure detector"));
        }

        /// <summary>
        /// Loads an instantiates a given <see cref="FailureDetector"/> implementation. The class to be loaded must have a constructor
        /// that accepts a <see cref="Config"/> and an <see cref="EventStream"/> parameter. Will throw <see cref="ConfigurationException"/>
        /// if the implementation cannot be loaded.
        /// </summary>
        /// <param name="context">The ActorContext used to resolve an <see cref="ActorSystem"/> for this <see cref="FailureDetector"/> instance.</param>
        /// <param name="fqcn">The fully-qualified .NET assembly name of the FailureDetector implementation class to be loaded.</param>
        /// <param name="config">Configuration that will be passed to the implementation.</param>
        /// <exception cref="ConfigurationException">
        /// This exception is thrown when the given <paramref name="fqcn"/> could not be resolved.
        /// </exception>
        /// <returns>A configured instance of the given <see cref="FailureDetector"/> implementation.</returns>
        public static FailureDetector LoadFailureDetector(this IActorContext context, string fqcn, Config config)
        {
            return Load(fqcn, config, context.System);
        }
    }
}

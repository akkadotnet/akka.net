//-----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Diagnostics.CodeAnalysis;
using Akka.Configuration;
using Akka.Util;

namespace Akka.Cluster.Metrics;

/// <summary>
/// Loads Metrics providers configured by name. Built-in providers are constructed by their callers.
/// </summary>
internal static class MetricsProviderLoader
{
    internal static bool IsBuiltIn(string? configuredType, Type builtInType) =>
        TypeExtensions.TrySplitTypeName(configuredType, out var name, out var assembly) &&
        (assembly is null || string.Equals(assembly, "Akka.Cluster.Metrics", StringComparison.OrdinalIgnoreCase)) &&
        string.Equals(name, builtInType.FullName, StringComparison.Ordinal);

    internal static Try<T> Create<T>(string? configuredType, object constructorArgument, string setting, string alternative)
        where T : class
    {
        if (!AkkaFeatures.IsDynamicTypeLoadingSupported)
        {
            return new Try<T>(new ConfigurationException(
                AkkaFeatures.NotBuiltIn(setting, configuredType ?? string.Empty, alternative)));
        }

        if (string.IsNullOrWhiteSpace(configuredType))
            return new Try<T>(new ConfigurationException($"No provider type is configured for [{setting}]."));

        return CreateReflecting<T>(configuredType, constructorArgument);
    }

    [RequiresUnreferencedCode("Custom metrics providers configured by name must retain their public constructors.")]
    private static Try<T> CreateReflecting<T>(string configuredType, object constructorArgument) where T : class
    {
        try
        {
            var type = Type.GetType(configuredType, throwOnError: true)
                ?? throw new TypeLoadException($"Could not load the configured metrics provider [{configuredType}].");
            if (!typeof(T).IsAssignableFrom(type))
                throw new ConfigurationException($"Metrics provider [{configuredType}] must implement or derive from [{typeof(T).FullName}].");

            return (T?)Activator.CreateInstance(type, constructorArgument)
                ?? throw new ConfigurationException($"Could not create an instance of metrics provider [{configuredType}].");
        }
        catch (Exception ex)
        {
            return new Try<T>(ex);
        }
    }
}

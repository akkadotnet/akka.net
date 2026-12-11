//-----------------------------------------------------------------------
// <copyright file="BuiltInDowningProviderSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2025 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using Akka.Cluster.SBR;
using Akka.Cluster.Tests.Serialization;
using Akka.Configuration;
using Xunit;

namespace Akka.Cluster.Tests;

[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class BuiltInDowningProviderSpec
{
    [Fact(DisplayName = "Should_ResolveBuiltInDowningProviders_When_DynamicTypeLoadingIsOff")]
    public void Should_ResolveBuiltInDowningProviders_When_DynamicTypeLoadingIsOff()
    {
        const string featureSwitch = "Akka.DynamicTypeLoading";
        var hadSwitch = AppContext.TryGetSwitch(featureSwitch, out var previous);
        AppContext.SetSwitch(featureSwitch, false);
        try
        {
            Assert.Equal(typeof(SplitBrainResolverProvider),
                DowningProvider.ResolveType("Akka.Cluster.SBR.SplitBrainResolverProvider, Akka.Cluster"));
            Assert.Equal(typeof(NoDowning), DowningProvider.ResolveType("Akka.Cluster.NoDowning"));
            Assert.Equal(typeof(AutoDowning), DowningProvider.ResolveType(typeof(AutoDowning).AssemblyQualifiedName!));

            var failure = Assert.Throws<ConfigurationException>(() =>
                DowningProvider.ResolveType("Akka.Cluster.NoDowning, Other.Assembly"));
            Assert.Contains("akka.cluster.downing-provider-class", failure.Message);
            Assert.Contains(featureSwitch, failure.Message);
        }
        finally
        {
            AppContext.SetSwitch(featureSwitch, !hadSwitch || previous);
        }
    }
}

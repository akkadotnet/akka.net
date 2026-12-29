//-----------------------------------------------------------------------
// <copyright file="FailureDetectorLoaderSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2025 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using Akka.Configuration;
using Akka.Event;
using Akka.Remote.Configuration;
using Akka.Remote.Tests.Serialization;
using Akka.TestKit;
using Xunit;

namespace Akka.Remote.Tests;

[Collection(DynamicTypeLoadingCollection.Name)]
public sealed class FailureDetectorLoaderSpec(ITestOutputHelper output) : AkkaSpec(output)
{
    [Fact(DisplayName = "Should_LoadBuiltInDetectors_When_DynamicTypeLoadingIsOff")]
    public void Should_LoadBuiltInDetectors_When_DynamicTypeLoadingIsOff()
    {
        const string featureSwitch = "Akka.DynamicTypeLoading";
        var hadSwitch = AppContext.TryGetSwitch(featureSwitch, out var previous);
        var config = RemoteConfigFactory.Default();
        var deadline = config.GetConfig("akka.remote.transport-failure-detector");
        var phi = config.GetConfig("akka.remote.watch-failure-detector");
        var customName = typeof(CustomDetector).AssemblyQualifiedName!;

        try
        {
            AppContext.SetSwitch(featureSwitch, true);
            Assert.IsType<CustomDetector>(FailureDetectorLoader.Load(customName, deadline, Sys));

            AppContext.SetSwitch(featureSwitch, false);
            Assert.IsType<DeadlineFailureDetector>(FailureDetectorLoader.Load(deadline.GetString("implementation-class"), deadline, Sys));
            Assert.IsType<PhiAccrualFailureDetector>(FailureDetectorLoader.Load(phi.GetString("implementation-class"), phi, Sys));

            var failure = Assert.Throws<ConfigurationException>(() => FailureDetectorLoader.Load(customName, deadline, Sys));
            Assert.Contains(featureSwitch, failure.Message);
        }
        finally
        {
            AppContext.SetSwitch(featureSwitch, !hadSwitch || previous);
        }
    }

    public sealed class CustomDetector(Config config, EventStream eventStream) : DeadlineFailureDetector(config, eventStream);
}

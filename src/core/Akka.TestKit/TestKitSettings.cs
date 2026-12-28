//-----------------------------------------------------------------------
// <copyright file="TestKitSettings.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using Akka.Actor;
using Akka.Configuration;

namespace Akka.TestKit
{
    /// <summary>
    /// Contains settings to be used when writing tests with TestKit.
    /// </summary>
    public class TestKitSettings : IExtension
    {
        /// <summary>
        /// Initializes a new instance of the <see cref="TestKitSettings"/> class.
        /// </summary>
        /// <param name="config">The configuration to use when setting up the tests.</param>
        /// <exception cref="ConfigurationException">
        /// This exception is thrown when a negative value is given for the <c>akka.test.timefactor</c> configuration item.
        /// </exception>
        public TestKitSettings(Config config)
        {
            if (config.IsNullOrEmpty())
                throw ConfigurationException.NullOrEmptyConfig<TestKitSettings>();

            DefaultTimeout = config.GetTimeSpan("akka.test.default-timeout", null, allowInfinite:false);
            SingleExpectDefault = config.GetTimeSpan("akka.test.single-expect-default", null, allowInfinite: false);
            ExpectNoMessageDefault = config.GetTimeSpan("akka.test.expect-no-message-default", null, allowInfinite: false);
            // "akka.test.startup-timeout" and "akka.test.filter-leeway" have no effect. They are still read
            // so existing configurations keep parsing and validating the same way.
#pragma warning disable CS0618 // Type or member is obsolete
            TestKitStartupTimeout = config.GetTimeSpan("akka.test.startup-timeout", null, allowInfinite: false);
            TestEventFilterLeeway = config.GetTimeSpan("akka.test.filter-leeway", null, allowInfinite: false);
#pragma warning restore CS0618 // Type or member is obsolete
            TestTimeFactor = config.GetDouble("akka.test.timefactor", 0);
            LogTestKitCalls = config.GetBoolean("akka.test.testkit.debug", false);

            if(TestTimeFactor <= 0)
                throw new ConfigurationException($@"Expected a positive value for ""akka.test.timefactor"" but found {TestTimeFactor}");
        }


        /// <summary>
        /// Gets the default timeout as specified in the setting akka.test.default-timeout.
        /// Typically used for Ask-timeouts. It is always finite.
        /// </summary>
        public TimeSpan DefaultTimeout { get; }

        /// <summary>Gets the config value "akka.test.single-expect-default". It is always finite.</summary>
        public TimeSpan SingleExpectDefault { get; }

        /// <summary>Gets the config value "akka.test.expect-no-message-default". It is always finite.</summary>
        public TimeSpan ExpectNoMessageDefault { get; }

        /// <summary>
        /// Gets the config value "akka.test.filter-leeway". It is always finite.
        /// <para>
        /// This setting has no effect: no part of the TestKit uses it. <c>EventFilter</c> waits use the
        /// remaining time of the enclosing <c>Within</c> block, or "akka.test.single-expect-default".
        /// </para>
        /// </summary>
        [Obsolete("akka.test.filter-leeway has no effect and will be removed in a future version")]
        public TimeSpan TestEventFilterLeeway { get; }

        /// <summary>
        /// Gets the config value "akka.test.startup-timeout". It is always finite.
        /// <para>
        /// This setting has no effect: no part of the TestKit uses it.
        /// </para>
        /// </summary>
        [Obsolete("akka.test.startup-timeout has no effect and will be removed in a future version")]
        public TimeSpan TestKitStartupTimeout { get; }

        /// <summary>
        /// Gets the timefactor by which all values are scaled by.
        /// <para>
        /// The tight timeouts you use during testing on your lightning-fast notebook 
        /// will invariably lead to spurious test failures on the heavily loaded 
        /// CI server. To account for this situation, all maximum durations are 
        /// internally scaled by this factor, which defaults to 1. To change this value
        /// set configuration "akka.test.timefactor" to a positive double/integer.</para>
        /// <para>
        /// You can scale other durations with the same factor by using the
        /// <see cref="TestKitBase.Dilated">Testkit.Dilated</see>
        /// </para>
        /// </summary>
        public double TestTimeFactor { get; }

        /// <summary>
        /// If set to <c>true</c> calls to testkit will be logged.
        /// This is enabled by setting the configuration value "akka.test.testkit.debug" to a true.
        /// </summary>
        public bool LogTestKitCalls { get; }
    }
}

// -----------------------------------------------------------------------
// <copyright file="LaneOptionsSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://dotnetfoundation.org/>
// </copyright>
// -----------------------------------------------------------------------

#nullable enable

using System.CommandLine;
using Xunit;

namespace RemotePingPong.Tests
{
    public sealed class LaneOptionsSpec
    {
        [Theory(DisplayName = "Endpoint lane options accept positive counts and reject nonpositive counts")]
        [InlineData("--client-inbound-lanes", "0")]
        [InlineData("--client-outbound-lanes", "-1")]
        [InlineData("--server-inbound-lanes", "0")]
        [InlineData("--server-outbound-lanes", "-1")]
        public void Should_RequirePositiveCounts_When_EndpointLanesAreSet(string option, string invalidCount)
        {
            var command = Program.BuildRootCommand();

            Assert.Empty(command.Parse(["run", option, "2"]).Errors);
            Assert.Contains(command.Parse(["run", option, invalidCount]).Errors,
                error => error.Message.Contains($"{option} must be greater than zero"));
        }

        [Theory(DisplayName = "Split commands accept common lane options for their local system")]
        [InlineData("client", "--client-outbound-lanes")]
        [InlineData("server", "--server-inbound-lanes")]
        public void Should_AcceptOnlyCommonLaneOptions_When_UsingSplitMode(string mode, string endpointOption)
        {
            var command = Program.BuildRootCommand();

            Assert.Empty(command.Parse([mode, "--host", "127.0.0.1", "--inbound-lanes", "2", "--outbound-lanes", "3"]).Errors);
            Assert.Contains(command.Parse([mode, "--host", "127.0.0.1", endpointOption, "2"]).Errors,
                error => error.Message.Contains(endpointOption));
        }
    }
}

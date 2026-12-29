//-----------------------------------------------------------------------
// <copyright file="PeerTextSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using FluentAssertions;
using Xunit;

namespace Akka.Remote.Tests
{
    public sealed class PeerTextSpec
    {
        // Escaping is covered end to end by the Artery inbound and daemon specs.
        [Fact(DisplayName = "Should_TruncateThenEscape_When_TextIsLong")]
        public void Should_TruncateThenEscape_When_TextIsLong()
        {
            var x = new string('x', PeerText.MaxLength);
            PeerText.ForLog("\n" + x).Should().Be(@"\u000A" + x.Substring(1) + "...");
        }
    }
}

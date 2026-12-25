//-----------------------------------------------------------------------
// <copyright file="OutboundConnectAttemptSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System.Threading;
using System.Threading.Tasks;
using Akka.Remote.Artery;
using FluentAssertions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    public sealed class OutboundConnectAttemptSpec
    {
        [Fact(DisplayName = "Should_Let_Exactly_One_Side_Win_When_The_Deadline_Fires_As_The_Connect_Completes")]
        public void Should_Let_Exactly_One_Side_Win_When_The_Deadline_Fires_As_The_Connect_Completes()
        {
            using var start = new Barrier(2);
            for (var round = 0; round < 2000; round++)
            {
                var attempt = new OutboundConnectAttempt();
                var expire = false;
                var deadline = Task.Run(() =>
                {
                    start.SignalAndWait();
                    expire = attempt.TryExpire();
                });
                start.SignalAndWait();
                var connect = attempt.TryConnect();
                deadline.Wait();

                (connect ^ expire).Should().BeTrue("a connect is either taken or failed by its deadline, never both or neither");
            }
        }
    }
}

//-----------------------------------------------------------------------
// <copyright file="FindingActors.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/actors/receive-actor-api.md

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.TestKit.Xunit;
using Xunit;

namespace DocsExamples.Actors.ActorApi.Finding
{
    public static class SelectionExamples
    {
        #region resolve-one
        public static async Task<IActorRef> FindOrNobodyAsync(ActorSystem system, string path)
        {
            try
            {
                return await system.ActorSelection(path).ResolveOne(TimeSpan.FromSeconds(3));
            }
            catch (ActorNotFoundException)
            {
                // nothing lives at that path, or no reply arrived within 3 seconds
                return ActorRefs.Nobody;
            }
        }
        #endregion
    }

    public sealed class EchoActor : ReceiveActor
    {
        public EchoActor()
        {
            ReceiveAny(msg => Sender.Tell(msg));
        }
    }

    public class FindingActorsSpecs : TestKit
    {
        [Fact]
        public async Task ResolveOne_should_find_live_actor_or_return_Nobody()
        {
            var echo = Sys.ActorOf(Props.Create<EchoActor>(), "echo");

            Assert.Equal(echo, await SelectionExamples.FindOrNobodyAsync(Sys, "/user/echo"));
            Assert.Equal(ActorRefs.Nobody, await SelectionExamples.FindOrNobodyAsync(Sys, "/user/missing"));
        }
    }
}

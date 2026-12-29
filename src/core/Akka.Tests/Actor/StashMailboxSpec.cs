//-----------------------------------------------------------------------
// <copyright file="StashMailboxSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using Akka.Actor;
using Akka.Dispatch;
using Akka.Dispatch.MessageQueues;
using Akka.TestKit;
using Akka.TestKit.TestActors;
using Akka.Util.Internal;
using FluentAssertions;
using Xunit;

namespace Akka.Tests.Actor
{
    public class StashMailboxSpec : AkkaSpec
    {
        [Fact]
        public void When_creating_normal_actor_Then_a_normal_mailbox_is_created()
        {
            var actorRef = ActorOf<BlackHoleActor>();
            var intRef = (RepointableActorRef)actorRef;
            intRef.MailboxType.GetType().ShouldBe(typeof(UnboundedMailbox));
        }

        [Fact]
        public void When_creating_actor_marked_with_WithUnboundedStash_a_mailbox_which_supports_unbounded_stash_is_created()
        {
            var actorRef = ActorOf<UnboundedStashActor>();
            var intRef = (RepointableActorRef)actorRef;
            intRef.MailboxType.GetType().ShouldBe(typeof(UnboundedDequeBasedMailbox));
        }

        [Fact(DisplayName = "Should_UseBoundedDequeMailbox_When_StashActorSelectsItInProps")]
        public void Should_UseBoundedDequeMailbox_When_StashActorSelectsItInProps()
        {
            var actorRef = Sys.ActorOf(Props.Create<StashActor>().WithMailbox("akka.actor.mailbox.bounded-deque-based"));
            var intRef = (RepointableActorRef)actorRef;
            intRef.MailboxType.Should().BeOfType<BoundedDequeBasedMailbox>().Which.Capacity.Should().Be(1000);
        }

        private class StashActor : BlackHoleActor, IWithStash
        {
            public IStash Stash { get; set; }
        }

        private class UnboundedStashActor : BlackHoleActor, IWithUnboundedStash
        {
            public IStash Stash { get; set; }
        }
    }
}


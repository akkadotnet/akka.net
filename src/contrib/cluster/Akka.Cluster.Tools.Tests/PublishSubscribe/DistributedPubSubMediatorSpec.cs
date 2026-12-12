//-----------------------------------------------------------------------
// <copyright file="DistributedPubSubMediatorSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using Akka.Actor;
using Akka.Configuration;
using Akka.Actor.Dsl;
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.TestKit;
using Xunit;
using Akka.Event;
using System.Threading;
using System.Threading.Tasks;

namespace Akka.Cluster.Tools.Tests.PublishSubscribe
{
    [Collection(nameof(DistributedPubSubMediatorSpec))]
    public class DistributedPubSubMediatorSpec : AkkaSpec
    {
        public DistributedPubSubMediatorSpec(ITestOutputHelper output) : base(GetConfig(), output)
        {
        }

        public static Config GetConfig()
        {
            return ConfigurationFactory.ParseString(
                @"akka.actor.provider = cluster");
        }

        /// <summary>
        /// Checks to see if http://stackoverflow.com/questions/41249465/how-to-test-distributedpubsub-with-the-testkit-in-akka-net is resolved
        /// </summary>
        [Fact]
        public void DistributedPubSubMediator_can_be_activated_in_child_actor()
        {
            EventFilter.Exception<NullReferenceException>().Expect(0, () =>
            {
                var actor = Sys.ActorOf((dsl, _) =>
                {
                    IActorRef mediator = null;
                    dsl.OnPreStart = actorContext =>
                    {
                        mediator = DistributedPubSub.Get(actorContext.System).Mediator;
                    };

                    dsl.Receive<string>(s => s.Equals("check"),
                        (_, actorContext) => { actorContext.Sender.Tell(mediator); });
                }, "childActor");

                actor.Tell("check");
                var a = ExpectMsg<IActorRef>();
                a.ShouldNotBe(ActorRefs.NoSender);
                a.ShouldNotBe(ActorRefs.Nobody);
            });
        }

        /// <summary>
        /// Reproduction for https://github.com/akkadotnet/akka.net/issues/5352
        /// </summary>
        [Fact]
        public async Task DistributedPubSubMediator_should_send_messages_to_dead_letter()
        {
            // arrange
            var mediator = DistributedPubSub.Get(Sys).Mediator;
            var actor = Sys.ActorOf((_, _) => { }, "childActor");

            // act
            // create a topic
            mediator.Tell(new Subscribe("pub-sub", actor));
            _ = ExpectMsg<SubscribeAck>();

            // all subscribers should be removed from this topic
            // topic actor will still be alive for default value of 120s
            mediator.Tell(new Unsubscribe("pub-sub", actor));
            _ = ExpectMsg<UnsubscribeAck>();

            // assert
            await EventFilter.DeadLetter<object>().ExpectAsync(1,
                () => { mediator.Tell(new Publish("pub-sub", "hit")); return Task.CompletedTask; });
        }

#nullable enable
        [Theory(DisplayName = "GetTopics returns only decoded topic names with a group subscription and a registered actor")]
        [InlineData("orders")]
        [InlineData("orders/eu")]
        [InlineData("order book")]
        [InlineData("kunde:ä")]
        public async Task Should_return_only_decoded_topic_names_When_group_and_actor_registrations_exist(string topic)
        {
            var mediator = DistributedPubSub.Get(Sys).Mediator;
            var client = CreateTestProbe();
            var timeout = TimeSpan.FromSeconds(3);

            client.Send(mediator, new Subscribe(topic, client.Ref, "workers"));
            await client.ExpectMsgAsync<SubscribeAck>(timeout);
            client.Send(mediator, new Put(client.Ref));
            client.Send(mediator, GetTopics.Instance);

            var reply = await client.ExpectMsgAsync<CurrentTopics>(timeout);
            Assert.Equal(topic, Assert.Single(reply.Topics));
        }

        [Theory(DisplayName = "Group publishing delivers only to the exact topic")]
        [InlineData("ORDERS")]
        [InlineData("Orders")]
        [InlineData("orders0")]
        public async Task Should_IsolateTopics_When_PublishingToEachGroup(string otherTopic)
        {
            var mediator = DistributedPubSub.Get(Sys).Mediator;
            var subscriber = CreateTestProbe();
            var otherSubscriber = CreateTestProbe();
            var timeout = TimeSpan.FromSeconds(3);

            mediator.Tell(new Subscribe("orders", subscriber.Ref, "group"));
            await ExpectMsgAsync<SubscribeAck>(timeout);
            mediator.Tell(new Subscribe(otherTopic, otherSubscriber.Ref, "group"));
            await ExpectMsgAsync<SubscribeAck>(timeout);
            // A direct subscription makes delivery to the upper-bound topic actor observable.
            mediator.Tell(new Subscribe(otherTopic, otherSubscriber.Ref));
            await ExpectMsgAsync<SubscribeAck>(timeout);

            mediator.Tell(new Publish("orders", "message", sendOneMessageToEachGroup: true));

            await subscriber.ExpectMsgAsync("message", timeout);
            await otherSubscriber.ExpectNoMsgAsync(TimeSpan.FromSeconds(1));
        }
#nullable restore
    }

    public sealed class QueryTopics
    {
        public static QueryTopics Instance = new();
    }

    public sealed class PublishTopic
    {
        public static PublishTopic Instance = new();
    }
}

// -----------------------------------------------------------------------
//  <copyright file="DistributedPubSubPublishWithAckSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//      Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.Cluster.Tools.PublishSubscribe.Internal;
using Akka.Configuration;
using Akka.TestKit;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Cluster.Tools.Tests.PublishSubscribe;

[Collection(nameof(DistributedPubSubMediatorSpec))]
public class DistributedPubSubPublishWithAckSpec : AkkaSpec
{
    public DistributedPubSubPublishWithAckSpec(ITestOutputHelper output) : base(GetConfig(), output)
    {
    }

    private static Config GetConfig()
    {
        return ConfigurationFactory.ParseString(
            """
            akka.actor.provider = cluster
            akka.cluster.pub-sub.buffered-messages.max-per-topic = 2
            akka.cluster.pub-sub.buffered-messages.timeout-check-interval = 100ms
            """);
    }

    [Fact(DisplayName = "PublishWithAck message should be buffered")]
    public async Task PublishWithAckBufferTest()
    {
        var mediator = DistributedPubSub.Get(Sys).Mediator;
        mediator.Tell(new PublishWithAck("topic", "msg-1", 10.Seconds()));
        mediator.Tell(new PublishWithAck("topic", "msg-2", 10.Seconds()));

        // Should not send NACKs
        await ExpectNoMsgAsync(200.Milliseconds());
        
        // Should not re-send messages if topic does not match
        mediator.Tell(new Subscribe("topic2", TestActor));
        var subAck = await ExpectMsgAsync<SubscribeAck>();
        subAck.Subscribe.Topic.ShouldBe("topic2");
        await ExpectNoMsgAsync(200.Milliseconds());
        
        // Should not re-send messages if topic match
        mediator.Tell(new Subscribe("topic", TestActor));
        subAck = await ExpectMsgAsync<SubscribeAck>();
        subAck.Subscribe.Topic.ShouldBe("topic");

        await ExpectMsgAllOfMatchingPredicatesAsync([ 
            PredicateInfo.Create<string>(msg => msg is "msg-1"), 
            PredicateInfo.Create<PublishSucceeded>(msg => msg.Message is { Message: "msg-1", Topic: "topic" }), 
            PredicateInfo.Create<string>(msg => msg is "msg-2"), 
            PredicateInfo.Create<PublishSucceeded>(msg => msg.Message is { Message: "msg-2", Topic: "topic" }) ]).ToListAsync();

        // Should not send extra messages
        await ExpectNoMsgAsync(200.Milliseconds());
    }
    
    [Fact(DisplayName = "PublishWithAck message buffer should NACK buffer overflowed messages")]
    public async Task PublishWithAckBufferOverflowTest()
    {
        var mediator = DistributedPubSub.Get(Sys).Mediator;
        mediator.Tell(new PublishWithAck("topic", "msg-1", 10.Seconds()));
        mediator.Tell(new PublishWithAck("topic", "msg-2", 10.Seconds()));
        
        // Should dequeue and NACK msg-1, the oldest message in the buffer
        mediator.Tell(new PublishWithAck("topic", "msg-3", 10.Seconds()));
        var failed = await ExpectMsgAsync<PublishFailed>();
        failed.Message.Topic.ShouldBe("topic");
        failed.Message.Message.ShouldBe("msg-1");
        
        // Should dequeue and NACK msg-2, the oldest message in the buffer
        mediator.Tell(new PublishWithAck("topic", "msg-4", 10.Seconds()));
        failed = await ExpectMsgAsync<PublishFailed>();
        failed.Message.Topic.ShouldBe("topic");
        failed.Message.Message.ShouldBe("msg-2");
        
        // Should not re-send messages if topic match.
        // msg-1 and msg-2 should never be re-sent
        mediator.Tell(new Subscribe("topic", TestActor));
        var subAck = await ExpectMsgAsync<SubscribeAck>();
        subAck.Subscribe.Topic.ShouldBe("topic");

        await ExpectMsgAllOfMatchingPredicatesAsync([ 
            PredicateInfo.Create<string>(msg => msg is "msg-3"), 
            PredicateInfo.Create<PublishSucceeded>(msg => msg.Message is { Message: "msg-3", Topic: "topic" }), 
            PredicateInfo.Create<string>(msg => msg is "msg-4"), 
            PredicateInfo.Create<PublishSucceeded>(msg => msg.Message is { Message: "msg-4", Topic: "topic" }) ]).ToListAsync();

        // Should not send extra messages
        await ExpectNoMsgAsync(200.Milliseconds());
    }
    
    [Fact(DisplayName = "PublishWithAck message should fail when timed-out")]
    public async Task PublishWithAckMessageTimeoutTest()
    {
        var mediator = DistributedPubSub.Get(Sys).Mediator;
        mediator.Tell(new PublishWithAck("topic", "msg-1", 300.Milliseconds()));
        mediator.Tell(new PublishWithAck("topic", "msg-2", 10.Milliseconds()));
        
        // msg-2 should time out first
        var failed = await ExpectMsgAsync<PublishFailed>();
        failed.Message.Topic.ShouldBe("topic");
        failed.Message.Message.ShouldBe("msg-2");

        // msg-1 should time out second
        failed = await ExpectMsgAsync<PublishFailed>();
        failed.Message.Topic.ShouldBe("topic");
        failed.Message.Message.ShouldBe("msg-1");
        
        // Buffer is empty, should not re-send anything
        mediator.Tell(new Subscribe("topic", TestActor));
        var subAck = await ExpectMsgAsync<SubscribeAck>();
        subAck.Subscribe.Topic.ShouldBe("topic");

        // Should not send extra messages
        await ExpectNoMsgAsync(200.Milliseconds());
    }

    [Fact(DisplayName = "Should_ack_PublishWithAck_When_topic_has_a_subscriber")]
    public async Task Should_ack_PublishWithAck_When_topic_has_a_subscriber()
    {
        var mediator = DistributedPubSub.Get(Sys).Mediator;
        var subscriber = CreateTestProbe();
        var publisher = CreateTestProbe();

        mediator.Tell(new Subscribe("topic", subscriber.Ref), subscriber.Ref);
        await subscriber.ExpectMsgAsync<SubscribeAck>(3.Seconds());

        mediator.Tell(new PublishWithAck("topic", "msg-1", 10.Seconds()), publisher.Ref);
        await subscriber.ExpectMsgAsync("msg-1", 3.Seconds());
        var succeeded = await publisher.ExpectMsgAsync<PublishSucceeded>(3.Seconds());
        succeeded.Message.Message.ShouldBe("msg-1");
    }

    [Fact(DisplayName = "Should_buffer_PublishWithAck_When_topic_actor_has_no_subscribers_left")]
    public async Task Should_buffer_PublishWithAck_When_topic_actor_has_no_subscribers_left()
    {
        var mediator = DistributedPubSub.Get(Sys).Mediator;
        var subscriber = CreateTestProbe();
        var publisher = CreateTestProbe();

        mediator.Tell(new Subscribe("topic", subscriber.Ref), subscriber.Ref);
        await subscriber.ExpectMsgAsync<SubscribeAck>(3.Seconds());
        mediator.Tell(new Unsubscribe("topic", subscriber.Ref), subscriber.Ref);
        await subscriber.ExpectMsgAsync<UnsubscribeAck>(3.Seconds());

        // the topic actor lingers for removed-time-to-live without subscribers: nobody receives the message,
        // so it must be buffered rather than acked
        mediator.Tell(new PublishWithAck("topic", "msg-1", 10.Seconds()), publisher.Ref);
        await publisher.ExpectNoMsgAsync(500.Milliseconds());

        // a subscriber arriving at the existing topic actor receives the buffered message
        mediator.Tell(new Subscribe("topic", subscriber.Ref), subscriber.Ref);
        await subscriber.ExpectMsgAsync<SubscribeAck>(3.Seconds());
        await subscriber.ExpectMsgAsync("msg-1", 3.Seconds());
        var succeeded = await publisher.ExpectMsgAsync<PublishSucceeded>(3.Seconds());
        succeeded.Message.Message.ShouldBe("msg-1");
    }

    [Fact(DisplayName = "Should_buffer_PublishWithAck_When_last_subscriber_of_topic_terminated")]
    public async Task Should_buffer_PublishWithAck_When_last_subscriber_of_topic_terminated()
    {
        var mediator = DistributedPubSub.Get(Sys).Mediator;
        var subscriber = CreateTestProbe();
        var publisher = CreateTestProbe();

        mediator.Tell(new Subscribe("topic", subscriber.Ref), subscriber.Ref);
        await subscriber.ExpectMsgAsync<SubscribeAck>(3.Seconds());
        Watch(subscriber.Ref);
        subscriber.Ref.Tell(PoisonPill.Instance);
        await ExpectTerminatedAsync(subscriber.Ref, 3.Seconds());

        // once the topic actor has removed the terminated subscriber, it has told the mediator it has none left
        await AwaitAssertAsync(async () =>
        {
            var count = await mediator.Ask<int>(new CountSubscribers("topic"), 3.Seconds());
            count.ShouldBe(0);
        }, 5.Seconds());

        mediator.Tell(new PublishWithAck("topic", "msg-1", 10.Seconds()), publisher.Ref);
        await publisher.ExpectNoMsgAsync(500.Milliseconds());

        var newSubscriber = CreateTestProbe();
        mediator.Tell(new Subscribe("topic", newSubscriber.Ref), newSubscriber.Ref);
        await newSubscriber.ExpectMsgAsync<SubscribeAck>(3.Seconds());
        await newSubscriber.ExpectMsgAsync("msg-1", 3.Seconds());
        await publisher.ExpectMsgAsync<PublishSucceeded>(3.Seconds());
    }

    [Fact(DisplayName = "Should_buffer_PublishWithAck_to_each_group_When_group_actor_has_no_subscribers_left")]
    public async Task Should_buffer_PublishWithAck_to_each_group_When_group_actor_has_no_subscribers_left()
    {
        var mediator = DistributedPubSub.Get(Sys).Mediator;
        var subscriber = CreateTestProbe();
        var publisher = CreateTestProbe();

        mediator.Tell(new Subscribe("topic", subscriber.Ref, "group"), subscriber.Ref);
        await subscriber.ExpectMsgAsync<SubscribeAck>(3.Seconds());
        mediator.Tell(new Unsubscribe("topic", subscriber.Ref, "group"), subscriber.Ref);
        await subscriber.ExpectMsgAsync<UnsubscribeAck>(3.Seconds());

        mediator.Tell(new PublishWithAck("topic", "msg-1", 10.Seconds(), sendOneMessageToEachGroup: true), publisher.Ref);
        await publisher.ExpectNoMsgAsync(500.Milliseconds());

        mediator.Tell(new Subscribe("topic", subscriber.Ref, "group"), subscriber.Ref);
        await subscriber.ExpectMsgAsync<SubscribeAck>(3.Seconds());
        await subscriber.ExpectMsgAsync("msg-1", 3.Seconds());
        await publisher.ExpectMsgAsync<PublishSucceeded>(3.Seconds());
    }
}
// -----------------------------------------------------------------------
//  <copyright file="DistributedPubSubPublishWithAckSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//      Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

#nullable enable

using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.Cluster.Tools.PublishSubscribe.Internal;
using Akka.Configuration;
using Akka.TestKit;
using Akka.TestKit.Configs;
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

    [Theory(DisplayName = "PublishWithAck waits after the last subscriber unsubscribes")]
    [InlineData(null)]
    [InlineData("group")]
    public async Task Should_BufferPublishWithAck_When_LastSubscriberUnsubscribes(string? group)
    {
        var mediator = DistributedPubSub.Get(Sys).Mediator;
        var subscriber = CreateTestProbe();
        var publish = new PublishWithAck("topic", "message", 10.Seconds(), sendOneMessageToEachGroup: group is not null);

        mediator.Tell(new Subscribe("topic", subscriber.Ref, group));
        await ExpectMsgAsync<SubscribeAck>(3.Seconds());
        mediator.Tell(new Unsubscribe("topic", subscriber.Ref, group));
        await ExpectMsgAsync<UnsubscribeAck>(3.Seconds());

        mediator.Tell(publish);
        await ExpectNoMsgAsync(200.Milliseconds());

        mediator.Tell(new Subscribe("topic", subscriber.Ref, group));
        await ExpectMsgAsync<SubscribeAck>(3.Seconds());
        await subscriber.ExpectMsgAsync("message", 3.Seconds());
        await ExpectMsgAsync(new PublishSucceeded(publish), 3.Seconds());
    }

    [Fact(DisplayName = "PublishWithAck waits after the last subscriber terminates")]
    public async Task Should_BufferPublishWithAck_When_LastSubscriberTerminates()
    {
        var mediator = DistributedPubSub.Get(Sys).Mediator;
        var subscriber = CreateTestProbe();
        var publish = new PublishWithAck("topic", "message", 10.Seconds());

        mediator.Tell(new Subscribe("topic", subscriber.Ref));
        await ExpectMsgAsync<SubscribeAck>(3.Seconds());
        Watch(subscriber.Ref);
        Sys.Stop(subscriber.Ref);
        await ExpectTerminatedAsync(subscriber.Ref, 3.Seconds());
        await AwaitAssertAsync(async () =>
        {
            var count = await mediator.Ask<int>(new CountSubscribers("topic"), 3.Seconds());
            count.ShouldBe(0);
        }, 5.Seconds());

        mediator.Tell(publish);
        await ExpectNoMsgAsync(200.Milliseconds());

        var replacement = CreateTestProbe();
        mediator.Tell(new Subscribe("topic", replacement.Ref));
        await ExpectMsgAsync<SubscribeAck>(3.Seconds());
        await replacement.ExpectMsgAsync("message", 3.Seconds());
        await ExpectMsgAsync(new PublishSucceeded(publish), 3.Seconds());
    }

    [Fact(DisplayName = "PublishWithAck times out at its original deadline after an empty topic is retried")]
    public async Task Should_KeepOriginalDeadline_When_EmptyTopicIsRetried()
    {
        var config = TestConfigs.TestSchedulerConfig.WithFallback(Sys.Settings.Config);
        await using var kit = new TestKit.Xunit.TestKit(config, output: Output);
        var scheduler = (TestScheduler)kit.Sys.Scheduler;
        var mediator = DistributedPubSub.Get(kit.Sys).Mediator;
        var probe = kit.CreateTestProbe();
        var publish = new PublishWithAck("topic", "message", 50.Milliseconds());
        var replyTimeout = 3.Seconds();

        probe.Send(mediator, new Subscribe("topic", probe.Ref));
        await probe.ExpectMsgAsync<SubscribeAck>(replyTimeout);
        probe.Send(mediator, new Unsubscribe("topic", probe.Ref));
        await probe.ExpectMsgAsync<UnsubscribeAck>(replyTimeout);

        probe.Send(mediator, publish);
        probe.Send(mediator, new Identify("buffered"));
        await probe.ExpectMsgAsync<ActorIdentity>(replyTimeout);
        scheduler.Advance(publish.Timeout / 2);

        probe.Send(mediator, new NewBucketKeysAdded([$"{mediator.Path.ToStringWithoutAddress()}/topic"]));
        probe.Send(mediator, new Identify("retry-queued"));
        await probe.ExpectMsgAsync<ActorIdentity>(replyTimeout);
        // The flush enqueues a retry, so wait for that mailbox turn before advancing time.
        probe.Send(mediator, new Identify("replayed"));
        await probe.ExpectMsgAsync<ActorIdentity>(replyTimeout);
        scheduler.Advance(publish.Timeout / 2);

        await probe.ExpectMsgAsync(new PublishFailed(publish, PublishFailReason.Timeout), replyTimeout);
    }
}

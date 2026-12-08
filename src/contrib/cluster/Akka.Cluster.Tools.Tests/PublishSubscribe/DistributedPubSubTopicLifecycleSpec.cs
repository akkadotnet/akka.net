// -----------------------------------------------------------------------
//  <copyright file="DistributedPubSubTopicLifecycleSpec.cs" company="Akka.NET Project">
//      Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//      Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
//  </copyright>
// -----------------------------------------------------------------------

#nullable enable

using System;
using System.Reflection;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Cluster.Tools.PublishSubscribe;
using Akka.Cluster.Tools.PublishSubscribe.Internal;
using Akka.Configuration;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Cluster.Tools.Tests.PublishSubscribe;

/// <summary>
/// Covers how the mediator's topic and group actors are pruned, and how the mediator behaves with the
/// registry entries (and tombstones) they leave behind.
/// </summary>
[Collection(nameof(DistributedPubSubMediatorSpec))]
public class DistributedPubSubTopicLifecycleSpec : AkkaSpec
{
    private static readonly TimeSpan AckTimeout = TimeSpan.FromSeconds(3);

    public DistributedPubSubTopicLifecycleSpec(ITestOutputHelper output) : base(GetConfig(), output)
    {
    }

    private static Config GetConfig() => ConfigurationFactory.ParseString("""
        akka.actor.provider = cluster
        akka.loglevel = INFO
        akka.cluster.pub-sub.send-to-dead-letters-when-no-subscribers = off
        """);

    private IActorRef NewMediator(string name, TimeSpan removedTimeToLive)
    {
        var settings = DistributedPubSubSettings.Create(Sys).WithRemovedTimeToLive(removedTimeToLive);
        return Sys.ActorOf(DistributedPubSubMediator.Props(settings), name);
    }

    private async Task SubscribeAsync(IActorRef mediator, string topic, TestProbe subscriber, string? group = null)
    {
        mediator.Tell(new Subscribe(topic, subscriber.Ref, group), subscriber.Ref);
        await subscriber.ExpectMsgAsync<SubscribeAck>(AckTimeout);
    }

    private async Task UnsubscribeAsync(IActorRef mediator, string topic, TestProbe subscriber, string? group = null)
    {
        mediator.Tell(new Unsubscribe(topic, subscriber.Ref, group), subscriber.Ref);
        await subscriber.ExpectMsgAsync<UnsubscribeAck>(AckTimeout);
    }

    private async Task AwaitActorStoppedAsync(string path)
    {
        await AwaitAssertAsync(async () =>
        {
            var identity = await Sys.ActorSelection(path).Ask<ActorIdentity>(new Identify(1), AckTimeout);
            identity.Subject.Should().BeNull($"[{path}] should have been stopped after removed-time-to-live");
        }, TimeSpan.FromSeconds(8), TimeSpan.FromMilliseconds(250));
    }

    private async Task StopGroupActorAsync(string groupPath)
    {
        var group = await Sys.ActorSelection(groupPath).ResolveOne(AckTimeout);
        Watch(group);
        group.Tell(PoisonPill.Instance);
        await ExpectTerminatedAsync(group, AckTimeout);
    }

    [Fact(DisplayName = "Should keep the replacement topic subscribed when an old notification arrives")]
    public async Task Should_KeepReplacementSubscribed_When_PreviousTopicReportsItsLastSubscriber()
    {
        const string topic = "jobs";
        var mediator = NewMediator("replacementMediator", TimeSpan.FromMilliseconds(200));
        var subscriber = CreateTestProbe();
        await SubscribeAsync(mediator, topic, subscriber);
        var path = "/user/replacementMediator/jobs";
        var previous = await Sys.ActorSelection(path).ResolveOne(AckTimeout);
        await UnsubscribeAsync(mediator, topic, subscriber);
        await AwaitActorStoppedAsync(path);

        await SubscribeAsync(mediator, topic, subscriber);
        mediator.Tell(LastSubscriberRemoved.Instance, previous);
        mediator.Tell(new PublishWithAck(topic, "next", AckTimeout), TestActor);
        await subscriber.ExpectMsgAsync("next", AckTimeout);
        await ExpectMsgAsync<PublishSucceeded>(AckTimeout);
    }

    [Fact(DisplayName = "Should_not_forward_NoMoreSubscribers_to_topic_subscribers_When_group_becomes_empty")]
    public async Task Should_not_forward_NoMoreSubscribers_to_topic_subscribers_When_group_becomes_empty()
    {
        var mediator = NewMediator("lifecycleMediator1", TimeSpan.FromSeconds(1));
        var direct = CreateTestProbe("direct");
        var grouped = CreateTestProbe("grouped");

        await SubscribeAsync(mediator, "topic1", direct);
        await SubscribeAsync(mediator, "topic1", grouped, "g");
        await UnsubscribeAsync(mediator, "topic1", grouped, "g");

        // the empty group prunes itself after removed-time-to-live; its internal NoMoreSubscribers signal is
        // handled by the topic actor and never reaches the topic's direct subscriber
        await AwaitActorStoppedAsync("/user/lifecycleMediator1/topic1/g");
        await direct.ExpectNoMsgAsync(TimeSpan.FromSeconds(1));
    }

    [Fact(DisplayName = "Should_stop_group_and_topic_actors_When_they_are_empty_for_removed_time_to_live")]
    public async Task Should_stop_group_and_topic_actors_When_they_are_empty_for_removed_time_to_live()
    {
        var mediator = NewMediator("lifecycleMediator2", TimeSpan.FromSeconds(1));
        var grouped = CreateTestProbe("grouped2");

        await SubscribeAsync(mediator, "topic2", grouped, "g");
        await UnsubscribeAsync(mediator, "topic2", grouped, "g");

        await AwaitActorStoppedAsync("/user/lifecycleMediator2/topic2/g");
        // the topic had only that group, so it is pruned as well
        await AwaitActorStoppedAsync("/user/lifecycleMediator2/topic2");

        // and the topic can be used again
        await SubscribeAsync(mediator, "topic2", grouped, "g");
        mediator.Tell(new Publish("topic2", "after-prune", sendOneMessageToEachGroup: true));
        await grouped.ExpectMsgAsync("after-prune", AckTimeout);
    }

    [Fact(DisplayName = "Should_keep_unrelated_subscriptions_When_publishing_to_each_group_after_group_actor_terminated")]
    public async Task Should_keep_unrelated_subscriptions_When_publishing_to_each_group_after_group_actor_terminated()
    {
        var mediator = NewMediator("lifecycleMediator3", TimeSpan.FromSeconds(120));
        var grouped = CreateTestProbe("grouped3");
        var other = CreateTestProbe("other3");

        await SubscribeAsync(mediator, "other-topic", other);
        await SubscribeAsync(mediator, "topic3", grouped, "g");

        // the mediator replaces the terminated group's registration with a tombstone
        await StopGroupActorAsync("/user/lifecycleMediator3/topic3/g");

        // a tombstone is not a routee: routing to it used to throw inside the mediator, which restarted and
        // lost every local subscription
        await EventFilter.Exception<NullReferenceException>().ExpectAsync(0, async () =>
        {
            await AwaitAssertAsync(async () =>
            {
                mediator.Tell(new Publish("topic3", "to-each-group", sendOneMessageToEachGroup: true));
                mediator.Tell(new Publish("other-topic", "still-subscribed"));
                await other.ExpectMsgAsync("still-subscribed", TimeSpan.FromMilliseconds(500));
            }, AckTimeout);
        });

        await grouped.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300));
    }

    [Fact(DisplayName = "Should_buffer_PublishWithAck_When_publishing_to_each_group_and_only_removed_groups_remain")]
    public async Task Should_buffer_PublishWithAck_When_publishing_to_each_group_and_only_removed_groups_remain()
    {
        var mediator = NewMediator("lifecycleMediator4", TimeSpan.FromSeconds(120));
        var grouped = CreateTestProbe("grouped4");
        var publisher = CreateTestProbe("publisher4");

        await SubscribeAsync(mediator, "topic4", grouped, "g");
        await StopGroupActorAsync("/user/lifecycleMediator4/topic4/g");

        // wait until the mediator has replaced the group's registration with a tombstone (only the topic is left)
        await AwaitAssertAsync(async () =>
        {
            var registered = await mediator.Ask<int>(Count.Instance, AckTimeout);
            registered.Should().Be(1);
        }, AckTimeout);

        // the only group left is a tombstone, which can't receive the message, so it must not be acked
        mediator.Tell(new PublishWithAck("topic4", "nobody-listens", TimeSpan.FromSeconds(10), sendOneMessageToEachGroup: true),
            publisher.Ref);
        await publisher.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(500));

        // a new group subscriber gets the buffered message
        await SubscribeAsync(mediator, "topic4", grouped, "g");
        await grouped.ExpectMsgAsync("nobody-listens", AckTimeout);
        var succeeded = await publisher.ExpectMsgAsync<PublishSucceeded>(AckTimeout);
        succeeded.Message.Message.Should().Be("nobody-listens");
    }

    [Theory(DisplayName = "Should_not_deliver_to_other_topic_When_publishing_to_each_group_and_topic_names_share_a_prefix")]
    [InlineData("orders", "ORDERS")] // culture-aware comparison treats these as nearly equal
    [InlineData("orders", "Orders")]
    [InlineData("orders", "orders0")] // the key range end (topic + "0") belongs to another topic
    public async Task Should_not_deliver_to_other_topic_When_publishing_to_each_group_and_topic_names_share_a_prefix(
        string topic, string otherTopic)
    {
        var mediator = NewMediator("lifecycleMediator5", TimeSpan.FromSeconds(120));
        var subscriber = CreateTestProbe("subscriber5");
        var otherSubscriber = CreateTestProbe("otherSubscriber5");

        await SubscribeAsync(mediator, topic, subscriber, "g");
        await SubscribeAsync(mediator, otherTopic, otherSubscriber, "g");
        // a direct subscription too, so the other topic's own actor (key "/user/<mediator>/<otherTopic>") has
        // a subscriber that would see anything routed to it
        await SubscribeAsync(mediator, otherTopic, otherSubscriber);

        mediator.Tell(new Publish(topic, "only-for-this-topic", sendOneMessageToEachGroup: true));

        await subscriber.ExpectMsgAsync("only-for-this-topic", AckTimeout);
        await otherSubscriber.ExpectNoMsgAsync(TimeSpan.FromSeconds(1));
    }

    [Fact(DisplayName = "Should_return_only_topic_names_When_getting_topics_with_group_subscriptions_and_put_registrations")]
    public async Task Should_return_only_topic_names_When_getting_topics_with_group_subscriptions_and_put_registrations()
    {
        var mediator = NewMediator("lifecycleMediator6", TimeSpan.FromSeconds(120));
        var grouped = CreateTestProbe("grouped6");
        var direct = CreateTestProbe("direct6");
        var registered = CreateTestProbe("registered6");

        await SubscribeAsync(mediator, "topic6", grouped, "g");
        await SubscribeAsync(mediator, "topic6b", direct);
        mediator.Tell(new Put(registered.Ref));

        await AwaitAssertAsync(async () =>
        {
            var topics = await mediator.Ask<CurrentTopics>(GetTopics.Instance, AckTimeout);
            topics.Topics.Should().BeEquivalentTo("topic6", "topic6b");
        }, AckTimeout);
    }

    [Fact(DisplayName = "Should_not_cache_topic_names_When_publishing_counting_or_unsubscribing_without_a_local_topic")]
    public async Task Should_not_cache_topic_names_When_publishing_counting_or_unsubscribing_without_a_local_topic()
    {
        var settings = DistributedPubSubSettings.Create(Sys);
        var mediatorRef = ActorOfAsTestActorRef<DistributedPubSubMediator>(
            DistributedPubSubMediator.Props(settings), "lifecycleMediator7");
        var publisher = CreateTestProbe("publisher7");

        for (var i = 0; i < 100; i++)
        {
            mediatorRef.Tell(new Publish($"publish-only-{i}", "msg"), publisher.Ref);
            mediatorRef.Tell(new Publish($"publish-groups-{i}", "msg", sendOneMessageToEachGroup: true), publisher.Ref);
            mediatorRef.Tell(new CountSubscribers($"count-only-{i}"), publisher.Ref);
            mediatorRef.Tell(new Unsubscribe($"unsubscribe-only-{i}", publisher.Ref), publisher.Ref);
        }

        for (var i = 0; i < 100; i++)
            await publisher.ExpectMsgAsync<int>(AckTimeout);

        var cache = GetCache(mediatorRef.UnderlyingActor);
        cache.TopicToEncodedMap.Should().BeEmpty();
        cache.EncodedToTopicMap.Should().BeEmpty();
        cache.MakeKeyMap.Should().BeEmpty();
        cache.MakeKeyReverseMap.Should().BeEmpty();

        // a subscription still populates the cache, and the entry goes when the topic actor stops
        var subscriber = CreateTestProbe("subscriber7");
        await SubscribeAsync(mediatorRef, "subscribed", subscriber);
        cache.TopicToEncodedMap.Should().ContainKey("subscribed");
    }

    private static PubSubCache GetCache(DistributedPubSubMediator mediator)
    {
        var field = typeof(DistributedPubSubMediator).GetField("_cache", BindingFlags.Instance | BindingFlags.NonPublic);
        field.Should().NotBeNull();
        return (PubSubCache)field!.GetValue(mediator)!;
    }
}

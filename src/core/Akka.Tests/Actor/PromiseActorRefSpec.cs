//-----------------------------------------------------------------------
// <copyright file="PromiseActorRefSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Dispatch.SysMsg;
using Akka.TestKit;
using Xunit;

namespace Akka.Tests.Actor
{
    public sealed class PromiseActorRefSpec : AkkaSpec
    {
        public PromiseActorRefSpec(ITestOutputHelper output) : base(output)
        {
        }

        private PromiseActorRef CreatePromise(TimeSpan timeout)
        {
            return PromiseActorRef.Apply(((ExtendedActorSystem)Sys).Provider, timeout, "target", "message");
        }

        [Fact(DisplayName = "Should_DeliverTerminated_When_AWatchedPromiseActorRefTimesOut")]
        public async Task Should_DeliverTerminated_When_AWatchedPromiseActorRefTimesOut()
        {
            var promise = CreatePromise(TimeSpan.FromMilliseconds(300));
            var probe = CreateTestProbe();
            probe.Watch(promise);

            await probe.ExpectTerminatedAsync(promise, TimeSpan.FromSeconds(3));
        }

        [Fact(DisplayName = "Should_DeliverTerminated_When_AWatchedPromiseActorRefReceivesItsReply")]
        public async Task Should_DeliverTerminated_When_AWatchedPromiseActorRefReceivesItsReply()
        {
            var promise = CreatePromise(TimeSpan.FromSeconds(30));
            var probe = CreateTestProbe();
            probe.Watch(promise);
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));

            promise.Tell("reply");

            await probe.ExpectTerminatedAsync(promise, TimeSpan.FromSeconds(3));
            (await promise.Result.WaitAsync(TimeSpan.FromSeconds(3))).ShouldBe("reply");
        }

        [Fact(DisplayName = "Should_NotNotifyEarly_When_TheSameWatcherWatchesAPromiseActorRefTwice")]
        public async Task Should_NotNotifyEarly_When_TheSameWatcherWatchesAPromiseActorRefTwice()
        {
            var promise = CreatePromise(TimeSpan.FromSeconds(30));
            var probe = CreateTestProbe();
            probe.Watch(promise);
            // a duplicate Watch must be a no-op, not a death notification for a live actor
            promise.SendSystemMessage(new Watch(promise, (IInternalActorRef)probe.Ref));
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));

            promise.Stop();

            await probe.ExpectTerminatedAsync(promise, TimeSpan.FromSeconds(3));
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(200));
        }

        [Fact(DisplayName = "Should_DeliverTerminatedRightAway_When_WatchingAnAlreadyStoppedPromiseActorRef")]
        public async Task Should_DeliverTerminatedRightAway_When_WatchingAnAlreadyStoppedPromiseActorRef()
        {
            var promise = CreatePromise(TimeSpan.FromSeconds(30));
            promise.Stop();

            var probe = CreateTestProbe();
            probe.Watch(promise);

            await probe.ExpectTerminatedAsync(promise, TimeSpan.FromSeconds(3));
        }
    }
}

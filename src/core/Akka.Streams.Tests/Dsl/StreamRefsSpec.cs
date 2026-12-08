//-----------------------------------------------------------------------
// <copyright file="StreamRefsSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using Akka.Actor;
using System;
using Akka.Actor.Internal;
using Akka.Configuration;
using Akka.Streams.Dsl;
using Akka.Streams.Implementation.StreamRef;
using Akka.Streams.TestKit;
using Akka.TestKit;
using Akka.TestKit.Extensions;
using FluentAssertions;
using System.Linq;
using System.Threading.Tasks;
using Akka.TestKit.Xunit.Attributes;
using FluentAssertions.Extensions;
using Xunit;

namespace Akka.Streams.Tests
{
    internal sealed class DataSourceActor : ActorBase
    {
        public static Props Props(IActorRef probe) =>
            Akka.Actor.Props.Create(() => new DataSourceActor(probe));//.WithDispatcher("akka.test.stream-dispatcher");

        private readonly IActorRef _probe;
        private readonly ActorMaterializer _materializer;

        public DataSourceActor(IActorRef probe)
        {
            _probe = probe;
            _materializer = Context.System.Materializer();
        }

        protected override void PostStop()
        {
            base.PostStop();
            _materializer.Dispose();
        }

        protected override bool Receive(object message)
        {
            switch (message)
            {
                case "give":
                    {
                        /*
                         * Here we're able to send a source to a remote recipient
                         * For them it's a Source; for us it is a Sink we run data "into"
                         */
                        var source = Source.From(new[] { "hello", "world" });
                        var aref = source.RunWith(StreamRefs.SourceRef<string>(), _materializer);
                        var sender = this.Sender;
                        aref.PipeTo(sender);
                        return true;
                    }
                case "give-infinite":
                    {
                        var source = Source.From(Enumerable.Range(1, int.MaxValue).Select(i => "ping-" + i));
                        var t = source.ToMaterialized(StreamRefs.SourceRef<string>(), Keep.Right).Run(_materializer);
                        var sender = this.Sender;
                        t.PipeTo(sender);
                        return true;
                    }
                case "give-fail":
                    {
                        var r = Source.Failed<string>(new Exception("Boom!"))
                            .RunWith(StreamRefs.SourceRef<string>(), _materializer);
                        var sender = this.Sender;
                        r.PipeTo(sender);
                        return true;
                    }
                case "give-complete-asap":
                    {
                        var r = Source.Empty<string>().RunWith(StreamRefs.SourceRef<string>(), _materializer);
                        var sender = this.Sender;
                        r.PipeTo(sender);
                        return true;
                    }
                case "give-subscribe-timeout":
                    {
                        var r = Source.Repeat("is anyone there?")
                            .ToMaterialized(StreamRefs.SourceRef<string>(), Keep.Right)
                            .WithAttributes(StreamRefAttributes.CreateSubscriptionTimeout(TimeSpan.FromMilliseconds(500)))
                            .Run(_materializer);
                        var sender = this.Sender;
                        r.PipeTo(sender);
                        return true;
                    }
                case "receive":
                    {
                        /*
                         * We write out code, knowing that the other side will stream the data into it.
                         * For them it's a Sink; for us it's a Source.
                         */
                        var sink = StreamRefs.SinkRef<string>().To(Sink.ActorRef<string>(_probe, "<COMPLETE>", ex => new Status.Failure(ex)))
                            .Run(_materializer);
                        var sender = this.Sender;
                        sink.PipeTo(sender);
                        return true;
                    }
                case "receive-ignore":
                    {
                        var sink = StreamRefs.SinkRef<string>().To(Sink.Ignore<string>()).Run(_materializer);
                        var sender = Sender;
                        sink.PipeTo(sender);
                        return true;
                    }
                case "receive-subscribe-timeout":
                    {
                        var sink = StreamRefs.SinkRef<string>()
                            .WithAttributes(StreamRefAttributes.CreateSubscriptionTimeout(TimeSpan.FromMilliseconds(500)))
                            .To(Sink.ActorRef<string>(_probe, "<COMPLETE>", ex => new Status.Failure(ex)))
                            .Run(_materializer);
                        var sender = this.Sender;
                        sink.PipeTo(sender);
                        return true;
                    }
                case "receive-32":
                    {
                        //                    var t = StreamRefs.SinkRef<string>()
                        //                        .ToMaterialized(TestSink.SinkProbe<string>(Context.System), Keep.Both)
                        //                        .Run(_materializer);
                        //
                        //                    var sink = t.Item1;
                        //                    var driver = t.Item2;
                        //                    Task.Run(() =>
                        //                    {
                        //                        driver.EnsureSubscription();
                        //                        driver.Request(2);
                        //                        driver.ExpectNext();
                        //                        driver.ExpectNext();
                        //                        driver.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
                        //                        driver.Request(30);
                        //                        driver.ExpectNextN(30);
                        //
                        //                        return "<COMPLETED>";
                        //                    }).PipeTo(_probe);

                        return true;
                    }
                default: return false;
            }
        }
    }

    internal sealed class SourceMsg
    {
        public ISourceRef<string> DataSource { get; }

        public SourceMsg(ISourceRef<string> dataSource)
        {
            DataSource = dataSource;
        }
    }

    internal sealed class BulkSourceMsg
    {
        public ISourceRef<ReadOnlyMemory<byte>> DataSource { get; }

        public BulkSourceMsg(ISourceRef<ReadOnlyMemory<byte>> dataSource)
        {
            DataSource = dataSource;
        }
    }

    internal sealed class SinkMsg
    {
        public ISinkRef<string> DataSink { get; }

        public SinkMsg(ISinkRef<string> dataSink)
        {
            DataSink = dataSink;
        }
    }

    internal sealed class BulkSinkMsg
    {
        public ISinkRef<ReadOnlyMemory<byte>> DataSink { get; }

        public BulkSinkMsg(ISinkRef<ReadOnlyMemory<byte>> dataSink)
        {
            DataSink = dataSink;
        }
    }

    public class StreamRefsSpec : AkkaSpec
    {
        // One cold stream-ref handshake is three one-way remote hops. Budget it
        // explicitly, between the product's own two clocks: demand redelivery retries
        // every 1 s, and the subscription timeout fires at 30 s. 15 s allows fourteen
        // redeliveries and still fails before the product's guard would mask it.
        private static readonly TimeSpan RemoteTimeout = TimeSpan.FromSeconds(15);

        public static Config Config()
        {
            return ConfigurationFactory.ParseString(@"
            akka {
              loglevel = INFO
              actor {
                provider = remote
                serialize-messages = off
              }
              remote.dot-netty.tcp {
                port = 0
                hostname = ""127.0.0.1""
              }
            }");
        }

        public StreamRefsSpec(ITestOutputHelper output) : this(Config(), output: output)
        {
        }

        protected StreamRefsSpec(Config config, ITestOutputHelper output = null) : base(config, output)
        {
            Materializer = Sys.Materializer();
            RemoteSystem = ActorSystem.Create("remote-system", Config());
            InitializeLogger(RemoteSystem);
            _probe = CreateTestProbe();
        }

        public override async ValueTask InitializeAsync()
        {
            await base.InitializeAsync();

            var it = RemoteSystem.ActorOf(DataSourceActor.Props(_probe.Ref), "remoteActor");
            var remoteAddress = ((ActorSystemImpl)RemoteSystem).Provider.DefaultAddress;
            Sys.ActorSelection(it.Path.ToStringWithAddress(remoteAddress)).Tell(new Identify("hi"));

            _remoteActor = (await ExpectMsgAsync<ActorIdentity>(TimeSpan.FromSeconds(30))).Subject;
        }

        public override async ValueTask DisposeAsync()
        {
            // Remote system first: its DataSourceActor holds a direct IActorRef into the
            // local Sys. ShutdownAsync does not pin a thread pool thread the way the
            // synchronous Shutdown() does, which matters on a 2-vCPU agent.
            await ShutdownAsync(RemoteSystem);

            // base chains Dispose(true) -> AfterAll() -> BeforeTermination() ->
            // Materializer.Dispose(), then shuts Sys down without blocking. This keeps
            // the original teardown order: remote system, local materializer, local Sys.
            await base.DisposeAsync();
        }

        protected readonly ActorSystem RemoteSystem;
        protected readonly ActorMaterializer Materializer;
        private readonly TestProbe _probe;
        private IActorRef _remoteActor;

        protected override void BeforeTermination()
        {
            base.BeforeTermination();
            Materializer.Dispose();
        }

        [Fact]
        public async Task SourceRef_must_send_messages_via_remoting()
        {
            _remoteActor.Tell("give", TestActor);
            var sourceRef = await ExpectMsgAsync<ISourceRef<string>>();

            sourceRef.Source.RunWith(Sink.ActorRef<string>(_probe.Ref, "<COMPLETE>", ex => new Status.Failure(ex)), Materializer);

            await _probe.ExpectMsgAsync("hello");
            await _probe.ExpectMsgAsync("world");
            await _probe.ExpectMsgAsync("<COMPLETE>");
        }

        [Fact]
        public async Task SourceRef_must_fail_when_remote_source_failed()
        {
            _remoteActor.Tell("give-fail", TestActor);
            var sourceRef = await ExpectMsgAsync<ISourceRef<string>>();

            sourceRef.Source.RunWith(Sink.ActorRef<string>(_probe.Ref, "<COMPLETE>", ex => new Status.Failure(ex)), Materializer);

            var f = await _probe.ExpectMsgAsync<Status.Failure>();
            f.Cause.Message.Should().Contain("Remote stream (");
            f.Cause.Message.Should().Contain("Boom!");
        }

        [Fact]
        public async Task SourceRef_must_complete_properly_when_remote_source_is_empty()
        {
            // this is a special case since it makes sure that the remote stage is still there when we connect to it
            _remoteActor.Tell("give-complete-asap", TestActor);
            var sourceRef = await ExpectMsgAsync<ISourceRef<string>>();

            sourceRef.Source.RunWith(Sink.ActorRef<string>(_probe.Ref, "<COMPLETE>", ex => new Status.Failure(ex)), Materializer);

            await _probe.ExpectMsgAsync("<COMPLETE>");
        }

        [Fact]
        public async Task SourceRef_must_respect_backpressure_from_implied_by_target_Sink()
        {
            _remoteActor.Tell("give-infinite", TestActor);
            var sourceRef = await ExpectMsgAsync<ISourceRef<string>>();

            var probe = sourceRef.Source.RunWith(this.SinkProbe<string>(), Materializer);

            await probe.EnsureSubscriptionAsync();
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));

            probe.Request(1);
            await probe.ExpectNextAsync("ping-1");
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));

            probe.Request(20);
            await probe.ExpectNextNAsync(Enumerable.Range(1, 20).Select(i => "ping-" + (i + 1)));
            probe.Cancel();

            // since no demand anyway
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));

            // should not cause more pulling, since we issued a cancel already
            probe.Request(10);
            await probe.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));
        }

        [Fact]
        public async Task SourceRef_must_receive_timeout_if_subscribing_too_late_to_the_source_ref()
        {
            _remoteActor.Tell("give-subscribe-timeout", TestActor);
            var sourceRef = await ExpectMsgAsync<ISourceRef<string>>();


            // not materializing it, awaiting the timeout... There is no observable event to
            // wait on here (the subscription timeout fires on the remote side with nothing
            // materialized locally to signal it), so this is a genuine wall-clock wait for the
            // 500 ms subscription timeout to elapse.
            await Task.Delay(Dilated(800.Milliseconds()));

            var probe = sourceRef.Source.RunWith(this.SinkProbe<string>(), Materializer);

            // the local "remote sink" should cancel, since it should notice the origin target actor is dead
            await probe.EnsureSubscriptionAsync();
            var ex = await probe.ExpectErrorAsync();
            ex.Message.Should().Contain("has terminated unexpectedly");
        }

        [LocalFact(SkipLocal = "Racy on Azure DevOps")]
        public async Task SourceRef_must_not_receive_subscription_timeout_when_got_subscribed()
        {
            _remoteActor.Tell("give-subscribe-timeout", TestActor);
            var remoteSource = await ExpectMsgAsync<ISourceRef<string>>();
            // materialize directly and start consuming, timeout is 500ms
            var eventualString = remoteSource.Source
                .Throttle(1, 100.Milliseconds(), 1, ThrottleMode.Shaping)
                .Take(60)
                .RunWith(Sink.Seq<string>(), Materializer);

            (await eventualString.AwaitWithTimeout(8.Seconds())).Should().BeTrue();
        }

        [Fact]
        public async Task SourceRef_must_not_receive_timeout_when_data_is_being_sent()
        {
            _remoteActor.Tell("give-infinite", TestActor);
            var remoteSource = await ExpectMsgAsync<ISourceRef<string>>();

            var done = remoteSource.Source
                .Throttle(1, 200.Milliseconds(), 1, ThrottleMode.Shaping)
                .TakeWithin(5.Seconds()) // which is > than the subscription timeout (so we make sure the timeout was cancelled
                .RunWith(Sink.Seq<string>(), Materializer);

            (await done.AwaitWithTimeout(8.Seconds())).Should().BeTrue();
        }

        [Fact]
        public async Task SinkRef_must_receive_elements_via_remoting()
        {
            _remoteActor.Tell("receive", TestActor);

            // one wire round trip plus a remote materialization
            var remoteSink = await ExpectMsgAsync<ISinkRef<string>>(RemoteTimeout);

            // WatchTermination sits between the source and the SinkRef stage. Source.From
            // can only emit once the stage pulls, and the stage only pulls once
            // CumulativeDemand has come back over the wire. So this task completing IS the
            // handshake, asserted as an event instead of as a wall-clock window.
            var sent = Source.From(new[] { "hello", "world" })
                .WatchTermination(Keep.Right)
                .To(remoteSink.Sink)
                .Run(Materializer);

            (await sent.AwaitWithTimeout(RemoteTimeout))
                .Should().BeTrue("the SinkRef demand handshake should complete");

            await _probe.ExpectMsgAsync("hello", RemoteTimeout);
            await _probe.ExpectMsgAsync("world", RemoteTimeout);
            await _probe.ExpectMsgAsync("<COMPLETE>", RemoteTimeout);
        }

        [Fact]
        public async Task SinkRef_must_fail_origin_if_remote_Sink_gets_a_failure()
        {
            _remoteActor.Tell("receive", TestActor);
            var remoteSink = await ExpectMsgAsync<ISinkRef<string>>();

            Source.Failed<string>(new Exception("Boom!"))
                .To(remoteSink.Sink)
                .Run(Materializer);

            var failure = await _probe.ExpectMsgAsync<Status.Failure>();
            failure.Cause.Message.Should().Contain("Remote stream (");
            failure.Cause.Message.Should().Contain("Boom!");
        }

        [Fact]
        public async Task SinkRef_must_receive_hundreds_of_elements_via_remoting()
        {
            _remoteActor.Tell("receive", TestActor);
            var remoteSink = await ExpectMsgAsync<ISinkRef<string>>();

            var msgs = Enumerable.Range(1, 100).Select(i => "payload-" + i).ToArray();

            Source.From(msgs).RunWith(remoteSink.Sink, Materializer);

            foreach (var msg in msgs)
            {
                await _probe.ExpectMsgAsync(msg);
            }

            await _probe.ExpectMsgAsync("<COMPLETE>");
        }

        [Fact]
        public async Task SinkRef_must_receive_timeout_if_subscribing_too_late_to_the_sink_ref()
        {
            _remoteActor.Tell("receive-subscribe-timeout", TestActor);
            var remoteSink = await ExpectMsgAsync<ISinkRef<string>>();

            // not materializing it, awaiting the timeout... There is no observable event to
            // wait on here (the subscription timeout fires on the remote side with nothing
            // materialized locally to signal it), so this is a genuine wall-clock wait for the
            // 500 ms subscription timeout to elapse.
            await Task.Delay(Dilated(800.Milliseconds()));

            var probe = this.SourceProbe<string>().To(remoteSink.Sink).Run(Materializer);

            var failure = await _probe.ExpectMsgAsync<Status.Failure>();
            failure.Cause.Message.Should().Contain("Remote side did not subscribe (materialize) handed out Sink reference");

            // the local "remote sink" should cancel, since it should notice the origin target actor is dead
            await probe.ExpectCancellationAsync();
        }

        [LocalFact(SkipLocal = "Racy on Azure DevOps")]
        public async Task SinkRef_must_not_receive_timeout_if_subscribing_is_already_done_to_the_sink_ref()
        {
            _remoteActor.Tell("receive-subscribe-timeout", TestActor);
            var remoteSink = await ExpectMsgAsync<ISinkRef<string>>();
            Source.Repeat("whatever")
                .Throttle(1, 100.Milliseconds(), 1, ThrottleMode.Shaping)
                .Take(10)
                .RunWith(remoteSink.Sink, Materializer);

            for (int i = 0; i < 10; i++)
            {
                await _probe.ExpectMsgAsync("whatever");
            }

            await _probe.ExpectMsgAsync("<COMPLETE>");
        }

        [Fact]
        public async Task SinkRef_must_not_receive_timeout_while_data_is_being_sent()
        {
            _remoteActor.Tell("receive-ignore", TestActor);
            var remoteSink = await ExpectMsgAsync<ISinkRef<string>>();

            var done =
                Source.Repeat("hello-24934")
                    .Throttle(1, 300.Milliseconds(), 1, ThrottleMode.Shaping)
                    .TakeWithin(5.Seconds()) // which is > than the subscription timeout (so we make sure the timeout was cancelled)
                    .AlsoToMaterialized(Sink.Last<string>(), Keep.Right)
                    .To(remoteSink.Sink)
                    .Run(Materializer);

            (await done.AwaitWithTimeout(8.Seconds())).Should().BeTrue();

        }

        [Fact(Skip = "FIXME: how to pass test assertions to remote system?")]
        public async Task SinkRef_must_respect_backpressure_implied_by_origin_Sink()
        {
            _remoteActor.Tell("receive-32", TestActor);
            var sinkRef = await ExpectMsgAsync<ISinkRef<string>>();

            Source.Repeat("hello").RunWith(sinkRef.Sink, Materializer);

            // if we get this message, it means no checks in the request/expect semantics were broken, good!
            await _probe.ExpectMsgAsync("<COMPLETED>");
        }

        [Fact]
        public async Task SinkRef_must_not_allow_materializing_multiple_times()
        {
            _remoteActor.Tell("receive-subscribe-timeout", TestActor);
            var sinkRef = await ExpectMsgAsync<ISinkRef<string>>();

            var p1 = this.SourceProbe<string>().To(sinkRef.Sink).Run(Materializer);
            await p1.EnsureSubscriptionAsync();
            var req = await p1.ExpectRequestAsync();

            var p2 = this.SourceProbe<string>().To(sinkRef.Sink).Run(Materializer);
            await p2.EnsureSubscriptionAsync(); // will be cancelled immediately, since it's 2nd
            await p2.ExpectCancellationAsync();
        }

        [Fact]
        public async Task SourceRef_Source_property_should_be_idempotent_issue_7895()
        {
            // Reproduction test for issue #7895: https://github.com/akkadotnet/akka.net/issues/7895
            // The .Source property creates a new SourceRefStageImpl on every access,
            // which is not idempotent behavior and can cause intermittent subscription timeouts

            // Create a SourceRef
            var sourceRef = await Source.From(new[] { 1, 2, 3 })
                .ToMaterialized(StreamRefs.SourceRef<int>(), Keep.Right)
                .Run(Materializer);

            // Access .Source property twice (simulates multiple accesses)
            // This could happen via debugger inspection, logging, serialization, etc.
            var source1 = sourceRef.Source;
            var source2 = sourceRef.Source;

            // BUG: They're NOT the same object (non-idempotent behavior)
            // Each property access creates a new Source with a new SourceRefStageImpl
            // When fixed, this assertion should PASS with ReferenceEquals(source1, source2) == true
            ReferenceEquals(source1, source2).Should().BeTrue(
                "Source property should be idempotent and return the same instance");
        }

        [Fact]
        public async Task SourceRef_multiple_materializations_cause_timeout_issue_7895()
        {
            // Reproduction test for issue #7895: https://github.com/akkadotnet/akka.net/issues/7895
            // This test demonstrates the race condition from multiple .Source property accesses
            // Multiple .Source property accesses create racing SourceRefStageImpl instances

            // Create a SourceRef with short timeout
            var sourceRef = await Source.From(Enumerable.Range(1, 100))
                .ToMaterialized(StreamRefs.SourceRef<int>(), Keep.Right)
                .WithAttributes(StreamRefAttributes.CreateSubscriptionTimeout(TimeSpan.FromSeconds(3)))
                .Run(Materializer);

            // Access .Source twice - creates TWO SourceRefStageImpl instances
            var source1 = sourceRef.Source;
            var source2 = sourceRef.Source;

            // Materialize both - they race for the same SinkRef handshake
            var task1 = source1.RunWith(Sink.Seq<int>(), Materializer);
            var task2 = source2.RunWith(Sink.Seq<int>(), Materializer);

            // Wait for both with timeout protection
            var allTasks = Task.WhenAll(
                task1.ContinueWith(t => t),
                task2.ContinueWith(t => t)
            );

            try
            {
                await allTasks;
            }
            catch
            {
                // Expected: at least one should fail
            }

            // Check results - at least one should have failed/timed out
            var results = new[] { task1, task2 };
            var completedCount = results.Count(t => t.Status == TaskStatus.RanToCompletion);
            var faultedCount = results.Count(t => t.Status == TaskStatus.Faulted);

            // Due to race condition: sometimes both fail, sometimes one succeeds
            (completedCount + faultedCount).Should().Be(2, "Both tasks should have completed or faulted");

            // At least one should have issues due to duplicate stage instances
            if (faultedCount > 0)
            {
                var failedTask = results.First(t => t.Status == TaskStatus.Faulted);
                failedTask.Exception.InnerException.Should().BeOfType<RemoteStreamRefActorTerminatedException>();
            }
        }

        [Fact(DisplayName = "Should_reject_stranger_and_keep_serving_partner_When_SinkRef_stage_receives_demand_from_second_partner")]
        public async Task Should_reject_stranger_and_keep_serving_partner_When_SinkRef_stage_receives_demand_from_second_partner()
        {
            var sourceRef = await Source.From(Enumerable.Range(1, 1000))
                .RunWith(StreamRefs.SourceRef<int>(), Materializer);

            // legitimate partner with a small receive buffer
            var partner = sourceRef.Source
                .WithAttributes(StreamRefAttributes.CreateBufferCapacity(2))
                .RunWith(this.SinkProbe<int>(), Materializer);
            await partner.RequestAsync(1);
            await partner.ExpectNextAsync(1, TimeSpan.FromSeconds(3));

            // a second (illegal) partner sends demand to the stage actor backing the SourceRef
            var stranger = CreateTestProbe();
            var stageActor = ((SourceRefImpl<int>)sourceRef).InitialPartnerRef;
            stageActor.Tell(new CumulativeDemand(100), stranger.Ref);

            // the stranger is told off, and its demand must not be adopted: otherwise the partner would be sent
            // elements beyond its own demand and fail with a buffer overflow
            var failure = await stranger.ExpectMsgAsync<RemoteStreamFailure>(TimeSpan.FromSeconds(3));
            failure.Message.Should().Contain("Illegal sender for CumulativeDemand");

            await partner.RequestAsync(1);
            await partner.ExpectNextAsync(2, TimeSpan.FromSeconds(3));
            await partner.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(500));

            await partner.RequestAsync(3);
            await partner.ExpectNextNAsync(new[] { 3, 4, 5 }, TimeSpan.FromSeconds(3));
            await partner.CancelAsync();
        }

        // The tests below use a TestProbe as the SourceRef's partner, so they can observe the demand the
        // stage sends and terminate the partner without a final RemoteStreamCompleted/RemoteStreamFailure.
        // That makes per-stream StreamRefAttributes observable without any remoting. See issue #8878.

        [Fact(DisplayName = "Should_use_BufferCapacity_attribute_When_SourceRef_requests_demand")]
        public async Task Should_use_BufferCapacity_attribute_When_SourceRef_requests_demand()
        {
            var partner = CreateTestProbe();
            var source = new SourceRefImpl<string>(partner.Ref).Source
                .WithAttributes(StreamRefAttributes.CreateBufferCapacity(4));

            var sink = source.RunWith(this.SinkProbe<string>(), Materializer);
            await sink.RequestAsync(1);

            // the initial demand fills the receive buffer, whose size comes from the attribute (default is 32)
            var demand = await partner.ExpectMsgAsync<CumulativeDemand>();
            demand.SeqNr.Should().Be(4);

            await sink.CancelAsync();
        }

        [Fact(DisplayName = "Should_use_DemandRedeliveryInterval_attribute_When_SourceRef_redelivers_demand")]
        public async Task Should_use_DemandRedeliveryInterval_attribute_When_SourceRef_redelivers_demand()
        {
            var partner = CreateTestProbe();
            var source = new SourceRefImpl<string>(partner.Ref).Source
                .WithAttributes(StreamRefAttributes.CreateDemandRedeliveryInterval(TimeSpan.FromMilliseconds(100)));

            var sink = source.RunWith(this.SinkProbe<string>(), Materializer);
            await sink.RequestAsync(1);

            var first = await partner.ExpectMsgAsync<CumulativeDemand>();
            // with the 1s default from reference.conf, several redeliveries would not arrive this quickly
            for (var i = 0; i < 3; i++)
            {
                var redelivered = await partner.ExpectMsgAsync<CumulativeDemand>(TimeSpan.FromMilliseconds(800));
                redelivered.SeqNr.Should().Be(first.SeqNr);
            }

            await sink.CancelAsync();
        }

        [Fact(DisplayName = "Should_use_FinalTerminationSignalDeadline_attribute_When_SourceRef_partner_terminates_without_final_signal")]
        public async Task Should_use_FinalTerminationSignalDeadline_attribute_When_SourceRef_partner_terminates_without_final_signal()
        {
            // the materializer-level deadline is short; the per-stream attribute must win over it
            var materializer = Sys.Materializer(ActorMaterializerSettings.Create(Sys).WithStreamRefSettings(
                StreamRefSettings.Create(ConfigurationFactory.ParseString("final-termination-signal-deadline = 100ms"))));
            try
            {
                var partner = CreateTestProbe();
                var source = new SourceRefImpl<string>(partner.Ref).Source
                    .WithAttributes(StreamRefAttributes.CreateFinalTerminationSignalDeadline(TimeSpan.FromSeconds(2)));

                var sink = source.RunWith(this.SinkProbe<string>(), materializer);
                await sink.EnsureSubscriptionAsync();
                await sink.RequestAsync(1);
                await partner.ExpectMsgAsync<CumulativeDemand>();

                // partner dies without sending RemoteStreamCompleted/RemoteStreamFailure (e.g. network partition)
                Sys.Stop(partner.Ref);

                // the stage must wait for the attribute's 2s deadline, not the materializer's 100ms
                await sink.ExpectNoMsgAsync(TimeSpan.FromSeconds(1));

                var ex = await sink.ExpectErrorAsync();
                ex.Should().BeOfType<RemoteStreamRefActorTerminatedException>();
                ex.Message.Should().Contain("has terminated unexpectedly");
            }
            finally
            {
                materializer.Dispose();
            }
        }
    }
}

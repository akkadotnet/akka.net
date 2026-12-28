//-----------------------------------------------------------------------
// <copyright file="ChannelsAndAsyncEnumerableDocTests.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/streams/channels-and-async-enumerable.md
// IAsyncEnumerable specs are excluded on .NET Framework, mirroring Akka.Streams.Tests/Dsl/AsyncEnumerableSpec.cs
#if !NETFRAMEWORK
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using Akka;
using Akka.Actor;
using Akka.Hosting;
using Akka.Streams;
using Akka.Streams.Dsl;
using Akka.TestKit.Extensions;
using Akka.TestKit.Xunit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace DocsExamples.Streams.Channels
{
    public sealed record SensorReading(string SensorId, double Value);

    public sealed record Order(string OrderId, decimal Total);

    public sealed record Alert(string Message);

    public class ChannelsAndAsyncEnumerableDocTests : TestKit
    {
        private static readonly TimeSpan StreamTimeout = TimeSpan.FromSeconds(10);

        private ActorMaterializer Materializer { get; }

        public ChannelsAndAsyncEnumerableDocTests(ITestOutputHelper output)
            : base("{}", output)
        {
            Materializer = Sys.Materializer();
        }

        [Fact]
        public async Task ChannelSource_FromReader_should_stream_channel_contents()
        {
            #region channel-source-from-reader
            // producers wait once 100 readings are queued and not yet read by the stream
            var channel = Channel.CreateBounded<SensorReading>(new BoundedChannelOptions(100)
            {
                FullMode = BoundedChannelFullMode.Wait
            });

            Task<IImmutableList<double>> averages = ChannelSource.FromReader(channel.Reader)
                .Grouped(10)
                .Select(batch => batch.Average(r => r.Value))
                .RunWith(Sink.Seq<double>(), Materializer);

            // any .NET code can produce into the channel
            for (var i = 0; i < 100; i++)
                await channel.Writer.WriteAsync(new SensorReading("sensor-1", i));

            // completing the writer completes the stream
            channel.Writer.Complete();
            #endregion

            var result = await averages.WithTimeout(StreamTimeout);
            Assert.Equal(10, result.Count);
            Assert.Equal(4.5, result[0]);
        }

        [Fact]
        public async Task Source_Channel_should_accept_concurrent_writers()
        {
            #region source-channel-materialized-writer
            var (writer, received) = Source.Channel<Order>(bufferSize: 64)
                .ToMaterialized(Sink.Seq<Order>(), Keep.Both)
                .Run(Materializer);

            // several producers can write at the same time - WriteAsync waits when the buffer is full
            var producers = Enumerable.Range(0, 4).Select(async producer =>
            {
                for (var i = 0; i < 25; i++)
                    await writer.WriteAsync(new Order($"order-{producer}-{i}", 10m));
            });
            await Task.WhenAll(producers);

            writer.Complete();
            #endregion

            var orders = await received.WithTimeout(StreamTimeout);
            Assert.Equal(100, orders.Count);
        }

        [Fact]
        public async Task ChannelSink_AsReader_should_complete_reader_with_stream()
        {
            #region channel-sink-as-reader
            ChannelReader<Order> reader = Source.From(Enumerable.Range(1, 50))
                .Select(i => new Order($"order-{i}", i * 2m))
                .RunWith(ChannelSink.AsReader<Order>(bufferSize: 16), Materializer);

            // the stream completes the channel when it finishes, which ends this loop
            decimal total = 0;
            await foreach (var order in reader.ReadAllAsync())
                total += order.Total;
            #endregion

            Assert.Equal(2550m, total);
        }

        [Fact]
        public async Task ChannelSink_FromWriter_owner_should_complete_channel()
        {
            #region channel-sink-owner
            var channel = Channel.CreateBounded<Order>(32);

            // isOwner: true - the stream completes (or fails) the channel when it finishes
            Source.From(Enumerable.Range(1, 10))
                .Select(i => new Order($"order-{i}", 25m))
                .RunWith(ChannelSink.FromWriter(channel.Writer, isOwner: true), Materializer);

            var orders = new List<Order>();
            await foreach (var order in channel.Reader.ReadAllAsync())
                orders.Add(order);

            // Completion faults with the stream's exception if the stream failed
            await channel.Reader.Completion;
            #endregion

            Assert.Equal(10, orders.Count);
        }

        [Fact]
        public async Task ChannelSink_FromWriter_not_owner_should_leave_channel_open()
        {
            #region channel-sink-shared
            // an application-wide channel read by a long-running dispatcher;
            // the stream is one of several producers, so it must not complete the channel
            var alerts = Channel.CreateUnbounded<Alert>();

            Source.From(new[] { "disk full", "cpu hot", "queue backed up" })
                .Select(msg => new Alert(msg))
                .RunWith(ChannelSink.FromWriter(alerts.Writer, isOwner: false), Materializer);

            // other code keeps writing to the same channel
            await alerts.Writer.WriteAsync(new Alert("manual page"));
            #endregion

            var received = new List<Alert>();
            for (var i = 0; i < 4; i++)
                received.Add(await alerts.Reader.ReadAsync().AsTask().WithTimeout(StreamTimeout));

            Assert.Equal(4, received.Count);
            Assert.False(alerts.Reader.Completion.IsCompleted);
            alerts.Writer.Complete();
        }

        #region async-enumerable-source
        // any async iterator works; [EnumeratorCancellation] lets the stream cancel it
        private static async IAsyncEnumerable<SensorReading> PollSensorAsync(
            string sensorId,
            [EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var i = 0;
            while (!cancellationToken.IsCancellationRequested)
            {
                // stands in for an HTTP call, a database page, a gRPC stream, etc.
                await Task.Delay(10, cancellationToken);
                yield return new SensorReading(sensorId, i++);
            }
        }

        private Task<IImmutableList<SensorReading>> FirstReadings(int count)
        {
            // the factory runs once per materialization, so each run gets a fresh iterator
            return Source.From(() => PollSensorAsync("sensor-1"))
                .Take(count) // Take cancels upstream, which cancels the iterator's token
                .RunWith(Sink.Seq<SensorReading>(), Materializer);
        }
        #endregion

        [Fact]
        public async Task Source_From_IAsyncEnumerable_should_pull_on_demand()
        {
            var readings = await FirstReadings(5).WithTimeout(StreamTimeout);
            Assert.Equal(5, readings.Count);
            Assert.Equal(4.0, readings[4].Value);
        }

        [Fact]
        public async Task RunAsAsyncEnumerable_should_expose_stream_to_await_foreach()
        {
            using var cts = new CancellationTokenSource(StreamTimeout);

            #region run-as-async-enumerable
            Source<Order, NotUsed> orders = Source.From(Enumerable.Range(1, 20))
                .Select(i => new Order($"order-{i}", i));

            // nothing runs yet - each enumeration materializes the stream again
            IAsyncEnumerable<Order> enumerable = orders.RunAsAsyncEnumerable(Materializer);

            decimal total = 0;
            await foreach (var order in enumerable.WithCancellation(cts.Token))
            {
                total += order.Total;

                // leaving the loop early disposes the enumerator, which shuts the stream down
                if (total > 100)
                    break;
            }
            #endregion

            Assert.Equal(105m, total);
        }

        [Fact]
        public async Task RunAsAsyncEnumerableBuffer_should_use_custom_buffer()
        {
            var orders = Source.From(Enumerable.Range(1, 20)).Select(i => new Order($"order-{i}", i));
            var count = 0;

            #region run-as-async-enumerable-buffer
            // at most one element is buffered ahead of the consumer
            await foreach (var order in orders.RunAsAsyncEnumerableBuffer(Materializer, minBuffer: 1, maxBuffer: 1))
            {
                count++;
            }
            #endregion

            Assert.Equal(20, count);
        }
    }

    #region channel-hosted-service
    // reads orders that ASP.NET Core endpoints (or anything else) write into a shared channel
    public sealed class OrderIngestionService : BackgroundService
    {
        private readonly ActorSystem _system;
        private readonly Channel<Order> _orders;

        public OrderIngestionService(ActorSystem system, Channel<Order> orders)
        {
            _system = system;
            _orders = orders;
        }

        protected override async Task ExecuteAsync(CancellationToken stoppingToken)
        {
            await ChannelSource.FromReader(_orders.Reader)
                .Via(stoppingToken.AsFlow<Order>(cancelGracefully: true)) // stop when the host stops
                .GroupedWithin(100, TimeSpan.FromMilliseconds(500))
                .SelectAsync(1, batch => SaveBatchAsync(batch.ToList()))
                .RunWith(Sink.Ignore<int>(), _system.Materializer());
        }

        private static Task<int> SaveBatchAsync(IReadOnlyList<Order> batch)
        {
            // write the batch to your database here
            return Task.FromResult(batch.Count);
        }
    }
    #endregion

    public static class OrderIngestionProgram
    {
        #region channel-hosted-registration
        public static IHost BuildHost(string[] args)
        {
            var builder = Host.CreateApplicationBuilder(args);

            // bounded, so a slow database pushes back on the producers instead of growing memory
            builder.Services.AddSingleton(Channel.CreateBounded<Order>(new BoundedChannelOptions(1_000)
            {
                FullMode = BoundedChannelFullMode.Wait,
                SingleReader = true
            }));

            builder.Services.AddAkka("OrderSystem", (akka, serviceProvider) => { });
            builder.Services.AddHostedService<OrderIngestionService>();

            return builder.Build();
        }
        #endregion
    }
}
#endif

//-----------------------------------------------------------------------
// <copyright file="ArteryEnvelopeCodecMetricsSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Event;
using Akka.Remote.Artery;
using Akka.Serialization;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Remote.Tests.Artery
{
    /// <summary>
    /// The size <see cref="ArteryEnvelopeCodec"/> reports for <c>akka.remote.log-frame-size-exceeding</c>: the frame
    /// body, which is also what the frame limits count. <see cref="ArteryRemoteMetricsSpec"/> covers the streams.
    /// </summary>
    public class ArteryEnvelopeCodecMetricsSpec : AkkaSpec
    {
        private const int Limit = 1000;

        private readonly RemoteMetricsOn _metrics;
        private readonly TestProbe _reports;

        public ArteryEnvelopeCodecMetricsSpec(ITestOutputHelper output) : base($"""
            akka.loglevel = INFO
            akka.remote.log-frame-size-exceeding = {Limit}b
            """, output)
        {
            _metrics = new RemoteMetricsOn((ExtendedActorSystem)Sys);
            _reports = CreateTestProbe();
            _reports.IgnoreMessages<Info>(info => info.LogClass != typeof(RemoteMetricsOn));
            Sys.EventStream.Subscribe(_reports, typeof(Info));
        }

        private PooledPayloadWriter Encode(object message, int? maxFrameLength = null, PooledPayloadWriter? appendTo = null) =>
            ArteryEnvelopeCodec.Encode(Sys.Serialization, 42L, "akka://s@h:1/user/sender", "akka://r@h:2/user/recipient", message,
                maxFrameLength ?? ArteryEnvelopeCodecSpec.DefaultMaxFrameLength, reuse: appendTo, append: appendTo is not null,
                remoteMetrics: _metrics);

        private async Task ExpectReportAsync(Type type, long bytes) =>
            (await _reports.ExpectMsgAsync<Info>()).Message.ToString().Should().Be($"Payload size for [{type.FullName}] is [{bytes}] bytes");

        [Fact(DisplayName = "A frame is reported from the limit on, with the length of its body")]
        public async Task Should_ReportFrameBodyLength_When_FrameReachesTheLimit()
        {
            int envelopeLength;
            using (var empty = Encode(Array.Empty<byte>()))
                envelopeLength = empty.WrittenCount - ArteryEnvelopeHeader.FrameLengthFieldLength;

            Encode(new byte[Limit - envelopeLength - 1]).Dispose();
            Encode(new byte[Limit - envelopeLength]).Dispose();

            await ExpectReportAsync(typeof(byte[]), Limit);
        }

        [Fact(DisplayName = "Frames in one batch are measured one by one")]
        public async Task Should_ReportEachFrameAlone_When_FramesShareABuffer()
        {
            // The first two are over the limit only together.
            using var batch = Encode(new byte[600]);
            Encode(new byte[600], appendTo: batch);
            var lastFrameStart = batch.WrittenCount;
            lastFrameStart.Should().BeGreaterThan(Limit);
            Encode(new string('x', 2000), appendTo: batch);

            await ExpectReportAsync(typeof(string), batch.WrittenCount - lastFrameStart - ArteryEnvelopeHeader.FrameLengthFieldLength);
        }

        [Fact(DisplayName = "A frame that is refused as too long is reported as well")]
        public async Task Should_ReportFrame_When_ItIsOverTheMaximumFrameSize()
        {
            var refused = Assert.Throws<PayloadSizeExceededException>(() => { Encode(new byte[5000], maxFrameLength: 2000); });

            await ExpectReportAsync(typeof(byte[]), refused.AttemptedSize);
        }
    }
}

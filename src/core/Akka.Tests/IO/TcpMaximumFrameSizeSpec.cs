//-----------------------------------------------------------------------
// <copyright file="TcpMaximumFrameSizeSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.IO;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Tests.IO
{
    /// <summary>
    /// #8657: ordinary TCP keeps its frame-sized sends; Artery can opt into larger output segments.
    /// </summary>
    public sealed class TcpMaximumFrameSizeSpec : AkkaSpec
    {
        private const int WriteSize = 64 * 1024;

        public TcpMaximumFrameSizeSpec(ITestOutputHelper output) : base(output)
        {
        }

        [Theory(DisplayName = "Should_preserve_default_sends_and_apply_an_internal_output_segment_floor")]
        [InlineData(4 * 1024, 16, 0)]
        [InlineData(64 * 1024, 1, 0)]
        [InlineData(4 * 1024, 1, 64 * 1024)]
        [InlineData(128 * 1024, 1, 64 * 1024)]
        public async Task Should_preserve_default_sends_and_apply_an_internal_output_segment_floor(int maxFrameSize, int sends, int minimumWriteSegmentSize)
        {
            using var pair = await ConnectedSocketPair.CreateAsync();
            await using var stream = new BlockingWriteStream();
            var bindHandler = CreateTestProbe();
            var handler = CreateTestProbe();
            var settings = TcpSettings.Create(Sys) with
            {
                MaxFrameSizeBytes = maxFrameSize, SendBufferSize = maxFrameSize, ReceiveBufferSize = maxFrameSize
            };

            var options = minimumWriteSegmentSize == 0
                ? Array.Empty<Inet.SocketOption>()
                : new Inet.SocketOption[] { new Inet.SO.PipeBufferSize(1024 * 1024, minimumWriteSegmentSize: minimumWriteSegmentSize) };

            var connection = Sys.ActorOf(Props.Create(() => new TcpIncomingConnection(
                settings, pair.Server, bindHandler.Ref, options, false, stream)));
            await bindHandler.ExpectMsgAsync<Tcp.Connected>();
            bindHandler.Send(connection, new Tcp.Register(handler.Ref));

            handler.Send(connection, Tcp.Write.Create(new byte[WriteSize]));
            stream.ReleaseFirstWrite();

            await AwaitAssertAsync(() => stream.WriteSizes.Should().Equal(Enumerable.Repeat(WriteSize / sends, sends)));

            await WatchAsync(connection);
            handler.Send(connection, Tcp.Abort.Instance);
            await handler.ExpectMsgAsync<Tcp.Aborted>();
            await ExpectTerminatedAsync(connection);
        }
    }
}

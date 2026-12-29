//-----------------------------------------------------------------------
// <copyright file="TcpMaximumFrameSizeSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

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
        private const int WriteSize = 128 * 1024;

        public TcpMaximumFrameSizeSpec(ITestOutputHelper output) : base(output)
        {
        }

        [Theory(DisplayName = "TCP should honor the frame size and the independent pipe segment floors")]
        [InlineData(4 * 1024, false, 4 * 1024, 4 * 1024)]
        [InlineData(64 * 1024, false, 64 * 1024, 64 * 1024)]
        [InlineData(4 * 1024, true, 32 * 1024, 64 * 1024)]
        [InlineData(128 * 1024, true, 128 * 1024, 128 * 1024)]
        public async Task Read_and_write_segments_should_honor_the_floors(
            int frameSize, bool useSegmentFloors, int expectedReadSize, int expectedWriteSize)
        {
            using var pair = await ConnectedSocketPair.CreateAsync();
            await using var stream = new BlockingWriteStream();
            var bindHandler = CreateTestProbe();
            var handler = CreateTestProbe();
            var settings = TcpSettings.Create(Sys) with
            {
                MaxFrameSizeBytes = frameSize, SendBufferSize = frameSize, ReceiveBufferSize = frameSize
            };

            var pipeBuffer = useSegmentFloors
                ? new Inet.SO.PipeBufferSize(1024 * 1024,
                    minimumReadSegmentSize: 32 * 1024, minimumWriteSegmentSize: 64 * 1024)
                : new Inet.SO.PipeBufferSize(1024 * 1024);
            var options = new Inet.SocketOption[] { pipeBuffer };

            var connection = Sys.ActorOf(Props.Create(() => new TcpIncomingConnection(
                settings, pair.Server, bindHandler.Ref, options, false, stream)));
            await bindHandler.ExpectMsgAsync<Tcp.Connected>();
            bindHandler.Send(connection, new Tcp.Register(handler.Ref));

            (await stream.FirstReadBufferSize.WaitAsync(RemainingOrDefault)).Should().Be(expectedReadSize);

            handler.Send(connection, Tcp.Write.Create(new byte[WriteSize]));
            stream.ReleaseFirstWrite();

            await AwaitAssertAsync(() => stream.WriteSizes.Should()
                .Equal(Enumerable.Repeat(expectedWriteSize, WriteSize / expectedWriteSize)));

            await WatchAsync(connection);
            handler.Send(connection, Tcp.Abort.Instance);
            await handler.ExpectMsgAsync<Tcp.Aborted>();
            await ExpectTerminatedAsync(connection);
        }
    }
}

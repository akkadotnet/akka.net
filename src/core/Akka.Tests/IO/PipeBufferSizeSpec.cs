//-----------------------------------------------------------------------
// <copyright file="PipeBufferSizeSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using Akka.Configuration;
using Akka.IO;
using FluentAssertions;
using Xunit;

namespace Akka.Tests.IO
{
    /// <summary>
    /// Covers <see cref="Inet.SO.PipeBufferSize"/> -- the socket option that lets a caller (e.g.
    /// Artery) raise the pause/resume watermarks of a <c>TcpConnection</c>'s internal input
    /// <see cref="System.IO.Pipelines.Pipe"/> above Akka.IO's default (derived from
    /// <c>akka.io.tcp.receive-buffer-size</c>), without changing that default for every other
    /// Akka.IO TCP connection -- and <see cref="TcpConnection.ResolvePipeBufferSize"/>, the pure
    /// function <c>TcpIncomingConnection</c>/<c>TcpOutgoingConnection</c> use to pick between the
    /// option and the fallback when constructing their input pipe's <c>PipeOptions</c>.
    /// </summary>
    public class PipeBufferSizeSpec
    {
        private static TcpSettings DefaultTcpSettings =>
            TcpSettings.Create(ConfigurationFactory.Default().GetConfig("akka.io.tcp"));

        [Fact(DisplayName = "PipeBufferSize should expose the configured Size")]
        public void PipeBufferSize_should_expose_the_configured_size()
        {
            var option = new Inet.SO.PipeBufferSize(1024 * 1024);
            option.Size.Should().Be(1024 * 1024);
        }

        [Theory(DisplayName = "PipeBufferSize should reject a non-positive size")]
        [InlineData(0)]
        [InlineData(-1)]
        public void PipeBufferSize_should_reject_a_non_positive_size(int size)
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => new Inet.SO.PipeBufferSize(size));
        }

        [Fact(DisplayName = "ResolvePipeBufferSize should fall back to TcpSettings.ReceiveBufferSize when no PipeBufferSize option is present")]
        public void ResolvePipeBufferSize_should_fall_back_to_ReceiveBufferSize_when_no_option_present()
        {
            var settings = DefaultTcpSettings;

            var resolved = TcpConnection.ResolvePipeBufferSize(settings, Array.Empty<Inet.SocketOption>());

            resolved.Should().Be(settings.ReceiveBufferSize);
        }

        [Fact(DisplayName = "ResolvePipeBufferSize should use the PipeBufferSize option's Size when present")]
        public void ResolvePipeBufferSize_should_use_the_option_when_present()
        {
            var settings = DefaultTcpSettings;
            var options = new Inet.SocketOption[] { new Inet.SO.PipeBufferSize(1024 * 1024) };

            var resolved = TcpConnection.ResolvePipeBufferSize(settings, options);

            resolved.Should().Be(1024 * 1024);
            resolved.Should().NotBe(settings.ReceiveBufferSize, "the option must override Akka.IO's default receive-buffer-size-derived watermark");
        }

        [Fact(DisplayName = "ResolvePipeBufferSize should ignore unrelated socket options")]
        public void ResolvePipeBufferSize_should_ignore_unrelated_options()
        {
            var settings = DefaultTcpSettings;
            var options = new Inet.SocketOption[] { new Inet.SO.ReceiveBufferSize(4096), new Inet.SO.ReuseAddress(true) };

            var resolved = TcpConnection.ResolvePipeBufferSize(settings, options);

            resolved.Should().Be(settings.ReceiveBufferSize);
        }

        [Fact(DisplayName = "ResolvePipeBufferSize should use the LAST PipeBufferSize option when more than one is present")]
        public void ResolvePipeBufferSize_should_use_the_last_option_when_more_than_one_present()
        {
            var settings = DefaultTcpSettings;
            var options = new List<Inet.SocketOption>
            {
                new Inet.SO.PipeBufferSize(64 * 1024),
                new Inet.SO.PipeBufferSize(1024 * 1024)
            };

            var resolved = TcpConnection.ResolvePipeBufferSize(settings, options);

            resolved.Should().Be(1024 * 1024);
        }

        [Fact(DisplayName = "Public PipeBufferSize should preserve output segment sizing")]
        public void Public_option_should_preserve_output_segments()
        {
            var settings = DefaultTcpSettings;
            TcpConnection.ResolveOutputPipeOptions(settings, Array.Empty<Inet.SocketOption>())
                .MinimumSegmentSize.Should().Be(settings.MaxFrameSizeBytes);
            var options = new Inet.SocketOption[] { new Inet.SO.PipeBufferSize(1024 * 1024) };
            TcpConnection.ResolveOutputPipeOptions(settings, options)
                .MinimumSegmentSize.Should().Be(settings.MaxFrameSizeBytes);
        }

        [Theory(DisplayName = "Internal write segment floor should preserve larger frames and all pipe watermarks")]
        [InlineData(4096, 65536)]
        [InlineData(131072, 131072)]
        public void Internal_write_floor_should_only_raise_output_segments(int frameSize, int expected)
        {
            var settings = DefaultTcpSettings with { MaxFrameSizeBytes = frameSize };
            var options = new Inet.SocketOption[] { new Inet.SO.PipeBufferSize(1024 * 1024, minimumWriteSegmentSize: 65536) };
            TcpConnection.ResolvePipeBufferSize(settings, options).Should().Be(1024 * 1024);
            var output = TcpConnection.ResolveOutputPipeOptions(settings, options);
            output.MinimumSegmentSize.Should().Be(expected);
            output.ResumeWriterThreshold.Should().Be(1024 * 1024);
            output.PauseWriterThreshold.Should().Be(2 * 1024 * 1024);
        }

        [Fact(DisplayName = "The last PipeBufferSize should control the internal write floor")]
        public void Last_option_should_control_write_floor()
        {
            var settings = DefaultTcpSettings;
            var options = new Inet.SocketOption[]
            {
                new Inet.SO.PipeBufferSize(65536, minimumWriteSegmentSize: 65536),
                new Inet.SO.PipeBufferSize(131072)
            };
            var output = TcpConnection.ResolveOutputPipeOptions(settings, options);
            output.MinimumSegmentSize.Should().Be(settings.MaxFrameSizeBytes);
            output.ResumeWriterThreshold.Should().Be(131072);
        }

        [Fact(DisplayName = "Public PipeBufferSize should preserve ordinary IO segment sizing")]
        public void Public_option_should_preserve_segment_sizing()
        {
            var settings = DefaultTcpSettings;
            TcpConnection.ResolveInputPipeSegmentSize(settings, Array.Empty<Inet.SocketOption>())
                .Should().Be(settings.MaxFrameSizeBytes);
            var options = new Inet.SocketOption[] { new Inet.SO.PipeBufferSize(1024 * 1024) };
            TcpConnection.ResolveInputPipeSegmentSize(settings, options).Should().Be(settings.MaxFrameSizeBytes);
        }

        [Theory(DisplayName = "Internal read segment floor should preserve larger frames and output pipe settings")]
        [InlineData(4096, 32768)]
        [InlineData(65536, 65536)]
        public void Internal_read_floor_should_only_raise_input_segments(int frameSize, int expected)
        {
            var settings = DefaultTcpSettings with { MaxFrameSizeBytes = frameSize };
            var options = new Inet.SocketOption[] { new Inet.SO.PipeBufferSize(65536, minimumReadSegmentSize: 32768) };
            TcpConnection.ResolveInputPipeSegmentSize(settings, options).Should().Be(expected);
            TcpConnection.ResolvePipeBufferSize(settings, options).Should().Be(65536);
            var output = TcpConnection.ResolveOutputPipeOptions(settings, options);
            output.MinimumSegmentSize.Should().Be(frameSize);
            output.ResumeWriterThreshold.Should().Be(65536);
            output.PauseWriterThreshold.Should().Be(131072);
        }

        [Fact(DisplayName = "The last PipeBufferSize should control the internal read floor")]
        public void Last_option_should_control_read_floor()
        {
            var settings = DefaultTcpSettings;
            var options = new Inet.SocketOption[]
            {
                new Inet.SO.PipeBufferSize(65536, minimumReadSegmentSize: 32768),
                new Inet.SO.PipeBufferSize(131072)
            };
            TcpConnection.ResolveInputPipeSegmentSize(settings, options).Should().Be(settings.MaxFrameSizeBytes);
        }

        [Theory(DisplayName = "Read and write pipe segment floors should be independently optional")]
        [InlineData(0, 65536, 4096, 65536)]
        [InlineData(32768, 0, 32768, 4096)]
        [InlineData(32768, 65536, 32768, 65536)]
        public void Read_and_write_floors_should_be_independent(int readFloor, int writeFloor, int expectedRead, int expectedWrite)
        {
            var settings = DefaultTcpSettings with { MaxFrameSizeBytes = 4096 };
            var options = new Inet.SocketOption[]
            {
                new Inet.SO.PipeBufferSize(1024 * 1024,
                    minimumWriteSegmentSize: writeFloor, minimumReadSegmentSize: readFloor)
            };
            TcpConnection.ResolveInputPipeSegmentSize(settings, options).Should().Be(expectedRead);
            TcpConnection.ResolveOutputPipeOptions(settings, options).MinimumSegmentSize.Should().Be(expectedWrite);
        }
    }
}

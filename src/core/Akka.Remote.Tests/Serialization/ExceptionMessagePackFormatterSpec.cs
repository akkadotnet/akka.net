//-----------------------------------------------------------------------
// <copyright file="ExceptionMessagePackFormatterSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Remote.Serialization;
using MessagePack;
using SerializerFoundation;
using Xunit;

namespace Akka.Remote.Tests.Serialization;

public sealed class ExceptionMessagePackFormatterSpec
{
    private readonly ExceptionMessagePackFormatter _formatter = new();

    [Fact(DisplayName = "Should_PreserveRemoteExceptionDetails_When_AnUnknownTypeIsForwarded")]
    public void Should_PreserveRemoteExceptionDetails_When_AnUnknownTypeIsForwarded()
    {
        var cause = new RemoteException("Remote.UnknownException, Application", "outer", new TimeoutException("inner"))
        {
            Source = "test source",
            HelpLink = "test link"
        };
        cause.Data["custom"] = "ignored";
        ExceptionDispatchInfo.SetRemoteStackTrace(cause, "   at Remote.Frame()");

        var actual = Assert.IsType<RemoteException>(RoundTrip(cause));
        Assert.Equal(cause.OriginalTypeName, actual.OriginalTypeName);
        Assert.Equal(cause.Message, actual.Message);
        Assert.Equal(cause.Source, actual.Source);
        Assert.Contains("Remote.Frame()", actual.StackTrace);
        Assert.Null(actual.HelpLink);
        Assert.Empty(actual.Data);

        var inner = Assert.IsType<RemoteException>(actual.InnerException);
        Assert.StartsWith("System.TimeoutException,", inner.OriginalTypeName, StringComparison.Ordinal);
        Assert.Equal("inner", inner.Message);
    }

    [Fact(DisplayName = "Should_KeepExceptionTypes_When_RemoteAkkaCodeMatchesOnThem")]
    public void Should_KeepExceptionTypes_When_RemoteAkkaCodeMatchesOnThem()
    {
        Assert.IsType<ActorInitializationException>(RoundTrip(new ActorInitializationException("initialization")));
        Assert.IsType<ActorKilledException>(RoundTrip(new ActorKilledException("killed")));
        Assert.IsType<DeathPactException>(RoundTrip(new DeathPactException(ActorRefs.Nobody)));
        Assert.IsType<AskTimeoutException>(RoundTrip(new AskTimeoutException("timed out")));
        Assert.IsType<TaskCanceledException>(RoundTrip(new TaskCanceledException("canceled")));
    }

    [Fact(DisplayName = "Should_RejectDeepExceptionChains_When_WritingOrReading")]
    public void Should_RejectDeepExceptionChains_When_WritingOrReading()
    {
        const int depth = 101;
        Exception cause = new Exception("leaf");
        for (var index = 1; index < depth; index++)
            cause = new Exception("wrapper", cause);

        Assert.Throws<SerializationException>(() => Write(cause));

        var output = new ArrayBufferWriter<byte>();
        var writer = new BufferWriterWriteBuffer(output);
        for (var index = 0; index < depth; index++)
        {
            writer.WriteArrayHeader(5);
            writer.WriteString("Unknown, Remote");
            writer.WriteNil();
            writer.WriteNil();
            writer.WriteNil();
        }
        writer.WriteNil();
        writer.Flush();

        Assert.Throws<SerializationException>(() => Read(output.WrittenMemory));
    }

    private Exception RoundTrip(Exception cause) => Read(Write(cause));

    private ReadOnlyMemory<byte> Write(Exception cause)
    {
        var output = new ArrayBufferWriter<byte>();
        var writer = new BufferWriterWriteBuffer(output);
        _formatter.Write(ref writer, cause);
        writer.Flush();
        return output.WrittenMemory;
    }

    private Exception Read(ReadOnlyMemory<byte> bytes)
    {
        var sequence = new ReadOnlySequence<byte>(bytes);
        var reader = new MessagePackReader(in sequence);
        var result = _formatter.Read(ref reader);
        Assert.True(reader.End);
        return result;
    }
}

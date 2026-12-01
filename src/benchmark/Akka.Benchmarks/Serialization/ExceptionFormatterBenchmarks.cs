//-----------------------------------------------------------------------
// <copyright file="ExceptionFormatterBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Benchmarks.Configurations;
using Akka.Configuration;
using Akka.Remote.Serialization;
using Akka.Serialization;
using Akka.Serialization.V2;
using BenchmarkDotNet.Attributes;
using BenchmarkDotNet.Configs;
using MessagePack;

namespace Akka.Benchmarks.Serialization;

/// <summary>
/// Compares the legacy protobuf exception path (Status.Failure through MiscMessageSerializer, wrapped in
/// SerializerV1Adapter as Artery does) against the generated V2 serializer using ExceptionMessagePackFormatter.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(MicroBenchmarkConfig))]
[GroupBenchmarksBy(BenchmarkLogicalGroupRule.ByCategory)]
[CategoriesColumn]
public class ExceptionFormatterBenchmarks
{
    private const int LegacyIdentifier = 16;

    private ExtendedActorSystem _system = null!;
    private Exception _cause = null!;
    private Status.Failure _legacyMessage = null!;
    private ExceptionCarrier _v2Message = null!;
    private Serializer _legacySerializer = null!;
    private SerializerV1Adapter _legacyAdapter = null!;
    private SerializerV2 _v2Serializer = null!;
    private ArrayBufferWriter<byte> _buffer = null!;
    private ReadOnlySequence<byte> _legacySequence;
    private ReadOnlySequence<byte> _legacyManifest;
    private ReadOnlySequence<byte> _v2Sequence;
    private ReadOnlySequence<byte> _v2Manifest;
    private int _v2Identifier;

    [Params("Simple", "Inner", "RichAkka")]
    public string Shape { get; set; } = "Simple";

    [GlobalSetup]
    public void Setup()
    {
        var config = ConfigurationFactory.ParseString("""
            akka.actor.provider = remote
            akka.remote.artery.enabled = on
            akka.remote.artery.canonical.hostname = "127.0.0.1"
            akka.remote.artery.canonical.port = 0
            akka.loglevel = OFF
            """);
        var setup = ActorSystemSetup.Create(
            BootstrapSetup.Create().WithConfig(config),
            Akka.Serialization.SerializationSetup.Create(system =>
                ImmutableHashSet.Create(ExceptionCarrierSerializer.CreateSerializerDetails(system))));
        _system = (ExtendedActorSystem)ActorSystem.Create("exception-bench", setup);

        _cause = BuildCause(Shape);
        _legacyMessage = new Status.Failure(_cause);
        _v2Message = new ExceptionCarrier(_cause);
        _buffer = new ArrayBufferWriter<byte>(4096);

        _legacySerializer = _system.Serialization.FindSerializerFor(_legacyMessage);
        if (_legacySerializer is not MiscMessageSerializer || _legacySerializer.Identifier != LegacyIdentifier)
            throw new InvalidOperationException($"Expected MiscMessageSerializer (16) for Status.Failure, got [{_legacySerializer.GetType()}] ({_legacySerializer.Identifier}).");
        _legacyAdapter = new SerializerV1Adapter(_system, _legacySerializer);
        var legacyManifest = Akka.Serialization.Serialization.ManifestFor(_legacySerializer, _legacyMessage);

        var found = _system.Serialization.FindSerializerFor(_v2Message);
        if (found is not ExceptionCarrierSerializer v2)
            throw new InvalidOperationException($"Expected ExceptionCarrierSerializer, got [{found.GetType()}].");
        _v2Serializer = v2;
        _v2Identifier = v2.Identifier;
        var v2Manifest = v2.Manifest(_v2Message);

        _buffer.ResetWrittenCount();
        _legacyAdapter.Serialize(_legacyMessage, _buffer);
        var legacyBytes = _buffer.WrittenSpan.ToArray();
        _buffer.ResetWrittenCount();
        _v2Serializer.Serialize(_v2Message, _buffer);
        var v2Bytes = _buffer.WrittenSpan.ToArray();
        _buffer.ResetWrittenCount();

        Require(legacyBytes.AsSpan().SequenceEqual(_legacySerializer.ToBinary(_legacyMessage)), "Legacy buffer-writer bytes differ from ToBinary.");
        Require(v2Bytes.AsSpan().SequenceEqual(_v2Serializer.ToBinary(_v2Message)), "V2 buffer-writer bytes differ from ToBinary.");

        _legacySequence = new ReadOnlySequence<byte>(legacyBytes);
        _legacyManifest = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(legacyManifest));
        _v2Sequence = new ReadOnlySequence<byte>(v2Bytes);
        _v2Manifest = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(v2Manifest));

        var legacyRoundTrip = ((Status.Failure)ReadLegacy()).Cause;
        var v2RoundTrip = ((ExceptionCarrier)ReadV2()).Cause;
        Compare(_cause, legacyRoundTrip, "legacy");
        Compare(_cause, v2RoundTrip, "v2");

        var legacyException = new ExceptionSupport(_system).SerializeException(_cause).Length;
        var exceptionBuffer = new ArrayBufferWriter<byte>();
        var writer = new MessagePackWriter(exceptionBuffer);
        new ExceptionMessagePackFormatter(_system).Write(ref writer, _cause);
        writer.Flush();
        Console.WriteLine($"[exception-bench] {Shape}: legacy-message={legacyBytes.Length}B v2-message={v2Bytes.Length}B legacy-exception={legacyException}B v2-exception={exceptionBuffer.WrittenCount}B");
        if (Shape == "Simple")
        {
            Console.WriteLine($"[exception-bench] Simple legacy-hex: {Convert.ToHexString(legacyBytes)}");
            Console.WriteLine($"[exception-bench] Simple v2-hex: {Convert.ToHexString(v2Bytes)}");
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        _system.Terminate().GetAwaiter().GetResult();
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Write")]
    public int Legacy_Write()
    {
        _buffer.ResetWrittenCount();
        return _legacyAdapter.Serialize(_legacyMessage, _buffer);
    }

    [Benchmark]
    [BenchmarkCategory("Write")]
    public int V2_Write()
    {
        _buffer.ResetWrittenCount();
        return _v2Serializer.Serialize(_v2Message, _buffer);
    }

    [Benchmark(Baseline = true)]
    [BenchmarkCategory("Read")]
    public object Legacy_Read() => ReadLegacy();

    [Benchmark]
    [BenchmarkCategory("Read")]
    public object V2_Read() => ReadV2();

    private object ReadLegacy() => _system.Serialization.Deserialize(_legacySequence, LegacyIdentifier, _legacyManifest);

    private object ReadV2() => _system.Serialization.Deserialize(_v2Sequence, _v2Identifier, _v2Manifest);

    private Exception BuildCause(string shape)
    {
        switch (shape)
        {
            case "Simple":
                return ThrowAndCatch(new InvalidOperationException("Something went wrong"));
            case "Inner":
                return ThrowAndCatch(new InvalidOperationException("Outer failure", ThrowAndCatch(new TimeoutException("Inner timeout"))));
            case "RichAkka":
                var actor = _system.Provider.ResolveActorRef($"{_system.Provider.DefaultAddress.Protocol}://wire@127.0.0.1:2552/user/target#123");
                return ThrowAndCatch(new PreRestartException(
                    actor,
                    ThrowAndCatch(new Exception("restart failed")),
                    // No paramName: the legacy path re-appends " (Parameter 'x')" on read, so it cannot round-trip Message.
                    ThrowAndCatch(new ArgumentException("bad argument")),
                    "message-in-flight"));
            default:
                throw new InvalidOperationException($"Unknown shape [{shape}].");
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static T ThrowAndCatch<T>(T value) where T : Exception
    {
        try
        {
            throw value;
        }
        catch (T caught)
        {
            return caught;
        }
    }

    private static void Compare(Exception? expected, Exception? actual, string path)
    {
        if (expected is null || actual is null)
        {
            Require(expected is null && actual is null, $"{path}: nullness differs.");
            return;
        }

        Require(expected.GetType() == actual.GetType(), $"{path}: type [{expected.GetType()}] vs [{actual.GetType()}].");
        Require(expected.Message == actual.Message, $"{path}: message [{expected.Message}] vs [{actual.Message}].");
        Require(expected.StackTrace == actual.StackTrace, $"{path}: stack trace differs.");
        Compare(expected.InnerException, actual.InnerException, path + "/inner");

        if (expected is PreRestartException pre)
        {
            var post = (PreRestartException)actual;
            Require(pre.Actor.Path.ToString() == post.Actor.Path.ToString(), $"{path}: actor path [{pre.Actor.Path}] vs [{post.Actor.Path}].");
            Compare(pre.RestartException, post.RestartException, path + "/restart");
            Require(Equals(pre.OptionalMessage, post.OptionalMessage), $"{path}: optional message [{pre.OptionalMessage}] vs [{post.OptionalMessage}].");
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }
}

public interface IExceptionFormatterBenchmarkMessage
{
}

[AkkaSerializable(Manifest = "exception-carrier")]
public sealed record ExceptionCarrier([property: AkkaField(1)] Exception Cause) : IExceptionFormatterBenchmarkMessage;

[AkkaSerializer<IExceptionFormatterBenchmarkMessage>("exception-formatter-benchmark", 876610)]
[AkkaSerializerFormatter<Exception, ExceptionMessagePackFormatter>]
public sealed partial class ExceptionCarrierSerializer : AkkaSerializer
{
    public static partial SerializerDetails CreateSerializerDetails(ExtendedActorSystem system);
}

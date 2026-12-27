// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Benchmarks.Configurations;
using Akka.Configuration;
using Akka.Dispatch.SysMsg;
using Akka.Remote;
using Akka.Remote.Serialization;
using Akka.Serialization;
using Akka.Util;
using BenchmarkDotNet.Attributes;

namespace Akka.Benchmarks.Serialization;

/// <summary>Real legacy/native byte-array writes, buffer writes, byte-array reads and Artery sequence reads for six protocol shapes.</summary>
[MemoryDiagnoser]
[Config(typeof(MicroBenchmarkConfig))]
public class SystemMessageSerializerBenchmarks
{
    private ExtendedActorSystem _legacySystem = null!;
    private ExtendedActorSystem _v2System = null!;
    private Serializer _legacy = null!;
    private SerializerV2 _adapter = null!;
    private SerializerV2 _native = null!;
    private object _message = null!;
    private string _manifest = null!;
    private string _nativeManifest = null!;
    private byte[] _legacyBytes = null!;
    private byte[] _nativeBytes = null!;
    private ReadOnlySequence<byte> _legacySequence;
    private ReadOnlySequence<byte> _nativeSequence;
    private ReadOnlySequence<byte> _manifestSequence;
    private ReadOnlySequence<byte> _nativeManifestSequence;
    private readonly ArrayBufferWriter<byte> _buffer = new(4096);

    [Params("Suspend", "Watch", "Supervise", "DeathWatch", "Recreate", "Failed")]
    public string Shape { get; set; } = "Watch";

    [GlobalSetup]
    public void Setup()
    {
        _legacySystem = (ExtendedActorSystem)ActorSystem.Create("system-wire-bench", Settings(false));
        _v2System = (ExtendedActorSystem)ActorSystem.Create("system-wire-bench", Settings(true));
        var target = (IInternalActorRef)_legacySystem.Provider.ResolveActorRef("akka.tcp://wire@127.0.0.1:2552/user/target#123");
        var watcher = (IInternalActorRef)_legacySystem.Provider.ResolveActorRef("akka.tcp://wire@127.0.0.1:2552/user/watcher#456");
        var cause = new InvalidOperationException("failed", new TimeoutException("inner"))
        {
            Source = "benchmark-source"
        };
        _message = Shape switch
        {
            "Suspend" => new Suspend(),
            "Watch" => new Watch(target, watcher),
            "Supervise" => new Supervise(target, true),
            "Recreate" => new Recreate(cause),
            "DeathWatch" => new DeathWatchNotification(target, true, true),
            "Failed" => new Failed(target, cause, long.MinValue),
            _ => throw new InvalidOperationException($"Unknown benchmark shape [{Shape}].")
        };
        // The public legacy constructor anchors Remote; no friend assembly or private codec.
        _ = new SystemMessageSerializer(_legacySystem);
        _legacy = _legacySystem.Serialization.FindSerializerFor(_message);
        _native = (SerializerV2)_v2System.Serialization.FindSerializerFor(_message);
        _adapter = new SerializerV1Adapter(_legacySystem, _legacy);
        _manifest = Akka.Serialization.Serialization.ManifestFor(_legacy, _message);
        _nativeManifest = _native.Manifest(_message);
        if (_legacy.Identifier != 22 || _native.Identifier != 62)
            throw new InvalidOperationException("System benchmark must use real off/on bindings.");
        _legacyBytes = _legacy.ToBinary(_message);
        _nativeBytes = _native.ToBinary(_message);
        Validate(_legacy.FromBinary(_legacyBytes, _manifest));
        Validate(_native.FromBinary(_nativeBytes, _nativeManifest));
        Validate(_legacySystem.Serialization.Deserialize(_legacyBytes, 22, _manifest));
        Validate(_legacySystem.Serialization.Deserialize(_nativeBytes, 62, _nativeManifest));
        Validate(_v2System.Serialization.Deserialize(_legacyBytes, 22, _manifest));
        Validate(_v2System.Serialization.Deserialize(_nativeBytes, 62, _nativeManifest));
        _legacySequence = new ReadOnlySequence<byte>(_legacyBytes);
        _nativeSequence = new ReadOnlySequence<byte>(_nativeBytes);
        _manifestSequence = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(_manifest));
        _nativeManifestSequence = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(_nativeManifest));
        Validate(_v2System.Serialization.Deserialize(_legacySequence, 22, _manifestSequence));
        Validate(_v2System.Serialization.Deserialize(_nativeSequence, 62, _nativeManifestSequence));
        Console.WriteLine($"[system-wire] {Shape}: legacy22={_legacyBytes.Length}B native62={_nativeBytes.Length}B");
    }

    private static Config Settings(bool enabled) => ConfigurationFactory.ParseString($$"""
        akka.actor.provider = remote
        akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
        akka.remote.dot-netty.tcp.port = 0
        akka.loglevel = OFF
        akka.actor.serialization-v2 = {{(enabled ? "on" : "off")}}
        """);

    private void Validate(object actual)
    {
        Require(actual.GetType() == _message.GetType(), "Root type differs.");
        switch (_message)
        {
            case Suspend:
                break;
            case Watch value:
                var watch = (Watch)actual;
                Actor(value.Watchee, watch.Watchee);
                Actor(value.Watcher, watch.Watcher);
                break;
            case Supervise value:
                var supervise = (Supervise)actual;
                Actor(value.Child, supervise.Child);
                Require(value.Async == supervise.Async, "Supervise async flag differs.");
                break;
            case Recreate value:
                Cause(value.Cause, ((Recreate)actual).Cause);
                break;
            case DeathWatchNotification value:
                var death = (DeathWatchNotification)actual;
                Actor(value.Actor, death.Actor);
                Require(value.ExistenceConfirmed == death.ExistenceConfirmed && value.AddressTerminated == death.AddressTerminated,
                    "DeathWatch flags differ.");
                break;
            case Failed value:
                var failed = (Failed)actual;
                Actor(value.Child, failed.Child);
                Require(value.Uid == failed.Uid, "Signed failure UID differs.");
                Cause(value.Cause, failed.Cause);
                break;
            default:
                throw new InvalidOperationException("Missing validation shape.");
        }
    }

    private static void Actor(IActorRef expected, IActorRef actual)
    {
        Require(expected.Path.ToSerializationFormat() == actual.Path.ToSerializationFormat() && expected.Path.Uid == actual.Path.Uid,
            "Actor path/UID differs.");
        Require(expected.Equals(actual), "Public actor identity differs.");
    }

    private static void Cause(Exception? expected, Exception? actual)
    {
        if (expected is null)
        {
            Require(actual is null, "Null cause differs.");
            return;
        }
        if (actual is not RemoteException decoded)
            throw new InvalidOperationException("Expected a remote exception.");
        Require(expected.GetType().TypeQualifiedName() == decoded.OriginalTypeName && expected.Message == decoded.Message
            && expected.StackTrace == decoded.StackTrace && expected.Source == decoded.Source, "Exception state differs.");
        Cause(expected.InnerException, decoded.InnerException);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
            throw new InvalidOperationException(message);
    }

    [Benchmark]
    public byte[] LegacyToBinary() => _legacy.ToBinary(_message);
    [Benchmark]
    public byte[] NativeToBinary() => _native.ToBinary(_message);
    [Benchmark]
    public int LegacyToWriter() => Write(_adapter);
    [Benchmark]
    public int NativeToWriter() => Write(_native);
    [Benchmark]
    public object LegacyFromBinary() => _legacy.FromBinary(_legacyBytes, _manifest);
    [Benchmark]
    public object NativeFromBinary() => _native.FromBinary(_nativeBytes, _nativeManifest);

    // Artery inbound path: legacy id 22 reaches its serializer through SerializerV1Adapter,
    // which copies the payload to an array; id 62 reads the sequence and UTF-8 manifest directly.
    [Benchmark]
    public object LegacyArteryRead() => _v2System.Serialization.Deserialize(_legacySequence, 22, _manifestSequence);
    [Benchmark]
    public object NativeArteryRead() => _v2System.Serialization.Deserialize(_nativeSequence, 62, _nativeManifestSequence);

    private int Write(SerializerV2 serializer)
    {
        _buffer.Clear();
        return serializer.Serialize(_message, _buffer);
    }

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await Task.WhenAll(_legacySystem.Terminate(), _v2System.Terminate()).WaitAsync(TimeSpan.FromSeconds(10));
    }
}

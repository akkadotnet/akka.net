//-----------------------------------------------------------------------
// <copyright file="DDataProtocolSerializerBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Benchmarks.Configurations;
using Akka.Cluster;
using Akka.Configuration;
using Akka.DistributedData;
using Akka.Remote.Serialization;
using Akka.Serialization;
using BenchmarkDotNet.Attributes;

namespace Akka.Benchmarks.DData;

/// <summary>Compare the legacy and V2 DData bindings across byte arrays and Artery buffers.</summary>
[Config(typeof(MicroBenchmarkConfig))]
public class DDataProtocolSerializerBenchmarks
{
    private ExtendedActorSystem _legacySystem = null!;
    private ExtendedActorSystem _v2System = null!;
    private Serializer _legacy = null!;
    private SerializerV2 _legacyAdapter = null!;
    private SerializerV2 _generated = null!;
    private object _message = null!;
    private string _manifest = null!;
    private byte[] _legacyBytes = null!;
    private byte[] _v2Bytes = null!;
    private ReadOnlySequence<byte> _legacySequence;
    private ReadOnlySequence<byte> _v2Sequence;
    private ReadOnlySequence<byte> _manifestSequence;
    private readonly ArrayBufferWriter<byte> _buffer = new();

    [Params("ORSet", "ORSetDelta", "GCounter", "LWWRegister", "ORDictionary", "Write", "Gossip", "Status", "DeltaPropagation")]
    public string Shape { get; set; } = "ORSet";

    [GlobalSetup]
    public void Setup()
    {
        _legacySystem = (ExtendedActorSystem)ActorSystem.Create("ddata-protocol-bench", Config(false));
        _v2System = (ExtendedActorSystem)ActorSystem.Create("ddata-protocol-bench", Config(true));
        _message = CreateMessage();
        _legacy = _legacySystem.Serialization.FindSerializerFor(_message);
        _generated = (SerializerV2)_v2System.Serialization.FindSerializerFor(_message);
        _legacyAdapter = new SerializerV1Adapter(_legacySystem, _legacy);
        _manifest = Akka.Serialization.Serialization.ManifestFor(_legacy, _message);
        var expectedLegacyId = _message is IReplicatorMessage ? 12 : 11;
        if (_legacy.Identifier != expectedLegacyId || _generated.Identifier != expectedLegacyId + 40 ||
            _generated.Manifest(_message) != _manifest)
            throw new InvalidOperationException("DData protocol benchmark selected the wrong ids or manifests.");

        _legacyBytes = _legacy.ToBinary(_message);
        _v2Bytes = _generated.ToBinary(_message);
        _legacySequence = new ReadOnlySequence<byte>(_legacyBytes);
        _v2Sequence = new ReadOnlySequence<byte>(_v2Bytes);
        _manifestSequence = new ReadOnlySequence<byte>(Encoding.UTF8.GetBytes(_manifest));
        foreach (var restored in new[]
                 {
                     ProtobufArteryRead(),
                     MessagePackArteryRead(),
                     _legacySystem.Serialization.Deserialize(_v2Bytes, _generated.Identifier, _manifest)
                 })
        {
            if (restored.GetType() != _message.GetType() ||
                !_legacyBytes.AsSpan().SequenceEqual(_legacy.ToBinary(restored)))
                throw new InvalidOperationException("DData protocol benchmark failed full-member validation.");
        }
        Console.WriteLine($"{Shape}: protobuf={_legacyBytes.Length}B MessagePack={_v2Bytes.Length}B");
    }

    private object CreateMessage()
    {
        UniqueAddress Node(int index) => new(new Address("akka.tcp", _legacySystem.Name, "127.0.0.1", 2552 + index), index + 1);
        var node = Node(0);
        var entries = Enumerable.Range(0, 10);

        ORSet<string> CreateSet() => entries.Aggregate(ORSet<string>.Empty, (set, i) => set.Add(node, $"element-{i}"));

        return Shape switch
        {
            "ORSet" => CreateSet(),
            "ORSetDelta" => ORSet<string>.Empty.Add(node, "element-0").Delta,
            "GCounter" => Enumerable.Range(0, 25).Aggregate(GCounter.Empty, (counter, i) => counter.Increment(Node(i), (ulong)i + 1)),
            "LWWRegister" => new LWWRegister<string>(node, "value", timestamp: 1),
            "ORDictionary" => ORDictionary.Create(entries.Select(i => (node, $"key-{i}", CreateSet()))),
            // As in the Sharding benchmark, the public protobuf reader constructs internal
            // protocol records. Write carries a 10-element ORSet; Gossip has 10 such envelopes;
            // Status has 10 SHA-1 digests; DeltaPropagation carries 10 adds for one key.
            "Write" => ReadProtocol("I",
                "0A056B65792D3012790A770A701F8B080000000000000375CB3B0A8030140551FC27AF901041C4D2DE90F87741E9D4CA" +
                "C55B5ADEEA760387914E5AB1528B0ED3EEBCF32E98AF3189119BAAB4679A50E14F4625A7525029A9545414154D45061D" +
                "AF78C7E71D3D322027E48C5C902B7243EEC80379FE360FDA6D90010000100B2201431A120A0E0A093132372E302E302E" +
                "3110F8131001"),
            "Gossip" => ReadProtocol("N",
                "1F8B0800000000000003E360146A62E462CD4EADD43512AAE42AE72A90EFE6600003E6D2D3D65C0D0622AC817FD4D74F" +
                "10703C72E9DE841FE58E2FAF9C3A1A1D75EF551973FB44BFA88D41DD7C97DFEDF9AC3763BD61A7E0EC555BD267053CF4" +
                "77535D1E14A0B932244444D4D7954D767DC5F1E7B2B6460AEA4F7A6226681739BF3BC15CF9CF8CFF56EE04460606016E" +
                "254667B8234C0683230C0683232C068323CC068323CC0783230C0783232C0783234C0783238C07D011924C103B191419" +
                "A10C0D46034600A085D0C84A050000"),
            "Status" => ReadProtocol("M",
                "10011A1D0A056B65792D3212148AC01BBEA45D0FAA97F372C325494AD92843C44D1A1D0A056B65792D3412147804B6FC" +
                "74B5C0A74CC0820420FA0EDF6B1A117C1A1D0A056B65792D3012148D0323566A2F26C0A1BB5C75D7DADE3DC04C23851A" +
                "1D0A056B65792D3812144F42ED2FF2FF65883B2BDF2656E9E95040D8267D1A1D0A056B65792D361214A855A4982BB07A" +
                "4E57C31750CCCEC1817ED712141A1D0A056B65792D371214B8DA694D9E9F7C4F798731FA9FC6AFE60BCC10811A1D0A05" +
                "6B65792D311214DFD51D0B254C71A284E783B4BE7D393FB3C0CAA51A1D0A056B65792D3912146B25E7592C075A7C638B" +
                "2AABDA1CC1C71442F4CB1A1D0A056B65792D351214BAD71C95CC163598359C817BCECD5046FAF9F8871A1D0A056B6579" +
                "2D3312144E986AC85D3FE0CD334771D222C954E27D639ACA21020000000000000029010000000000000030013801"),
            "DeltaPropagation" => ReadProtocol("Q",
                "0A120A0E0A093132372E302E302E3110F813100112AA030A056B65792D30129C030A99030A90030A180A160A120A0E0A" +
                "093132372E302E302E3110F8131001100A120208021A180A160A120A0E0A093132372E302E302E3110F813100110011A" +
                "180A160A120A0E0A093132372E302E302E3110F813100110021A180A160A120A0E0A093132372E302E302E3110F81310" +
                "0110031A180A160A120A0E0A093132372E302E302E3110F813100110041A180A160A120A0E0A093132372E302E302E31" +
                "10F813100110051A180A160A120A0E0A093132372E302E302E3110F813100110061A180A160A120A0E0A093132372E30" +
                "2E302E3110F813100110071A180A160A120A0E0A093132372E302E302E3110F813100110081A180A160A120A0E0A0931" +
                "32372E302E302E3110F813100110091A180A160A120A0E0A093132372E302E302E3110F8131001100A2209656C656D65" +
                "6E742D302209656C656D656E742D312209656C656D656E742D322209656C656D656E742D332209656C656D656E742D34" +
                "2209656C656D656E742D352209656C656D656E742D362209656C656D656E742D372209656C656D656E742D382209656C" +
                "656D656E742D39100B220243611801200A1801"),
            _ => throw new InvalidOperationException($"Unknown benchmark shape [{Shape}]")
        };
    }

    private object ReadProtocol(string manifest, string hex) =>
        _legacySystem.Serialization.Deserialize(Convert.FromHexString(hex), 12, manifest);

    private static Config Config(bool v2) => ConfigurationFactory.ParseString($$"""
        akka.actor.provider = remote
        akka.remote.dot-netty.tcp.hostname = "127.0.0.1"
        akka.remote.dot-netty.tcp.port = 0
        akka.actor.serialization-v2 = {{(v2 ? "on" : "off")}}
        """).WithFallback(Akka.DistributedData.DistributedData.DefaultConfig())
        .WithFallback(ConfigurationFactory.FromResource<PrimitiveSerializers>("Akka.Remote.Configuration.Remote.conf"));

    [GlobalCleanup]
    public async Task Cleanup()
    {
        await Task.WhenAll(_legacySystem.Terminate(), _v2System.Terminate()).WaitAsync(TimeSpan.FromSeconds(10));
    }

    [Benchmark]
    public byte[] ProtobufSerialize() => _legacy.ToBinary(_message);

    [Benchmark]
    public byte[] MessagePackSerialize() => _generated.ToBinary(_message);

    [Benchmark]
    public int ProtobufBufferWrite() => WriteToBuffer(_legacyAdapter);

    [Benchmark]
    public int MessagePackBufferWrite() => WriteToBuffer(_generated);

    [Benchmark]
    public object ProtobufDeserialize() => _legacy.FromBinary(_legacyBytes, _manifest);

    [Benchmark]
    public object MessagePackDeserialize() => _generated.FromBinary(_v2Bytes, _manifest);

    [Benchmark]
    public object ProtobufArteryRead() => _v2System.Serialization.Deserialize(_legacySequence, _legacy.Identifier, _manifestSequence);

    [Benchmark]
    public object MessagePackArteryRead() => _v2System.Serialization.Deserialize(_v2Sequence, _generated.Identifier, _manifestSequence);

    private int WriteToBuffer(SerializerV2 serializer)
    {
        _buffer.Clear();
        return serializer.Serialize(_message, _buffer);
    }
}

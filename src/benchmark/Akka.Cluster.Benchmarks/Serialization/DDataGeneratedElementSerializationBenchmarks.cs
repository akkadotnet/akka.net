// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Immutable;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Setup;
using Akka.Benchmarks.Configurations;
using Akka.Configuration;
using Akka.DistributedData;
using Akka.DistributedData.Internal;
using Akka.DistributedData.TestMessages;
using Akka.Serialization;
using BenchmarkDotNet.Attributes;
using DDataGossip = Akka.DistributedData.Internal.Gossip;

namespace Akka.Cluster.Benchmarks.Serialization;

[Config(typeof(MicroBenchmarkConfig))]
public class DDataGeneratedElementSerializationBenchmarks
{
    private readonly ArrayBufferWriter<byte> _writer = new();
    private ExtendedActorSystem _system = null!;
    private SerializerV2 _crdtSerializer = null!;
    private SerializerV2 _replicatorSerializer = null!;
    private ORSet<Order> _set = null!;
    private LWWRegister<Order> _register = null!;
    private DDataGossip _gossip = null!;

    [GlobalSetup]
    public void Setup()
    {
        var config = ConfigurationFactory.ParseString("akka.actor.serialization-v2 = on")
            .WithFallback(DistributedData.DistributedData.DefaultConfig());
        var setup = ActorSystemSetup.Create(BootstrapSetup.Create().WithConfig(config),
            SerializationSetup.Create(system => ImmutableHashSet.Create(OrdersSerializer.CreateSerializerDetails(system))));
        _system = (ExtendedActorSystem)ActorSystem.Create("ddata-generated-elements", setup);

        var node = new UniqueAddress(new Address("akka", _system.Name, "node.example", 2552), 1);
        _set = ORSet<Order>.Empty;
        for (var index = 0; index < 100; index++)
            _set = _set.Add(node, new Order(index, $"sku-{index:D3}", index + 1));
        _register = new LWWRegister<Order>(node, new Order(42, "sku-042", 43), 17);
        _gossip = new DDataGossip(ImmutableDictionary<string, DataEnvelope>.Empty
            .Add("orders", new DataEnvelope(ORSet<Order>.Empty.Add(node, _register.Value)))
            .Add("register", new DataEnvelope(_register))
            .Add("custom", new DataEnvelope(new OrderCount(100))), sendBack: true);

        _crdtSerializer = (SerializerV2)_system.Serialization.FindSerializerFor(_set);
        _replicatorSerializer = (SerializerV2)_system.Serialization.FindSerializerFor(_gossip);
        if (_crdtSerializer.Identifier != 51 || _replicatorSerializer.Identifier != 52
            || _system.Serialization.FindSerializerFor(_register) != _crdtSerializer
            || _system.Serialization.FindSerializerFor(_register.Value).Identifier != OrdersSerializer.Id)
            throw new InvalidOperationException("Expected V2 DData and generated order serializers.");
    }

    [Benchmark]
    public int SerializeORSet() => Write(_crdtSerializer, _set);

    [Benchmark]
    public int SerializeLWWRegister() => Write(_crdtSerializer, _register);

    [Benchmark]
    public int SerializeGossip() => Write(_replicatorSerializer, _gossip);

    private int Write(SerializerV2 serializer, object value)
    {
        _writer.Clear();
        return serializer.Serialize(value, _writer);
    }

    [GlobalCleanup]
    public Task Cleanup() => _system.Terminate().WaitAsync(TimeSpan.FromSeconds(10));
}

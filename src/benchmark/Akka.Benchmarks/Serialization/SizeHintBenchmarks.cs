//-----------------------------------------------------------------------
// <copyright file="SizeHintBenchmarks.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Collections.Immutable;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Dsl;
using Akka.Actor.Setup;
using Akka.Benchmarks.Configurations;
using Akka.Serialization;
using Akka.Serialization.V2;
using BenchmarkDotNet.Attributes;

namespace Akka.Benchmarks.Serialization;

/// <summary>
/// Cost of <see cref="SerializerV2.SizeHint"/> and the size helpers it is built from. Artery calls
/// SizeHint on every outbound V2 message, so it should cost a handful of additions.
/// </summary>
[MemoryDiagnoser]
[Config(typeof(MicroBenchmarkConfig))]
public class SizeHintBenchmarks
{
    private ExtendedActorSystem _system = null!;
    private SerializerV2 _orderSerializer = null!;
    private SerializerV2 _envelopeSerializer = null!;
    private SubmitOrder _message = null!;
    private BenchmarkOuterEnvelope _singleEnvelope = null!;
    private BenchmarkOuterEnvelope _twoLevelEnvelope = null!;
    private IActorRef _localRef = null!;
    private IActorRef _remoteRef = null!;
    private decimal _decimal;
    private DateTimeOffset _dateTimeOffset;

    [GlobalSetup]
    public void Setup()
    {
        var setup = ActorSystemSetup.Create(SerializationSetup.Create(system =>
        {
            var order = OrderBenchmarkSerializer.CreateSerializerDetails(system);
            var envelope = EnvelopeBenchmarkSerializer.CreateSerializerDetails(system);
            return ImmutableHashSet.Create(order, envelope);
        }));
        _system = (ExtendedActorSystem)ActorSystem.Create("size-hint-bench", setup);

        _localRef = _system.ActorOf(act => act.ReceiveAny((message, context) => context.Sender.Tell(message)), "replyTo");
        _remoteRef = new RemoteLookingActorRef(_system.Provider);
        _message = new SubmitOrder(
            "order-12345",
            Guid.Parse("964e7a77-4112-4f75-8fa4-5a2d8af546bb"),
            12500042L,
            true,
            1337.42m,
            DateTimeOffset.FromUnixTimeMilliseconds(1_735_689_600_000).ToOffset(TimeSpan.FromMinutes(345)),
            OrderPriority.High,
            _localRef);
        _singleEnvelope = new BenchmarkOuterEnvelope("outer", _message);
        _twoLevelEnvelope = new BenchmarkOuterEnvelope("outer", new BenchmarkInnerEnvelope("inner", _message));
        _decimal = _message.Total;
        _dateTimeOffset = _message.CreatedAt;

        _orderSerializer = (SerializerV2)_system.Serialization.FindSerializerFor(_message);
        _envelopeSerializer = (SerializerV2)_system.Serialization.FindSerializerFor(_singleEnvelope);

        // Sizing must stay exact: the hint is only useful if it equals what the writer produces.
        Check(_system.Serialization.Serialize(_message).Length, _orderSerializer.SizeHint(_message));
        Check(_system.Serialization.Serialize(_singleEnvelope).Length, _envelopeSerializer.SizeHint(_singleEnvelope));
        Check(_system.Serialization.Serialize(_twoLevelEnvelope).Length, _envelopeSerializer.SizeHint(_twoLevelEnvelope));
    }

    private static void Check(int written, int hint)
    {
        if (written != hint)
            throw new InvalidOperationException($"SizeHint [{hint}] does not match written bytes [{written}].");
    }

    [GlobalCleanup]
    public async Task Cleanup() => await _system.Terminate();

    [Benchmark]
    public int SizeHint_SubmitOrder() => _orderSerializer.SizeHint(_message);

    [Benchmark]
    public int SizeHint_SingleEnvelope() => _envelopeSerializer.SizeHint(_singleEnvelope);

    [Benchmark]
    public int SizeHint_TwoLevelEnvelope() => _envelopeSerializer.SizeHint(_twoLevelEnvelope);

    // Artery shape: SizeHint runs with the transport information set.
    [Benchmark]
    public int SizeHint_SubmitOrder_InTransport()
        => Akka.Serialization.Serialization.WithTransport(_system, this, static self => self._orderSerializer.SizeHint(self._message));

    [Benchmark]
    public int SizeOfActorRef_Local() => MessagePackSizes.SizeOfActorRef(_localRef);

    [Benchmark]
    public int SizeOfActorRef_Remote() => MessagePackSizes.SizeOfActorRef(_remoteRef);

    [Benchmark]
    public int SizeOfActorRef_Local_InTransport()
        => Akka.Serialization.Serialization.WithTransport(_system, this, static self => MessagePackSizes.SizeOfActorRef(self._localRef));

    [Benchmark]
    public int SizeOfActorRef_Remote_InTransport()
        => Akka.Serialization.Serialization.WithTransport(_system, this, static self => MessagePackSizes.SizeOfActorRef(self._remoteRef));

    [Benchmark]
    public int SizeOfDecimal() => MessagePackSizes.SizeOfDecimal(_decimal);

    [Benchmark]
    public int SizeOfDateTimeOffset() => MessagePackSizes.SizeOfDateTimeOffset(_dateTimeOffset);
}

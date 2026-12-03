// -----------------------------------------------------------------------
// Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// -----------------------------------------------------------------------

#nullable enable
using System;
using System.Buffers;
using System.Collections.Generic;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.TestKit;
using Xunit;

namespace Akka.Serialization.V2.Tests;

public sealed class EnvelopeScratchBufferSpec : AkkaSpec
{
    private readonly GeneratedTestSerializer _outer;
    private readonly ScratchPayloadSerializer _payload;

    public EnvelopeScratchBufferSpec(ITestOutputHelper output) : base(output)
    {
        _outer = new GeneratedTestSerializer((ExtendedActorSystem)Sys);
        _payload = new ScratchPayloadSerializer((ExtendedActorSystem)Sys);
        Sys.Serialization.AddSerializer("scratch-payload", _payload);
        Sys.Serialization.AddSerializationMap(typeof(ScratchPayload), _payload);
    }

    [Fact(DisplayName = "Should_PreserveEachPayload_When_NestedWritesReenterTheSameSerializer")]
    public void Should_PreserveEachPayload_When_NestedWritesReenterTheSameSerializer()
    {
        // Arrange
        byte[]? leafBytes = null;
        byte[]? middleBytes = null;
        var leaf = new ScratchPayload([31, 32, 33, 34]);
        var middle = new ScratchPayload([21, 22, 23, 24], _ => leafBytes = Encode(leaf));
        var outer = new ScratchPayload([11, 12, 13, 14], _ => middleBytes = Encode(middle));

        // Act
        var outerBytes = Encode(outer);

        // Assert
        Assert.Equal(outer.Bytes, ReadPayload(outerBytes));
        Assert.Equal(middle.Bytes, ReadPayload(Assert.IsType<byte[]>(middleBytes)));
        Assert.Equal(leaf.Bytes, ReadPayload(Assert.IsType<byte[]>(leafBytes)));
        Assert.Equal(3, _payload.Writers.Count);
        Assert.NotSame(_payload.Writers[0], _payload.Writers[1]);
        Assert.NotSame(_payload.Writers[0], _payload.Writers[2]);
        Assert.NotSame(_payload.Writers[1], _payload.Writers[2]);
    }

    [Theory(DisplayName = "Should_AllowTheNextWrite_When_NestedSerializationFailsOrMisreportsItsCount")]
    [InlineData(false, 64)]
    [InlineData(true, 64)]
    public void Should_AllowTheNextWrite_When_NestedSerializationFailsOrMisreportsItsCount(bool wrongCount, int payloadLength)
    {
        // Arrange
        var invalid = new ScratchPayload(new byte[payloadLength], Fail: !wrongCount, WrongCount: wrongCount);
        var valid = new ScratchPayload([7, 8, 9]);

        // Act
        _ = Assert.Throws<SerializationException>(() => Encode(invalid));
        var bytes = Encode(valid);

        // Assert
        Assert.Equal(valid.Bytes, ReadPayload(bytes));
        Assert.Equal(2, _payload.Writers.Count);
    }

    [Fact(DisplayName = "Should_KeepTheStageBorrowed_When_TheDestinationReentersDuringTheOuterCopy")]
    public void Should_KeepTheStageBorrowed_When_TheDestinationReentersDuringTheOuterCopy()
    {
        // Arrange
        byte[]? nestedBytes = null;
        var nested = new ScratchPayload([41, 42, 43]);
        var content = new byte[512];
        content.AsSpan().Fill(0x5a);
        var destination = new ReentrantWriter(content.Length);
        var payload = new ScratchPayload(content,
            _ => destination.BeforeRequest = () => nestedBytes = Encode(nested));

        // Act
        var count = _outer.Serialize(new AttributeInnerEnvelope("outer", payload), destination);

        // Assert
        Assert.Equal(destination.Written.Length, count);
        Assert.Equal(payload.Bytes, ReadPayload(destination.Written.ToArray()));
        Assert.Equal(nested.Bytes, ReadPayload(Assert.IsType<byte[]>(nestedBytes)));
        Assert.Equal(2, _payload.Writers.Count);
        Assert.NotSame(_payload.Writers[0], _payload.Writers[1]);
    }

    private byte[] Encode(ScratchPayload payload) => _outer.ToBinary(new AttributeInnerEnvelope("outer", payload));

    private byte[] ReadPayload(byte[] bytes)
    {
        var message = Assert.IsType<AttributeInnerEnvelope>(_outer.FromBinary(bytes, "attribute-inner-envelope-v1"));
        return Assert.IsType<ScratchPayload>(message.Payload).Bytes;
    }

    private sealed record ScratchPayload(byte[] Bytes, Action<IBufferWriter<byte>>? Callback = null,
        bool Fail = false, bool WrongCount = false);

    private sealed class ScratchPayloadSerializer(ExtendedActorSystem system) : SerializerV2(system)
    {
        public List<IBufferWriter<byte>> Writers { get; } = new();
        public override int Identifier => 198701;
        public override string Manifest(object obj) => "scratch-payload";

        public override int Serialize(object obj, IBufferWriter<byte> writer)
        {
            var payload = (ScratchPayload)obj;
            Writers.Add(writer);
            var prefixLength = payload.Bytes.Length / 2;
            writer.Write(payload.Bytes.AsSpan(0, prefixLength));
            payload.Callback?.Invoke(writer);
            if (payload.Fail)
                throw new SerializationException("deliberate payload failure");
            writer.Write(payload.Bytes.AsSpan(prefixLength));
            return payload.Bytes.Length + (payload.WrongCount ? 1 : 0);
        }

        public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest) => new ScratchPayload(bytes.ToArray());
    }

    private sealed class ReentrantWriter(int minimumRequestSize) : IBufferWriter<byte>
    {
        private readonly ArrayBufferWriter<byte> _writer = new();
        public Action? BeforeRequest { get; set; }
        public ReadOnlyMemory<byte> Written => _writer.WrittenMemory;
        public void Advance(int count) => _writer.Advance(count);

        public Memory<byte> GetMemory(int sizeHint = 0)
        {
            Reenter(sizeHint);
            return _writer.GetMemory(sizeHint)[..Math.Max(1, sizeHint)];
        }

        public Span<byte> GetSpan(int sizeHint = 0)
        {
            Reenter(sizeHint);
            return _writer.GetSpan(sizeHint)[..Math.Max(1, sizeHint)];
        }

        private void Reenter(int sizeHint)
        {
            if (sizeHint < minimumRequestSize)
                return;
            var callback = BeforeRequest;
            BeforeRequest = null;
            callback?.Invoke();
        }
    }
}

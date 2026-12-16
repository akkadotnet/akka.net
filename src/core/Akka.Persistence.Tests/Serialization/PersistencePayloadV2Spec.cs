//-----------------------------------------------------------------------
// <copyright file="PersistencePayloadV2Spec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Buffers;
using System.Collections.Immutable;
using System.Text;
using Akka.Actor;
using Akka.Persistence.Serialization;
using Akka.Serialization;
using Akka.TestKit;
using FluentAssertions;
using Xunit;
using PayloadProto = Akka.Persistence.Serialization.Proto.Msg.PersistentPayload;
using PersistentProto = Akka.Persistence.Serialization.Proto.Msg.PersistentMessage;
using SnapshotEnvelope = Akka.Persistence.Serialization.Snapshot;

namespace Akka.Persistence.Tests.Serialization
{
    public sealed class PersistencePayloadV2Spec : AkkaSpec
    {
        private readonly PersistenceMessageSerializer _messages;
        private readonly PersistenceSnapshotSerializer _snapshots;

        public PersistencePayloadV2Spec(ITestOutputHelper output) : base($$"""
            akka.actor {
                serializers {
                    split-v2 = "{{typeof(SplitPayloadSerializer).AssemblyQualifiedName}}"
                    override-v2 = "{{typeof(OverridePayloadSerializer).AssemblyQualifiedName}}"
                }
                serialization-bindings {
                    "{{typeof(SplitPayload).AssemblyQualifiedName}}" = split-v2
                    "{{typeof(OverridePayload).AssemblyQualifiedName}}" = override-v2
                }
            }
            """, output)
        {
            var system = (ExtendedActorSystem)Sys;
            _messages = new PersistenceMessageSerializer(system);
            _snapshots = new PersistenceSnapshotSerializer(system);
        }

        [Fact(DisplayName = "Persistence envelopes preserve V2 payload bytes across advances and buffer growth")]
        public void Should_PreserveV2Payload_When_WriterGrows()
        {
            var payload = new SplitPayload("first:" + new string('x', 8192));
            var message = _messages.ToBinary(new Persistent(payload, sender: TestActor));
            var snapshot = _snapshots.ToBinary(new SnapshotEnvelope(payload));

            var messagePayload = PersistentProto.Parser.ParseFrom(message).Payload;
            messagePayload.SerializerId.Should().Be(77125);
            messagePayload.PayloadManifest.ToStringUtf8().Should().Be("split");
            messagePayload.Payload.ToStringUtf8().Should().Be(payload.Value);
            PayloadProto.Parser.ParseFrom(snapshot).Should().Be(messagePayload);

            var restored = _messages.FromBinary<Persistent>(message);
            restored.Payload.Should().Be(payload);
            restored.Sender.Should().Be(TestActor);
            _snapshots.FromBinary<SnapshotEnvelope>(snapshot).Data.Should().Be(payload);
        }

        [Fact(DisplayName = "Atomic writes preserve each nested V2 payload")]
        public void Should_PreserveEachV2Payload_When_WritingAtomically()
        {
            var first = new SplitPayload("first:" + new string('x', 8192));
            var second = new SplitPayload("second:" + new string('y', 16384));
            var write = new AtomicWrite(ImmutableArray.Create<IPersistentRepresentation>(
                new Persistent(first, 1, "id"), new Persistent(second, 2, "id")));

            var restored = _messages.FromBinary<AtomicWrite>(_messages.ToBinary(write));
            var events = (IImmutableList<IPersistentRepresentation>)restored.Payload;
            events[0].Payload.Should().Be(first);
            events[1].Payload.Should().Be(second);
        }

        [Fact(DisplayName = "Persistence serializers recover after a V2 payload throws following an advance")]
        public void Should_Recover_When_V2SerializationThrows()
        {
            var previous = Akka.Serialization.Serialization.CurrentTransportInformation;
            var invalid = new SplitPayload("partial:payload", true);
            Assert.Throws<InvalidOperationException>(() => _messages.ToBinary(new Persistent(invalid)));
            Assert.Throws<InvalidOperationException>(() => _snapshots.ToBinary(new SnapshotEnvelope(invalid)));

            Akka.Serialization.Serialization.CurrentTransportInformation.Should().BeSameAs(previous);
            var payload = new SplitPayload("next:value");
            _messages.FromBinary<Persistent>(_messages.ToBinary(new Persistent(payload))).Payload.Should().Be(payload);
            _snapshots.FromBinary<SnapshotEnvelope>(_snapshots.ToBinary(new SnapshotEnvelope(payload))).Data.Should().Be(payload);
        }

        [Fact(DisplayName = "Persistence envelopes respect overridden V2 byte-array hooks")]
        public void Should_UseByteArrayHooks_When_V2SerializerOverridesThem()
        {
            var payload = new OverridePayload("value");
            var message = _messages.ToBinary(new Persistent(payload));
            var snapshot = _snapshots.ToBinary(new SnapshotEnvelope(payload));

            PersistentProto.Parser.ParseFrom(message).Payload.Payload.ToStringUtf8().Should().Be("override:value");
            PayloadProto.Parser.ParseFrom(snapshot).Payload.ToStringUtf8().Should().Be("override:value");
            _messages.FromBinary<Persistent>(message).Payload.Should().Be(payload);
            _snapshots.FromBinary<SnapshotEnvelope>(snapshot).Data.Should().Be(payload);
        }

        public sealed record SplitPayload(string Value, bool ThrowAfterFirstAdvance = false);

        public sealed class SplitPayloadSerializer : SerializerV2
        {
            public SplitPayloadSerializer(ExtendedActorSystem system) : base(system)
            {
            }

            public override int Identifier => 77125;
            public override string Manifest(object obj) => "split";

            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                Akka.Serialization.Serialization.GetCurrentTransportInformation().System.Should().BeSameAs(system);
                var payload = (SplitPayload)obj;
                var value = payload.Value.AsSpan();
                var split = value.IndexOf(':') + 1;
                var written = Write(writer, value[..split]);
                if (payload.ThrowAfterFirstAdvance)
                    throw new InvalidOperationException("Failed after advancing the payload writer.");

                return written + Write(writer, value[split..]);
            }

            public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest) =>
                throw new NotSupportedException("The persistence envelope should pass a UTF-8 manifest.");

            public override object Deserialize(ReadOnlySequence<byte> bytes, ReadOnlySequence<byte> manifest)
            {
                Encoding.UTF8.GetString(in manifest).Should().Be("split");
                return new SplitPayload(Encoding.UTF8.GetString(in bytes));
            }

            private static int Write(IBufferWriter<byte> writer, ReadOnlySpan<char> value)
            {
                var written = Encoding.UTF8.GetBytes(value, writer.GetSpan(Encoding.UTF8.GetByteCount(value)));
                writer.Advance(written);
                return written;
            }
        }

        public sealed record OverridePayload(string Value);

        public sealed class OverridePayloadSerializer : SerializerV2
        {
            public OverridePayloadSerializer(ExtendedActorSystem system) : base(system)
            {
            }

            public override int Identifier => 77126;
            public override string Manifest(object obj) => "override";
            public override int Serialize(object obj, IBufferWriter<byte> writer) => throw new NotSupportedException();
            public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest) => throw new NotSupportedException();

            public override byte[] ToBinary(object obj) =>
                Encoding.UTF8.GetBytes("override:" + ((OverridePayload)obj).Value);

            public override object FromBinary(byte[] bytes, string manifest)
            {
                manifest.Should().Be("override");
                return new OverridePayload(Encoding.UTF8.GetString(bytes)["override:".Length..]);
            }
        }
    }
}

//-----------------------------------------------------------------------
// <copyright file="PersistenceMessageSerializerSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Runtime.Serialization;
using Akka.Actor;
using Akka.Configuration;
using Akka.Persistence.Fsm;
using Akka.Persistence.Serialization;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Persistence.Tests.Serialization
{
    public class PersistenceMessageSerializerSpec : AkkaSpec
    {
        public static readonly Config CustomSerializers = @"
            akka.actor {
              serializers {
                my-payload = ""Akka.Persistence.Tests.Serialization.MyPayloadSerializer, Akka.Persistence.Tests""
              }
              serialization-bindings {
                ""Akka.Persistence.Tests.Serialization.MyPayload, Akka.Persistence.Tests"" = my-payload
                ""Akka.Persistence.Tests.Serialization.PersistenceMessageSerializerSpec+NullPayload, Akka.Persistence.Tests"" = my-payload
              }
            }";

        private readonly PersistenceMessageSerializer _serializer;

        public PersistenceMessageSerializerSpec() : base(CustomSerializers)
        {
            _serializer = new PersistenceMessageSerializer(Sys.As<ExtendedActorSystem>());
        }

        [Fact]
        public void MessageSerializer_should_serialize_manifest_provided_by_EventAdapter()
        {
            var p1 = new Persistent(new MyPayload("a"), sender: TestActor).WithManifest("manifest");
            var bytes = _serializer.ToBinary(p1);
            var back = _serializer.FromBinary<Persistent>(bytes);

            back.Manifest.Should().Be(p1.Manifest);
        }

        [Fact]
        public void MessageSerializer_should_serialize_events_with_no_manifest_and_null_type()
        {
            var p1 = new Persistent(new MyPayload("a"), sender: TestActor);
            var bytes = _serializer.ToBinary(p1);
            var back = _serializer.FromBinary(bytes, null);

            back.Should().BeOfType<Persistent>();
            var persisted = (Persistent)back;
            persisted.Payload.Should().BeOfType<MyPayload>();
            persisted.Sender.Should().BeEquivalentTo(TestActor);
            var payload = (MyPayload)persisted.Payload;

            // Yes, the data isn't "a" but ".a.", the custom serializer added these dots.
            payload.Data.ShouldBe(".a."); 

            // frozen legacy bytes (written before the payload copy was removed), including a raw byte[] payload
            var frozen = new Persistent(new MyPayload("a"), 5L, "pid", "man", false, null, "guid", 42L);
            var atomicWrite = new AtomicWrite(System.Collections.Immutable.ImmutableList.Create<IPersistentRepresentation>(
                new Persistent(new byte[] { 1, 2, 3 }, 1L, "pid", null, false, null, "guid"),
                new Persistent(new MyPayload("b"), 2L, "pid", null, true, null, "guid")));
            BitConverter.ToString(_serializer.ToBinary(frozen)).Replace("-", "").Should().Be("0A5008C3DA0412022E611A46416B6B612E50657273697374656E63652E54657374732E53657269616C697A6174696F6E2E4D795061796C6F61642C20416B6B612E50657273697374656E63652E546573747310051A0370696462036D616E6A04677569647054");
            BitConverter.ToString(_serializer.ToBinary(atomicWrite)).Replace("-", "").Should().Be("0A160A070804120301020310011A037069646A04677569640A610A5008C3DA0412022E621A46416B6B612E50657273697374656E63652E54657374732E53657269616C697A6174696F6E2E4D795061796C6F61642C20416B6B612E50657273697374656E63652E546573747310021A0370696420016A0467756964");
        }

        [Fact]
        public void MessageSerializer_should_serialize_state_change_event()
        {
            var p1 = new Persistent(new PersistentFSM.StateChangeEvent("a", TimeSpan.FromSeconds(10)), sender: TestActor);
            var bytes = _serializer.ToBinary(p1);
            var back = _serializer.FromBinary<Persistent>(bytes);
            var payload = back.Payload as PersistentFSM.StateChangeEvent;
            payload.Should().NotBeNull();
            payload.StateIdentifier.Should().Be("a");
            payload.Timeout.Should().Be(TimeSpan.FromSeconds(10));
        }

        [Fact]
        public void MessageSerializer_should_serialize_AtLeastOnceDeliverySnapshot()
        {
            var unconfirmed = new[]
            {
                new UnconfirmedDelivery(1, TestActor.Path, "a"),
                new UnconfirmedDelivery(2, TestActor.Path, "b"),
                new UnconfirmedDelivery(3, TestActor.Path, "big string")
            };
            var atLeastOnceDeliverySnapshot = new AtLeastOnceDeliverySnapshot(17, unconfirmed);

            var bytes = _serializer.ToBinary(atLeastOnceDeliverySnapshot);
            var backSnapshot = _serializer.FromBinary<AtLeastOnceDeliverySnapshot>(bytes);
            backSnapshot.Should().NotBeNull();
            backSnapshot.Should().Be(atLeastOnceDeliverySnapshot);
        }

        [Fact]
        public void MessageSerializer_should_serialize_fsm_snapshot()
        {
            var snapshot = new PersistentFSM.PersistentFSMSnapshot<MyPayload>("a", new MyPayload("b"), TimeSpan.FromSeconds(10));
            var bytes = _serializer.ToBinary(snapshot);
            var backSnapshot = _serializer.FromBinary<PersistentFSM.PersistentFSMSnapshot<MyPayload>>(bytes);
            backSnapshot.Should().NotBeNull();
            backSnapshot.StateIdentifier.Should().Be("a");
            backSnapshot.Data.Data.Should().Be(".b.");    // custom MyPayload serializer prepends and appends .
            backSnapshot.Timeout.Should().Be(TimeSpan.FromSeconds(10));

            // frozen legacy bytes of the snapshot serializer (written before the payload copy was removed)
            var snapshotSerializer = new PersistenceSnapshotSerializer(Sys.As<ExtendedActorSystem>());
            BitConverter.ToString(snapshotSerializer.ToBinary(new Akka.Persistence.Serialization.Snapshot(new MyPayload("snap")))).Replace("-", "").Should().Be("08C3DA0412052E736E61701A46416B6B612E50657273697374656E63652E54657374732E53657269616C697A6174696F6E2E4D795061796C6F61642C20416B6B612E50657273697374656E63652E5465737473");
        }

        // MyPayloadSerializer.ToBinary returns null for anything that is not a MyPayload
        public sealed class NullPayload
        {
        }

        [Fact(DisplayName = "Serializers should throw SerializationException when the payload serializer returns null")]
        public void Should_ThrowSerializationException_When_PayloadSerializerReturnsNull()
        {
            var snapshotSerializer = new PersistenceSnapshotSerializer(Sys.As<ExtendedActorSystem>());

            Action persistent = () => _serializer.ToBinary(new Persistent(new NullPayload()));
            Action snapshot = () => snapshotSerializer.ToBinary(new Akka.Persistence.Serialization.Snapshot(new NullPayload()));

            persistent.Should().Throw<SerializationException>();
            snapshot.Should().Throw<SerializationException>();
        }

        [Fact]
        public void MessageSerializer_ToBinary_should_throw_an_exception_on_wrong_type()
        {
            Action serializeAction = () => _serializer.ToBinary("non supporter string type");
            serializeAction.Should().Throw<ArgumentException>()
                .WithMessage($"Can't serialize object of type [{typeof(string)}] in [{typeof(PersistenceMessageSerializer)}]");

            Action deserializeAction = () =>
            {
                _serializer.FromBinary<string>(new byte[] { 4, 5, 6 });
            };

            deserializeAction.Should().Throw<SerializationException>()
                .WithMessage($"Unimplemented deserialization of message with type [{typeof(string)}] in [{typeof(PersistenceMessageSerializer)}]");
        }
    }
}

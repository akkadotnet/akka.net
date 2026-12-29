//-----------------------------------------------------------------------
// <copyright file="SerializationSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Text.RegularExpressions;
using Akka.Actor;
using Akka.Configuration;
using Akka.Dispatch.SysMsg;
using Akka.Routing;
using Akka.Serialization;
using Akka.TestKit;
using Akka.TestKit.TestActors;
using Akka.Util;
using Akka.Util.Reflection;
using FluentAssertions;
using Newtonsoft.Json.Linq;
using Xunit;

namespace Akka.Tests.Serialization
{
    
    public class SerializationSpec : AkkaSpec
    {
        public class UntypedContainerMessage : IEquatable<UntypedContainerMessage>
        {
            public bool Equals(UntypedContainerMessage other)
            {
                if (ReferenceEquals(null, other)) return false;
                if (ReferenceEquals(this, other)) return true;
                return Equals(Contents, other.Contents);
            }

            public override bool Equals(object obj)
            {
                if (ReferenceEquals(null, obj)) return false;
                if (ReferenceEquals(this, obj)) return true;
                if (obj.GetType() != this.GetType()) return false;
                return Equals((UntypedContainerMessage) obj);
            }

            public override int GetHashCode()
            {
                return (Contents != null ? Contents.GetHashCode() : 0);
            }

            public static bool operator ==(UntypedContainerMessage left, UntypedContainerMessage right)
            {
                return Equals(left, right);
            }

            public static bool operator !=(UntypedContainerMessage left, UntypedContainerMessage right)
            {
                return !Equals(left, right);
            }

            public object Contents { get; set; }

            public override string ToString()
            {
                return string.Format("<UntypedContainerMessage {0}>", Contents);
            }
        }
        public class ContainerMessage<T>
        {
            public ContainerMessage(T contents)
            {
                Contents = contents;
            }
            public T Contents { get;private set; }
        }
        public class ImmutableMessageWithPrivateCtor
        {
            public string Foo { get; private set; }
            public string Bar { get; private set; }

            protected ImmutableMessageWithPrivateCtor()
            {
            }

            protected bool Equals(ImmutableMessageWithPrivateCtor other)
            {
                return string.Equals(Bar, other.Bar) && string.Equals(Foo, other.Foo);
            }

            public override bool Equals(object obj)
            {
                if (ReferenceEquals(null, obj)) return false;
                if (ReferenceEquals(this, obj)) return true;
                if (obj.GetType() != GetType()) return false;
                return Equals((ImmutableMessageWithPrivateCtor) obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return ((Bar != null ? Bar.GetHashCode() : 0)*397) ^ (Foo != null ? Foo.GetHashCode() : 0);
                }
            }

            public ImmutableMessageWithPrivateCtor((string, string) nonConventionalArg)
            {
                Foo = nonConventionalArg.Item1;
                Bar = nonConventionalArg.Item2;
            }
        }

        public class ImmutableMessage
        {
            public string Foo { get;private set; }
            public string Bar { get;private set; }

            public ImmutableMessage()
            {
                
            }

            protected bool Equals(ImmutableMessage other)
            {
                return string.Equals(Bar, other.Bar) && string.Equals(Foo, other.Foo);
            }

            public override bool Equals(object obj)
            {
                if (ReferenceEquals(null, obj)) return false;
                if (ReferenceEquals(this, obj)) return true;
                if (obj.GetType() != GetType()) return false;
                return Equals((ImmutableMessage) obj);
            }

            public override int GetHashCode()
            {
                unchecked
                {
                    return ((Bar != null ? Bar.GetHashCode() : 0)*397) ^ (Foo != null ? Foo.GetHashCode() : 0);
                }
            }

            public ImmutableMessage((string,string) nonConventionalArg)
            {
                Foo = nonConventionalArg.Item1;
                Bar = nonConventionalArg.Item2;
            }
        }

        public class EmptyActor : UntypedActor
        {
            protected override void OnReceive(object message)
            {
                Context.System.EventStream.Publish(Sender);
            }
        }
        public class SomeMessage
        {
            public IActorRef ActorRef { get; set; }
        }

        [Fact]
        public void Can_serialize_address_message()
        {
            var message = new UntypedContainerMessage { Contents = new Address("abc","def") };
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_decimal()
        {
            var message = 123.456m;
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_decimal_message()
        {
            var message = new UntypedContainerMessage { Contents = 123.456m };
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_float_message()
        {
            var message = new UntypedContainerMessage {Contents = 123.456f};
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_long_message()
        {
            var message = new UntypedContainerMessage { Contents = 123L };
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_double_message()
        {
            var message = new UntypedContainerMessage { Contents = 123.456d };
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_int_message()
        {
            var message = new UntypedContainerMessage { Contents = 123};
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_long()
        {
            var message = 123L;
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_double()
        {
            var message = 123.456d;
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_int()
        {
            var message = 123;
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_float()
        {
            var message = 123.456f;
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_address()
        {
            var message = new Address("abc", "def", "ghi", 123);
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_immutable_messages()
        {
            var message = new ImmutableMessage(("aaa", "bbb"));
            AssertEqual(message);        
        }

        [Fact]
        public void Can_serialize_immutable_messages_with_private_ctor()
        {
            var message = new ImmutableMessageWithPrivateCtor(("aaa", "bbb"));
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_Props()
        {           
            var message = Props.Create<BlackHoleActor>().WithMailbox("abc").WithDispatcher("def");
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_Deploy()
        {
            var message = new Deploy(NoRouter.Instance).WithMailbox("abc");
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_RemoteScope()
        {
            var message = new RemoteScope(new Address("akka.tcp", "foo", "localhost", 8080));
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_LocalScope()
        {
            var message = LocalScope.Instance;
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_RoundRobinPool()
        {
            var decider = Decider.From(
             Directive.Restart,
             Directive.Stop.When<ArgumentException>(),
             Directive.Stop.When<NullReferenceException>());

            var supervisor = new OneForOneStrategy(decider);

            var message = new RoundRobinPool(10, new DefaultResizer(0,1),supervisor,"abc");
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_RoundRobinGroup()
        {
            var message = new RoundRobinGroup("abc");
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_RandomPool()
        {
            var decider = Decider.From(
             Directive.Restart,
             Directive.Stop.When<ArgumentException>(),
             Directive.Stop.When<NullReferenceException>());

            var supervisor = new OneForOneStrategy(decider);

            var message = new RandomPool(10, new DefaultResizer(0, 1),supervisor,"abc");
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_RandomGroup()
        {
            var message = new RandomGroup("abc");
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_ConsistentHashPool()
        {
            var decider = Decider.From(
               Directive.Restart,
               Directive.Stop.When<ArgumentException>(),
               Directive.Stop.When<NullReferenceException>());

            var supervisor = new OneForOneStrategy(decider);

            var message = new ConsistentHashingPool(10,null,supervisor,"abc");
            AssertEqual(message);
        }


        [Fact]
        public void Can_serialize_TailChoppingPool()
        {
            var decider = Decider.From(
             Directive.Restart,
             Directive.Stop.When<ArgumentException>(),
             Directive.Stop.When<NullReferenceException>());

            var supervisor = new OneForOneStrategy(decider);

            var message = new TailChoppingPool(10, null, supervisor, "abc", TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(2));
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_ScatterGatherFirstCompletedPool()
        {
            var decider = Decider.From(
             Directive.Restart,
             Directive.Stop.When<ArgumentException>(),
             Directive.Stop.When<NullReferenceException>());

            var supervisor = new OneForOneStrategy(decider);

            var message = new ScatterGatherFirstCompletedPool(10, null, TimeSpan.MaxValue, supervisor, "abc");
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_SmallestMailboxPool()
        {
            var decider = Decider.From(
             Directive.Restart,
             Directive.Stop.When<ArgumentException>(),
             Directive.Stop.When<NullReferenceException>());

            var supervisor = new OneForOneStrategy(decider);

            var message = new SmallestMailboxPool(10,null,supervisor,"abc");
            AssertEqual(message);
        }

        [Fact]
        public void Can_serialize_Resizer()
        {
            var message = new DefaultResizer(1, 20);
            AssertEqual(message);
        }

        private void AssertEqual<T>(T message)
        {
            var serializer = Sys.Serialization.FindSerializerFor(message);
            var serialized = serializer.ToBinary(message);
            var result = serializer.FromBinary(serialized, typeof(T));
            var deserialized = (T) result;

       //     Assert.True(message.Equals(deserialized));
            Assert.Equal(message, deserialized);
        }


        [Fact]
        public void Can_serialize_Config()
        {
            var message = ConfigurationFactory.Empty;
            var serializer = Sys.Serialization.FindSerializerFor(message);
            var serialized = serializer.ToBinary(message);
            var deserialized = (Config)serializer.FromBinary(serialized, typeof(Config));

            var config1 = message.ToString();
            var config2 = deserialized.ToString();

            Assert.Equal(config1, config2);
        }


        [Fact]
        public void Can_serialize_ActorRef()
        {
            var message = new SomeMessage
            {
                ActorRef = TestActor,
            };

            var serializer = Sys.Serialization.FindSerializerFor(message);
            var serialized = serializer.ToBinary(message);
            var deserialized = (SomeMessage)serializer.FromBinary(serialized, typeof(SomeMessage));

            Assert.Same(TestActor, deserialized.ActorRef);
        }

        [Fact]
        public void Can_serialize_ActorPath()
        {
            var uri = "akka.tcp://sys@localhost:9000/user/actor";
            var actorPath = ActorPath.Parse(uri);

            AssertEqual(actorPath);
        }

        [Fact]
        public void Can_serialize_ActorPathContainer()
        {
            var uri = "akka.tcp://sys@localhost:9000/user/actor";
            var actorPath = ActorPath.Parse(uri);
            var container = new ContainerMessage<ActorPath>(actorPath);
            var serializer = Sys.Serialization.FindSerializerFor(container);
            var serialized = serializer.ToBinary(container);
            var deserialized = (ContainerMessage<ActorPath>)serializer.FromBinary(serialized, typeof(ContainerMessage<ActorPath>));

            Assert.Equal(actorPath, deserialized.Contents);
        }

        [Fact]
        public void Can_serialize_singleton_messages()
        {
            var message = PoisonPill.Instance;

            var serializer = Sys.Serialization.FindSerializerFor(message);
            var serialized = serializer.ToBinary(message);
            var deserialized = (PoisonPill)serializer.FromBinary(serialized, typeof(PoisonPill));

            Assert.NotNull(deserialized);
        }

        [Fact]
        public void Can_translate_ActorRef_from_surrogate_type()
        {
            var aref = ActorOf<BlackHoleActor>();
            AssertEqual(aref);
        }

        [Fact]
        public void Can_serialize_Decider()
        {
            var decider = Decider.From(
                Directive.Restart,
                Directive.Stop.When<ArgumentException>(),
                Directive.Stop.When<NullReferenceException>());

            var serializer = Sys.Serialization.FindSerializerFor(decider);
            var bytes = serializer.ToBinary(decider);
            var sref = (DeployableDecider)serializer.FromBinary(bytes, typeof(DeployableDecider));
            Assert.NotNull(sref);
            Assert.Equal(decider.Pairs[0],sref.Pairs[0]);
            Assert.Equal(decider.Pairs[1], sref.Pairs[1]);
            Assert.Equal(decider.DefaultDirective, sref.DefaultDirective);            
        }

        [Fact]
        public void Can_serialize_Supervisor()
        {
            var decider = Decider.From(
                Directive.Restart,
                Directive.Stop.When<ArgumentException>(),
                Directive.Stop.When<NullReferenceException>());

            var supervisor = new OneForOneStrategy(decider);

            var serializer = Sys.Serialization.FindSerializerFor(supervisor);
            var bytes = serializer.ToBinary(supervisor);
            var sref = (OneForOneStrategy)serializer.FromBinary(bytes, typeof(OneForOneStrategy));
            Assert.NotNull(sref);
            var sdecider = sref.Decider as DeployableDecider;
            Assert.Equal(decider.Pairs[0], sdecider.Pairs[0]);
            Assert.Equal(decider.Pairs[1], sdecider.Pairs[1]);
            Assert.Equal(supervisor.MaxNumberOfRetries, sref.MaxNumberOfRetries);
            Assert.Equal(supervisor.WithinTimeRangeMilliseconds, sref.WithinTimeRangeMilliseconds);
            Assert.Equal(decider.DefaultDirective, sdecider.DefaultDirective);
        }

        [Fact]
        public void Can_serialize_FutureActorRef()
        {
            Sys.EventStream.Subscribe(TestActor, typeof(object));
            var empty = Sys.ActorOf<EmptyActor>();
            empty.Ask("hello");
            var f = ExpectMsg<FutureActorRef<object>>();


            var message = new SomeMessage
            {
                ActorRef = f,
            };

            var serializer = Sys.Serialization.FindSerializerFor(message);
            var serialized = serializer.ToBinary(message);
            var deserialized = (SomeMessage)serializer.FromBinary(serialized, typeof(SomeMessage));

            Assert.Same(f, deserialized.ActorRef);
        }

        [Fact]
        public void Can_get_serializer_by_binding()
        {
            Sys.Serialization.FindSerializerFor(null).Should().BeOfType<NullSerializer>();
            Sys.Serialization.FindSerializerFor(new byte[]{1,2,3}).Should().BeOfType<ByteArraySerializer>();
            Sys.Serialization.FindSerializerFor("dummy").Should().BeOfType<DummySerializer>();
            Sys.Serialization.FindSerializerFor(123).Should().BeOfType<NewtonSoftJsonSerializer>();
        }

        [Fact]
        public void Can_apply_a_config_based_serializer_by_the_binding()
        {
            var dummy = Sys.Serialization.FindSerializerFor("dummy").Should().BeOfType<DummySerializer>().Subject;
            dummy.Config.ShouldBe(null);

            var dummy2 = Sys.Serialization.GetSerializerById(-7).Should().BeOfType<DummyConfigurableSerializer>().Subject;
            dummy2.Config.ShouldNotBe(null);
            dummy2.Config.GetString("test-key", null).ShouldBe("test value");
        }

        [Fact]
        public void Can_roundtrip_native_v2_serializer()
        {
            var message = new NativeV2Message("v2 payload");
            var serializer = Sys.Serialization.FindSerializerFor(message);

            serializer.Should().BeOfType<NativeV2Serializer>();
            var manifest = Akka.Serialization.Serialization.ManifestFor(serializer, message);
            manifest.Should().Be(NativeV2Serializer.NativeManifest);

            var bytes = Sys.Serialization.Serialize(message);
            var deserialized = Sys.Serialization.Deserialize(bytes, serializer.Identifier, manifest);

            deserialized.Should().Be(message);
        }

        [Fact]
        public void Can_roundtrip_byte_array_serializer_through_v2_buffer_api()
        {
            var message = new byte[] { 1, 2, 3, 4 };
            var serializer = Sys.Serialization.FindSerializerV2For(message);

            serializer.Should().BeOfType<ByteArraySerializer>();
            serializer.Identifier.Should().Be(4);
            serializer.Manifest(message).Should().BeEmpty();
            serializer.SizeHint(message).Should().Be(message.Length);

            var writer = new ArrayBufferWriter<byte>();
            var metadata = Sys.Serialization.Serialize(message, writer);

            metadata.SerializerId.Should().Be(serializer.Identifier);
            metadata.Manifest.Should().BeEmpty();
            metadata.BytesWritten.Should().Be(message.Length);
            writer.WrittenSpan.ToArray().Should().Equal(message);

            var deserialized = Sys.Serialization.Deserialize(
                new ReadOnlySequence<byte>(writer.WrittenMemory),
                metadata.SerializerId,
                metadata.Manifest);

            deserialized.Should().BeOfType<byte[]>();
            ((byte[])deserialized).Should().Equal(message);

            var legacyDeserialized = serializer.FromBinary(message, string.Empty);
            legacyDeserialized.Should().BeSameAs(message);
        }

        public static readonly TheoryData<object, string, int, string> WriterCases = new()
        {
            // the json default for System.Object has no manifest
            { new ImmutableMessage(("aaa", "bbb")), null, 1, "" },
            // SerializerWithStringManifest, bound to its type
            { new V1Message("bound"), null, V1MessageSerializer.Id, "v1" },
            { new V1Message(string.Empty), null, V1MessageSerializer.Id, "v1" },
            // a plain serializer with IncludeManifest, using the type name or a manifest of its own
            { new CustomManifestMessage("type name"), null, CustomManifestSerializer.Id, typeof(CustomManifestMessage).TypeQualifiedName() },
            { new CustomManifestMessage("custom"), null, CustomManifestSerializer.Id, "custom" },
            // a serializer that returns null instead of a manifest
            { new NullManifestMessage(), null, NullManifestSerializer.Id, "" },
            { new NativeV2Message("v2 payload"), null, -106, NativeV2Serializer.NativeManifest },
            { new byte[] { 1, 2, 3 }, null, 4, "" },
            // the named serializer replaces the System.Object fallback, for V1 and V2 serializers
            { new UnboundV1Message("unbound"), "v1-message", V1MessageSerializer.Id, "v1" },
            { new UnboundV2Message(), "unbound-v2", UnboundV2Serializer.Id, "unbound" },
            // a binding wins over the named serializer, and an unknown name falls back to System.Object
            { new V1Message("bound"), "unbound-v2", V1MessageSerializer.Id, "v1" },
            { new ImmutableMessage(("ccc", "ddd")), "no-such-serializer", 1, "" }
        };

        [Theory(DisplayName = "Should_match_the_byte_array_path_When_serializing_into_a_writer")]
        [MemberData(nameof(WriterCases))]
        public void Should_match_the_byte_array_path_When_serializing_into_a_writer(object payload, string defaultSerializer, int id, string manifest)
        {
            // the writer goes first: resolving a type caches the result, so the other order would hide a lookup difference
            var writer = new ArrayBufferWriter<byte>();
            writer.Write(new byte[] { 0xAA });
            var metadata = Sys.Serialization.Serialize(payload, writer, defaultSerializer);

            metadata.SerializerId.Should().Be(id);
            metadata.Manifest.Should().Be(manifest);
            metadata.BytesWritten.Should().Be(writer.WrittenCount - 1);
            var bytes = writer.WrittenMemory.Slice(1);

            var serializer = Sys.Serialization.FindSerializerForType(payload.GetType(), defaultSerializer);
            metadata.SerializerId.Should().Be(serializer.Identifier);
            metadata.Manifest.Should().Be(serializer.Manifest(payload) ?? string.Empty);
            bytes.ToArray().Should().Equal(serializer.ToBinary(payload));

            Sys.Serialization.Deserialize(new ReadOnlySequence<byte>(bytes), metadata.SerializerId, metadata.Manifest)
                .Should().BeEquivalentTo(payload, o => o.RespectingRuntimeTypes());
        }

        [Fact(DisplayName = "Should_set_transport_information_When_serializing_into_a_writer")]
        public void Should_set_transport_information_When_serializing_into_a_writer()
        {
            var payload = new RefMessage(TestActor);
            var expected = Akka.Serialization.Serialization.WithTransport(
                (ExtendedActorSystem)Sys, () => Sys.Serialization.FindSerializerFor(payload).ToBinary(payload));

            // RefMessageSerializer throws when no transport information is set
            var writer = new ArrayBufferWriter<byte>();
            var metadata = Sys.Serialization.Serialize(payload, writer);

            writer.WrittenSpan.ToArray().Should().Equal(expected);
            ((RefMessage)Sys.Serialization.Deserialize(new ReadOnlySequence<byte>(writer.WrittenMemory), metadata.SerializerId, metadata.Manifest))
                .Ref.Should().BeSameAs(TestActor);
            Akka.Serialization.Serialization.CurrentTransportInformation.Should().BeNull();

            // information the caller already set is kept, as in Serialize(object)
            var outer = new Information(new Address("akka.tcp", "other", "host", 1), Sys);
            Akka.Serialization.Serialization.CurrentTransportInformation = outer;
            try
            {
                var nested = new ArrayBufferWriter<byte>();
                Sys.Serialization.Serialize(payload, nested);
                nested.WrittenSpan.ToArray().Should().Equal(Sys.Serialization.Serialize(payload)).And.NotEqual(expected);
                Akka.Serialization.Serialization.CurrentTransportInformation.Should().BeSameAs(outer);
            }
            finally
            {
                Akka.Serialization.Serialization.CurrentTransportInformation = null;
            }
        }

        [Fact(DisplayName = "Should_leave_partial_output_and_restore_transport_information_When_serializing_into_a_writer_fails")]
        public void Should_leave_partial_output_and_restore_transport_information_When_serializing_into_a_writer_fails()
        {
            using var writer = new PooledPayloadWriter();
            Action failing = () => Sys.Serialization.Serialize(new RefMessage(null), writer);

            failing.Should().Throw<InvalidOperationException>();
            writer.WrittenCount.Should().Be(1, "the serializer had written one byte before it threw");
            Akka.Serialization.Serialization.CurrentTransportInformation.Should().BeNull();

            // Reset is the documented way to reuse the writer
            writer.Reset();
            var metadata = Sys.Serialization.Serialize(new NativeV2Message("next"), writer);
            metadata.BytesWritten.Should().Be(writer.WrittenCount);
            writer.WrittenSpan.ToArray().Should().Equal(Encoding.UTF8.GetBytes("next"));

            Action noWriter = () => Sys.Serialization.Serialize("x", null);
            noWriter.Should().Throw<ArgumentNullException>();
            default(SerializedPayloadMetadata).Manifest.Should().BeEmpty();
        }

        [Fact]
        public void Native_v2_serializer_must_return_non_empty_manifest()
        {
            var serializer = new EmptyManifestV2Serializer((ExtendedActorSystem)Sys);
            Action action = () => Akka.Serialization.Serialization.ManifestFor(serializer, new NativeV2Message("no manifest"));

            action.Should().Throw<SerializationException>()
                .WithMessage("*must return a non-empty manifest*");
        }


        private static string LegacyTypeQualifiedName(Type type)
        {
            string coreAssemblyName = typeof(object).Assembly.GetName().Name;
            var assemblyName = type.Assembly.GetName().Name;
            var shortened = assemblyName.Equals(coreAssemblyName)
                ? type.FullName
                : $"{type.FullName}, {assemblyName}";
            return shortened;
        }

        [Fact]
        public void Legacy_and_shortened_types_names_are_equivalent()
        {
            var targetType = typeof(ParentClass<OtherClassA, OtherClassB, OtherClassC>.ChildClass);

            var legacyTypeManifest = LegacyTypeQualifiedName(targetType);
            var newTypeManifest = targetType.TypeQualifiedName();

            TypeCache.GetType(legacyTypeManifest).ShouldBeSame(TypeCache.GetType(newTypeManifest));
            Type.GetType(legacyTypeManifest).ShouldBeSame(Type.GetType(newTypeManifest));
        }

        [Fact]
        public void Missing_known_internal_serializer_id_should_append_help_message()
        {
            var serializer = Sys.Serialization;
            serializer.Invoking(s => s.Deserialize(null, 13, typeof(object))).Should()
                .Throw<SerializationException>()
                .Where(ex => ex.Message.Contains(SerializerErrorCode.ErrorCodes[13].ToString()));
        }

        [Fact]
        public void Missing_unknown_internal_serializer_id_should_append_help_message()
        {
            var serializer = Sys.Serialization;
            // no such thing as serializer with id 18
            serializer.Invoking(s => s.Deserialize(null, 18, typeof(object))).Should()
                .Throw<SerializationException>()
                .Where(ex => ex.Message.Contains("Could not find any internal Akka.NET serializer with Id [18]."));
        }

        [Fact]
        public void Missing_serializer_hint_should_only_be_given_for_unregistered_ids()
        {
            Sys.Serialization.GetMissingSerializerHint(1).Should().BeEmpty();
            Sys.Serialization.GetMissingSerializerHint(18).Should().Contain("Could not find any internal Akka.NET serializer with Id [18]");
            // built-in V2 ids have rows too
            SerializerErrorCode.GetErrorForSerializerId(43).Should().Contain("DaemonMsgCreateMessagePackSerializer");
            SerializerErrorCode.GetErrorForSerializerId(45).Should().Contain("ClusterMessagePackSerializer");
            SerializerErrorCode.GetErrorForSerializerId(46).Should().Contain("MessageContainerMessagePackSerializer");
            SerializerErrorCode.GetErrorForSerializerId(55).Should().Contain("ClusterClientMessagePackSerializer");
            SerializerErrorCode.GetErrorForSerializerId(50).Should().Contain("ClusterMetricsMessagePackSerializer");
            SerializerErrorCode.GetErrorForSerializerId(56).Should().Contain("MiscMessageMessagePackSerializer");
            SerializerErrorCode.GetErrorForSerializerId(62).Should().Contain("SystemMessageMessagePackSerializer");
            SerializerErrorCode.GetErrorForSerializerId(23).Should().Contain("ArteryControlMessageSerializer");
        }

        [Fact]
        public void Missing_custom_serializer_id_should_append_help_message()
        {
            var serializer = Sys.Serialization;
            serializer.Invoking(s => s.Deserialize(null, 101, typeof(object))).Should()
                .Throw<SerializationException>()
                .Where(ex => ex.Message.Contains("Serializer Id [101] is not one of the internal Akka.NET serializer."));
        }

        [Fact(DisplayName = "Should be able to serialize object property with JObject value")]
        public void ObjectPropertyJObjectTest()
        {
            var serializer = Sys.Serialization.FindSerializerForType(typeof(object)).Should().BeOfType<NewtonSoftJsonSerializer>().Subject;
            var obj = JObject.FromObject(new
            {
                FormattedMessage = "We are apple 20 points above value 10.01 ms",
                Message = "We are {0} {1} points above value {2} ms",
                Parameters = new List<object> { "apple", 20, 10.01F, 50L, (decimal) 9.9 },
                MessageType = 200
            });
            var instance = new ObjectTestClass { MyObject = obj};

            var serialized = serializer.ToBinary(instance);
            
            // Stack overflowed in the original bug
            var deserialized = serializer.FromBinary<ObjectTestClass>(serialized);
            deserialized.MyObject.Should().BeOfType<JObject>();
            var jObj = (JObject) deserialized.MyObject;
            
            ((JValue)jObj["FormattedMessage"])!.Value.Should().Be("We are apple 20 points above value 10.01 ms");
            ((JValue)jObj["Message"])!.Value.Should().Be("We are {0} {1} points above value {2} ms");
            var arr = ((JArray)jObj["Parameters"]);
            ((JValue)arr![0]).Value.Should().Be("apple");
            ((JValue)arr[1]).Value.Should().BeOfType<int>();
            ((JValue)arr[1]).Value.Should().Be(20);
            ((JValue)arr[2]).Value.Should().BeOfType<float>();
            ((JValue)arr[2]).Value.Should().Be(10.01F);
            ((JValue)arr[3]).Value.Should().BeOfType<long>();
            ((JValue)arr[3]).Value.Should().Be(50L);
            ((JValue)arr[4]).Value.Should().BeOfType<decimal>();
            ((JValue)arr[4]).Value.Should().Be((decimal)9.9);
            ((JValue)jObj["MessageType"])!.Value.Should().Be(200);
        }

        [Fact(DisplayName = "Should be able to serialize object property with anonymous type value")]
        public void ObjectPropertyObjectTest()
        {
            var serializer = Sys.Serialization.FindSerializerForType(typeof(object)).Should().BeOfType<NewtonSoftJsonSerializer>().Subject;
            var obj = new
            {
                FormattedMessage = "We are apple 20 points above value 10.01 ms",
                Message = "We are {0} {1} points above value {2} ms",
                Parameters = new List<object> { "apple", 20, 10.01F, 50L, (decimal) 9.9 },
                MessageType = 200
            };
            var instance = new ObjectTestClass { MyObject = obj};

            var serialized = serializer.ToBinary(instance);
            
            var deserialized = serializer.FromBinary<ObjectTestClass>(serialized);
            deserialized.MyObject.Should().BeEquivalentTo(obj);
        }
        
        public SerializationSpec():base(GetConfig())
        {
        }

        private static string GetConfig() => @"
            akka.actor {
                serializers {
                    dummy = """ + typeof(DummySerializer).AssemblyQualifiedName + @"""
                    dummy2 = """ + typeof(DummyConfigurableSerializer).AssemblyQualifiedName + @"""
                    native-v2 = """ + typeof(NativeV2Serializer).AssemblyQualifiedName + @"""
                    v1-message = """ + typeof(V1MessageSerializer).AssemblyQualifiedName + @"""
                    custom-manifest = """ + typeof(CustomManifestSerializer).AssemblyQualifiedName + @"""
                    null-manifest = """ + typeof(NullManifestSerializer).AssemblyQualifiedName + @"""
                    unbound-v2 = """ + typeof(UnboundV2Serializer).AssemblyQualifiedName + @"""
                    ref-message = """ + typeof(RefMessageSerializer).AssemblyQualifiedName + @"""
                }

                serialization-bindings {
                  ""System.String"" = dummy
                  """ + typeof(NativeV2Message).AssemblyQualifiedName + @""" = native-v2
                  """ + typeof(V1Message).AssemblyQualifiedName + @""" = v1-message
                  """ + typeof(CustomManifestMessage).AssemblyQualifiedName + @""" = custom-manifest
                  """ + typeof(NullManifestMessage).AssemblyQualifiedName + @""" = null-manifest
                  """ + typeof(RefMessage).AssemblyQualifiedName + @""" = ref-message
                }
                serialization-settings {
                    allow-unregistered-types = on
                    dummy2 {
                        test-key = ""test value""
                    }
                }
            }";

        public class DummySerializer : Serializer
        {
            public readonly Config Config;

            public DummySerializer(ExtendedActorSystem system) 
                : base(system)
            {
            }

            public DummySerializer(ExtendedActorSystem system, Config config) 
                : base(system)
            {
                Config = config;
            }

            public override int Identifier => -6;

            public override bool IncludeManifest
            {
                get { throw new NotImplementedException(); }
            }

            public override byte[] ToBinary(object obj)
            {
                throw new NotImplementedException();
            }

            public override object FromBinary(byte[] bytes, Type type)
            {
                throw new NotImplementedException();
            }
        }

        public class DummyConfigurableSerializer : Serializer
        {
            public readonly Config Config;

            public DummyConfigurableSerializer(ExtendedActorSystem system)
                : base(system)
            {
            }

            public DummyConfigurableSerializer(ExtendedActorSystem system, Config config)
                : base(system)
            {
                Config = config;
            }

            public override int Identifier => -7;

            public override bool IncludeManifest
            {
                get { throw new NotImplementedException(); }
            }

            public override byte[] ToBinary(object obj)
            {
                throw new NotImplementedException();
            }

            public override object FromBinary(byte[] bytes, Type type)
            {
                throw new NotImplementedException();
            }
        }

        public sealed class NativeV2Message : IEquatable<NativeV2Message>
        {
            public NativeV2Message(string value)
            {
                Value = value;
            }

            public string Value { get; }

            public bool Equals(NativeV2Message other)
            {
                if (ReferenceEquals(null, other)) return false;
                if (ReferenceEquals(this, other)) return true;
                return Value == other.Value;
            }

            public override bool Equals(object obj)
            {
                if (ReferenceEquals(null, obj)) return false;
                if (ReferenceEquals(this, obj)) return true;
                return obj.GetType() == GetType() && Equals((NativeV2Message)obj);
            }

            public override int GetHashCode()
            {
                return Value.GetHashCode();
            }
        }

        public sealed class NativeV2Serializer : SerializerV2
        {
            public const string NativeManifest = "native-v2";

            public NativeV2Serializer(ExtendedActorSystem system) : base(system)
            {
            }

            public override int Identifier => -106;

            public override string Manifest(object obj) => NativeManifest;

            public override int SizeHint(object obj)
            {
                return Encoding.UTF8.GetByteCount(((NativeV2Message)obj).Value);
            }

            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                var value = ((NativeV2Message)obj).Value;
                var byteCount = Encoding.UTF8.GetByteCount(value);
                var span = writer.GetSpan(byteCount);
                var written = Encoding.UTF8.GetBytes(value, span);
                writer.Advance(written);
                return written;
            }

            public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)
            {
                if (manifest != NativeManifest)
                    throw new SerializationException($"Unknown manifest [{manifest}]");
                return new NativeV2Message(Encoding.UTF8.GetString(bytes.ToArray()));
            }
        }

        public sealed record V1Message(string Value);

        /// <summary>Has no binding: only a default serializer name reaches <see cref="V1MessageSerializer"/>.</summary>
        public sealed record UnboundV1Message(string Value);

        public sealed class V1MessageSerializer : SerializerWithStringManifest
        {
            public const int Id = -108;

            public V1MessageSerializer(ExtendedActorSystem system) : base(system)
            {
            }

            public override int Identifier => Id;

            public override string Manifest(object obj) => "v1";

            public override byte[] ToBinary(object obj) => obj switch
            {
                V1Message m => Encoding.UTF8.GetBytes("b" + m.Value),
                UnboundV1Message m => Encoding.UTF8.GetBytes("u" + m.Value),
                _ => throw new ArgumentException($"Unsupported type {obj.GetType()}")
            };

            public override object FromBinary(byte[] bytes, string manifest)
            {
                var text = Encoding.UTF8.GetString(bytes);
                return text[0] == 'b' ? new V1Message(text.Substring(1)) : new UnboundV1Message(text.Substring(1));
            }
        }

        public sealed record CustomManifestMessage(string Value);

        /// <summary>Overrides <see cref="Serializer.Manifest"/> for one value, without being a <see cref="SerializerWithStringManifest"/>.</summary>
        public sealed class CustomManifestSerializer : Serializer
        {
            public const int Id = -109;

            public CustomManifestSerializer(ExtendedActorSystem system) : base(system)
            {
            }

            public override int Identifier => Id;

            public override bool IncludeManifest => true;

            public override string Manifest(object obj)
                => ((CustomManifestMessage)obj).Value == "custom" ? "custom" : base.Manifest(obj);

            public override byte[] ToBinary(object obj) => Encoding.UTF8.GetBytes(((CustomManifestMessage)obj).Value);

            public override object FromBinary(byte[] bytes, string manifest)
                => manifest == "custom" ? FromBinary(bytes, typeof(CustomManifestMessage)) : base.FromBinary(bytes, manifest);

            public override object FromBinary(byte[] bytes, Type type) => new CustomManifestMessage(Encoding.UTF8.GetString(bytes));
        }

        public sealed record NullManifestMessage;

        /// <summary>Returns a null manifest and an empty payload.</summary>
        public sealed class NullManifestSerializer : SerializerWithStringManifest
        {
            public const int Id = -110;

            public NullManifestSerializer(ExtendedActorSystem system) : base(system)
            {
            }

            public override int Identifier => Id;

            public override string Manifest(object obj) => null;

            public override byte[] ToBinary(object obj) => Array.Empty<byte>();

            public override object FromBinary(byte[] bytes, string manifest) => new NullManifestMessage();
        }

        public sealed record UnboundV2Message;

        public sealed class UnboundV2Serializer : SerializerV2
        {
            public const int Id = -111;

            public UnboundV2Serializer(ExtendedActorSystem system) : base(system)
            {
            }

            public override int Identifier => Id;

            public override string Manifest(object obj) => "unbound";

            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                writer.Write(new byte[] { 7 });
                return 1;
            }

            public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest) => new UnboundV2Message();
        }

        public sealed record RefMessage(IActorRef Ref);

        /// <summary>Needs transport information, and fails after its first byte when the ref is null.</summary>
        public sealed class RefMessageSerializer : SerializerV2
        {
            public RefMessageSerializer(ExtendedActorSystem system) : base(system)
            {
            }

            public override int Identifier => -112;

            public override string Manifest(object obj) => "ref";

            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                Akka.Serialization.Serialization.GetCurrentTransportInformation().System.Should().BeSameAs(system);
                writer.Write(new byte[] { 1 });
                if (((RefMessage)obj).Ref is not { } actorRef)
                    throw new InvalidOperationException("no ref");

                var path = Encoding.UTF8.GetBytes(Akka.Serialization.Serialization.SerializedActorPath(actorRef));
                writer.Write(path);
                return path.Length + 1;
            }

            public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)
                => new RefMessage(system.Serialization.DeserializeActorRef(Encoding.UTF8.GetString(bytes.Slice(1).ToArray())));
        }

        public sealed class EmptyManifestV2Serializer : SerializerV2
        {
            public EmptyManifestV2Serializer(ExtendedActorSystem system) : base(system)
            {
            }

            public override int Identifier => -107;

            public override string Manifest(object obj) => string.Empty;

            public override int Serialize(object obj, IBufferWriter<byte> writer)
            {
                return 0;
            }

            public override object Deserialize(ReadOnlySequence<byte> bytes, string manifest)
            {
                return new object();
            }
        }

        public sealed class OtherClassA { }

        public sealed class OtherClassB { }

        public sealed class OtherClassC { }

        public sealed class ParentClass<T1, T2, T3>
        {
            public sealed class ChildClass
            {
                public string Value { get; set; }
            }
        }
        
        public sealed class ObjectTestClass
        {
            public object MyObject { get; set; }
        }
    }

    public class DisallowUnregisteredTypesSpec : AkkaSpec
    {
        [Fact(DisplayName = "Should throw for unregistered type by default")]
        public void Should_throw_for_unregistered_type_by_default()
        {
            var serialization = Sys.Serialization;
            var unregisteredType = new UnregisteredMessage("test");

            var ex = Assert.Throws<SerializationException>(() =>
                serialization.FindSerializerFor(unregisteredType));

            ex.Message.Should().Contain("No serializer binding found");
            ex.Message.Should().Contain("allow-unregistered-types");
        }

        public static readonly TheoryData<object> SimpleValues = new()
        {
            "text", true, 'c', 1, 2L, 3.5d, 4.5m, Guid.Empty, DateTime.UnixEpoch, DateTimeOffset.UnixEpoch, TimeSpan.FromSeconds(1)
        };

        [Theory(DisplayName = "Should find a serializer for simple values without a binding")]
        [MemberData(nameof(SimpleValues))]
        public void Should_find_a_serializer_for_simple_values_without_a_binding(object value)
        {
            Sys.Serialization.FindSerializerFor(value).Should().BeOfType<NewtonSoftJsonSerializer>();
        }

        [Fact(DisplayName = "Should still work for explicitly bound types by default")]
        public void Should_still_work_for_explicitly_bound_types_by_default()
        {
            var serialization = Sys.Serialization;
            // byte[] is explicitly bound in default config
            var serializer = serialization.FindSerializerFor(new byte[] { 1, 2, 3 });
            serializer.Should().BeOfType<ByteArraySerializer>();
        }

        private sealed class UnregisteredMessage
        {
            public string Value { get; }
            public UnregisteredMessage(string value) => Value = value;
        }
    }

    public class AllowUnregisteredTypesSpec : AkkaSpec
    {
        public AllowUnregisteredTypesSpec() : base("akka.actor.serialization-settings.allow-unregistered-types = true") { }

        [Fact(DisplayName = "Should use object fallback when unregistered types are allowed")]
        public void Should_use_object_fallback_when_unregistered_types_are_allowed()
        {
            var serialization = Sys.Serialization;
            var unregisteredType = new SomeRandomType();

            // Should not throw, should return json serializer
            var serializer = serialization.FindSerializerFor(unregisteredType);
            serializer.Should().BeOfType<NewtonSoftJsonSerializer>();
        }

        private sealed class SomeRandomType { }
    }

    /// <summary>
    /// Regression coverage for #8354, the mirror image of #6502/#6503: instead of a member
    /// statically typed as <c>object</c>, the member here is statically typed as a concrete
    /// <see cref="ISurrogated"/> type (<see cref="Address"/>). When the JSON for that member
    /// carries no `$type` metadata (`encode-type-names = false`, or an external producer),
    /// <see cref="NewtonSoftJsonSerializer.SurrogateConverter"/> used to hand the resulting
    /// <see cref="JObject"/> straight back to itself for the same type, recursing forever and
    /// crashing the process with a native, uncatchable <see cref="StackOverflowException"/>.
    /// </summary>
    public class SurrogatedMemberWithoutTypeNamesSpec : AkkaSpec
    {
        private static readonly Config Conf = ConfigurationFactory.ParseString(@"
            akka.actor {
                serialization-settings.json {
                    encode-type-names = false
                }
            }
        ");

        public SurrogatedMemberWithoutTypeNamesSpec() : base(Conf)
        {
        }

        [Fact(DisplayName = "Should deserialize a member statically typed as a concrete ISurrogated type when the JSON carries no $type metadata (#8354)")]
        public void Should_deserialize_ISurrogated_typed_member_without_type_metadata()
        {
            var serializer = Sys.Serialization.FindSerializerForType(typeof(object))
                .Should().BeOfType<NewtonSoftJsonSerializer>().Subject;

            var message = new MessageWithAddress
            {
                TargetAddress = new Address("akka.tcp", "sys", "localhost", 8081)
            };

            var serialized = serializer.ToBinary(message);

            // Used to trigger unbounded recursion between SurrogateConverter and
            // TranslateSurrogate, crashing the process with a native, uncatchable
            // StackOverflowException before the #8354 fix.
            var deserialized = serializer.FromBinary<MessageWithAddress>(serialized);

            deserialized.Should().NotBeNull();
            deserialized.TargetAddress.Should().Be(message.TargetAddress);
        }

        public sealed class MessageWithAddress
        {
            public Address TargetAddress { get; set; }
        }
    }
}

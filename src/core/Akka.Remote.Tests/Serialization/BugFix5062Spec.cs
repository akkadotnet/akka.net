//-----------------------------------------------------------------------
// <copyright file="BugFix5062Spec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Remote.Configuration;
using Akka.Serialization;
using Akka.TestKit;
using FluentAssertions;
using Google.Protobuf;
using Xunit;

namespace Akka.Remote.Tests.Serialization
{
    public class BugFix5062Spec: AkkaSpec
    {
        private static Config DDataConfig => ConfigurationFactory.ParseString($@"
            akka.actor {{
                serializers {{
                    dummyWithManifest = ""{typeof(DummySerializerWithStringManifest).AssemblyQualifiedName}""
                    null-returning = ""{typeof(NullReturningSerializer).AssemblyQualifiedName}""
                }}
                serialization-bindings {{
                    ""{typeof(SomeMessage).AssemblyQualifiedName}"" = dummyWithManifest
                    ""{typeof(NullMessage).AssemblyQualifiedName}"" = null-returning
                }}
                serialization-identifiers {{
	                ""{typeof(DummySerializerWithStringManifest).AssemblyQualifiedName}"" = 13
                }}
            }}")
            .WithFallback(RemoteConfigFactory.Default());

        public BugFix5062Spec(ITestOutputHelper output) : base(output, DDataConfig)
        { }

        [Fact]
        public void Failed_serialization_should_give_proper_exception_message()
        {
            var childName = "dummy";
            var message = new ActorSelectionMessage(
                new SomeMessage(), 
                new SelectionPathElement[] { new SelectChildName(childName) }, 
                true);

            var node1 = new Address("akka.tcp", "Sys", "localhost", 2551);
            var info = new Information(node1, Sys);
            var serialized = MessageSerializer.Serialize((ExtendedActorSystem)Sys, info, message);

            var o = new object();
            o.Invoking(_ => MessageSerializer.Deserialize((ExtendedActorSystem)Sys, serialized)).Should()
                .Throw<SerializationException>()
                .WithMessage($"Failed to deserialize payload object when deserializing {nameof(ActorSelectionMessage)} with payload [SerializerId=13, Manifest=SM] addressed to [{childName}].")
                .WithInnerExceptionExactly<NotImplementedException>();

            // serializer 13 is registered here and threw, so the message must not claim it is missing
            Record.Exception(() => MessageSerializer.Deserialize((ExtendedActorSystem)Sys, serialized))
                .Message.Should().NotContain("Could not find any internal Akka.NET serializer")
                .And.NotContain(SerializerErrorCode.ErrorCodes[13].ToString());

            // a system with no serializer registered for id 13 still gets the hint
            var other = ActorSystem.Create("NoSerializer13", RemoteConfigFactory.Default());
            try
            {
                o.Invoking(_ => MessageSerializer.Deserialize((ExtendedActorSystem)other, serialized)).Should()
                    .Throw<SerializationException>()
                    .WithMessage($"Failed to deserialize payload object when deserializing {nameof(ActorSelectionMessage)} with payload [SerializerId=13, Manifest=SM] addressed to [{childName}]. {Serializer.GetErrorForSerializerId(13)}");
            }
            finally
            {
                Shutdown(other);
            }
        }

        [Fact(DisplayName = "MessageSerializer should throw SerializationException When a serializer returns null")]
        public void Should_ThrowSerializationException_When_SerializerReturnsNull()
        {
            var info = new Information(new Address("akka.tcp", "Sys", "localhost", 2551), Sys);
            var support = new Akka.Remote.Serialization.WrappedPayloadSupport((ExtendedActorSystem)Sys);

            Action classic = () => MessageSerializer.Serialize((ExtendedActorSystem)Sys, info, new NullMessage());
            Action wrapped = () => support.PayloadToProto(new NullMessage());

            classic.Should().Throw<SerializationException>();
            wrapped.Should().Throw<SerializationException>();
        }

        public sealed class NullMessage
        {
        }

        public sealed class NullReturningSerializer : Serializer
        {
            public NullReturningSerializer(ExtendedActorSystem system) : base(system)
            {
            }

            public override int Identifier => 9231;

            public override bool IncludeManifest => false;

            public override byte[] ToBinary(object obj) => null;

            public override object FromBinary(byte[] bytes, Type type) => throw new NotSupportedException();
        }

        public class SomeMessage
        {
        }

        public class DummySerializerWithStringManifest : SerializerWithStringManifest
        {
            public DummySerializerWithStringManifest(ExtendedActorSystem system) : base(system)
            {
            }

            public override byte[] ToBinary(object obj)
            {
                return Array.Empty<byte>();
            }

            public override object FromBinary(byte[] bytes, string manifest)
            {
                throw new NotImplementedException();
            }

            public override string Manifest(object o)
            {
                if (o is SomeMessage)
                    return "SM";
                throw new Exception("Unknown object type");
            }
        }


    }
}

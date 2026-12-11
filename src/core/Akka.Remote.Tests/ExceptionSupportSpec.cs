//-----------------------------------------------------------------------
// <copyright file="ExceptionSupportSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.Serialization;
using System.Text;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Dispatch;
using Akka.IO.Buffers;
using Akka.Pattern;
using Akka.Remote.Serialization;
using Akka.Remote.Transport;
using Akka.Serialization;
using Akka.TestKit;
using Google.Protobuf;
using Xunit;
using FluentAssertions;
using ExceptionData = Akka.Remote.Serialization.Proto.Msg.ExceptionData;
using Payload = Akka.Remote.Serialization.Proto.Msg.Payload;

namespace Akka.Remote.Tests
{
    public class ExceptionSupportSpec : AkkaSpec
    {
        private readonly ExceptionSupport _serializer;
        private readonly Exception _innerException = new("inner message");
        private readonly Exception _innerException2 = new("inner message 2");

        private static readonly Config CountingSerializerConfig = ConfigurationFactory.ParseString($@"
            akka.actor.serializers.counting = ""{typeof(CountingSerializer).FullName}, Akka.Remote.Tests""
            akka.actor.serialization-identifiers {{ ""{typeof(CountingSerializer).FullName}, Akka.Remote.Tests"" = 48151 }}");

        public ExceptionSupportSpec(ITestOutputHelper output) : base(CountingSerializerConfig, output)
        {
            _serializer = new ExceptionSupport((ExtendedActorSystem)Sys);
            CountingSerializer.Reads = 0;
            NotAnException.Constructed = 0;
        }

        private static ExceptionData Data(Type type, bool forwarded)
        {
            // a forwarded name is resolved only by the retry against the assembly the type was forwarded from
            var data = new ExceptionData
            {
                TypeName = $"{type.FullName}, {(forwarded ? "No.Such.Assembly" : type.Assembly.GetName().Name)}",
                TypeForwardedFrom = forwarded ? type.Assembly.GetName().Name : "",
                Message = "message",
                InnerException = new ExceptionData()
            };
            data.CustomFields.Add("State", new Payload { SerializerId = 48151, Message = ByteString.CopyFromUtf8("state") });
            return data;
        }

        [Theory(DisplayName = "Should_RefuseTheRecordBeforeReadingFieldsOrConstructing_When_TheTypeIsNotAnException")]
        [InlineData(false)]
        [InlineData(true)]
        public void Should_RefuseTheRecordBeforeReadingFieldsOrConstructing_When_TheTypeIsNotAnException(bool forwarded)
        {
            // the same record naming an exception type resolves and reads, field included
            _serializer.ExceptionFromProto(Data(typeof(WithState), forwarded)).Should().BeOfType<WithState>().Which.State.Should().Be("read");
            CountingSerializer.Reads = 0;

            Assert.Throws<SerializationException>(() => _serializer.ExceptionFromProto(Data(typeof(NotAnException), forwarded)));
            NotAnException.Constructed.Should().Be(0);
            CountingSerializer.Reads.Should().Be(0);
        }

        public sealed class NotAnException : ISerializable
        {
            public static int Constructed;

            private NotAnException(SerializationInfo info, StreamingContext context) => Constructed++;

            public void GetObjectData(SerializationInfo info, StreamingContext context)
            {
            }
        }

        public sealed class WithState : AkkaException
        {
            private WithState(SerializationInfo info, StreamingContext context) : base(info, context) => State = info.GetString("State");

            public string State { get; }
        }

        public sealed class CountingSerializer : Serializer
        {
            public static int Reads;

            public CountingSerializer(ExtendedActorSystem system) : base(system)
            {
            }

            public override bool IncludeManifest => false;

            public override byte[] ToBinary(object obj) => throw new NotSupportedException();

            public override object FromBinary(byte[] bytes, Type type)
            {
                Reads++;
                return "read";
            }
        }

        [Theory]
        [InlineData(new object[]{typeof(ActorInterruptedException)})]
        [InlineData(new object[]{typeof(ActorNotFoundException)})]
        [InlineData(new object[]{typeof(InvalidActorNameException)})]
        [InlineData(new object[]{typeof(LoggerInitializationException)})]
        [InlineData(new object[]{typeof(StashOverflowException)})]
        [InlineData(new object[]{typeof(ConfigurationException)})]
        [InlineData(new object[]{typeof(RejectedExecutionException)})]
        [InlineData(new object[]{typeof(IllegalStateException)})]
        [InlineData(new object[]{typeof(RemoteTransportException)})]
        [InlineData(new object[]{typeof(AkkaProtocolException)})]
        [InlineData(new object[]{typeof(InvalidAssociationException)})]
        public void ExceptionSupport_should_serialize_exceptions_with_inner_exception(Type type)
        {
            var instance = (Exception) Activator.CreateInstance(type, "TestMessage", _innerException);
            AssertDefaultsEquals(instance);
        }

        [Theory]
        [InlineData(new object[]{typeof(ActorKilledException)})]
        [InlineData(new object[]{typeof(AskTimeoutException)})]
        [InlineData(new object[]{typeof(IllegalActorNameException)})]
        [InlineData(new object[]{typeof(IllegalActorStateException)})]
        [InlineData(new object[]{typeof(InvalidMessageException)})]
        [InlineData(new object[]{typeof(SchedulerException)})]
        [InlineData(new object[]{typeof(BufferPoolAllocationException)})]
        public void ExceptionSupport_should_serialize_exceptions_with_message(Type type)
        {
            var instance = (Exception) Activator.CreateInstance(type, "TestMessage");
            AssertDefaultsEquals(instance);
        }

        [Theory]
        [InlineData(new object[]{typeof(UserCalledFailException)})]
        public void ExceptionSupport_should_serialize_exceptions(Type type)
        {
            var instance = (Exception) Activator.CreateInstance(type, new object[]{});
            AssertDefaultsEquals(instance);
        }

        [Fact]
        public void ExceptionSupport_should_serialize_ActorInitializationException()
        {
            var probe = CreateTestProbe();
            var exception = AssertDefaultsEquals(new ActorInitializationException(probe.Ref, "TestMessage", _innerException));

            exception.Actor.Should().NotBeNull();
            exception.Actor.Equals(probe).Should().BeTrue();
        }

        [Fact]
        public void ExceptionSupport_should_serialize_DeathPactException()
        {
            var probe = CreateTestProbe();
            var exception = AssertDefaultsEquals(new DeathPactException(probe.Ref));

            exception.DeadActor.Should().NotBeNull();
            exception.DeadActor.Equals(probe).Should().BeTrue();
        }

        [Fact]
        public void ExceptionSupport_should_serialize_PostRestartException()
        {
            var probe = CreateTestProbe();
            var exception = AssertDefaultsEquals(new PostRestartException(probe.Ref, _innerException, _innerException2));

            exception.Actor.Should().NotBeNull();
            exception.Actor.Equals(probe).Should().BeTrue();
            AssertExceptionEquals(_innerException2, exception.OriginalCause);
        }

        [Fact]
        public void ExceptionSupport_should_serialize_PreRestartException()
        {
            var probe = CreateTestProbe();
            var testMessage = new
            {
                value = 1
            };
            var exception = AssertDefaultsEquals(new PreRestartException(probe.Ref, _innerException2, _innerException, testMessage));

            exception.Actor.Should().NotBeNull();
            exception.Actor.Equals(probe).Should().BeTrue();
            AssertExceptionEquals(_innerException2, exception.RestartException);
            exception.OptionalMessage.Should().BeEquivalentTo(testMessage);
        }

        [Fact]
        public void ExceptionSupport_should_serialize_OpenCircuitException()
        {
            var remaining = new TimeSpan(1234567);
            var exception = AssertDefaultsEquals(new OpenCircuitException("TestMessage", _innerException, remaining));

            exception.RemainingDuration.Should().Be(remaining);
        }

        private T AssertDefaultsEquals<T>(T expected) where T: Exception
        {
            var serialized = _serializer.ExceptionToProto(expected);
            var deserialized = (T)_serializer.ExceptionFromProto(serialized);

            AssertExceptionEquals(expected, deserialized);

            return deserialized;
        }

        private void AssertExceptionEquals(Exception expected, Exception actual)
        {
            actual.Message.Should().Be(expected.Message);
            // HResult is not serialized
            // actual.HResult.Should().Be(expected.HResult);
            actual.Source.Should().Be(expected.Source);
            actual.StackTrace.Should().Be(expected.StackTrace);
            actual.TargetSite.Should().BeEquivalentTo(expected.TargetSite);
            if (actual.InnerException != null)
            {
                AssertExceptionEquals(actual.InnerException, expected.InnerException);
            }
        }
    }
}

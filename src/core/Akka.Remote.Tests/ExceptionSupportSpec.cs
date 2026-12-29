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
using Akka.Routing;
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

        public ExceptionSupportSpec(ITestOutputHelper output) : base(output)
        {
            _serializer = new ExceptionSupport((ExtendedActorSystem)Sys);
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
            AssertDefaultsEquals(new ActorInitializationException(CreateTestProbe().Ref, "TestMessage", _innerException));
        }

        [Fact]
        public void ExceptionSupport_should_serialize_PostRestartException()
        {
            AssertDefaultsEquals(new PostRestartException(CreateTestProbe().Ref, _innerException, _innerException2), typeof(ActorInitializationException));
        }

        [Fact]
        public void ExceptionSupport_should_serialize_PreRestartException()
        {
            AssertDefaultsEquals(new PreRestartException(CreateTestProbe().Ref, _innerException2, _innerException, new { value = 1 }), typeof(ActorInitializationException));
        }

        [Fact]
        public void ExceptionSupport_should_serialize_OpenCircuitException()
        {
            AssertDefaultsEquals(new OpenCircuitException("TestMessage", _innerException, new TimeSpan(1234567)));
        }

        [Fact]
        public void ExceptionSupport_should_serialize_exceptions_with_a_field_that_has_no_binding()
        {
            // InnerExceptions is an Exception[]
            var exception = new AggregateException("TestMessage", _innerException, _innerException2);
            AssertDefaultsEquals(exception);
            _serializer.ExceptionToProto(exception).CustomFields.Should().ContainKey("InnerExceptions");
        }

        [Fact(DisplayName = "Should_ArriveAsRemoteExceptionWithoutReadingCustomFields_When_TheTypeIsUnknown")]
        public void Should_ArriveAsRemoteExceptionWithoutReadingCustomFields_When_TheTypeIsUnknown()
        {
            var proto = new ExceptionData
            {
                TypeName = "Does.Not.Exist, Nowhere", Message = "outer", Source = "source", StackTrace = "   at Remote.Frame()",
                InnerException = new ExceptionData { TypeName = "Also.Missing, Nowhere", Message = "inner" }
            };
            // no serializer has this id, so reading the field would throw
            proto.CustomFields.Add("State", new Payload { SerializerId = 987654321, Message = ByteString.CopyFromUtf8("x") });

            var actual = _serializer.ExceptionFromProto(proto).Should().BeOfType<RemoteException>().Subject;
            (actual.OriginalTypeName, actual.Message, actual.Source).Should().Be(("Does.Not.Exist, Nowhere", "outer", "source"));
            actual.StackTrace.Should().Contain("Remote.Frame()");
            actual.InnerException.Should().BeOfType<RemoteException>().Which.OriginalTypeName.Should().Be("Also.Missing, Nowhere");

            // sending it on keeps the original type name, message and inner chain
            var forwarded = _serializer.ExceptionToProto(actual);
            forwarded.TypeName.Should().Be("Does.Not.Exist, Nowhere");
            var again = _serializer.ExceptionFromProto(forwarded).Should().BeOfType<RemoteException>().Subject;
            (again.OriginalTypeName, again.Message).Should().Be(("Does.Not.Exist, Nowhere", "outer"));
            again.InnerException.Should().BeOfType<RemoteException>().Which.OriginalTypeName.Should().Be("Also.Missing, Nowhere");
            actual.ToString().Should().Contain("Does.Not.Exist, Nowhere");

            // a name that resolves to a real type is never loaded or constructed
            var canary = _serializer.ExceptionFromProto(new ExceptionData { TypeName = typeof(CanaryException).AssemblyQualifiedName, Message = "m" });
            canary.Should().BeOfType<RemoteException>();
            (_canaryTypeInitialized, _canaryConstructed).Should().Be((false, false));
        }

        private static bool _canaryTypeInitialized;
        private static bool _canaryConstructed;

        private sealed class CanaryException : Exception
        {
            // the flags live on the spec, as touching a static of this class would itself run its static constructor
            static CanaryException() => _canaryTypeInitialized = true;

            public CanaryException(SerializationInfo info, StreamingContext context) : base(info, context) => _canaryConstructed = true;
        }

        [Fact(DisplayName = "Should_StopTheChild_When_TheDefaultDeciderGetsARemoteFailureItMatches")]
        public void Should_StopTheChild_When_TheDefaultDeciderGetsARemoteFailureItMatches()
        {
            Exception[] stops = [new ActorInitializationException("x"), new ActorKilledException("x"), new DeathPactException(TestActor),
                new PreRestartException(TestActor, new Exception("r"), new Exception("c"), null), new PostRestartException(TestActor, new Exception("c"), new Exception("o"))];
            foreach (var cause in stops)
                SupervisorStrategy.DefaultDecider.Decide(_serializer.ExceptionFromProto(_serializer.ExceptionToProto(cause))).Should().Be(Directive.Stop, cause.GetType().Name);

            SupervisorStrategy.DefaultDecider.Decide(_serializer.ExceptionFromProto(_serializer.ExceptionToProto(new ArithmeticException()))).Should().Be(Directive.Restart);
        }

        private sealed class ReplyActor : ReceiveActor
        {
            public ReplyActor(object reply) => ReceiveAny(_ => Sender.Tell(reply));
        }

        [Fact(DisplayName = "Should_ReplyWithAskTimeout_When_TailChoppingRouteeFailsWithATypeItCatches")]
        public async Task Should_ReplyWithAskTimeout_When_TailChoppingRouteeFailsWithATypeItCatches()
        {
            foreach (var cause in new Exception[] { new AskTimeoutException("routee"), new TaskCanceledException("routee") })
            {
                var received = new Status.Failure(_serializer.ExceptionFromProto(_serializer.ExceptionToProto(cause)));
                var routee = Sys.ActorOf(Props.Create(() => new ReplyActor(received)));
                Sys.ActorOf(Props.Empty.WithRouter(new TailChoppingGroup([routee.Path.ToStringWithoutAddress()], TimeSpan.FromSeconds(30), TimeSpan.FromSeconds(30))))
                    .Tell("go", TestActor);

                // TailChopping turns only the types it catches into its own AskTimeoutException
                var reply = await ExpectMsgAsync<Status.Failure>(TimeSpan.FromSeconds(10));
                reply.Cause.Should().BeOfType<AskTimeoutException>().And.NotBeSameAs(received.Cause);
            }
        }

        // the types that keep their own type; everything else arrives as RemoteException
        private static readonly Type[] KeptTypes =
            [typeof(ActorInitializationException), typeof(ActorKilledException), typeof(DeathPactException), typeof(AskTimeoutException), typeof(TaskCanceledException)];

        private void AssertDefaultsEquals(Exception expected, Type arrivesAs = null)
        {
            arrivesAs ??= KeptTypes.Contains(expected.GetType()) ? expected.GetType() : typeof(RemoteException);
            var deserialized = _serializer.ExceptionFromProto(_serializer.ExceptionToProto(expected));

            deserialized.Should().BeOfType(arrivesAs);
            if (deserialized is RemoteException remote)
                remote.OriginalTypeName.Should().StartWith(expected.GetType().FullName + ",");
            AssertExceptionEquals(expected, deserialized);
        }

        private void AssertExceptionEquals(Exception expected, Exception actual)
        {
            actual.Message.Should().Be(expected.Message);
            // HResult is not serialized
            // actual.HResult.Should().Be(expected.HResult);
            actual.Source.Should().Be(expected.Source);
            if (expected.StackTrace is null)
                actual.StackTrace.Should().BeNull();
            else
                actual.StackTrace.Should().StartWith(expected.StackTrace);
            actual.TargetSite.Should().BeEquivalentTo(expected.TargetSite);
            if (actual.InnerException != null)
            {
                AssertExceptionEquals(actual.InnerException, expected.InnerException);
            }
        }
    }
}

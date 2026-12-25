//-----------------------------------------------------------------------
// <copyright file="DaemonMsgCreateSerializerSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Linq;
using System.Linq.Expressions;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Google.Protobuf;
using Akka.Remote.Serialization;
using Akka.Routing;
using Akka.TestKit;
using Xunit;

namespace Akka.Remote.Tests.Serialization
{
    // the dynamic type loading switch is process-wide
    [Collection(DynamicTypeLoadingCollection.Name)]
    public class DaemonMsgCreateSerializerSpec : AkkaSpec
    {
        class MyActor : UntypedActor
        {
            protected override void OnReceive(object message)
            {
                
            }
        }

        private readonly Akka.Serialization.Serialization _ser;
        private readonly IActorRef _supervisor;

        public DaemonMsgCreateSerializerSpec()
            : base(@"
            akka.actor.provider = remote
            akka.remote.dot-netty.tcp {
                hostname = 127.0.0.1
                port = 0
            }        
        ")
        {
            _ser = Sys.Serialization;
            _supervisor = Sys.ActorOf(Props.Create<MyActor>(), "supervisor");
        }

        [Fact]
        public void Serialization_must_resolve_DaemonMsgCreateSerializer()
        {
            _ser.FindSerializerForType(typeof(DaemonMsgCreate)).GetType().ShouldBe(typeof(DaemonMsgCreateSerializer));
        }

        [Fact(DisplayName = "Should_RejectAndLogError_When_ReceivingDaemonMsgCreateWithDynamicTypeLoadingOff")]
        public async Task Should_RejectAndLogError_When_ReceivingDaemonMsgCreateWithDynamicTypeLoadingOff()
        {
            var serializer = new DaemonMsgCreateSerializer((ExtendedActorSystem)Sys);
            var proto = Akka.Remote.Serialization.Proto.Msg.DaemonMsgCreateData.Parser.ParseFrom(
                serializer.ToBinary(new DaemonMsgCreate(Props.Create<MyActor>(), new Deploy(), "foo", _supervisor)));
            // a type name that cannot resolve: the guard must run before anything is resolved
            proto.Props.Clazz = "No.Such.Actor, No.Such.Assembly";
            var bytes = proto.ToByteArray();

            const string switchName = "Akka.DynamicTypeLoading";
            var hadSwitch = AppContext.TryGetSwitch(switchName, out var previous);
            AppContext.SetSwitch(switchName, false);
            try
            {
                await EventFilter.Error().ExpectOneAsync(() =>
                {
                    Assert.Throws<SerializationException>(() => serializer.FromBinary(bytes, typeof(DaemonMsgCreate)));
                    return Task.CompletedTask;
                });
            }
            finally
            {
                AppContext.SetSwitch(switchName, !hadSwitch || previous);
            }
        }

        [Fact]
        public void Serialization_must_serialize_and_deserialize_DaemonMsgCreate_with_FromClassCreator()
        {
            VerifySerialization(new DaemonMsgCreate(Props.Create<MyActor>(), new Deploy(), "foo", _supervisor));
        }

        [Fact]
        public void Serialization_must_serialize_and_deserialize_DaemonMsgCreate_with_function_creator()
        {
            VerifySerialization(new DaemonMsgCreate(Props.Create(() => new MyActor()), new Deploy(), "foo", _supervisor));
        }

        public static readonly TheoryData<RouterConfig> Routers = new()
        {
            new RoundRobinPool(5, null, new OneForOneStrategy(3, TimeSpan.FromSeconds(10), Decider.From(Directive.Escalate)), null),
            new SmallestMailboxPool(5),
            new RoundRobinGroup("/user/a", "/user/b")
        };

        [Theory]
        [MemberData(nameof(Routers))]
        public void Serialization_must_serialize_and_deserialize_DaemonMsgCreate_with_Deploy_and_RouterConfig(RouterConfig router)
        {
            var deploy1 = new Deploy("path1",
                ConfigurationFactory.ParseString("a=1"),
                router,
                new RemoteScope(new Address("akka", "Test", "host1", 1921)),
                "mydispatcher").WithStashCapacity(10);
            var deploy2 = new Deploy("path2",
                ConfigurationFactory.ParseString("a=2"),
                FromConfig.Instance,
                new RemoteScope(new Address("akka", "Test", "host2", 1922)),
                Deploy.NoDispatcherGiven);
            VerifySerialization(new DaemonMsgCreate(Props.Create<MyActor>().WithDispatcher("my-disp").WithDeploy(deploy1), deploy2, "foo", _supervisor));
        }

        #region Helper methods

        private void VerifySerialization(DaemonMsgCreate msg)
        {
            var daemonMsgSerializer = _ser.FindSerializerFor(msg);
            var binary = daemonMsgSerializer.ToBinary(msg);
            var actual = (DaemonMsgCreate) _ser.Deserialize(binary, daemonMsgSerializer.Identifier, typeof (DaemonMsgCreate));
            
            AssertDaemonMsgCreate(msg, actual);
        }

        private void AssertDaemonMsgCreate(DaemonMsgCreate expected, DaemonMsgCreate actual)
        {
            Assert.Equal(expected.Props.GetType(), actual.Props.GetType());
            Assert.Equal(expected.Props.Arguments.Length, actual.Props.Arguments.Length);
// ReSharper disable once ReturnValueOfPureMethodIsNotUsed
            actual.Props.Arguments.Zip(expected.Props.Arguments, (g, e) =>
            {
                if (e is Expression)
                {
                }
                else
                {
                    Assert.Equal(g, e);
                }
                return g;
            });
            Assert.Equal(expected.Props.Deploy,actual.Props.Deploy);
            Assert.Equal(expected.Deploy, actual.Deploy);
            Assert.Equal(expected.Path, actual.Path);
            Assert.Equal(expected.Supervisor, actual.Supervisor);
        }

        #endregion
    }
}


//-----------------------------------------------------------------------
// <copyright file="RemoteDeploymentDynamicTypeLoadingSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2026 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable
using System;
using System.Runtime.Serialization;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Remote.Serialization;
using Akka.Remote.Tests.Serialization;
using Akka.TestKit;
using Xunit;

namespace Akka.Remote.Tests
{
    /// <summary>
    /// Remote deployment needs the receiving node to resolve the actor type by name, so it is rejected on both
    /// sides while <c>Akka.DynamicTypeLoading</c> is off. The switch is process-wide, hence the collection.
    /// </summary>
    [Collection(DynamicTypeLoadingCollection.Name)]
    public sealed class RemoteDeploymentDynamicTypeLoadingSpec : AkkaSpec
    {
        private const string SwitchName = "Akka.DynamicTypeLoading";

        private static readonly Config RemoteProvider = ConfigurationFactory.ParseString(@"
            akka.actor.provider = remote
            akka.remote.dot-netty.tcp { hostname = 127.0.0.1, port = 0 }");

        public RemoteDeploymentDynamicTypeLoadingSpec(ITestOutputHelper output) : base(RemoteProvider, output)
        {
        }

        private sealed class EchoActor : ReceiveActor
        {
            public EchoActor()
            {
                ReceiveAny(msg => Sender.Tell(msg));
            }
        }

        private static Address UnreachableAddress => new("akka.tcp", "other", "127.0.0.1", 0);

        private Props RemoteProps => Props.Create(() => new EchoActor())
            .WithDeploy(new Deploy(new RemoteScope(UnreachableAddress)));

        private DaemonMsgCreateSerializer NewSerializer() => new((ExtendedActorSystem)Sys);

        private DaemonMsgCreate NewMessage() =>
            new(Props.Create<EchoActor>(), Deploy.None, "akka.tcp://sys@127.0.0.1:1/remote/user/echo", (IInternalActorRef)TestActor);

        private static void WithSwitch(bool value, Action action)
        {
            var hadSwitch = AppContext.TryGetSwitch(SwitchName, out var previous);
            AppContext.SetSwitch(SwitchName, value);
            try
            {
                action();
            }
            finally
            {
                AppContext.SetSwitch(SwitchName, !hadSwitch || previous);
            }
        }

        [Fact(DisplayName = "Should_ThrowConfigurationException_When_RemoteDeployingWithDynamicTypeLoadingOff")]
        public void Should_ThrowConfigurationException_When_RemoteDeployingWithDynamicTypeLoadingOff()
        {
            WithSwitch(false, () => Assert.Throws<ConfigurationException>(() => Sys.ActorOf(RemoteProps, "remote-off")));
        }

        [Fact(DisplayName = "Should_RejectAndLogError_When_ReceivingDaemonMsgCreateWithDynamicTypeLoadingOff")]
        public async Task Should_RejectAndLogError_When_ReceivingDaemonMsgCreateWithDynamicTypeLoadingOff()
        {
            var serializer = NewSerializer();
            var bytes = serializer.ToBinary(NewMessage());

            var hadSwitch = AppContext.TryGetSwitch(SwitchName, out var previous);
            AppContext.SetSwitch(SwitchName, false);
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
                AppContext.SetSwitch(SwitchName, !hadSwitch || previous);
            }
        }

        [Fact(DisplayName = "Should_DeployAndRoundTripDaemonMsgCreate_When_DynamicTypeLoadingIsOn")]
        public void Should_DeployAndRoundTripDaemonMsgCreate_When_DynamicTypeLoadingIsOn()
        {
            WithSwitch(true, () =>
            {
                var serializer = NewSerializer();
                var roundTripped = Assert.IsType<DaemonMsgCreate>(serializer.FromBinary(serializer.ToBinary(NewMessage()), typeof(DaemonMsgCreate)));
                Assert.Equal(typeof(EchoActor), roundTripped.Props.Type);
                Assert.Equal(NewMessage().Path, roundTripped.Path);

                var remoteRef = Sys.ActorOf(RemoteProps, "remote-on");
                Assert.NotNull(remoteRef);
            });
        }
    }
}

//-----------------------------------------------------------------------
// <copyright file="RemoteDaemonSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Actor.Internal;
using Akka.TestKit;
using FluentAssertions;
using Xunit;

namespace Akka.Remote.Tests
{
    
    public class RemoteDaemonSpec : AkkaSpec
    {
        public RemoteDaemonSpec(ITestOutputHelper output) : base(GetConfig(), output) { }

        public class SomeActor : UntypedActor
        {
            protected override void OnReceive(object message)
            {
                Context.System.EventStream.Publish(message);
            }
        }

        public class MyRemoteActor : UntypedActor
        {
            public MyRemoteActor(ManualResetEventSlim childCreatedEvent)
            {
                var child = Context.ActorOf<SomeActor>("child");
                childCreatedEvent.Set();
            }
            protected override void OnReceive(object message)
            {               
            }
        }

        private sealed class WideUidChild : MinimalActorRef
        {
            public WideUidChild(ActorPath path, IActorRefProvider provider)
            {
                Path = path;
                Provider = provider;
            }

            public override ActorPath Path { get; }
            public override IActorRefProvider Provider { get; }
        }

        private static string GetConfig()
        {
            return @"
akka {  
    actor {
        provider = ""Akka.Remote.RemoteActorRefProvider, Akka.Remote""
    }
    remote {
         test-transport {
            transport-class = ""Akka.Remote.Transport.TestTransport, Akka.Remote""
            applied-adapters = []
            transport-protocol = test
            port = 891
            hostname = ""127.0.0.1""
        }
    }
}
";
        }

        [Fact]
        public async Task Can_create_actor_using_remote_daemon_and_interact_with_child()
        {
            var p = CreateTestProbe();
            Sys.EventStream.Subscribe(p.Ref, typeof(string));
            var supervisor = Sys.ActorOf<SomeActor>();
            var provider = (RemoteActorRefProvider)((ActorSystemImpl)Sys).Provider;
            var daemon = provider.RemoteDaemon;
            var childCreatedEvent=new ManualResetEventSlim();


            var path = (((ActorSystemImpl)Sys).Guardian.Path.Address + "/remote/user/foo").ToString();

            //ask to create an actor MyRemoteActor, this actor has a child "child"
            daemon.Tell(new DaemonMsgCreate(Props.Create(() => new MyRemoteActor(childCreatedEvent)), null, path, supervisor));

            //Wait for the child to be created (actors are instantiated async)
            childCreatedEvent.Wait();

            //try to resolve the child actor "child"
            var child = provider.ResolveActorRef(provider.RootPath / "remote/user/foo/child".Split('/'));
            //pass a message to the child
            child.Tell("hello");
            //expect the child to forward the message to the eventstream
            await p.ExpectMsgAsync("hello");
        }

        public class Announcer : UntypedActor
        {
            public Announcer() => Context.System.EventStream.Publish("announcer-started:" + Self.Path.ToStringWithoutAddress());

            protected override void OnReceive(object message)
            {
            }
        }

        [Fact(DisplayName = "Should_IgnoreDaemonMsgCreate_When_PathIsNotUnderRemote")]
        public async Task Should_IgnoreDaemonMsgCreate_When_PathIsNotUnderRemote()
        {
            var p = CreateTestProbe();
            Sys.EventStream.Subscribe(p.Ref, typeof(string));
            var supervisor = Sys.ActorOf<SomeActor>();
            var provider = (RemoteActorRefProvider)((ActorSystemImpl)Sys).Provider;
            var daemon = provider.RemoteDaemon;
            var address = ((ActorSystemImpl)Sys).Guardian.Path.Address;

            // The daemon used to drop the first element whatever it was, so this created /remote/a/b.
            daemon.Tell(new DaemonMsgCreate(Props.Create<Announcer>(), null, $"{address}/user/a/b", supervisor));

            // A create under /remote still works, and arrives after the one above.
            daemon.Tell(new DaemonMsgCreate(Props.Create<Announcer>(), null, $"{address}/remote/user/c", supervisor));

            await p.ExpectMsgAsync("announcer-started:/remote/user/c", TimeSpan.FromSeconds(5));
            await p.ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300));
            provider.ResolveActorRef(provider.RootPath / "remote/a/b".Split('/')).Should().BeOfType<EmptyLocalActorRef>();
        }

        [Theory(DisplayName = "Should_MatchChildByNameAndUid_When_UidDoesNotFitInInt")]
        [InlineData(int.MaxValue + 1L)]
        [InlineData(1_000_000_000_000_000L)]
        [InlineData(long.MaxValue)]
        public void Should_MatchChildByNameAndUid_When_UidDoesNotFitInInt(long uid)
        {
            var provider = (RemoteActorRefProvider)((ActorSystemImpl)Sys).Provider;
            var daemon = (RemoteSystemDaemon)provider.RemoteDaemon;
            var name = "wide" + uid;
            var child = new WideUidChild((daemon.Path / name).WithUid(uid), provider);
            daemon.AddChild(name, child);
            try
            {
                daemon.GetChild(new[] { $"{name}#{uid}" }).Should().BeSameAs(child);
                daemon.GetChild(new[] { name }).Should().BeSameAs(child);
                daemon.GetChild(new[] { $"{name}#{(uid == long.MaxValue ? uid - 1 : uid + 1)}" }).Should().Be(ActorRefs.Nobody);
            }
            finally
            {
                daemon.RemoveChild(name, child);
            }
        }
    }
}


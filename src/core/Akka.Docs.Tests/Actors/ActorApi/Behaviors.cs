//-----------------------------------------------------------------------
// <copyright file="Behaviors.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/actors/receive-actor-api.md

using System;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.TestKit.Xunit;
using Xunit;

namespace DocsExamples.Actors.ActorApi.Behaviors
{
    public sealed record Connect(string Host);

    public sealed record Disconnect;

    public sealed record Send(string Payload);

    public sealed record Sent(string Payload);

    public sealed record NotConnected(string Payload);

    #region become-receive
    public sealed class ConnectionActor : ReceiveActor
    {
        public ConnectionActor()
        {
            // the initial behavior
            Disconnected();
        }

        private void Disconnected()
        {
            Receive<Connect>(_ => Become(Connected));
            Receive<Send>(send => Sender.Tell(new NotConnected(send.Payload)));
        }

        private void Connected()
        {
            Receive<Send>(send => Sender.Tell(new Sent(send.Payload)));
            Receive<Disconnect>(_ => Become(Disconnected));
        }
    }
    #endregion

    #region become-untyped
    public sealed class UntypedConnectionActor : UntypedActor
    {
        // OnReceive is the initial behavior
        protected override void OnReceive(object message) => Disconnected(message);

        private void Disconnected(object message)
        {
            switch (message)
            {
                case Connect:
                    Become(Connected);
                    break;
                case Send send:
                    Sender.Tell(new NotConnected(send.Payload));
                    break;
                default:
                    Unhandled(message);
                    break;
            }
        }

        private void Connected(object message)
        {
            switch (message)
            {
                case Send send:
                    Sender.Tell(new Sent(send.Payload));
                    break;
                case Disconnect:
                    Become(Disconnected);
                    break;
                default:
                    Unhandled(message);
                    break;
            }
        }
    }
    #endregion

    #region become-stacked
    public sealed record Pause;

    public sealed record Resume;

    public sealed class PausableActor : ReceiveActor
    {
        public PausableActor()
        {
            Receive<Pause>(_ => BecomeStacked(Paused));
            Receive<string>(work => Sender.Tell($"processed: {work}"));
        }

        private void Paused()
        {
            // pops this behavior and returns to the one that was active before Pause
            Receive<Resume>(_ => UnbecomeStacked());
            Receive<string>(work => Sender.Tell($"paused, rejected: {work}"));
        }
    }
    #endregion

    #region stash
    public sealed class BufferingConnectionActor : ReceiveActor, IWithStash
    {
        // assigned by Akka.NET when the actor is created
        public IStash Stash { get; set; }

        public BufferingConnectionActor()
        {
            Disconnected();
        }

        private void Disconnected()
        {
            Receive<Connect>(_ =>
            {
                Become(Connected);

                // re-queues stashed messages, in their original order, ahead of newer mail
                Stash.UnstashAll();
            });

            // can't send yet, so hold on to the message
            Receive<Send>(_ => Stash.Stash());
        }

        private void Connected()
        {
            Receive<Send>(send => Sender.Tell(new Sent(send.Payload)));
            Receive<Disconnect>(_ => Become(Disconnected));
        }
    }
    #endregion

    public static class StashProps
    {
        #region stash-capacity
        public static Props BoundedBufferingConnection() =>
            // the 101st call to Stash() throws StashOverflowException
            Props.Create<BufferingConnectionActor>().WithStashCapacity(100);
        #endregion
    }

    public class BehaviorsSpecs : TestKit
    {
        [Fact]
        public async Task Both_connection_actors_should_switch_behavior()
        {
            var receiveActor = Sys.ActorOf(Props.Create<ConnectionActor>(), "connection");
            var untypedActor = Sys.ActorOf(Props.Create<UntypedConnectionActor>(), "untyped-connection");

            foreach (var actor in new[] { receiveActor, untypedActor })
            {
                actor.Tell(new Send("a"), TestActor);
                await ExpectMsgAsync(new NotConnected("a"));

                actor.Tell(new Connect("localhost"), TestActor);
                actor.Tell(new Send("b"), TestActor);
                await ExpectMsgAsync(new Sent("b"));

                actor.Tell(new Disconnect(), TestActor);
                actor.Tell(new Send("c"), TestActor);
                await ExpectMsgAsync(new NotConnected("c"));
            }
        }

        [Fact]
        public async Task BecomeStacked_should_return_to_previous_behavior()
        {
            var actor = Sys.ActorOf(Props.Create<PausableActor>(), "pausable");

            actor.Tell(new Pause(), TestActor);
            actor.Tell("x", TestActor);
            await ExpectMsgAsync("paused, rejected: x");

            actor.Tell(new Resume(), TestActor);
            actor.Tell("y", TestActor);
            await ExpectMsgAsync("processed: y");
        }

        [Fact]
        public async Task Stashed_messages_should_replay_in_order_with_original_sender()
        {
            var actor = Sys.ActorOf(StashProps.BoundedBufferingConnection(), "buffering");

            actor.Tell(new Send("1"), TestActor);
            actor.Tell(new Send("2"), TestActor);
            await ExpectNoMsgAsync(TimeSpan.FromMilliseconds(100));

            actor.Tell(new Connect("localhost"));

            await ExpectMsgAsync(new Sent("1"));
            await ExpectMsgAsync(new Sent("2"));
        }
    }
}

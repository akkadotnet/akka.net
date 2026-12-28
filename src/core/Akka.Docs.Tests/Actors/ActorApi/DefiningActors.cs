//-----------------------------------------------------------------------
// <copyright file="DefiningActors.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

// Samples for docs/articles/actors/receive-actor-api.md

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.TestKit.Xunit;
using Xunit;

namespace DocsExamples.Actors.ActorApi.Defining
{
    #region message-protocol
    // commands ask an actor to change something
    public static class CounterCommands
    {
        public sealed record Increment(string Key, int Amount);
    }

    // queries ask an actor to report on its state
    public static class CounterQueries
    {
        public sealed record GetCount(string Key);
    }

    public sealed record CountResult(string Key, int Count);
    #endregion

    #region receive-actor
    public sealed class CounterActor : ReceiveActor
    {
        private readonly Dictionary<string, int> _counts = new();

        public CounterActor()
        {
            Receive<CounterCommands.Increment>(inc =>
            {
                _counts[inc.Key] = Current(inc.Key) + inc.Amount;
            });

            Receive<CounterQueries.GetCount>(query =>
            {
                Sender.Tell(new CountResult(query.Key, Current(query.Key)));
            });

            // no catch-all needed: anything that matches no handler goes to Unhandled
        }

        private int Current(string key) => _counts.TryGetValue(key, out var count) ? count : 0;
    }
    #endregion

    #region untyped-actor
    public sealed class UntypedCounterActor : UntypedActor
    {
        private readonly Dictionary<string, int> _counts = new();

        protected override void OnReceive(object message)
        {
            switch (message)
            {
                case CounterCommands.Increment inc:
                    _counts[inc.Key] = Current(inc.Key) + inc.Amount;
                    break;
                case CounterQueries.GetCount query:
                    Sender.Tell(new CountResult(query.Key, Current(query.Key)));
                    break;
                default:
                    // always pass messages you don't handle to Unhandled
                    Unhandled(message);
                    break;
            }
        }

        private int Current(string key) => _counts.TryGetValue(key, out var count) ? count : 0;
    }
    #endregion

    #region props-factory
    public sealed class GreeterActor : ReceiveActor
    {
        public GreeterActor(string greeting)
        {
            Receive<string>(name => Sender.Tell($"{greeting}, {name}"));
        }

        // keeps the Props next to the constructor it calls
        public static Props Props(string greeting) =>
            Akka.Actor.Props.Create(() => new GreeterActor(greeting));
    }
    #endregion

    #region create-child
    public sealed class ParentActor : ReceiveActor
    {
        private IActorRef _greeter = ActorRefs.Nobody;

        public ParentActor()
        {
            // Forward keeps the original Sender, so the child replies straight to the caller
            Receive<string>(name => _greeter.Forward(name));
        }

        protected override void PreStart()
        {
            // a child of this actor, at /user/<this actor's name>/greeter
            _greeter = Context.ActorOf(GreeterActor.Props("Hello"), "greeter");
        }
    }
    #endregion

    public class DefiningActorsSpecs : TestKit
    {
        [Fact]
        public async Task ReceiveActor_and_UntypedActor_should_behave_the_same()
        {
            var receiveCounter = Sys.ActorOf(Props.Create<CounterActor>(), "receive-counter");
            var untypedCounter = Sys.ActorOf(Props.Create<UntypedCounterActor>(), "untyped-counter");

            foreach (var counter in new[] { receiveCounter, untypedCounter })
            {
                counter.Tell(new CounterCommands.Increment("orders", 2));
                counter.Tell(new CounterCommands.Increment("orders", 3));

                var result = await counter.Ask<CountResult>(
                    new CounterQueries.GetCount("orders"), TimeSpan.FromSeconds(3));
                Assert.Equal(5, result.Count);
            }
        }

        [Fact]
        public async Task Parent_should_forward_to_child_created_from_props_factory()
        {
            var parent = Sys.ActorOf(Props.Create<ParentActor>(), "parent");

            parent.Tell("Akka.NET", TestActor);

            await ExpectMsgAsync("Hello, Akka.NET");
        }
    }
}

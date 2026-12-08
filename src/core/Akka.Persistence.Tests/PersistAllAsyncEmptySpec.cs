//-----------------------------------------------------------------------
// <copyright file="PersistAllAsyncEmptySpec.cs" company="Akka.NET Project">
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Akka.Actor;
using Xunit;

namespace Akka.Persistence.Tests
{
    /// <summary>
    /// <c>PersistAllAsync</c> with no events must be a no-op, like <c>PersistAll</c>, instead of
    /// building an empty <see cref="AtomicWrite"/> (which throws).
    /// </summary>
    public sealed class PersistAllAsyncEmptySpec : PersistenceSpec
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        public PersistAllAsyncEmptySpec(ITestOutputHelper output)
            : base(Configuration(nameof(PersistAllAsyncEmptySpec)), output)
        {
        }

        public enum Variant
        {
            SyncHandlerEmpty,
            SyncHandlerNull,
            AsyncHandlerEmpty,
            AsyncHandlerNull
        }

        private sealed class EmptyPersistingActor : UntypedPersistentActor
        {
            private readonly Variant _variant;

            public EmptyPersistingActor(string persistenceId, Variant variant)
            {
                PersistenceId = persistenceId;
                _variant = variant;
            }

            public override string PersistenceId { get; }

            protected override void OnRecover(object message)
            {
            }

            protected override void OnCommand(object message)
            {
                var sender = Sender;
                switch (message)
                {
                    case "persist-nothing":
                        switch (_variant)
                        {
                            case Variant.SyncHandlerEmpty:
                                PersistAllAsync(Array.Empty<string>(), e => sender.Tell($"unexpected-{e}"));
                                break;
                            case Variant.SyncHandlerNull:
                                PersistAllAsync((IEnumerable<string>)null!, e => sender.Tell($"unexpected-{e}"));
                                break;
                            case Variant.AsyncHandlerEmpty:
                                PersistAllAsync(Array.Empty<string>(), e =>
                                {
                                    sender.Tell($"unexpected-{e}");
                                    return Task.CompletedTask;
                                });
                                break;
                            case Variant.AsyncHandlerNull:
                                PersistAllAsync((IEnumerable<string>)null!, e =>
                                {
                                    sender.Tell($"unexpected-{e}");
                                    return Task.CompletedTask;
                                });
                                break;
                        }

                        sender.Tell("nothing-persisted");
                        break;
                    case string s:
                        Persist(s, e => sender.Tell($"{e}-{LastSequenceNr}"));
                        break;
                }
            }
        }

        [Theory(DisplayName = "Should_persist_nothing_When_PersistAllAsync_gets_no_events")]
        [InlineData(Variant.SyncHandlerEmpty)]
        [InlineData(Variant.SyncHandlerNull)]
        [InlineData(Variant.AsyncHandlerEmpty)]
        [InlineData(Variant.AsyncHandlerNull)]
        public async Task Should_persist_nothing_When_PersistAllAsync_gets_no_events(Variant variant)
        {
            var actor = Sys.ActorOf(Props.Create(() => new EmptyPersistingActor(Name, variant)));
            Watch(actor);

            actor.Tell("persist-nothing");
            await ExpectMsgAsync("nothing-persisted", Timeout);

            // the actor is still alive and the empty call consumed no sequence number
            actor.Tell("a");
            await ExpectMsgAsync("a-1", Timeout);
            await ExpectNoMsgAsync(TimeSpan.FromMilliseconds(300));
        }
    }
}

// -----------------------------------------------------------------------
// <copyright file="JournalRestartReplySpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
// -----------------------------------------------------------------------

#nullable enable

using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Persistence.Journal;
using Akka.TestKit;
using Xunit;

namespace Akka.Persistence.Tests.Journal;

public sealed class JournalRestartReplySpec(ITestOutputHelper output)
    : PersistenceSpec(Configuration(nameof(JournalRestartReplySpec), serialization: "off", extraConfig: $$"""
        {{PluginId}}.class = "{{typeof(ControlledJournal).AssemblyQualifiedName}}"
        """), output)
{
    private const string PluginId = "akka.persistence.journal.restart-test";

    private sealed class Write(string id)
    {
        public string Id { get; } = id;
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Written { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed class ControlledJournal : MemoryJournal
    {
        protected override bool ReceivePluginInternal(object message)
        {
            switch (message)
            {
                case "restart":
                    throw new InvalidOperationException("test journal restart");
                case "ready":
                    Sender.Tell("ready");
                    return true;
                default:
                    return base.ReceivePluginInternal(message);
            }
        }

        protected override async Task<IImmutableList<Exception>> WriteMessagesAsync(IEnumerable<AtomicWrite> messages,
            CancellationToken cancellationToken)
        {
            var batch = messages.ToList();
            var write = (Write)((IEnumerable<IPersistentRepresentation>)batch.Single().Payload).Single().Payload;
            write.Started.SetResult();
            await write.Release.Task.WaitAsync(cancellationToken);
            var result = await base.WriteMessagesAsync(batch, cancellationToken);
            write.Written.SetResult();
            return result;
        }
    }

    private sealed class Writer : UntypedPersistentActor
    {
        public Writer(string persistenceId)
        {
            PersistenceId = persistenceId;
            JournalPluginId = PluginId;
        }

        public override string PersistenceId { get; }

        protected override void OnRecover(object message)
        {
        }

        protected override void OnCommand(object message)
        {
            if (message is Write write)
            {
                var replyTo = Sender;
                Persist(write, persisted => replyTo.Tell(persisted.Id));
            }
        }
    }

    [Fact(DisplayName = "Should deliver in-flight write replies in order across a journal restart")]
    public async Task Should_deliver_in_flight_replies_across_journal_restart()
    {
        var ct = TestContext.Current.CancellationToken;
        var timeout = TimeSpan.FromSeconds(5);
        var extension = Extension;
        var guardian = (ActorRefWithCell)((ExtendedActorSystem)Sys).SystemGuardian;
        var originalChildren = guardian.Children.ToArray();
        var journal = extension.JournalFor(PluginId);

        journal.Tell("ready", TestActor);
        await ExpectMsgAsync("ready", timeout);
        var permitter = extension.RecoveryPermitterFor(PluginId);
        var siblings = guardian.Children.Except(originalChildren).Where(actor => actor != journal && actor != permitter)
            .ToArray();

        // Run both callbacks inline so the probe observes the order in which replies reach the writers.
        var firstWriter = Sys.ActorOf(Props.Create(() => new Writer("first")).WithDispatcher(CallingThreadDispatcher.Id));
        var secondWriter = Sys.ActorOf(Props.Create(() => new Writer("second")).WithDispatcher(CallingThreadDispatcher.Id));
        var first = new Write("first");
        var second = new Write("second");

        try
        {
            firstWriter.Tell(first, TestActor);
            await first.Started.Task.WaitAsync(timeout, ct);

            journal.Tell("restart", TestActor);
            journal.Tell("ready", TestActor);
            await ExpectMsgAsync("ready", timeout);

            secondWriter.Tell(second, TestActor);
            await second.Started.Task.WaitAsync(timeout, ct);
            second.Release.SetResult();
            await second.Written.Task.WaitAsync(timeout, ct);
            first.Release.SetResult();

            await ExpectMsgAsync("first", timeout);
            await ExpectMsgAsync("second", timeout);
        }
        finally
        {
            first.Release.TrySetResult();
            second.Release.TrySetResult();
        }

        var receiver = Assert.Single(siblings);
        Watch(receiver);
        Sys.Stop(journal);
        await ExpectTerminatedAsync(receiver, timeout);
    }
}

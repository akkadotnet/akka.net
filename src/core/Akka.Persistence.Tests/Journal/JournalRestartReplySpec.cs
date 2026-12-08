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
using Xunit;

namespace Akka.Persistence.Tests.Journal;

public sealed class JournalRestartReplySpec(ITestOutputHelper output)
    : PersistenceSpec(Configuration(nameof(JournalRestartReplySpec), serialization: "off", extraConfig: """
        akka.persistence.journal.restart-test {
            class = "Akka.Persistence.Tests.Journal.JournalRestartReplySpec+ControlledJournal, Akka.Persistence.Tests"
        }
        """), output)
{
    private sealed class PendingWrite
    {
        public readonly TaskCompletionSource Started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Written = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Release = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    public sealed class ControlledJournal : MemoryJournal
    {
        protected override bool ReceivePluginInternal(object message)
        {
            if (message is "restart")
                throw new InvalidOperationException("test journal restart");
            return base.ReceivePluginInternal(message);
        }

        protected override async Task<IImmutableList<Exception>> WriteMessagesAsync(IEnumerable<AtomicWrite> messages, CancellationToken cancellationToken)
        {
            var batch = messages.ToList();
            var write = (PendingWrite)((IImmutableList<IPersistentRepresentation>)batch.Single().Payload).Single().Payload;
            write.Started.SetResult();
            await write.Release.Task.WaitAsync(cancellationToken);
            var result = await base.WriteMessagesAsync(batch, cancellationToken);
            write.Written.SetResult();
            return result;
        }
    }

    [Fact(DisplayName = "Should_DeliverInFlightRepliesInOrder_When_TheJournalRestarts")]
    public async Task Should_DeliverInFlightRepliesInOrder_When_TheJournalRestarts()
    {
        var ct = TestContext.Current.CancellationToken;
        var timeout = TimeSpan.FromSeconds(5);
        var journal = Extension.JournalFor("akka.persistence.journal.restart-test");
        var replies = CreateTestProbe();

        PendingWrite Send(long sequenceNr)
        {
            var write = new PendingWrite();
            var persistent = new Persistent(write, sequenceNr, "journal-restart");
            journal.Tell(new WriteMessages([new AtomicWrite(persistent)], replies.Ref, 1), TestActor);
            return write;
        }

        var first = Send(1);
        await first.Started.Task.WaitAsync(timeout, ct);
        journal.Tell("restart", TestActor);
        var second = Send(2);
        await second.Started.Task.WaitAsync(timeout, ct);

        second.Release.SetResult();
        await second.Written.Task.WaitAsync(timeout, ct);
        first.Release.SetResult();
        foreach (var sequenceNr in new[] { 1L, 2L })
        {
            await replies.ExpectMsgAsync<WriteMessagesSuccessful>(timeout);
            var reply = await replies.ExpectMsgAsync<WriteMessageSuccess>(timeout);
            Assert.Equal(sequenceNr, reply.Persistent.SequenceNr);
        }
    }

    [Fact(DisplayName = "Should_StopResequencingReplies_When_TheJournalTerminates")]
    public async Task Should_StopResequencingReplies_When_TheJournalTerminates()
    {
        var journal = CreateTestProbe();
        var receiver = Sys.ActorOf(Props.Create(() => new AsyncWriteJournal.Resequencer(journal.Ref)));
        Watch(receiver);
        Sys.Stop(journal.Ref);
        await ExpectTerminatedAsync(receiver, TimeSpan.FromSeconds(5));
    }
}

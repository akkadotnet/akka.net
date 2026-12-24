//-----------------------------------------------------------------------
// <copyright file="SnapshotStoreSaveSnapshotSpec.cs" company="Akka.NET Project">
//     Copyright (C) 2009-2022 Lightbend Inc. <http://www.lightbend.com>
//     Copyright (C) 2013-2025 .NET Foundation <https://github.com/akkadotnet/akka.net>
// </copyright>
//-----------------------------------------------------------------------

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Akka.Actor;
using Akka.Configuration;
using Akka.Persistence.Snapshot;
using Akka.Persistence.TCK.Serialization;
using Akka.TestKit;
using Xunit;

namespace Akka.Persistence.TCK.Snapshot;

/// <summary>
/// This spec aims to verify custom <see cref="SnapshotStore"/> <c>SaveSnapshot</c> implementations. 
/// This is an optional spec that checks if <c>SaveSnapshot</c> supports:
/// 1. Saving snapshots with the same sequence number (upsert operation)
/// 2. Saving snapshots concurrently and be able to save them in correct order
/// </summary>
public class SnapshotStoreSaveSnapshotSpec : PluginSpec
{
    private const int RepeatCount = 200;

    private static readonly string SpecConfigTemplate = 
        $$"""
akka.persistence.publish-plugin-commands = on
akka.persistence.snapshot-store {
    plugin = "akka.persistence.snapshot-store.my"
    my {
        class = "TestPersistencePlugin.MySnapshotStore, TestPersistencePlugin"
        plugin-dispatcher = "akka.persistence.dispatchers.default-plugin-dispatcher"
    }
}
akka.actor {
    serializers {
        persistence-tck-test="{{typeof(TestSerializer).FullName}}, {{typeof(TestSerializer).Assembly.GetName().Name}}"
    }
    serialization-bindings {
        "{{typeof(TestPayload).FullName}}, {{typeof(TestPayload).Assembly.GetName().Name}}" = persistence-tck-test
    }
}
""";

    private static readonly Config Config = 
        ConfigurationFactory.ParseString(SpecConfigTemplate);

    private string _guid = string.Empty;
    
    protected override bool SupportsSerialization => true;
    protected virtual bool SupportsConcurrentSaves => false;
    protected string PersistenceId => $"ac-{_guid}";
    protected readonly TestProbe SenderProbe;

    protected SnapshotStoreSaveSnapshotSpec(Config config = null, string actorSystemName = null, ITestOutputHelper output = null) 
        : base(FromConfig(config).WithFallback(Config), actorSystemName ?? "SnapshotStoreSpec", output)
    {
        SenderProbe = CreateTestProbe();
    }

    [Fact(DisplayName = "Rapid multiple SaveSnapshot invocation with no journal persist should only save the latest snapshot")]
    public virtual async Task MultipleSnapshotsWithNoPersistTest()
    {
        if(!SupportsConcurrentSaves)
            return;

        foreach (var iteration in Enumerable.Range(1, RepeatCount))
        {
            NewPersistenceId();
            
            var persistenceActor = CreatePersistenceActor(Sys);
            
            // No persist call before SaveSnapshot burst
            await WatchFromProbeAsync(persistenceActor);
            persistenceActor.Tell(new TakeSnapshotsWithValues(new []{ new[]{0}, new[]{1}, new[]{2}, new []{3} }), SenderProbe);
            await ExpectReplyAsync<SnapshotAck>(persistenceActor);
            await UnwatchFromProbeAsync(persistenceActor);
            
            await StopActorAsync(persistenceActor);
            persistenceActor = CreatePersistenceActor(Sys);
            
            await WatchFromProbeAsync(persistenceActor);
            persistenceActor.Tell(GetAll.Instance, SenderProbe);
            var result = await ExpectReplyAsync<int[]>(persistenceActor);
            await UnwatchFromProbeAsync(persistenceActor);
            await StopActorAsync(persistenceActor);
            
            Assert.Single(result); // expecting an array with length 1
            Assert.Equal(3, result[0]); // recovered snapshot should be the last snapshot
            
            Output.WriteLine($"Iteration: {iteration}");
        }
    }

    [Fact(DisplayName = "Rapid multiple SaveSnapshot invocation with journal persist should only save the latest snapshot")]
    public virtual async Task MultipleSnapshotsWithPersistTest()
    {
        if(!SupportsConcurrentSaves)
            return;

        foreach (var iteration in Enumerable.Range(1, RepeatCount))
        {
            NewPersistenceId();
        
            var persistenceActor = CreatePersistenceActor(Sys);
            
            // persist 2 events
            await WatchFromProbeAsync(persistenceActor);
            persistenceActor.Tell(1, SenderProbe);
            await ExpectReplyAsync<Ack>(persistenceActor);
            persistenceActor.Tell(2, SenderProbe);
            await ExpectReplyAsync<Ack>(persistenceActor);
            
            persistenceActor.Tell(new TakeSnapshotsWithValues(new []{ new[]{0}, new[]{1}, new[]{2}, new []{3} }), SenderProbe);
            await ExpectReplyAsync<SnapshotAck>(persistenceActor);
            await UnwatchFromProbeAsync(persistenceActor);
            
            await StopActorAsync(persistenceActor);
            persistenceActor = CreatePersistenceActor(Sys);
        
            await WatchFromProbeAsync(persistenceActor);
            persistenceActor.Tell(GetAll.Instance, SenderProbe);
            var result = await ExpectReplyAsync<int[]>(persistenceActor);
            await UnwatchFromProbeAsync(persistenceActor);
            await StopActorAsync(persistenceActor);
            
            Assert.Single(result); // expecting an array with length 1
            Assert.Equal(3, result[0]); // recovered snapshot should be the last snapshot
            
            Output.WriteLine($"Iteration: {iteration}");
        }
    }
    
    [Fact(DisplayName = "Multiple SaveSnapshot invocation with the same sequence number should not throw")]
    public virtual async Task MultipleSnapshotsWithSameSeqNo()
    {
        var persistence = Persistence.Instance.Apply(Sys);
        var snapshotStore = persistence.SnapshotStoreFor(null);
        var snap = new TestPayload(SenderProbe.Ref);
        
        var metadata = new SnapshotMetadata(PersistenceId, 3, DateTime.UtcNow);
        snapshotStore.Tell(new SaveSnapshot(metadata, snap), SenderProbe);
        var success = await SenderProbe.ExpectMsgAsync<SaveSnapshotSuccess>(TimeSpan.FromMinutes(10));
        Assert.Equal(success.Metadata.PersistenceId, metadata.PersistenceId);
        Assert.Equal(success.Metadata.Timestamp, metadata.Timestamp);
        Assert.Equal(success.Metadata.SequenceNr, metadata.SequenceNr);
        
        metadata = new SnapshotMetadata(PersistenceId, 3, DateTime.UtcNow);
        snapshotStore.Tell(new SaveSnapshot(metadata, 3), SenderProbe);
        success = await SenderProbe.ExpectMsgAsync<SaveSnapshotSuccess>();
        Assert.Equal(success.Metadata.PersistenceId, metadata.PersistenceId);
        Assert.Equal(success.Metadata.Timestamp, metadata.Timestamp);
        Assert.Equal(success.Metadata.SequenceNr, metadata.SequenceNr);
    }
    
    #region Utility

    private void NewPersistenceId()
    {
        _guid = Guid.NewGuid().ToString("N")[^8..];
    }
    
    private int _actorCounter;

    // A fresh name per incarnation: the parent frees a stopped child's name after the watcher saw Terminated,
    // so reusing one name right after ExpectTerminated races with that cleanup.
    private IActorRef CreatePersistenceActor(ActorSystem sys)
        => sys.ActorOf(Props.Create(() => new MyPersistenceActor(PersistenceId)), $"persistence-actor-{++_actorCounter}");

    // Every wait on the persistent actor spans its recovery (snapshot load + journal replay) and one store call.
    // The stores promise success or failure within their circuit-breaker call-timeout, and recovery within
    // recovery-event-timeout, so the bound comes from the configuration of the plugins under test rather than
    // a guess: waiting less than that would report a slow store as a missing reply.
    private TimeSpan StoreCallBound
    {
        get
        {
            var journalConfig = Extension.JournalConfigFor(string.Empty);
            var snapshotConfig = Extension.SnapshotStoreConfigFor(string.Empty);
            return journalConfig.GetTimeSpan("recovery-event-timeout", null, false)
                + journalConfig.GetTimeSpan("circuit-breaker.call-timeout", null, false)
                + snapshotConfig.GetTimeSpan("circuit-breaker.call-timeout", null, false);
        }
    }

    private Task WatchFromProbeAsync(IActorRef actor) => SenderProbe.WatchAsync(actor);

    private Task UnwatchFromProbeAsync(IActorRef actor) => SenderProbe.UnwatchAsync(actor);

    /// <summary>
    /// Waits for <typeparamref name="T"/> from <paramref name="actor"/>, failing with the real cause when the actor
    /// reports a failed snapshot save or stops (recovery or persist failure) instead of replying.
    /// </summary>
    private async Task<T> ExpectReplyAsync<T>(IActorRef actor)
    {
        var bound = StoreCallBound;
        var message = await SenderProbe.ReceiveOneAsync(bound);
        switch (message)
        {
            case T reply:
                return reply;
            case SnapshotNack nack:
                Assert.Fail($"Snapshot save failed while waiting for {typeof(T).Name}: {nack.Cause}");
                break;
            case Terminated terminated:
                Assert.Fail($"{terminated.ActorRef} stopped while waiting for {typeof(T).Name}; it did not recover or persist.");
                break;
            case null:
                Assert.Fail($"No {typeof(T).Name} from {actor} within {bound}, the store's call timeout plus the recovery timeout.");
                break;
            default:
                Assert.Fail($"Expected {typeof(T).Name} from {actor} but received {message.GetType().Name}: {message}");
                break;
        }

        throw new InvalidOperationException("Unreachable: Assert.Fail always throws.");
    }

    private async Task StopActorAsync(IActorRef actor)
    {
        await WatchAsync(actor);
        actor.Tell(PoisonPill.Instance);
        await ExpectTerminatedAsync(actor);
        await UnwatchAsync(actor);
    }
    #endregion

    #region Classes
    private sealed class MyPersistenceActor : ReceivePersistentActor
    {
        private List<int> _values = new();
        private IActorRef? _sender;
        private int _snapshotCount;
        private int _savedSnapshotCount;

        public MyPersistenceActor(string persistenceId)
        {
            PersistenceId = persistenceId;

            Recover<SnapshotOffer>(
                offer =>
                {
                    if (offer.Snapshot is IEnumerable<int> ints)
                        _values = ints.ToList();
                });
            
            Recover<int>(_values.Add);
            
            Command<int>( i =>
            {
                _sender = Sender;
                Persist(i, _ =>
                    {
                        _values.Add(i);
                        _sender.Tell(Ack.Instance);
                    });
            });
            
            Command<TakeSnapshot>(_ => SaveSnapshot(_values));
            
            Command<TakeSnapshotWithValue>(msg => SaveSnapshots(new []{ msg.Values }));
            
            Command<TakeSnapshotsWithValues>(msg => SaveSnapshots(msg.Values));
            
            Command<GetAll>(_ => Sender.Tell(_values.ToArray()));
            
            Command<SaveSnapshotFailure>(
                failure => _sender.Tell(new SnapshotNack(failure.Cause)));

            Command<SaveSnapshotSuccess>(
                _ =>
                {
                    _savedSnapshotCount++;
                    if(_savedSnapshotCount == _snapshotCount)
                        _sender.Tell(SnapshotAck.Instance);
                });
        }

        public override string PersistenceId { get; }

        private void SaveSnapshots(int[][] snapshots)
        {
            _sender = Sender;
            _snapshotCount = snapshots.Length;
            _savedSnapshotCount = 0;
            foreach (var snapshot in snapshots)
            {
                _values = snapshot.ToList();
                SaveSnapshot(_values);
            }
        }
    }
    
    private sealed class Ack
    {
        public static readonly Ack Instance = new Ack();
        private Ack() { }
    }
    
    private sealed class SnapshotAck
    {
        public static readonly SnapshotAck Instance = new();
        private SnapshotAck() { }
    }

    private sealed record SnapshotNack(Exception Cause);

    private sealed class GetAll
    {
        public static readonly GetAll Instance = new();
        private GetAll() { }
    }
    
    private sealed class TakeSnapshot
    {
        public static readonly TakeSnapshot Instance = new();
        private TakeSnapshot() { }
    }

    private sealed record TakeSnapshotWithValue(int[] Values);
    
    private sealed record TakeSnapshotsWithValues(int[][] Values);
    
    #endregion
}

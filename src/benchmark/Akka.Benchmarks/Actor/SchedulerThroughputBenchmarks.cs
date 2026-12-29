#nullable enable

using System;
using System.Threading;
using Akka.Actor;
using Akka.Configuration;
using Akka.Event;
using BenchmarkDotNet.Attributes;

namespace Akka.Benchmarks.Actor;

[MemoryDiagnoser]
public class SchedulerThroughputBenchmarks
{
    private const int BatchSize = 8192;
    private static readonly TimeSpan Delay = TimeSpan.FromDays(1);
    private static readonly Action Work = static () => { };

    private HashedWheelTimerScheduler _scheduler = null!;
    private IActionScheduler _actions = null!;
    private Barrier _batch = null!;
    private Thread[] _producers = [];
    private bool _stopping;

    [Params(1, 8)]
    public int ProducerCount { get; set; }

    [GlobalSetup]
    public void Setup()
    {
        _scheduler = new HashedWheelTimerScheduler(ConfigurationFactory.Default(), NoLogger.Instance);
        _actions = _scheduler;
        if (ProducerCount == 1)
            return;

        // Keep the producers alive across invocations so the batch measures scheduler throughput.
        _batch = new Barrier(ProducerCount + 1);
        _producers = new Thread[ProducerCount];
        for (var i = 0; i < _producers.Length; i++)
        {
            _producers[i] = new Thread(Produce) { IsBackground = true };
            _producers[i].Start();
        }
    }

    [Benchmark(OperationsPerInvoke = BatchSize)]
    public void ScheduleOnceAndCancel()
    {
        if (ProducerCount == 1)
        {
            RunBatch(BatchSize);
            return;
        }

        _batch.SignalAndWait();
        _batch.SignalAndWait();
    }

    private void Produce()
    {
        var count = BatchSize / ProducerCount;
        while (true)
        {
            _batch.SignalAndWait();
            if (_stopping)
                return;
            RunBatch(count);
            _batch.SignalAndWait();
        }
    }

    private void RunBatch(int count)
    {
        for (var i = 0; i < count; i++)
        {
            using var cancelable = new Cancelable(_actions);
            _actions.ScheduleOnce(Delay, Work, cancelable);
            cancelable.Cancel();
        }
    }

    [GlobalCleanup]
    public void Cleanup()
    {
        if (_producers.Length != 0)
        {
            _stopping = true;
            _batch.SignalAndWait();
            foreach (var producer in _producers)
                producer.Join();
            _batch.Dispose();
        }

        _scheduler.Dispose();
    }
}

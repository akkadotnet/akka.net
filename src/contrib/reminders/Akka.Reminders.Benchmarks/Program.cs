#nullable enable

using System.Reflection;
using Akka.Reminders.Benchmarks;
using BenchmarkDotNet.Running;

if (args.Length > 0 && args[0] == "--scheduler-throughput")
{
    if (args.Length < 4)
        throw new ArgumentException("Usage: --scheduler-throughput <one-off|due-recurring|early-recurring|recurring-retry> <count> <repeats> [status-read-latency-ms]");
    await SchedulerThroughput.RunAsync(args);
    return;
}

BenchmarkSwitcher.FromAssembly(Assembly.GetExecutingAssembly()).Run(args);

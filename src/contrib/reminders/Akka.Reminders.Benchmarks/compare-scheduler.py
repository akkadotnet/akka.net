"""Run identical scheduler harnesses serially against the same disposable database.

Build each benchmark project in Release first. Choose MySQL or PostgreSQL as documented
in README.md. The PostgreSQL harness truncates reminders.scheduled_reminders.
"""
import argparse
import csv
import json
import os
from collections import defaultdict
from pathlib import Path
import statistics
import subprocess

parser = argparse.ArgumentParser(description=__doc__)
parser.add_argument("--provider", choices=["mysql", "postgresql"], help="Check the configured provider before resetting data")
parser.add_argument("--dev", type=Path, required=True)
parser.add_argument("--unfixed", type=Path)
parser.add_argument("--fixed", type=Path, required=True)
parser.add_argument("--output", type=Path, required=True)
parser.add_argument("--repeats", type=int, default=3)
parser.add_argument("--rounds", type=int, default=1, help="Reverse the revision order on alternate rounds")
parser.add_argument("--counts", type=int, nargs="+", default=[1000, 5000, 25000])
parser.add_argument("--scenarios", nargs="+", default=["one-off", "due-recurring", "early-recurring", "recurring-retry"])
args = parser.parse_args()
mysql = "REMINDERS_BENCHMARK_MYSQL_CONNECTION_STRING" in os.environ
provider = "mysql" if mysql else "postgresql"
if args.provider and args.provider != provider:
    parser.error(f"Requested {args.provider}, but the environment selects {provider}. "
                 "Check REMINDERS_BENCHMARK_MYSQL_CONNECTION_STRING.")
if args.rounds < 1 or args.repeats < 1:
    parser.error("Rounds and repeats must be positive.")
args.output.mkdir(parents=True, exist_ok=True)
revisions = {name: getattr(args, name).resolve() for name in ("dev", "unfixed", "fixed") if getattr(args, name)}
metadata = {
    name: subprocess.check_output(["git", "rev-parse", "HEAD"], cwd=path, text=True).strip()
    for name, path in revisions.items()
}
(args.output / "revisions.json").write_text(json.dumps(metadata, indent=2) + "\n")


def summarize(samples):
    def median(key):
        return statistics.median(row[key] for row in samples)

    return {
        "samples": len(samples),
        "median_ms": round(median("elapsedMs"), 3),
        "min_ms": round(min(row["elapsedMs"] for row in samples), 3),
        "max_ms": round(max(row["elapsedMs"] for row in samples), 3),
        "commands": median("commands"),
        "median_command_ms": round(median("commandMs"), 3),
        "status_reads": median("statusReads"),
        "fetches": median("fetches"),
        "commits": median("commits"),
        "overviews": median("overviews"),
    }


def write_csv(filename, records):
    with (args.output / filename).open("w", newline="") as table:
        writer = csv.DictWriter(table, fieldnames=list(records[0]))
        writer.writeheader()
        writer.writerows(records)


summary = []
pooled = defaultdict(list)
with (args.output / "scheduler-results.jsonl").open("w") as stream:
    for count in args.counts:
        for scenario in args.scenarios:
            for round_number in range(1, args.rounds + 1):
                order = list(revisions.items())
                if round_number % 2 == 0:
                    order.reverse()
                for name, path in order:
                    dll = path / "src/contrib/reminders/Akka.Reminders.Benchmarks/bin/Release/net10.0/Akka.Reminders.Benchmarks.dll"
                    result = subprocess.run(
                        ["dotnet", str(dll), "--scheduler-throughput", scenario, str(count), str(args.repeats)],
                        cwd=path, capture_output=True, text=True, timeout=600)
                    log = args.output / f"{name}-{scenario}-{count}-{round_number}.log"
                    log.write_text(result.stdout + result.stderr)
                    if result.returncode:
                        raise RuntimeError(f"{name} {scenario} {count} failed; see {log}")
                    rows = [json.loads(line) for line in result.stdout.splitlines() if line.startswith('{"scenario"')]
                    if (len(rows) != args.repeats + 1 or not rows[0]["warmup"]
                            or any(row["warmup"] for row in rows[1:])
                            or any(row["deliveries"] != count for row in rows)):
                        raise RuntimeError(f"Incomplete benchmark output: {log}")
                    if any(row.get("provider") != provider or row["scenario"] != scenario or row["count"] != count
                           for row in rows):
                        raise RuntimeError(f"Unexpected workload. Rebuild both checkouts with the same harness. See {log}")
                    for row in rows:
                        row["revision"] = name
                        row["round"] = round_number
                        stream.write(json.dumps(row) + "\n")
                    stream.flush()
                    measured = [row for row in rows if not row["warmup"]]
                    pooled[count, scenario, name].extend(measured)
                    summary.append({
                        "provider": provider, "count": count, "scenario": scenario,
                        "revision": name, "round": round_number, **summarize(measured),
                    })
                    print(json.dumps(summary[-1]), flush=True)
                    write_csv("scheduler-comparison.csv", summary)

# Pool individual measured runs, since the median of round medians can differ.
write_csv("scheduler-overall.csv", [
    {"provider": provider, "count": count, "scenario": scenario, "revision": name, **summarize(samples)}
    for (count, scenario, name), samples in pooled.items()
])

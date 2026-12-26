# Reminder storage benchmarks

Run the commands from the repository root. Use Release builds and dedicated disposable
databases. PostgreSQL setup truncates `reminders.scheduled_reminders`. MySQL setup creates
a uniquely named table and drops it at cleanup.

## SQL generation and parameter binding

`BatchConstructionBenchmarks` runs without a database. It generates acknowledgement SQL
and separately binds five parameters per row to a fresh command. It measures warm caches
at 1, 100 and 300 rows. The PostgreSQL baseline uses the SQL and parameter interpolation
from `382e85214`. Setup checks that both versions generate identical SQL and parameter counts.

```bash
bench=src/contrib/reminders/Akka.Reminders.Benchmarks
dotnet build "$bench" -c Release
dotnet "$bench/bin/Release/net10.0/Akka.Reminders.Benchmarks.dll" \
  --filter '*BatchConstruction*' --inProcess --warmupCount 3 --iterationCount 6 --iterationTime 200
```

### Local results

Managed bytes per 100-row acknowledgement batch on macOS ARM64 with .NET 10.
MySQL already cached whole statements on the baseline branch. Its SQL measurement
is a cache hit. PostgreSQL caches the VALUES fragment and builds the qualified statement
for each call.

| Operation | Original PostgreSQL | Shared PostgreSQL | Shared MySQL |
| --- | ---: | ---: | ---: |
| Generate SQL | 66,400 B | 23,504 B | 0 B |
| Bind 500 parameters | 154,592 B | 136,352 B | 111,873 B |

## Database setup

Choose one provider. Setting `REMINDERS_BENCHMARK_MYSQL_CONNECTION_STRING` selects MySQL
for both BenchmarkDotNet storage benchmarks and the scheduler harness.

```bash
docker run -d --rm --name reminders-mysql -p 127.0.0.1:53306:3306 \
  -e MYSQL_DATABASE=bench -e MYSQL_USER=bench -e MYSQL_PASSWORD=localbench \
  -e MYSQL_RANDOM_ROOT_PASSWORD=yes mysql:8.4
export REMINDERS_BENCHMARK_MYSQL_CONNECTION_STRING='Server=127.0.0.1;Port=53306;Database=bench;User ID=bench;Password=localbench;SslMode=Disabled'
```

```bash
unset REMINDERS_BENCHMARK_MYSQL_CONNECTION_STRING
docker run -d --rm --name reminders-postgres -p 127.0.0.1:55432:5432 \
  -e POSTGRES_PASSWORD=localbench -e POSTGRES_DB=bench postgres:16-alpine
export REMINDERS_BENCHMARK_CONNECTION_STRING='Host=127.0.0.1;Port=55432;Database=bench;Username=postgres;Password=localbench;SSL Mode=Disable'
```

Wait for the server to accept connections. Stop the selected disposable container after
the run with `docker stop reminders-mysql` or `docker stop reminders-postgres`.

## Scheduler throughput

The harness freezes the clock and counts envelope sends. The timed region begins with
a fetch message and ends at a following scheduler mailbox query. Initialization,
population, reset and shutdown run outside the timer. This measures scheduler delivery,
excluding consumer acknowledgement and recovery latency.

```bash
dotnet "$bench/bin/Release/net10.0/Akka.Reminders.Benchmarks.dll" \
  --scheduler-throughput early-recurring 1000 5
```

Scenarios include `one-off`, `due-recurring`, `early-recurring` (due two seconds ahead) and
`recurring-retry` (attempt one with its successor present). The scheduler uses a fetch batch
of 1,000, commit chunks of 100, five seconds of slippage, a one-hour recurring interval
and a two-hour acknowledgement timeout. One warmup precedes the requested measured runs.
The JSON output counts driver activities with SQL text separately from scheduler calls.
`commandMs` sums the driver-reported durations of those activities.
This excludes protocol exchanges such as connection setup and transaction control that
the driver does not expose as SQL statements.

For a comparison, build the same harness against both provider revisions. Copy the
benchmark project file and scheduler harness into an isolated checkout of the baseline.
Leave `BatchConstructionBenchmarks.cs` in the new revision since it uses new internal helpers.

```bash
git worktree add --detach ../reminders-before 382e85214
cp "$bench"/{Akka.Reminders.Benchmarks.csproj,Program.cs,SchedulerThroughput.cs,SqlReminderBenchmarkBase.cs} \
  "../reminders-before/$bench/"
dotnet build "../reminders-before/$bench" -c Release
python3 "$bench/compare-scheduler.py" --dev ../reminders-before --fixed . \
  --counts 1000 --scenarios one-off early-recurring --rounds 2 --repeats 15 --output /tmp/reminders-comparison
```

The script checks every delivery and writes raw JSON, logs, revision identifiers and a
CSV summary. Each round reverses revision order. Omit the count and scenario options to run all four cases at 1,000, 5,000
and 25,000 reminders. Supply `--unfixed` to include a third checkout.

### Local scheduler results

Each case delivered 1,000 envelopes per run. Results below are medians in milliseconds
over two rounds of 15 measured runs per revision, with a warmup per process. The shared
revision ran first in one round and second in the other. The comparison used the same
harness against `382e85214` and the shared implementation, with MySQL 8.4 and PostgreSQL 16
running separately in Docker on macOS ARM64. Other tests and builds were stopped.

| Provider | Scenario | Before | Shared | Driver time before | Driver time shared | SQL commands in both |
| --- | --- | ---: | ---: | ---: | ---: | ---: |
| MySQL | One-off | 143.1 | 156.1 | 84.5 | 85.6 | 16 |
| MySQL | Early recurring | 351.1 | 373.3 | 238.9 | 258.2 | 37 |
| PostgreSQL | One-off | 82.9 | 99.9 | 55.7 | 67.1 | 16 |
| PostgreSQL | Early recurring | 277.3 | 226.5 | 211.6 | 171.7 | 37 |

PostgreSQL early recurring improved in both rounds. The other three cases changed
direction with run order. For example, MySQL early recurring went from 356 to 447 ms
when the shared revision ran first and from 326 to 309 ms when it ran second. Driver
time followed the same pattern. The host was under variable load, so the allocation
reductions do not establish a general throughput improvement.

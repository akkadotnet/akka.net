# Reminder storage benchmarks

Run the commands from the repository root. Use Release builds and dedicated disposable
databases. PostgreSQL setup truncates `reminders.scheduled_reminders`. MySQL setup creates
a uniquely named table and drops it at cleanup.

## SQL generation and parameter binding

The batch benchmarks generate acknowledgement SQL and separately bind five parameters
per row to a fresh command. They need no database server. Each provider runs with warm
caches at 1 row, 100 rows and its statement limit (200 rows for SQLite and 300 elsewhere).
The original PostgreSQL, SQL Server and SQLite cases preserve the interpolation loops
from before the refactor. Setup checks input counts and compares normalized SQL for
PostgreSQL and SQL Server. SQLite setup executes both the original CASE statement and
the current VALUES join against an in-memory table with their respective bindings.
SQL Server also captures the target update count in an
output parameter added during execution, outside the binding benchmark. MySQL already
cached complete statements on the baseline.

```bash
bench=src/contrib/reminders/Akka.Reminders.Benchmarks
dotnet build "$bench" -c Release
dotnet "$bench/bin/Release/net10.0/Akka.Reminders.Benchmarks.dll" \
  --filter '*BatchConstruction*' '*SqlitePagination*' --inProcess --warmupCount 3 --iterationCount 6 --iterationTime 200
```

### Original macOS results

Managed bytes per 100-row acknowledgement batch on macOS ARM64 with .NET 10, before
the parameter name refinements.
MySQL already cached whole statements on the baseline branch. Its SQL measurement
is a cache hit. PostgreSQL caches the VALUES fragment and builds the qualified statement
for each call.

| Operation | Original PostgreSQL | Shared PostgreSQL | Shared MySQL |
| --- | ---: | ---: | ---: |
| Generate SQL | 66,400 B | 23,504 B | 0 B |
| Bind 500 parameters | 154,592 B | 136,352 B | 111,873 B |

### Linux results for the shared providers

BenchmarkDotNet 0.15.8 on .NET 10.0.16, Linux x64, Ryzen 9 9900X, Release.
Each case used three warmups and six measured iterations targeting 200 ms.
The table shows the mean time and managed bytes per 100-row batch, including
500 parameters for binding. The shared code includes the compact parameter names
from `e932ade8a`. The original loops are embedded in the benchmark so each pair
uses the same runtime and driver.

| Operation | Original µs | Shared µs | Original bytes | Shared bytes |
| --- | ---: | ---: | ---: | ---: |
| PostgreSQL SQL generation | 5.12 | 0.57 | 66,400 | 21,504 |
| PostgreSQL binding | 16.18 | 8.13 | 154,592 | 119,552 |
| SQL Server SQL generation | 4.27 | 0.38 | 34,760 | 10,864 |
| SQL Server binding | 14.51 | 8.63 | 116,536 | 98,296 |
| SQLite SQL generation | 11.52 | 2.50 | 172,112 | 70,352 |
| SQLite binding | 12.86 | 6.91 | 79,616 | 61,376 |

MySQL reused the entire statement with zero managed allocations on cache hits.
Binding the same batch took 30.48 µs and allocated 111,872 bytes. There is no
uncached MySQL baseline in this comparison.

### SQLite entity pagination

`SqlitePaginationBenchmarks` seeds a private in-memory database with 1,000
readable reminders for one entity. Setup checks that skipping five and taking ten
returns keys 5 through 14 in order. The timed call includes opening the connection,
executing the query and deserializing the page. Run it on both checkouts using the
commands below.

| Revision | Mean | Allocated per page |
| --- | ---: | ---: |
| `bb9facb7d` | 2.225 ms | 709.43 KiB |
| Shared | 0.257 ms | 16.20 KiB |

Stopping once the page filled saved 97.7% of the managed allocation on this workload.
Server-backed providers may still transfer additional rows when closing the reader.

## Database setup

Choose one provider. Setting `REMINDERS_BENCHMARK_MYSQL_CONNECTION_STRING` selects MySQL
for both BenchmarkDotNet storage benchmarks and the scheduler harness.

```bash
docker run -d --rm --name reminders-mysql -p 127.0.0.1:53306:3306 \
  -e MYSQL_DATABASE=bench -e MYSQL_USER=bench -e MYSQL_PASSWORD=localbench \
  -e MYSQL_RANDOM_ROOT_PASSWORD=yes mysql:8.4
provider=mysql
export REMINDERS_BENCHMARK_MYSQL_CONNECTION_STRING='Server=127.0.0.1;Port=53306;Database=bench;User ID=bench;Password=localbench;SslMode=Disabled'
```

```bash
provider=postgresql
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
benchmark project file, scheduler harness and SQLite pagination benchmark into a separate
checkout of the baseline. The batch construction benchmarks use new internal helpers
and stay in the current checkout. Select one database above before running the comparison.

```bash
git worktree add --detach ../reminders-before bb9facb7d
cp "$bench"/{Akka.Reminders.Benchmarks.csproj,Program.cs,SchedulerThroughput.cs,SqlReminderBenchmarkBase.cs,SqlitePaginationBenchmarks.cs} \
  "../reminders-before/$bench/"
dotnet build "../reminders-before/$bench" -c Release
dotnet "../reminders-before/$bench/bin/Release/net10.0/Akka.Reminders.Benchmarks.dll" \
  --filter '*SqlitePagination*' --inProcess --warmupCount 3 --iterationCount 6 --iterationTime 200
python3 "$bench/compare-scheduler.py" --provider "$provider" --dev ../reminders-before --fixed . \
  --counts 1000 --scenarios one-off early-recurring --rounds 4 --repeats 15 \
  --output "/tmp/reminders-comparison-$provider"
```

`--provider` checks the environment before the harness resets any data. Each process
reports its actual provider and delivery count. Each round reverses revision order.
The script writes raw samples, logs, revision identifiers, per-round results in
`scheduler-comparison.csv` and pooled results in `scheduler-overall.csv`. Both CSVs
exclude warmups. Timings and operation counts are medians unless marked min or max.
Omit the count and scenario options for all four cases at 1,000, 5,000 and 25,000
reminders. Supply `--unfixed` to include a third checkout.

### Linux scheduler results

The comparison used the same harness on `bb9facb7d` (dev) and the shared providers
from `e932ade8a`, with the benchmark accessors added for SQL Server and SQLite.
PostgreSQL 16 and MySQL 8.4 ran in separate local Docker containers on the Linux
host described above. The harness tested one provider at a time.

Each time is the median of 60 timed runs across four alternating rounds of 15,
after one warmup per process. All 480 runs delivered 1,000 envelopes. Every one-off
run issued 16 measured SQL commands and every early recurring run issued 37.

| Provider | Scenario | dev ms | Shared ms | Change in time | Rounds faster on shared |
| --- | --- | ---: | ---: | ---: | ---: |
| PostgreSQL | One-off | 24.43 | 24.25 | −0.7% | 2 of 4 |
| PostgreSQL | Early recurring | 100.68 | 86.54 | −14.0% | 4 of 4 |
| MySQL | One-off | 48.64 | 49.08 | +0.9% | 1 of 4 |
| MySQL | Early recurring | 98.92 | 106.03 | +7.2% | 1 of 4 |

The PostgreSQL one-off slowdown seen on macOS did not reproduce here. Early
recurring delivery on PostgreSQL had a lower median in every round. On MySQL
the shared early recurring median ranged from 88.22 to 120.17 ms across rounds.

To check whether that MySQL slowdown persisted, a separate run used
`--provider mysql --scenarios early-recurring --counts 1000 --rounds 8 --repeats 15`
with a fresh output directory. Over 120 measured runs per revision the medians
were 107.84 ms on dev and 106.27 ms on shared (1.5% faster). Shared won five of
eight rounds. All 240 runs delivered 1,000 envelopes with 37 measured SQL commands.
The change in direction across experiments makes the MySQL result inconclusive.

### Original macOS scheduler results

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

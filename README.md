# NativeOrchestrator

A saga orchestrator for long-running work, built on the .NET Generic Host. It is a central service: it calls external
systems, polls them until they finish, and compensates the steps that succeeded (and the one that was interrupted) when
a later one fails, the saga is cancelled or something times out. Every state
change is saved to a database, so a saga can run for days and survive restarts and deployments.

- **Base classes** for sagas and steps (plain, polling, HTTP), with a typed data object per saga.
- **Durable polling, retries and timeouts.** Nothing waits in memory: a saga that polls every hour for two days is a
  database row with a due time.
- **Storage that doesn't depend on the database:** the engine depends on two interfaces, implemented on EF Core (any
  relational provider), with SQL Server 2025 as the shipped provider.
- **Built-in .NET first:** Generic Host, `BackgroundService`, options with validation, `TimeProvider`,
  System.Text.Json source generation, `IHttpClientFactory`, `[LoggerMessage]`, `Meter` and `ActivitySource`, health
  checks, EF Core and Microsoft.Extensions.Http.Resilience.

## Projects

| Project | Kind | What it holds |
| --- | --- | --- |
| `src/NativeOrchestrator.Core` | class library | Base classes (`Saga<TData>`, `SagaStep<TData>`, `PollingSagaStep<TData, TOperation>`, `HttpSagaStep<TData>`, `HttpPollingSagaStep<TData>`), the engine, the worker, `ISagaClient`, options, retry and backoff policies, scheduling, maintenance, and the store contracts (`ISagaRepository`, `ISagaWorkQueue`, `ISagaMaintenanceStore`, `SagaRecord`). No database code. |
| `src/NativeOrchestrator.Api` | class library | The HTTP API: `AddApi()` and `MapSagaEndpoints()`, which start, read and cancel sagas. |
| `src/NativeOrchestrator.Data.SqlServer` | class library | The SQL Server store: `UseSqlServer(...)`, its health check, the database script and a locking claim query. Built on EF Core, which stays internal. |
| `src/NativeOrchestrator.Data.InMemory` | class library | `UseInMemoryStore()`: a store in memory, for tests and local experiments. |
| `src/NativeOrchestrator.SampleApp` | ASP.NET Core app | The orchestrator service, an example host of the libraries: HTTP API, worker, the scheduled `client` saga and `IApiManagementService`, simulated in memory. |
| `tests/NativeOrchestrator.Core.Tests` | xUnit v3 | Engine, polling, retries, compensation, options and worker, on a fake clock. |
| `tests/NativeOrchestrator.Api.Tests` | xUnit v3 | The endpoints over HTTP, on an in-process test server with the in-memory store. |
| `tests/NativeOrchestrator.Data.SqlServer.Tests` | xUnit v3 | The store contract and the engine against SQL Server in a Testcontainers container. |
| `tests/NativeOrchestrator.SampleApp.Tests` | xUnit v3 | The app end to end with `WebApplicationFactory`: API, worker, SQL Server (Testcontainers), and startup validation. |

`tests/Shared` holds the store contract tests and test helpers, compiled into the Core and SQL Server test projects.

**Interactive docs:** open [`docs/index.html`](docs/index.html) in a browser for the design principles, workflows,
activity diagrams, the class dependency tree and an example for every feature.

## Run it locally

You need the .NET 11 SDK (see the repository's `global.json`) and Docker.

```sh
cd NativeOrchestrator
docker compose up -d --wait               # SQL Server 2025 on localhost:1433

# Once: create the database, then its objects
docker compose exec -T sqlserver /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P 'NativeOrchestrator!2026' -C -b -Q "CREATE DATABASE NativeOrchestrator"
docker compose exec -T sqlserver /opt/mssql-tools18/bin/sqlcmd -S localhost -U sa -P 'NativeOrchestrator!2026' -C -b -d NativeOrchestrator -i /scripts/saga.sql

dotnet run --project src/NativeOrchestrator.SampleApp
```

In VS Code, F5 does all of this. The app listens on `http://localhost:5080`. Send the requests in
[`NativeOrchestrator.SampleApp.http`](src/NativeOrchestrator.SampleApp/NativeOrchestrator.SampleApp.http) (VS Code REST Client or Visual
Studio): one per scenario, each with its status request. The `client` saga also starts by itself every 5 minutes. Its two
operations go to `ApiManagementService`, which keeps them in memory and finishes each after a random delay of up to 20
seconds (`ApiManagement:MaxDuration`).

### HTTP API

`NativeOrchestrator.Api` adds these endpoints to any ASP.NET Core app:

```csharp
builder.Services.AddProblemDetails();
builder.Services.AddSagaOrchestrator(configuration.GetSection("SagaOrchestrator"))
  // sagas and a store
  .AddApi();

var app = builder.Build();
app.MapSagaEndpoints();
```

The endpoints are **open to anyone** unless you secure them. `MapSagaEndpoints` returns the `/sagas` route group, so
conventions apply to all four: `app.MapSagaEndpoints().RequireAuthorization()` (with authentication and authorization
set up by the host). Status URLs are the request's path base plus `/sagas/{id}`, so map the endpoints on the
application, not inside another group. Call it once: the endpoint names are unique. Without `AddApi()` it fails at startup.
Exception handling, problem details and health checks stay with the host.

The endpoints (the `/health/...` endpoints are the app's own):

| Request | Answer |
| --- | --- |
| `POST /sagas/{sagaType}` with `{ "data": {...}, "correlationId": "..." }` | `202` with `{ sagaId, created, outcome, statusUrl }`. The same correlation ID returns the existing saga (`created: false`, `outcome: "Duplicate"`). For a single-instance saga that is already active (or failed), `409` with that saga (`outcome: "AlreadyRunning"`). `400` for invalid data, `404` for an unknown type. |
| `GET /sagas/{id}` | The saga: status, current step, data, steps (with checks and errors), failure. |
| `GET /sagas/{id}/history` | Its history, oldest first. |
| `POST /sagas/{id}/cancel` | `202` (requested), `409` (finished, skipped or already compensating), `404`. |
| `GET /health/live` | Liveness: `200 Healthy` while the process answers. It checks nothing, so a database outage doesn't restart the instance. |
| `GET /health/ready` | Readiness: `200 Healthy` when the saga database can be reached, `503 Unhealthy` when it can't. |

## How it works

```
 POST /sagas/{type} ─► ISagaClient ─► store: new row (Pending, due now) ─► wakes the local worker

 SagaWorker (every instance, up to MaxConcurrency sagas at once)
   ┌──────────────────────────────────────────────────────────────────────────────┐
   │ 1. ClaimDue: lease due sagas (UPDLOCK, READPAST on SQL Server)               │
   │ 2. SagaEngine: run steps until one must wait; save after each step           │
   │    (LeaseKeeper renews the lease meanwhile)                                  │
   │ 3. Final save: status, NextRunAtUtc, history; release the lease              │
   └──────────────────────────────────────────────────────────────────────────────┘
```

**Saga states**

```
Pending ─► Running ⇄ Waiting ─► Completed
              │
              ├─ step failed / step timed out / saga timed out / cancelled
              ▼
        Compensating ─► Compensated          (the interrupted step, then every succeeded step undone, latest first)
              └───────► Failed               (a compensation failed after its retries: needs manual action)

Skipped    (a scheduled occurrence blocked by a single-instance saga: stored, never run)
```

**A step's run** (`SagaStepExecutor`):

| The step... | Then |
| --- | --- |
| returns `StepResult.Success()` | Saved; the next step runs in the same run. |
| returns `StepResult.Poll(delay?)` | Saved as `Waiting`, due after the polling delay (or `delay`, capped at `MaxDelay`). |
| throws (transient) | `IRetryPolicy` decides: due again after a backoff, or the step fails after `MaxAttempts`. |
| returns `StepResult.Failure(...)` or throws `StepFailedException` | Fails without retries. |
| runs past `StepOptions.Timeout` (measured from its first start) | Is `Interrupted`, and the saga fails as `StepTimedOut`. With `ContinueOnError` it is `Failed` instead. |

A failed step compensates the saga, unless it has `ContinueOnError`. Compensations are retried with
`CompensationRetry`. If one still fails, the rest still run and the saga ends `Failed`.

**The interrupted step.** A step can be stopped while it is in progress: the saga is cancelled or exceeds `MaxDuration`,
or the step times out. Its work may still be running in the external system, or may have finished without the saga
recording it, for example when a cancellation drops the run that was executing it. That step becomes `Interrupted` and is
compensated first, with `CompensateInterruptedAsync` instead of `CompensateAsync`, then the succeeded steps, latest
first. `CompensateInterruptedAsync` does nothing by default. A `PollingSagaStep` calls `CancelOperationAsync` with the
saved operation, or does nothing if the operation wasn't saved yet. The step then ends `Compensated` (its `Error` keeps
why it was interrupted) or `CompensationFailed`. A step that fails on its own (`StepResult.Failure`, a failed check,
retries used up) isn't compensated.

**Guarantees.** A saga runs on one instance at a time: a lease plus a version check on every save. Cancellation bumps the
version, so a run that is in progress can't overwrite it. Steps run **at least once**: if an instance dies after calling an
external system but before saving, the step runs again. So every step gets `context.IdempotencyKey`
(`{sagaId}:{step}`, or `...:compensate`), and the HTTP base classes send it as an `Idempotency-Key` header.

## Writing a saga

```csharp
public sealed class ClientSaga : Saga<ClientSagaData>
{
  protected override void Configure(ISagaBuilder<ClientSagaData> saga) => saga
    .Step<ProvisionClientStep>()                                                 // PollingSagaStep, compensates by reverting
    .Step<SynchronizeClientStep>(configure: step => step.Timeout = TimeSpan.FromHours(6)); // compensates by reverting

  protected override string? Validate(ClientSagaData data) =>
    string.IsNullOrWhiteSpace(data.RunName) ? "runName is required." : null;
}
```

```csharp
builder.Services.AddSagaOrchestrator(configuration.GetSection("SagaOrchestrator"))
  .AddSaga<ClientSaga, ClientSagaData>("client")
  .UseSqlServer(configuration.GetSection("SagaOrchestrator:SqlServer"),
    sql => sql.ConnectionString = configuration.GetConnectionString("Sagas")!)
  .ConfigureSerializer(json => json.TypeInfoResolverChain.Insert(0, AppJsonContext.Default));
```

Steps are created from DI on each run, so they take services in their constructors. Step and saga names are stored with
every saga and are configuration keys, so keep them stable once sagas are running (defaults: the class name without its
`Step` or `Saga` suffix). Changes to `context.Data` are saved when a step succeeds or polls, and dropped when it fails.

To allow only one active saga of a type at a time (for example a nightly sync that must not overlap itself), set
`SingleInstance`: in code (`AddSaga<...>("name", saga => saga.SingleInstance = true)`) or in configuration
(`Sagas:{name}:SingleInstance`). While one is pending, running, waiting or compensating, a start returns it with
`SagaStartOutcome.AlreadyRunning` and the new data is not used. Once it completes or compensates, the next start creates
a new saga. A saga that ends `Failed` (a compensation failed) keeps blocking by default, because it needs manual action
first. After fixing what it left behind, release it in SQL:
`UPDATE saga.Sagas SET ActiveInstanceKey = NULL WHERE Id = '<saga id>' AND Status = 'Failed'`. To let the next saga
start as soon as one fails instead, set `FailedBlocksNewStarts` to `false` (in code or as
`Sagas:{name}:FailedBlocksNewStarts`); it is read when the saga finishes. The store enforces all this with a unique key,
so it holds across instances and concurrent starts. A repeated correlation ID is checked first and still returns
`Duplicate`. `SingleInstance` applies to sagas started after it changes. In the app, `client` is
single-instance with `FailedBlocksNewStarts` off, so a failed run doesn't stop the next scheduled one.

| Base class | Use it for | You implement |
| --- | --- | --- |
| `SagaStep<TData>` | Anything | `ExecuteAsync`, and `CompensateAsync` if the step can be undone; `CompensateInterruptedAsync` if an interrupted run leaves something behind |
| `PollingSagaStep<TData, TOperation>` | Start an operation, then poll it | `StartAsync` (returns the operation, which is saved), `CheckAsync`; optionally `CancelOperationAsync` |
| `HttpSagaStep<TData>` | One HTTP call | `ClientName`, `ExecuteAsync` using `SendAsync` |
| `HttpPollingSagaStep<TData>` | HTTP `202` + `Location` polling | `ClientName`, `CreateStartRequest`, `ReadStatusAsync`; optionally `CreateCancelRequest` |

The HTTP base classes treat `408`, `429` and `5xx` as transient (retried) and other `4xx` as permanent failures.
`202` keeps polling and honours `Retry-After`. `HttpPollingSagaStep` sends the request from `CreateCancelRequest` (none
by default; for example a `DELETE` to the status URL) when the step is interrupted, with the `...:compensate`
idempotency key; `404` and `410` count as cancelled.

## Scheduling

A saga can also start on a CRON schedule, declared at setup:

```csharp
.AddSaga<ClientSaga, ClientSagaData>("client", saga => saga.SingleInstance = true)
.AddSchedule("client-every-5-minutes", "client", "*/5 * * * *", occurrence => new ClientSagaData
{
  RunName = $"client-{occurrence.ScheduledAtUtc:yyyyMMdd-HHmm}",
  ScheduledAtUtc = occurrence.ScheduledAtUtc,
}, schedule => schedule.TimeZone = "Europe/Lisbon")
```

The expression has five fields (`minute hour day-of-month month day-of-week`), or six with seconds first. Fields take
`*`, values, lists, ranges and steps (`*/15`, `1-5`, `0-30/10`); months and days also take names (`JAN`, `MON-FRI`).
Macros: `@yearly`, `@monthly`, `@weekly`, `@daily`, `@hourly`. When both day fields are restricted, either one matches,
as in standard cron. The data factory gets the occurrence (`ScheduleName`, `ScheduledAtUtc`), and the data still goes
through the saga's `Validate`.

| Case | What happens |
| --- | --- |
| An occurrence is due | Every instance with the worker enabled tries to start it, with the correlation ID `schedule:{name}:{yyyyMMddTHHmmssZ}`. The correlation index lets exactly one create the saga. |
| The app was down when an occurrence was due | On startup, only the latest missed occurrence starts, and only if it's within `MisfireThreshold` (default 1 hour). Older ones are skipped, never backfilled. |
| The saga is `SingleInstance` and one is still active | The occurrence is skipped, not queued: it is logged and stored as a `Skipped` saga with the occurrence's correlation ID, so no instance starts it later. If storing it fails, only that is tried again, every `ScanInterval`, while it's within the threshold. |
| The store is unavailable | The occurrence is tried again every `ScanInterval` while it's within the threshold. |
| The factory throws or `Validate` rejects the data | The occurrence is skipped and logged; it isn't retried. |
| A daylight-saving change skips the time | It runs when the clocks change. |
| A daylight-saving change repeats the time | It runs once, the first time (an every-15-minutes schedule doesn't run in the repeated hour). |
| `Enabled: false` | Nothing starts. When it's turned back on, missed occurrences don't catch up. |

Nothing is stored for the schedule itself, so there is no extra table. The scheduler reads its options at every wake-up
(at least once a minute), so changing `Schedules:{name}` in configuration applies without a restart. An invalid
expression or time zone, an unknown saga or the wrong data type fails at startup. In the app, `client-every-5-minutes`
starts `client` every 5 minutes. Its operations can take hours, so while one run is active the occurrences are skipped.

## Maintenance

`AddMaintenance` deletes old finished sagas on a CRON schedule, with their steps and history, so the tables don't grow
without limit:

```csharp
.AddMaintenance(retentionDays: 30)                       // every day at 03:00 UTC
.AddMaintenance(30, "0 2 * * SUN", maintenance =>        // or another schedule and options
{
  maintenance.TimeZone = "Europe/Lisbon";
  maintenance.IncludeFailed = true;
})
```

| What | Rule |
| --- | --- |
| Deleted | Sagas whose status is `Completed`, `Compensated` or `Skipped` (and `Failed` with `IncludeFailed`) and that finished (`CompletedAtUtc`) more than `RetentionDays` ago, with their `SagaSteps` and `SagaHistory` rows. Age counts from when a saga finished, so one that ran for 40 days and finished yesterday is kept. |
| Never deleted | Active sagas, however old (`Pending`, `Running`, `Waiting`, `Compensating`); a leased saga; a `Failed` saga that still holds its single-instance key (it blocks new starts on purpose). |
| One instance per occurrence | Every instance with the worker enabled runs the schedule, but an occurrence runs only on the instance that leases it: one row per task in `saga.MaintenanceLeases`, taken with a single conditional `UPDATE`. When it finishes, the occurrence is recorded as completed, so an instance that wakes later skips it. |
| An instance stops mid-purge | Its lease expires (`LeaseDuration`, renewed after every batch) and another instance runs the occurrence again while it's within `MisfireThreshold`. The purge is idempotent, so a partial run is harmless. |
| An error | The lease is released and the occurrence is tried again at the next check (at most a minute later) while it's within the threshold. |
| Next to running workers | Each batch of `BatchSize` sagas is its own short transaction. On SQL Server it takes only finished, unleased rows with `UPDLOCK, READPAST, ROWLOCK` (it skips what a worker has locked, never waits for it), deletes history and steps in chunks below the lock-escalation threshold, and runs with `DEADLOCK_PRIORITY LOW`, so a worker never loses a deadlock to it. An index on `CompletedAtUtc` keeps it from scanning the table. |

Validation at startup checks `RetentionDays` (at least 1), the expression, time zone, `BatchSize` (1 to 4000) and the
other options, and that the store implements `ISagaMaintenanceStore` (the SQL Server and in-memory stores do). The
retention must also be longer than every schedule's `MisfireThreshold`; otherwise a late instance could start a purged
occurrence again. After a purge, a start with the correlation ID of a purged saga creates a new saga.

## Configuration

Options are bound from configuration and validated at startup. Each level overrides the one before it: defaults, then
`SagaDefaults`, then the saga's code, then `Sagas:{name}`. For steps and schedules, configuration wins over code.

```jsonc
"SagaOrchestrator": {
  "WorkerEnabled": true, "MaxConcurrency": 16, "ScanInterval": "00:00:05",
  "LeaseDuration": "00:05:00", "LeaseRenewalInterval": "00:01:00",
  "SqlServer": { "CommandTimeout": "00:00:30", "MaxRetryCount": 6, "UseLockingClaim": true },
  "SagaDefaults": {                            // SagaOptions for every saga
    "MaxDuration": "7.00:00:00", "StepTimeout": "1.00:00:00", "ExecutionTimeout": "00:02:00",
    "Retry":   { "MaxAttempts": 8, "InitialDelay": "00:00:10", "MaxDelay": "00:15:00", "Multiplier": 2, "UseJitter": true },
    "Polling": { "InitialDelay": "00:00:30", "MaxDelay": "00:10:00", "Multiplier": 1.5 },
    "CompensationRetry": { "MaxAttempts": 10 }
  },
  "Sagas": {
    "client": {                                // SagaOptions for one saga
      "MaxDuration": "1.00:00:00", "StepTimeout": "06:00:00", "SingleInstance": true, "FailedBlocksNewStarts": false,
      "Steps": { "SynchronizeClient": { "Timeout": "06:00:00", "Polling": { "InitialDelay": "00:01:00", "MaxDelay": "00:15:00" } } }
    }
  },
  "Schedules": {
    "client-every-5-minutes": {                // SagaScheduleOptions for one schedule; configuration overrides code
      "Cron": "*/5 * * * *", "TimeZone": "UTC", "Enabled": true, "MisfireThreshold": "01:00:00"
    }
  },
  "Maintenance": {                             // SagaMaintenanceOptions, with AddMaintenance; configuration overrides code
    "RetentionDays": 30, "Cron": "0 3 * * *", "TimeZone": "UTC", "Enabled": true, "IncludeFailed": false,
    "MisfireThreshold": "01:00:00", "BatchSize": 500, "BatchDelay": "00:00:00.100", "LeaseDuration": "00:05:00"
  }
}
```

## Customising

| To change | Do this |
| --- | --- |
| Which steps run | `Configure` on your `Saga<TData>` |
| Behaviour after completion or failure | Override `OnCompletedAsync` / `OnFailedAsync` |
| Input validation | Override `Validate` |
| Which exceptions are retried | `UseRetryPolicy<T>()` with your `IRetryPolicy` |
| Delay curve | `UseBackoffStrategy<T>()` with your `IBackoffStrategy` |
| Serialization | `ConfigureSerializer(...)` or `UseSerializer<T>()` |
| Events (publish, alert) | `AddObserver<T>()` with an `ISagaLifecycleObserver` |
| Storage | `UseSqlServer(...)`, `UseInMemoryStore()`, or `UseStore<T>()` with a class implementing `ISagaRepository` and `ISagaWorkQueue` (and `ISagaMaintenanceStore`, for `AddMaintenance`) |
| How SQL Server claims sagas | `UseLockingClaim` in the SQL Server options |
| Clock | Register a `TimeProvider` |

A new store goes in its own `NativeOrchestrator.Data.{Provider}` project, which references Core only and uses
whatever data access suits the database: EF Core isn't required. It must pass `SagaStoreContractTests`: derive a test
class from it, as the in-memory and SQL Server tests do. A store that supports maintenance also implements
`ISagaMaintenanceStore` and passes `SagaMaintenanceStoreContractTests`.
`SagaRecord` and `StepRecord` have private setters, because only the engine changes them. A store that doesn't use EF
Core rebuilds them from its rows with `SagaRecord.Restore(...)` and `StepRecord.Restore(...)`, and calls
`saga.IncrementVersion()` after a successful save. `saga.RequestCancellation(nowUtc)` applies the cancellation rules
for a store that changes sagas in memory.

## SQL Server store

The store targets **SQL Server 2025** (or Azure SQL): EF Core runs at compatibility level 170, and saga data
(`DataJson`, always a JSON object) uses the native `json` column type. Step state (`StateJson`) stays `nvarchar(max)`,
because it can be a top-level scalar such as a string operation ID, which `json` rejects. Older SQL Server versions
aren't supported.

Four tables in the `saga` schema: `Sagas` (one row per saga, with the lease and an `int` version), `SagaSteps`,
`SagaHistory` (append-only) and `MaintenanceLeases` (one row per maintenance task). A unique index on
`(SagaType, CorrelationId)` makes starts idempotent, and a filtered unique index on `ActiveInstanceKey` (set while a
single-instance saga is active or failed) allows one at a time. An index on `(Status, NextRunAtUtc)` serves the claim
query, and one on `CompletedAtUtc` the maintenance purge.

The library never creates or changes the database. Create it separately, then run
[`Scripts/saga.sql`](src/NativeOrchestrator.Data.SqlServer/Scripts/saga.sql) in it before starting the app:

```sh
sqlcmd -S <server> -d <database> -b -i src/NativeOrchestrator.Data.SqlServer/Scripts/saga.sql
```

The script creates the schema, tables and indexes in one transaction. It creates only what is missing and never alters
an existing object, so it is safe to run again, but a later change to an existing table needs its own `ALTER` script.
The app's login only needs to read and write: `GRANT SELECT, INSERT, UPDATE, DELETE ON SCHEMA::saga TO <user>`.

`AddHealthChecks().AddSqlServerSagaStore(tags: ["ready"])` checks that the database can be reached. Map it on a
readiness endpoint only, as the app does (`/health/ready` takes the checks tagged `ready`; `/health/live` takes none):
when the database is down, an instance should stop taking HTTP traffic, not be restarted, and its worker keeps retrying
claims after `ScanInterval` on its own. Use `/health/live` for liveness and startup probes. By default the
store claims with `UPDLOCK, READPAST`, so instances never claim the same saga.
`UseLockingClaim: false` uses the provider-neutral `ExecuteUpdate` claim. Under contention, that claim can hand a saga
to two instances; the lease token on save rejects the second.

## Resilience

There are two layers:

| Layer | Handles | Built on |
| --- | --- | --- |
| In-call (seconds) | Timeouts, short retries, circuit breaker on each HTTP call | `Microsoft.Extensions.Http.Resilience`: `AddStandardResilienceHandler()` on each named client, configured from `Resilience` |
| Saga (minutes to days) | Retrying a failed step later, polling, timeouts, compensation | The engine (`IRetryPolicy`, `IBackoffStrategy`), saved in the database |

EF Core retries transient SQL errors on its own (`MaxRetryCount`).

Microsoft's resilience package is built on Polly (`Polly.Core` 8.4.2, transitively). `Directory.Build.targets` fails the
build if a project references Polly directly, or if a Polly version above `MaxAllowedPollyVersion` (8.4.2, in
`Directory.Build.props`) is resolved. Review the licence before raising it.

## Observability

- **Logs:** source-generated (`SagaLog`), with saga ID, type and step.
- **Traces:** an `ActivitySource` named `SagaOrchestrator`, one span per run (`saga.run`) and per maintenance run
  (`saga.maintenance`).
- **Metrics:** a `Meter` named `SagaOrchestrator` with `sagaorchestrator.steps`, `sagaorchestrator.step.duration`,
  `sagaorchestrator.sagas.finished`, `sagaorchestrator.schedule.occurrences` and `sagaorchestrator.maintenance.purged`.
- **History:** a per-saga timeline, read with `ISagaClient.GetHistoryAsync` or `GET /sagas/{id}/history`.

## Development

```sh
scripts/test-in-container.sh                          # build, every test and the format check in the .NET SDK container
dotnet build NativeOrchestrator.slnx
dotnet test --solution NativeOrchestrator.slnx        # SQL Server and app tests need Docker; without it they're skipped
dotnet format whitespace NativeOrchestrator.slnx --verify-no-changes
```

`scripts/test-in-container.sh` is the check that counts before a change is finished (Git Bash, WSL, macOS or Linux; it
needs Docker). It copies the repository into `mcr.microsoft.com/dotnet/sdk:11.0` without `bin`/`obj` and mounts the
Docker socket for Testcontainers, so the result doesn't depend on the host. On Windows with Smart App Control, freshly
built DLLs can be blocked on the host; in the container they aren't.

Package versions are central (`Directory.Packages.props`). Warnings are errors.

## Limits and next steps

- Steps run in sequence; parallel branches and waiting for external events (webhooks) aren't built yet.
- Polling checks stay in history only as counts; the first wait is recorded, not each check.
- Without `AddMaintenance`, finished sagas and their history are kept forever. Maintenance deletes them; it doesn't
  archive them. Schedules add a saga row per occurrence, including the skipped ones.
- A skipped occurrence can still be started by another instance before its `Skipped` row is stored: if the blocking saga
  finishes in that time, or the instance stops before storing it.
- When upgrading, instances of the previous version can't read `Skipped` sagas.
- Renaming or removing a step breaks compensation of sagas already past it; version saga definitions before changing
  them.

# AGENTS.md

Guidance for engineers and coding agents working on NativeOrchestrator. Read it before changing code. The
[README](README.md) explains how to use the library and how it works. This file records **why** it is built this way,
the rules that keep it correct, and what is left to do.

## What this is

A central orchestrator service for **long-running sagas**. It calls external systems, polls them until their work
finishes, and compensates the steps that succeeded when a later one fails. It is built on the .NET Generic Host, with no
workflow engine (no Durable Task, MassTransit or Temporal).

### Requirements it was built to

| #   | Requirement                                                                 | How it is met                                                                                                                                                                                                                                                                                                                           |
| --- | --------------------------------------------------------------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| 1   | Prioritise built-in .NET capabilities                                       | Generic Host, `BackgroundService`, options + validation, DI, `TimeProvider`, System.Text.Json source generation, `IHttpClientFactory`, `[LoggerMessage]`, `Meter`/`ActivitySource`, health checks, EF Core, `Microsoft.Extensions.Http.Resilience`, central package management. Third-party code only in tests (xUnit, Testcontainers). |
| 2   | Saga storage that doesn't depend on the database; implemented on SQL Server | The engine depends only on `ISagaRepository` + `ISagaWorkQueue`, defined in Core. Each provider is its own project: `NativeOrchestrator.Data.SqlServer` (built on EF Core, with a database script and a locking claim) and `NativeOrchestrator.Data.InMemory` (tests). A provider picks its own data access; EF Core isn't required.           |
| 3   | Sagas longer than 12 hours                                                  | Nothing waits in memory. Each saga is a database row with a due time (`NextRunAtUtc`); polls, retries and timeouts are stored, so they survive restarts. Tested to 26 hours in-memory and 14 hours on SQL Server, on a fake clock.                                                                                                      |
| 4   | Polling to see whether an activity has finished                             | `PollingSagaStep<TData, TOperation>` (start once, then check) and `HttpPollingSagaStep<TData>` (HTTP `202` + `Location`, honouring `Retry-After`), with `PollingOptions` backoff and a step timeout.                                                                                                                                    |
| 5   | SOLID and the options pattern                                               | Small single-purpose classes (claim, run steps, compensate, keep the lease, store). Extension through new classes and interfaces, not edits. Every setting is an options class, bound from configuration and validated at startup.                                                                                                      |
| 6   | Base classes with many concrete classes                                     | `Saga<TData>`, `SagaStep<TData>`, `PollingSagaStep`, `HttpSagaStep`, `HttpPollingSagaStep`. The app's `ClientSaga` has two `PollingSagaStep`s that call `IApiManagementService`.                                                                                                                                                                                          |
| 7   | Customisable                                                                | Hooks on `Saga<TData>`; replaceable `IRetryPolicy`, `IBackoffStrategy`, `ISagaSerializer`, store and `TimeProvider`; `ISagaLifecycleObserver`; options per saga and per step.                                                                                                                                                           |
| 8   | Code in a folder called `NativeOrchestrator`                                | This folder, with its own solution. It is self-contained so it can move to its own repository.                                                                                                                                                                                                                                          |
| 9   | Base classes in a separate class library from the app                       | `NativeOrchestrator.Core` (plus `NativeOrchestrator.Api` and the `NativeOrchestrator.Data.*` providers) is separate from `NativeOrchestrator.SampleApp`.                                                                                                                                                                                                             |
| —   | Resilience with Microsoft's package, not Polly (Polly's licensing change)   | `AddStandardResilienceHandler()` from `Microsoft.Extensions.Http.Resilience`. A build guard caps Polly (see [Decisions](#decisions)).                                                                                                                                                                                                   |

## Decisions

Each line is a deliberate choice. Change one only on purpose, and update this table.

| Area                  | Decision                                                                                                                                                                                                                                                                                                                    | Why                                                                                                                                                                                                                                                    |
| --------------------- | --------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Solution              | Separate `NativeOrchestrator.slnx`; central package versions; warnings as errors; code style enforced in the build                                                                                                                                                                                                          | Independent of the Durable Functions pilot it started next to.                                                                                                                                                                                         |
| Hosting               | One ASP.NET Core process runs the HTTP API and the worker. `WorkerEnabled: false` turns the worker off.                                                                                                                                                                                                                     | Simplest to deploy. Any number of instances share the database.                                                                                                                                                                                        |
| HTTP API              | Its own library, `NativeOrchestrator.Api` (Core + the ASP.NET Core framework): `AddApi()` on the builder, `MapSagaEndpoints()` on the app, which returns the fixed `/sagas` route group. Mapping without `AddApi` throws. Status URLs are the path base plus `/sagas/{id}`. The API brings its own source-generated JSON; authorization, problem details and health checks stay with the host. | The libraries work like an SDK: a host adds the API in two lines, keeps control of security and app-wide behaviour, and Core stays web-free. |
| Health                | The app maps `/health/live` (no checks) and `/health/ready` (checks tagged `ready`: the saga store's connection check, `AddSqlServerSagaStore(tags: ["ready"])`). There is no `/health`. The worker isn't a health check. | A database outage takes instances out of the load balancer without restarting them; the worker retries claims on its own. A worker check would fail while every slot runs a long step, and a crashed `BackgroundService` stops the host anyway. |
| Triggers              | HTTP (`POST /sagas/{type}`) and CRON schedules declared at setup (`AddSchedule`).                                                                                                                                                                                                                                           | Agreed scope. Queue triggers are a possible follow-up.                                                                                                                                                                                                 |
| Persistence           | One project per provider, `NativeOrchestrator.Data.{Provider}`, referencing Core only. SQL Server uses EF Core internally: one short-lived `DbContext` per operation through `IDbContextFactory`. Only `UseSqlServer`, `SqlServerSagaStoreOptions` and the health check are public.                                         | Core stays database-agnostic. Each provider picks its own data access (EF Core, ADO.NET, Dapper), and consumers get only the packages of the provider they use. No connection stays open while a saga waits.                                           |
| In-memory store       | `NativeOrchestrator.Data.InMemory` (`UseInMemoryStore()`), outside Core. Core's tests reference it, never SQL Server.                                                                                                                                                                                                       | Core ships no store. Engine tests stay fast and need no database.                                                                                                                                                                                      |
| Persistence model     | `SagaRecord`/`StepRecord` live in Core. In SQL Server, leases are EF **shadow properties**, so Core's model has no store details. Enums are stored as strings; data and step state as JSON (data in a native `json` column on SQL Server).                                                                                  | Core stays free of persistence concerns. Rows are readable in SQL. JSON text works on every provider.                                                                                                                                                  |
| SQL Server version    | Targets SQL Server 2025 / Azure SQL: EF Core `UseCompatibilityLevel(170)`; `DataJson` is a native `json` column; `StateJson` stays `nvarchar(max)`. Local Docker and Testcontainers use `mssql/server:2025-latest`.                                                                                                         | The `json` type stores parsed, compressed documents (faster reads and writes, smaller rows) and lets EF Core use SQL Server 2025 SQL. Step state can be a bare scalar (a string operation ID), which `json` rejects. Older versions are not supported. |
| Record encapsulation  | `SagaRecord`/`StepRecord` have **private setters**; every state change is an internal method on the record (`Start`, `WaitUntil`, `BeginCompensation`, `Finish`, `step.Succeed`, `step.RecordCheck`…). Public: `Restore(...)` for stores, `IncrementVersion`, `RequestCancellation`.                                        | The rules for a status change live in one place. EF Core fills private setters; `Restore` lets a store without EF Core rebuild records. Options classes keep `set`: the options pattern mutates them.                                                  |
| Schema                | Fixed `saga` schema; tables `Sagas`, `SagaSteps`, `SagaHistory`, `MaintenanceLeases`; unique `(SagaType, CorrelationId)` (filtered for nulls on SQL Server); index `(Status, NextRunAtUtc)`                                                                                                                                                      | The script, the mapping and the raw SQL share one fixed schema name. |
| Database setup        | The database is created separately and set up with `Scripts/saga.sql`, hand-written and safe to run again. The app never creates or changes database objects. `SqlServerSchemaScriptTests` compares the script with the EF Core mapping, and every SQL Server test runs on a database the script created. | The database is managed outside the application, and the app's login needs no DDL rights. The test stops the script and the mapping drifting apart. |
| Single instance       | Opt-in `SingleInstance` (on for `client`, with `FailedBlocksNewStarts` off). The client sets `SagaRecord.ActiveInstanceKey` = saga type, unique where set. `SagaRun.Finish` clears it, but keeps it on `Failed` while `FailedBlocksNewStarts` (default on). A blocked start gets the holder as `AlreadyRunning`.                                   | The database enforces it across instances and racing starts. A failed saga needs manual action, so by default the next one waits until an operator clears the key.                                                                                     |
| Scheduling            | Stateless: each instance computes occurrences (own parser in Core) and starts the latest due one with correlation ID `schedule:{name}:{time}`. Missed ones start only within `MisfireThreshold` (1 h); One blocked by `SingleInstance` is skipped and stored as a `Skipped` saga with its correlation ID (`SkippedOccurrenceRecorder`); a failed record is retried, never the start.                                                                          | The correlation index already gives exactly-once starts across instances, so no table or lease, and a `Skipped` row stops a later instance starting a blocked occurrence. A parser in Core keeps runtime code free of third-party packages.                                                                                      |
| Maintenance           | `AddMaintenance(retentionDays, cron = "0 3 * * *")`: a `SagaMaintenanceService` (hosted, on every instance with the worker) runs internal `ISagaMaintenanceTask`s at each CRON occurrence; the first is `PurgeFinishedSagasTask`. Each task has a lease row (`saga.MaintenanceLeases`) taken with one conditional `UPDATE` that also records the last completed occurrence. The purge deletes finished sagas older than the retention (by `CompletedAtUtc`), never active or leased ones, and `Failed` only with `IncludeFailed` and never while they hold their `ActiveInstanceKey`. SQL Server deletes in batches (`UPDLOCK, READPAST, ROWLOCK`, children in chunks of 4000, `DEADLOCK_PRIORITY LOW`), `BatchSize` at most 4000. The store side is `ISagaMaintenanceStore`, separate from the other store interfaces. | Exactly one instance per occurrence without a distributed lock service, recovery by lease expiry, and no blocking of workers: the purge touches only rows workers don't, skips locked rows, takes locks in the save's order and stays below lock escalation. A separate interface keeps maintenance optional for a store. Retention must exceed every schedule's `MisfireThreshold`, or a purged occurrence could start again. |
| Execution model       | A saga advances in **runs**: claim → run steps until one must wait → save → release. It is saved after every step (checkpoint).                                                                                                                                                                                             | Long sagas without memory or threads held. A crash repeats at most one step.                                                                                                                                                                           |
| Delivery              | Steps run **at least once**. `context.IdempotencyKey` = `{sagaId:N}:{step}` (`:compensate` for compensation), stable across retries. The HTTP base classes send it as `Idempotency-Key`.                                                                                                                                    | Exactly-once isn't possible with external systems. The key lets them ignore repeats. (The first plan included the attempt number; it was dropped, because a key that changes on retry defeats deduplication.)                                          |
| Concurrency           | A **lease** (owner, token, expiry) for mutual exclusion, plus an `int Version` concurrency token on every save. A save needs the current token _and_ the version it read.                                                                                                                                                   | The lease stops two instances running the same saga. The version stops a stale save overwriting newer state.                                                                                                                                           |
| Lease renewal         | `LeaseKeeper` renews every `LeaseRenewalInterval`. If the lease is lost, it cancels the run token.                                                                                                                                                                                                                          | Steps can take longer than a lease.                                                                                                                                                                                                                    |
| Cancellation          | `RequestCancellationAsync` sets the flag, makes the saga due now **and bumps the version**, so a run in progress fails its next save and drops its work. The next run compensates.                                                                                                                                          | No lost cancellations, at the cost of possibly repeating one step (which is allowed).                                                                                                                                                                  |
| Claiming              | SQL Server default: CTE with `UPDLOCK, READPAST, ROWLOCK`. Provider-neutral fallback: `ExecuteUpdate ... WHERE Id IN (SELECT TOP n ...)`, which can double-claim under contention; the save's token check makes that safe.                                                                                                  | Many instances claim without blocking each other. Other providers still work.                                                                                                                                                                          |
| Failures              | An exception = transient (durable retry through `IRetryPolicy`). `StepResult.Failure` / `StepFailedException` = permanent. HTTP: `408`, `429`, `5xx` transient; other `4xx` permanent. A failed step compensates unless it has `ContinueOnError`.                                                                           | A clear, predictable split.                                                                                                                                                                                                                            |
| Compensation          | Steps that **succeeded** are compensated, latest first. A step stopped while in progress (saga cancelled or timed out, step timed out) is `Interrupted` and compensated first, with the separate `CompensateInterruptedAsync` (no-op by default; `PollingSagaStep` calls `CancelOperationAsync` with the saved operation). The current step without a record (its run was dropped by a cancellation) gets one and is interrupted too. A step that fails on its own (`StepFailed`) and a timed-out step with `ContinueOnError` are not compensated. A failed compensation is retried (`CompensationRetry`), then marked `CompensationFailed`. The others still run, and the saga ends `Failed` (manual action). An interrupted step ends `Compensated`, keeping why in `Error`. | The classic saga model, plus the step whose external work may still be running or may have finished unrecorded. A separate hook, because `CompensateAsync` assumes the step succeeded. A broken compensation is never retried forever. |
| Timeouts              | Step timeout measured from the step's **first** start; saga `MaxDuration` from the saga's start; both from stored times. A wait never goes past the step deadline. `ExecutionTimeout` bounds one call.                                                                                                                      | Restarts don't reset timeouts, and timeouts are detected on time.                                                                                                                                                                                      |
| Polling               | `CheckCount` drives backoff. `Retry-After` is honoured but capped at `MaxDelay`. History records only the first wait (`StepWaiting`), not each check.                                                                                                                                                                       | Bounded history for sagas that poll for days.                                                                                                                                                                                                          |
| Options               | Precedence: class defaults → `SagaDefaults` → the saga's code → `Sagas:{name}`. Steps: configuration → code → saga. Per-step values are nullable so the layers merge. Validated at startup (`ValidateOnStart`, `IValidateOptions`); invalid step options in code fail when the registry is built.                           | Operations can tune timeouts without a deployment, and bad configuration fails fast.                                                                                                                                                                   |
| Registration          | Saga and step names are explicit or default to the class name without `Saga`/`Step`. Duplicates and empty sagas fail at startup: the worker depends on `SagaRegistry`, which builds every saga.                                                                                                                             | Names are stored in rows and used as configuration keys.                                                                                                                                                                                               |
| Unknown saga type     | A claimed saga whose type isn't registered is put off by `UnknownSagaTypeRetryDelay`, not failed.                                                                                                                                                                                                                           | Safe during rolling deployments.                                                                                                                                                                                                                       |
| Engine errors         | An unexpected engine or store error keeps the lease, so the saga runs again once the lease expires. A concurrency conflict or shutdown releases it at once.                                                                                                                                                                 | A natural backoff for repeated failures; fast recovery otherwise.                                                                                                                                                                                      |
| Final save            | Not cancelled by shutdown. The store's command timeout bounds it.                                                                                                                                                                                                                                                           | Finished work isn't thrown away on shutdown.                                                                                                                                                                                                           |
| Hooks and observers   | `OnCompletedAsync`/`OnFailedAsync` and `ISagaLifecycleObserver` run **after** the save, at most once; exceptions are logged.                                                                                                                                                                                                | Notifications never block or corrupt saga state. For guaranteed delivery, read `SagaHistory` (or add an outbox).                                                                                                                                       |
| HTTP resilience       | Two layers: Microsoft's standard resilience handler per named client (seconds), and the engine's durable retries (minutes to days). POST is retried too, which is safe thanks to idempotency keys.                                                                                                                          | Short blips don't cost a saga retry; long outages don't hold calls open.                                                                                                                                                                               |
| Polly                 | No direct Polly references. `Directory.Build.targets` fails the build on a direct reference or a transitive Polly above `MaxAllowedPollyVersion` (8.4.2, from `Microsoft.Extensions.Resilience` 11.0.1).                                                                                                                    | The user's licensing concern. Microsoft's package still depends on Polly.Core, so the guard makes any upgrade a conscious decision.                                                                                                                    |
| Serialization         | System.Text.Json, web defaults, source-generated contexts first (`ConfigureSerializer`), reflection as fallback.                                                                                                                                                                                                            | Fast and trimming-friendly.                                                                                                                                                                                                                            |
| Namespaces            | Flat per project: `NativeOrchestrator` (Core public API, and every provider's and the API's `Use…`/`Add…`/`Map…` extensions), `NativeOrchestrator.Api` (API bodies), `NativeOrchestrator.Data.SqlServer`, `NativeOrchestrator.Data.InMemory`; DI extensions in `Microsoft.Extensions.DependencyInjection` / `NativeOrchestrator`. Core folders group by scope (Sagas, Steps, Leasing…). | One `using` for consumers.                                                                                                                                                                                                                             |
| Saga hooks visibility | `Configure`, `Validate`, `OnCompletedAsync`, `OnFailedAsync` are `protected`; the runtime calls them through `internal Invoke*` wrappers.                                                                                                                                                                                   | `protected internal` breaks overrides in assemblies that see internals (the tests).                                                                                                                                                                    |
| Tests                 | xUnit v3 on Microsoft.Testing.Platform. Engine tests on `FakeTimeProvider` with no worker (`SagaTestHost` jumps the clock). Store contract tests shared by every store. SQL Server through **Testcontainers**, skipped with a reason when Docker isn't available. App tests run the real `Program` with `WebApplicationFactory`, the worker and SQL Server, in real time with short delays. The required run is in the .NET SDK container (`scripts/test-in-container.sh`). | Fast, deterministic tests for multi-day sagas, the real database for the store, and one end-to-end check of the host. The container makes the result independent of the host: Windows Smart App Control blocked freshly built DLLs on the host, so tests couldn't run there. |

## Layout

```
NativeOrchestrator.slnx
global.json                    # .NET 11 SDK; Microsoft.Testing.Platform for dotnet test
nuget.config                   # nuget.org as the only package source
Directory.Build.props          # net11.0, nullable, warnings as errors, code style in build, XML docs for libraries
Directory.Build.targets        # Polly guard
Directory.Packages.props       # every package version
compose.yaml                   # local SQL Server 2025
scripts/test-in-container.sh   # build, test and format check in the .NET SDK container (the required check)
docs/index.html                # interactive docs (rule 12): principles, workflows, diagrams, dependencies, examples
src/
  NativeOrchestrator.Core/                  # no database or ASP.NET Core dependency
    Sagas/               Saga, SagaContext, ISagaBuilder, SagaOptions, statuses, SagaFailure
    Steps/               SagaStep, StepContext, StepResult, StepOptions, StepStatus, SagaStepExecutor, StepInvoker
      Polling/           PollingSagaStep, PollResult, PollState, PollingOptions
      Http/              HttpSagaStep, HttpPollingSagaStep, HttpPollingOperation, SagaHttp
    Compensation/        CompensationRunner
    Retries/             IRetryPolicy, DefaultRetryPolicy, IBackoffStrategy, ExponentialBackoffStrategy, RetryOptions
    Leasing/             LeaseKeeper, SagaLease, ClaimedSaga, SagaClaimRequest
    Running/             SagaWorker, SagaEngine, SagaRun, SagaWorkSignal
    Storage/             ISagaRepository, ISagaWorkQueue, ISagaMaintenanceStore, SagaRecord, StepRecord, history, exceptions
    Client/              ISagaClient, SagaClient, SagaStartResult, SagaSnapshot, UnknownSagaTypeException
    Registry/            SagaRegistration, SagaRegistry, SagaRuntime (AddSaga registrations to runnable sagas)
    Scheduling/          CronExpression, SagaScheduler, SagaScheduleOptions, SagaScheduleRegistry, ScheduledOccurrence, SkippedOccurrenceRecorder
    Maintenance/         SagaMaintenanceService, SagaMaintenanceOptions, ISagaMaintenanceTask, PurgeFinishedSagasTask, MaintenanceLease*, SagaPurgeRequest
    Serialization/       ISagaSerializer, SystemTextJsonSagaSerializer, SagaSerializerOptions
    Observability/       SagaLog, SagaDiagnostics, ISagaLifecycleObserver
    DependencyInjection/ AddSagaOrchestrator, SagaOrchestratorBuilder, SagaOrchestratorOptions
  NativeOrchestrator.Api/                   # AddApi, MapSagaEndpoints, request/response records, handlers (internal)
  NativeOrchestrator.Data.InMemory/         # InMemorySagaStore, UseInMemoryStore (tests and local experiments)
  NativeOrchestrator.Data.SqlServer/        # UseSqlServer, options, health check, SqlServerClaimStrategy, SqlServerSagaMaintenanceStore
    EntityFrameworkCore/  SagaDbContext, mapping (Model/), EntityFrameworkSagaStore, claim strategies (internal)
    Scripts/             saga.sql: creates the schema, tables and indexes; the only definition of the database
  NativeOrchestrator.SampleApp/             # example host: ClientSaga + schedule, ApiManagementService (in-memory simulation), observer
tests/
  Shared/                                   # SagaStoreContractTests, SagaMaintenanceStoreContractTests, SagaTestHost, ScriptedSaga, MaintenanceStoreSpy (linked into the Core and SQL Server test projects)
  NativeOrchestrator.Core.Tests/
  NativeOrchestrator.Api.Tests/             # TestServer + in-memory store
  NativeOrchestrator.Data.SqlServer.Tests/  # Testcontainers
  NativeOrchestrator.SampleApp.Tests/       # WebApplicationFactory + Testcontainers: the app end to end, startup validation
```

## Commands

Prerequisites: the .NET 11 SDK (`global.json`), and Docker for the SQL Server tests and for running the app.

```sh
scripts/test-in-container.sh  # the required check: build, every test and the format check, in the .NET SDK container
dotnet build NativeOrchestrator.slnx
dotnet test --solution NativeOrchestrator.slnx
dotnet format whitespace NativeOrchestrator.slnx --verify-no-changes
docker compose up -d --wait  # then, once, create the database and run Scripts/saga.sql (README, "Run it locally")
dotnet run --project src/NativeOrchestrator.SampleApp  # http://localhost:5080
```

**Before finishing any change:** run `scripts/test-in-container.sh` and check that it passes: the build has no
warnings (warnings are errors), every test passes with the SQL Server and app tests run, not skipped, and the formatting
check is clean. **Always test in the SDK container**, even when `dotnet test` works on the host: it is the result that
counts, and it can't be blocked by host policies (Windows Smart App Control has blocked freshly built DLLs, so host runs
failed for reasons unrelated to the code). Running `dotnet test` on the host is fine while you work. If you changed the model,
update `Scripts/saga.sql` (`SqlServerSchemaScriptTests` compares the two). If you changed behaviour, update the README. If the change touches anything
the interactive docs cover, update [`docs/index.html`](docs/index.html) in the same change (rule 12).

## Code style

`.editorconfig` encodes most of these rules, and the build enforces them:

- 2-space indentation everywhere, **including continuation lines** (+2, not +4; `dotnet format` doesn't fix these).
- LF line endings, UTF-8, final newline, file-scoped namespaces, braces on new lines.
- **No primary constructors** on classes or structs: a standard constructor that assigns `private readonly` fields.
  Positional records are fine.
- Private fields `_camelCase`, never `this.`. Private static fields and constants PascalCase.
- One-line guard clauses have no braces.
- A blank line after a block's closing brace before the next statement (IDE2003).
- One type per file (private nested types and test helpers excepted). In the API, the request and response records sit
  at the top of the endpoint file that uses them.
- Public members of the libraries have XML docs (`GenerateDocumentationFile`).
- Validate public arguments with `ArgumentNullException.ThrowIfNull` / `ArgumentException.ThrowIfNullOrWhiteSpace`.
- Logging goes through `[LoggerMessage]` methods (`SagaLog` in Core).
- Library code uses `ConfigureAwait(false)` (CA2007, on for `src/` except the sample app). The sample app and tests don't.

## Rules that keep it correct

1. **Core has no database or web dependency.** Persistence goes through `ISagaRepository`/`ISagaWorkQueue`, and
   each provider lives in its own `NativeOrchestrator.Data.*` project.
2. **Every store passes `SagaStoreContractTests`** (and `SagaMaintenanceStoreContractTests` if it implements
   `ISagaMaintenanceStore`). Change the contract (interface docs) and the contract tests together.
3. **Nothing waits in memory across a poll or retry.** A step that must wait returns `StepResult.Poll(...)` or throws; it
   never sleeps.
4. **Save after every step**, before the next one runs. Don't batch steps into one save.
5. **Every save is fenced** by lease token and version. Never add a write path that skips them (cancellation
   deliberately bumps the version).
6. **Steps must be idempotent** and send `context.IdempotencyKey`. Compensations too, since they can repeat.
7. **Use `TimeProvider`** (`context.TimeProvider`) for time. Never `DateTime.UtcNow`, or tests on the fake clock
   break.
8. **Saga and step names are persisted.** Renaming or reordering steps affects sagas that are running (see
   [Next steps](#next-steps)).
9. **No direct Polly.** Keep the guard. Raise `MaxAllowedPollyVersion` only after reviewing the licence.
10. **Fail at startup on bad configuration**, with a message that says how to fix it.
11. **Keep the public API small.** Implementation types are `internal`. Tests see internals through
    `InternalsVisibleTo`.
12. **Keep the interactive docs current.** [`docs/index.html`](docs/index.html) documents the design principles,
    workflows, activity diagrams, class hierarchy, dependency tree, features with examples, and configuration. Update
    it in the same change whenever one of those changes: a rule or decision, how a saga is started, run, cancelled,
    leased or scheduled, a status or step outcome, a base class or its members, a constructor dependency or a new
    internal service, a public API, an option or its default, or a feature. All content is in the `DOCS` data block at
    the end of the file (`principles`, `diagrams`, `workflows`, `activities`, `types`, `features`, `configuration`);
    diagrams are Mermaid text. Keep the examples compiling against the real API and in the repository's code style.
    After editing, open the page and check that every diagram renders (a parse error shows as "Diagram error").

## How to...

- **Add a saga:** a `Saga<TData>` subclass plus its steps; `AddSaga<TSaga, TData>("name")`; add `TData` (and any step
  state types) to the app's `JsonSerializerContext`; optional `Sagas:{name}` configuration; demo requests in the
  `.http` file.
- **Add a schedule:** `AddSchedule<TData>("name", "saga", "cron", occurrence => data)` after the saga's `AddSaga`;
  optional `Schedules:{name}` configuration. Keep the name stable: it is part of each occurrence's correlation ID.
- **Add a maintenance task:** an internal `ISagaMaintenanceTask` in `Core/Maintenance/` (idempotent; renew the lease
  with `MaintenanceRun.RenewLeaseAsync` during long work), registered in `AddMaintenance` with `TryAddEnumerable`. Its
  `Name` is the lease row's key, so keep it stable. Store operations it needs go on `ISagaMaintenanceStore` and its
  contract tests.
- **Add a kind of step:** a base class in its own folder under `Core/Steps/` deriving from `SagaStep<TData>` (as
  `Steps/Polling/PollingSagaStep` does).
  Engine changes are only needed if it needs a new `StepResult` kind.
- **Add an endpoint:** a handler in `Api/SagaEndpoints.cs`, with its request and response records at the top of that file (add them
  to `SagaApiJsonContext`); tests in
  `NativeOrchestrator.Api.Tests`, the README table, and demo requests in the `.http` file.
- **Add an option:** a property on the options class, a check in its validator, README configuration docs, tests for
  precedence and validation.
- **Add a store:** a `NativeOrchestrator.Data.{Provider}` project that references Core only and implements both
  interfaces with whatever data access suits the database (EF Core isn't required), plus a `Use{Provider}(...)`
  extension in the `NativeOrchestrator` namespace. Rebuild records with `SagaRecord.Restore`/`StepRecord.Restore`
  and call `IncrementVersion` after each save. Then derive a test class from `SagaStoreContractTests`. To support
  `AddMaintenance`, also implement `ISagaMaintenanceStore` (`UseStore` registers it) and derive from
  `SagaMaintenanceStoreContractTests`.
- **Change saga or step state:** add or extend a method on `SagaRecord`/`StepRecord`; never add a public setter.
- **Change the model:** edit `EntityFrameworkCore/Model/*Configuration.cs`, then make the same change in
  `Scripts/saga.sql`, both in `NativeOrchestrator.Data.SqlServer`. The script only creates missing objects, so also
  write an `ALTER` script for databases that already exist.
- **Test engine behaviour:** use `SagaTestHost` with a `SagaShape` and `Script` (`tests/Shared`). Name tests as
  sentences (`A_failed_compensation_is_retried_then_...`), and cover the success path and the failure and edge cases.

## Next steps

Ordered by what to do first. Items marked **(gap)** are gaps in the current implementation, not new features.

### 1. Test gaps

- [x] `ExecutionTimeout`: a hanging step is cancelled and retried (`SagaEngineTests`).
- [x] Lease loss mid-run: `LeaseKeeper` cancels the run, nothing is saved, and the new owner keeps its lease (`SagaEngineTests`).
- [x] An unknown saga type is put off by `UnknownSagaTypeRetryDelay` (`SagaEngineTests`).
- [x] `ISagaLifecycleObserver` receives every saved event once, and a failing observer doesn't affect the saga
      (`LifecycleObserverTests`). `Created` isn't published: the client saves it, not the engine.
- [x] App tests with `WebApplicationFactory` and a Testcontainers SQL Server: full runs through the simulated
      `ApiManagementService` (completed and compensated), and options validation at startup
      (`NativeOrchestrator.SampleApp.Tests`).
- [ ] Chaos test: kill an instance during a step; another instance finishes the saga after the lease expires.
- [ ] Load test of claim throughput with several workers (for tuning `MaxConcurrency`, `ScanInterval` and indexes).

### 2. Before production

- [ ] **Authentication and authorization** on `/sagas` (for example, JWT bearer with policies per saga type), applied to the group `MapSagaEndpoints` returns. The app's API is open today.
- [ ] **Secrets:** the connection string from environment variables, user secrets or a key vault. `appsettings.Development.json`
      has the local Docker password only.
- [ ] **Real external systems:** replace the in-memory `ApiManagementService` with an `IApiManagementService` that
      calls the gateway (a typed `HttpClient` with `AddStandardResilienceHandler()`, the gateway URL and key from configuration and secrets).
- [ ] **Database in the deployment:** create it and run `Scripts/saga.sql` before the app starts.
- [ ] **OpenTelemetry:** export the `SagaOrchestrator` activity source and meter, plus ASP.NET Core, HttpClient and EF Core.
- [x] **Liveness and readiness:** `/health/live` checks nothing; `/health/ready` checks the saga database (tag `ready`).
- [ ] **Operations endpoints:** list and filter sagas (`GET /sagas?status=Failed&type=...`, paged); retry a failed
      compensation; resume or skip a step for a saga that needs manual action; release a failed single-instance saga
      (clear its `ActiveInstanceKey`, today done in SQL).
- [x] **Retention:** `AddMaintenance(retentionDays)` deletes finished sagas and their history on a CRON schedule.
      Archiving before deleting is not built.
- [ ] **Alerts** on `Failed` sagas (observer or query), on a growing number of due sagas (queue lag), and on lease losses.
- [ ] Rate limiting on the start endpoint (`Microsoft.AspNetCore.RateLimiting`).

### 3. Engine features

- [ ] **External events / callbacks:** a step that waits for a webhook (`POST /sagas/{id}/events/{name}`) instead of
      polling, with a timeout.
- [ ] **Parallel steps** (fan-out/fan-in), with results applied in declaration order.
- [ ] **Saga definition versioning:** store a definition version per saga, so steps can be renamed, added or removed
      without breaking sagas that are running.
- [x] **Cleaning up the interrupted step:** a step stopped while in progress (saga cancelled or timed out, step timed
      out) is compensated with `CompensateInterruptedAsync`; a polling step cancels its operation with `CancelOperationAsync`.
- [ ] Scheduled starts (`startAtUtc`) and priorities in the claim order.
- [ ] Optional transactional **outbox** for lifecycle events (today they are at most once).
- [ ] Optionally record every poll in history, or poll-progress details from the external system.
- [ ] A saga that starts other sagas and waits for them (sub-sagas).
- [ ] Queue triggers (for example, Azure Service Bus) as an alternative to HTTP.

### 4. Store

- [ ] A second provider, `NativeOrchestrator.Data.PostgreSql`, to prove the abstraction: its own data access, database
      script and a locking claim (`FOR UPDATE SKIP LOCKED`).
- [ ] Review `DateTimeOffset` handling on providers without native support (SQLite orders it as text).
- [ ] Index and partitioning review once real volumes are known; consider compressing large `DataJson`.

### 5. Packaging (if the libraries become NuGet packages)

- [ ] Package metadata (`PackageId`, version, authors, repository URL), Source Link, symbols.
- [ ] `Microsoft.CodeAnalysis.PublicApiAnalyzers` to track public API changes.
- [ ] Decide whether `tests/Shared` (contract tests, `SagaTestHost`) ships as a `NativeOrchestrator.Testing` package
      for consumers. The in-memory store already has its own project.

## Known limitations

- The provider-neutral claim can hand one saga to two instances under contention. It is safe (the second save is
  rejected) but repeats a step. Use the locking claim where the provider supports one.
- Lifecycle events and saga hooks are at most once.
- An interrupted polling step whose operation was started but not saved (the instance stopped between `StartAsync` and
  the save, or a cancellation dropped that run) has no operation to cancel, so `CancelOperationAsync` isn't called. The
  operation can be found by the step's idempotency key. An interrupted step may also never have started: its
  compensation must handle that.
- History and finished sagas grow without limit unless `AddMaintenance` is used. Schedules add one saga per occurrence.
- A maintenance batch that runs longer than `LeaseDuration` lets another instance take the occurrence over while the
  first finishes its batch. Both purge (on different rows, thanks to `READPAST`), which is safe; the first stops at its
  next lease renewal.
- A skipped occurrence is recorded after the start is rejected, not in the same operation. Another instance can still
  start it if the blocking saga finishes in between, or if the recording instance stops first.
- In a time zone with daylight saving, a schedule doesn't run during the repeated hour after its first pass.
- Polly.Core 8.4.2 is present transitively through Microsoft's resilience packages.

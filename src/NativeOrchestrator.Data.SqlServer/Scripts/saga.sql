/*
  Creates the NativeOrchestrator saga store: the saga schema, its tables and its indexes.

  Requires SQL Server 2025 (or Azure SQL), for the json type. Run it in an existing database:

    sqlcmd -S <server> -d <database> -b -i saga.sql

  It creates only what is missing and never changes or drops an existing object, so it is safe to run again.
  Everything happens in one transaction: on an error, nothing is created.

  Keep it in step with the EF Core mapping in EntityFrameworkCore/Model; a test compares the two.
*/

SET NOCOUNT ON;
SET XACT_ABORT ON;

-- Filtered indexes require these, and sqlcmd turns QUOTED_IDENTIFIER off by default.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;

BEGIN TRANSACTION;

-- CREATE SCHEMA must be the only statement in its batch.
IF SCHEMA_ID(N'saga') IS NULL
  EXEC (N'CREATE SCHEMA [saga];');

-- One row per saga, with its lease.
IF OBJECT_ID(N'[saga].[Sagas]', N'U') IS NULL
  CREATE TABLE [saga].[Sagas] (
    [Id] uniqueidentifier NOT NULL,
    [SagaType] nvarchar(100) NOT NULL,
    [CorrelationId] nvarchar(200) NULL,
    [ActiveInstanceKey] nvarchar(200) NULL,
    [Status] nvarchar(32) NOT NULL,
    [CurrentStepIndex] int NOT NULL,
    [DataJson] json NOT NULL,
    [CreatedAtUtc] datetimeoffset NOT NULL,
    [UpdatedAtUtc] datetimeoffset NOT NULL,
    [StartedAtUtc] datetimeoffset NULL,
    [CompletedAtUtc] datetimeoffset NULL,
    [NextRunAtUtc] datetimeoffset NULL,
    [CancellationRequested] bit NOT NULL,
    [FailureKind] nvarchar(32) NULL,
    [FailureStep] nvarchar(100) NULL,
    [Error] nvarchar(max) NULL,
    [Version] int NOT NULL,
    [LeaseOwner] nvarchar(200) NULL,
    [LeaseToken] uniqueidentifier NULL,
    [LeaseExpiresAtUtc] datetimeoffset NULL,
    CONSTRAINT [PK_Sagas] PRIMARY KEY ([Id])
  );

-- One row per step that has started. StateJson isn't json: it can be a top-level scalar, which json rejects.
IF OBJECT_ID(N'[saga].[SagaSteps]', N'U') IS NULL
  CREATE TABLE [saga].[SagaSteps] (
    [SagaId] uniqueidentifier NOT NULL,
    [StepIndex] int NOT NULL,
    [Name] nvarchar(100) NOT NULL,
    [Status] nvarchar(32) NOT NULL,
    [Attempt] int NOT NULL,
    [CheckCount] int NOT NULL,
    [CompensationAttempt] int NOT NULL,
    [StateJson] nvarchar(max) NULL,
    [StartedAtUtc] datetimeoffset NOT NULL,
    [CompletedAtUtc] datetimeoffset NULL,
    [Error] nvarchar(max) NULL,
    CONSTRAINT [PK_SagaSteps] PRIMARY KEY ([SagaId], [StepIndex]),
    CONSTRAINT [FK_SagaSteps_Sagas_SagaId] FOREIGN KEY ([SagaId]) REFERENCES [saga].[Sagas] ([Id]) ON DELETE CASCADE
  );

-- Saga events, append-only.
IF OBJECT_ID(N'[saga].[SagaHistory]', N'U') IS NULL
  CREATE TABLE [saga].[SagaHistory] (
    [Id] bigint NOT NULL IDENTITY,
    [SagaId] uniqueidentifier NOT NULL,
    [SagaType] nvarchar(100) NOT NULL,
    [TimestampUtc] datetimeoffset NOT NULL,
    [EventType] nvarchar(32) NOT NULL,
    [StepName] nvarchar(100) NULL,
    [Details] nvarchar(max) NULL,
    CONSTRAINT [PK_SagaHistory] PRIMARY KEY ([Id]),
    CONSTRAINT [FK_SagaHistory_Sagas_SagaId] FOREIGN KEY ([SagaId]) REFERENCES [saga].[Sagas] ([Id]) ON DELETE CASCADE
  );

-- One row per maintenance task, created by its first lease.
IF OBJECT_ID(N'[saga].[MaintenanceLeases]', N'U') IS NULL
  CREATE TABLE [saga].[MaintenanceLeases] (
    [TaskName] nvarchar(100) NOT NULL,
    [Owner] nvarchar(200) NULL,
    [Token] uniqueidentifier NULL,
    [ExpiresAtUtc] datetimeoffset NULL,
    [LastCompletedOccurrenceUtc] datetimeoffset NULL,
    [LastCompletedAtUtc] datetimeoffset NULL,
    CONSTRAINT [PK_MaintenanceLeases] PRIMARY KEY ([TaskName])
  );

-- Idempotent starts: one saga per type and correlation ID.
IF INDEXPROPERTY(OBJECT_ID(N'[saga].[Sagas]'), N'IX_Sagas_SagaType_CorrelationId', 'IndexID') IS NULL
  CREATE UNIQUE INDEX [IX_Sagas_SagaType_CorrelationId] ON [saga].[Sagas] ([SagaType], [CorrelationId])
    WHERE [CorrelationId] IS NOT NULL;

-- Single-instance sagas: one active saga per key.
IF INDEXPROPERTY(OBJECT_ID(N'[saga].[Sagas]'), N'IX_Sagas_ActiveInstanceKey', 'IndexID') IS NULL
  CREATE UNIQUE INDEX [IX_Sagas_ActiveInstanceKey] ON [saga].[Sagas] ([ActiveInstanceKey])
    WHERE [ActiveInstanceKey] IS NOT NULL;

-- Claiming: due sagas by status and due time.
IF INDEXPROPERTY(OBJECT_ID(N'[saga].[Sagas]'), N'IX_Sagas_Status_NextRunAtUtc', 'IndexID') IS NULL
  CREATE INDEX [IX_Sagas_Status_NextRunAtUtc] ON [saga].[Sagas] ([Status], [NextRunAtUtc]);

-- Maintenance: finished sagas by completion time.
IF INDEXPROPERTY(OBJECT_ID(N'[saga].[Sagas]'), N'IX_Sagas_CompletedAtUtc', 'IndexID') IS NULL
  CREATE INDEX [IX_Sagas_CompletedAtUtc] ON [saga].[Sagas] ([CompletedAtUtc]);

-- History of one saga.
IF INDEXPROPERTY(OBJECT_ID(N'[saga].[SagaHistory]'), N'IX_SagaHistory_SagaId', 'IndexID') IS NULL
  CREATE INDEX [IX_SagaHistory_SagaId] ON [saga].[SagaHistory] ([SagaId]);

COMMIT;

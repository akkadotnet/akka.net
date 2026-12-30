-- Adjust the schema and table names to match the storage settings.
-- Run against the reminder database after stopping scheduler/storage providers.
-- Set these names to match SqlServerReminderStorageSettings.
SET XACT_ABORT ON;
DECLARE @SchemaName sysname = N'reminders';
DECLARE @TableName sysname = N'scheduled_reminders';
DECLARE @FullTableName nvarchar(517) = QUOTENAME(@SchemaName) + N'.' + QUOTENAME(@TableName);

BEGIN TRANSACTION;
IF OBJECT_ID(@FullTableName, N'U') IS NULL
    THROW 51000, 'The configured reminder table does not exist.', 1;

IF COL_LENGTH(@FullTableName, N'Scope') IS NULL
    EXEC(N'ALTER TABLE ' + @FullTableName + N' ADD [Scope] NVARCHAR(255) COLLATE Latin1_General_100_BIN2 NOT NULL DEFAULT N''default'';');
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE object_id = OBJECT_ID(@FullTableName) AND name = N'IX_ScopeDue')
    EXEC(N'CREATE INDEX IX_ScopeDue ON ' + @FullTableName + N' ([Scope], WhenUtc)
        WHERE IsCompleted = 0 AND CompletionStatus = ''Pending'';');
COMMIT TRANSACTION;

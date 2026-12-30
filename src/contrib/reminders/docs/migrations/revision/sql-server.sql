-- Adjust the schema and table names to match the storage settings.
DECLARE @SchemaName sysname = N'reminders';
DECLARE @TableName sysname = N'scheduled_reminders';
DECLARE @FullTableName nvarchar(517) = QUOTENAME(@SchemaName) + N'.' + QUOTENAME(@TableName);

IF COL_LENGTH(@FullTableName, N'Revision') IS NULL
    EXEC(N'ALTER TABLE ' + @FullTableName + N' ADD Revision BIGINT NOT NULL DEFAULT 0;');

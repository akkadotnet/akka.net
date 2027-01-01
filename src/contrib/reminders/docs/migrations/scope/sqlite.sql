-- Adjust the schema and table names to match the storage settings.
-- Run once after checking PRAGMA table_info(scheduled_reminders) for the absence of scope.
BEGIN IMMEDIATE;
ALTER TABLE scheduled_reminders ADD COLUMN scope TEXT NOT NULL DEFAULT 'default';
CREATE INDEX IF NOT EXISTS ix_scheduled_reminders_scope_due ON scheduled_reminders (scope, when_utc)
WHERE is_completed = 0 AND completion_status = 'Pending';
COMMIT;

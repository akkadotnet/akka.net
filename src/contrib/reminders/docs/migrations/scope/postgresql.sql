-- Adjust the schema and table names to match the storage settings.
BEGIN;
ALTER TABLE reminders.scheduled_reminders ADD COLUMN IF NOT EXISTS scope VARCHAR(255) NOT NULL DEFAULT 'default';
CREATE INDEX IF NOT EXISTS ix_scheduled_reminders_scope_due ON reminders.scheduled_reminders (scope, when_utc)
WHERE is_completed = FALSE AND completion_status = 'Pending';
COMMIT;

-- Adjust the schema and table names to match the storage settings.
-- Run once if information_schema.columns does not list scope for this table.
ALTER TABLE `scheduled_reminders` ADD COLUMN scope VARCHAR(255) NOT NULL DEFAULT 'default', ADD INDEX ix_scope_due (scope, is_completed, completion_status, when_utc);

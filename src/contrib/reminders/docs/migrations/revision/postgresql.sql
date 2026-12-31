-- Adjust the schema and table names to match the storage settings.
ALTER TABLE reminders.scheduled_reminders ADD COLUMN IF NOT EXISTS revision BIGINT NOT NULL DEFAULT 0;

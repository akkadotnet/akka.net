-- Adjust the table name to match the storage settings.
-- Run once if PRAGMA table_info(scheduled_reminders) does not list revision.
ALTER TABLE scheduled_reminders ADD COLUMN revision INTEGER NOT NULL DEFAULT 0;

-- Run once if SHOW COLUMNS FROM scheduled_reminders LIKE 'retry_policy' returns no rows.
-- Adjust the table name for custom storage settings.
ALTER TABLE `scheduled_reminders` ADD COLUMN `retry_policy` INTEGER NOT NULL DEFAULT 0;

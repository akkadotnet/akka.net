-- Adjust the table name to match the storage settings.
-- Run once if information_schema.columns does not list revision for this table.
ALTER TABLE `scheduled_reminders` ADD COLUMN revision BIGINT NOT NULL DEFAULT 0;

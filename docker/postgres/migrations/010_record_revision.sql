-- Optimistic concurrency for Business Record updates (issue #172). Table-level grants
-- and the isolation policy on records.business_records already cover the new column.
ALTER TABLE records.business_records
  ADD COLUMN IF NOT EXISTS revision integer NOT NULL DEFAULT 1;

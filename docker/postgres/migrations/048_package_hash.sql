-- An imported Release records the hash of the package it came from (#225): re-importing the
-- same package is idempotent, and a different package may not take the same Release number.
-- The table already has FORCE ROW LEVEL SECURITY, the isolation policy and its grants, so the
-- new column inherits all three; no policy or grant is added here.
-- Idempotent; applied by the versioned migration runner (issue #221).

ALTER TABLE applications.releases ADD COLUMN IF NOT EXISTS package_hash text;

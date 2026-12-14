-- External Applications (ADR-0027, issue #76): an Application marked external serves only its
-- Runtime on the internet, through the gateway.
-- applications.applications is the grant-isolated registry with no RLS policy; egx_applications
-- already holds table rights, so the new column needs no grant.
ALTER TABLE applications.applications
  ADD COLUMN IF NOT EXISTS external boolean NOT NULL DEFAULT false;

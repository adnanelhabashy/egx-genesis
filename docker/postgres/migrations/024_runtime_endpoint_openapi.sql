-- Runtime Endpoint dispatcher (#86): OpenAPI 3.1 is generated once at Publish and stored on
-- the immutable Release; the versioned URL's major number is per Application.
ALTER TABLE applications.releases ADD COLUMN IF NOT EXISTS openapi jsonb;
ALTER TABLE applications.applications ADD COLUMN IF NOT EXISTS api_major integer NOT NULL DEFAULT 1;

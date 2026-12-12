-- Throwaway development seeds (issue #59): the two Applications the dev realm's redirect
-- URIs and the login tests use. Fixed ids so re-runs and existing volumes converge.
-- Never add real EGX data here (ADR-0039).
INSERT INTO applications.applications (id, slug, name) VALUES
    ('5eed0000-0000-4000-8000-000000000001', 'hr', 'HR'),
    ('5eed0000-0000-4000-8000-000000000002', 'procurement', 'Procurement')
ON CONFLICT (slug) DO NOTHING;

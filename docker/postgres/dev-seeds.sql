-- Throwaway development seeds (issue #59): the two Applications the dev realm's redirect
-- URIs and the login tests use. Fixed ids so re-runs and existing volumes converge.
-- Never add real EGX data here (ADR-0039).
INSERT INTO applications.applications (id, slug, name) VALUES
    ('5eed0000-0000-4000-8000-000000000001', 'hr', 'HR'),
    ('5eed0000-0000-4000-8000-000000000002', 'procurement', 'Procurement')
ON CONFLICT (slug) DO NOTHING;

-- The local Creator used by the Elsa Studio walkthrough (#65). The subject belongs to the
-- throwaway amira.hassan account in docker/keycloak/egx-genesis-realm.json.
INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer)
SELECT id, '5eed0000-0000-4000-8000-000000000101', true, false
FROM applications.applications WHERE slug = 'hr'
ON CONFLICT (application_id, user_id) DO UPDATE SET creator = true, reviewer = false;

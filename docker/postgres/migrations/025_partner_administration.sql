-- Partner administration (ADR-0041, issue #242): the Partner Administrator roster and the
-- 90-day access review. access.partners and access.partner_users come from #77 and are not
-- recreated. Isolation is the repository's deny-when-missing form: a connection declares its
-- Partner with SET LOCAL app.partner_id, and a missing setting matches no row.
-- The review worker alone declares app.access_review_worker = 'on', for its own transaction.
-- Idempotent; applied by the versioned migration runner (issue #221).

CREATE TABLE IF NOT EXISTS access.partner_administrators (
    partner_id uuid NOT NULL,
    user_id uuid NOT NULL,
    PRIMARY KEY (partner_id, user_id)
);

CREATE TABLE IF NOT EXISTS access.access_reviews (
    id uuid PRIMARY KEY DEFAULT gen_random_uuid(),
    partner_id uuid NOT NULL,
    period_start date NOT NULL,
    due_at timestamptz NOT NULL,
    confirmed_at timestamptz,
    confirmed_by uuid,
    UNIQUE (partner_id, period_start)
);

ALTER TABLE access.partner_administrators ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.partner_administrators FORCE ROW LEVEL SECURITY;
ALTER TABLE access.access_reviews ENABLE ROW LEVEL SECURITY;
ALTER TABLE access.access_reviews FORCE ROW LEVEL SECURITY;

DROP POLICY IF EXISTS isolation ON access.partner_administrators;
CREATE POLICY isolation ON access.partner_administrators
    USING (partner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid)
    WITH CHECK (partner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid);

DROP POLICY IF EXISTS isolation ON access.access_reviews;
CREATE POLICY isolation ON access.access_reviews
    USING (partner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid)
    WITH CHECK (partner_id = (SELECT NULLIF(current_setting('app.partner_id', true), ''))::uuid);

-- The access review job reads and advances every Partner's review in one transaction; this
-- named policy is the only way it crosses Partners (the same form as resume_worker).
DROP POLICY IF EXISTS access_review_worker ON access.access_reviews;
CREATE POLICY access_review_worker ON access.access_reviews FOR ALL
    USING (current_setting('app.access_review_worker', true) = 'on')
    WITH CHECK (current_setting('app.access_review_worker', true) = 'on');

GRANT SELECT, INSERT, UPDATE, DELETE ON access.partner_administrators TO egx_access;
GRANT SELECT, INSERT, UPDATE, DELETE ON access.access_reviews TO egx_access;

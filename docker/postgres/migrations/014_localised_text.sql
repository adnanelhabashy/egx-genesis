-- Arabic-aware normalisation (ADR-0038, issue #81). IMMUTABLE so it can back an
-- expression index. The N2 runner executes it as egx_migrator.
CREATE OR REPLACE FUNCTION records.arabic_normalize(input text)
RETURNS text
LANGUAGE sql
IMMUTABLE
PARALLEL SAFE
AS $$
    SELECT btrim(regexp_replace(
        regexp_replace(
            translate(replace(coalesce(input, ''), 'ـ', ''), 'أإآٱىة', 'اااييه'),
            E'[\u064B-\u065F\u0670]', '', 'g'),
        '\s+', ' ', 'g'))
$$;

CREATE INDEX IF NOT EXISTS business_records_arabic_normalize
    ON records.business_records ((records.arabic_normalize(data::text)));

REVOKE ALL ON FUNCTION records.arabic_normalize(text) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION records.arabic_normalize(text) TO egx_records, egx_migrator;

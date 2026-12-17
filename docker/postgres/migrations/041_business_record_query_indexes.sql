-- Grid queries (#101): the Record Store is paged and filtered by Application, Entity,
-- Partner and id. Both indexes support the Records query contract; no new table or grant.
CREATE INDEX IF NOT EXISTS business_records_app_entity_id
    ON records.business_records (application_id, entity, id);
CREATE INDEX IF NOT EXISTS business_records_app_partner_entity
    ON records.business_records (application_id, partner_owner_id, entity);

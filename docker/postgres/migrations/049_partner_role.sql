-- #445: a Partner Role is one a Partner Administrator may grant (ADR-0041). The flag comes
-- from the RolePermissions Definition and defaults false, so every existing role stays EGX.
ALTER TABLE access.application_roles
    ADD COLUMN IF NOT EXISTS partner_role boolean NOT NULL DEFAULT false;

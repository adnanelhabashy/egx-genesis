-- #236: Connector plugin kinds are enabled per Application in applications.enabled_plugins;
-- egx_integrations reads it through IPluginRegistry, while RLS still scopes rows to the
-- Application. Idempotent; applied by egx_migrator.
GRANT SELECT ON applications.enabled_plugins TO egx_integrations;

-- Walkthrough state for checkpoint-02 (docs/testing/checkpoint-02.md, #178).
--
-- Sara publishes these Drafts during the walk (step C0): the "Ready" screen in
-- scripts/try-it.sh runs this file before the hosts start, so nothing here is published.
-- The Disclosure Data Model, Forms, EntryPoint and RolePermissions become the active Release
-- only when a Reviewer presses Publish. The Workflow has two copies, as the platform's does:
-- the applications.definitions Draft Publish validates (#176) and the Elsa Workflow Draft the
-- Studio publishes beside it (WorkflowReleasePublisher); the Elsa row is what runs.
--
-- Idempotent on a second `scripts/try-it.sh` without --reset: every insert is a no-op when
-- its row exists. Delete the try-it database (--reset) to walk again from an empty state.
--
-- Two Application Users act on the seeded tasks: Ahmed Mahmoud (the requester's manager,
-- resolved by the #166 directory rule) and Sara Adel (the second holder of the reviewer
-- role, for section D3's claim race; the dev realm has no fourth Business User). The
-- checkpoint-01 seed already granted Amira the Creator membership; she starts the flow.
INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer)
SELECT id, :'manager_id', false, false FROM applications.applications WHERE slug = 'hr'
ON CONFLICT (application_id, user_id) DO NOTHING;

INSERT INTO access.application_memberships (application_id, user_id, creator, reviewer)
SELECT id, '5eed0000-0000-4000-8000-000000000102', false, false
FROM applications.applications WHERE slug = 'hr'
ON CONFLICT (application_id, user_id) DO NOTHING;

INSERT INTO access.application_roles (application_id, role_name)
SELECT id, role_name FROM applications.applications, unnest(ARRAY['requester', 'reviewer']) AS role_name
WHERE slug = 'hr'
ON CONFLICT DO NOTHING;

INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
SELECT id, 'requester', 'user', '5eed0000-0000-4000-8000-000000000101'
FROM applications.applications WHERE slug = 'hr'
ON CONFLICT DO NOTHING;

INSERT INTO access.role_grants (application_id, role_name, grantee_type, grantee)
SELECT id, 'reviewer', 'user', grantee
FROM applications.applications,
     unnest(ARRAY[:'manager_id', '5eed0000-0000-4000-8000-000000000102']) AS grantee
WHERE slug = 'hr'
ON CONFLICT DO NOTHING;

-- The Drafts. Amira is the recorded author, so the Review screen lists them under her.
INSERT INTO applications.definitions (application_id, kind, key, draft_content, updated_by)
SELECT id, 'DataModel', 'Disclosure', $json$
{"fields":[
  {"name":"title","type":"string","required":true,"maxLength":120},
  {"name":"incidentDate","type":"date"},
  {"name":"amount","type":"decimal","precision":18,"scale":2},
  {"name":"note","type":"string"}
]}
$json$, '5eed0000-0000-4000-8000-000000000101'
FROM applications.applications WHERE slug = 'hr'
ON CONFLICT (application_id, kind, key) DO NOTHING;

INSERT INTO applications.definitions (application_id, kind, key, draft_content, updated_by)
SELECT id, 'Form', 'disclosure', $json$
{"display":"form","title":"Disclosure","name":"disclosure","entity":"Disclosure","components":[
  {"type":"textfield","key":"title","label":"Title","validate":{"required":true,"maxLength":120}},
  {"type":"day","key":"incidentDate","label":"Incident date"},
  {"type":"number","key":"amount","label":"Amount","validate":{}}
]}
$json$, '5eed0000-0000-4000-8000-000000000101'
FROM applications.applications WHERE slug = 'hr'
ON CONFLICT (application_id, kind, key) DO NOTHING;

INSERT INTO applications.definitions (application_id, kind, key, draft_content, updated_by)
SELECT id, 'Form', 'disclosure-review', $json$
{"display":"form","title":"Disclosure review","name":"disclosure-review","entity":"Disclosure","components":[
  {"type":"textfield","key":"title","label":"Title","validate":{"required":true,"maxLength":120}},
  {"type":"day","key":"incidentDate","label":"Incident date"},
  {"type":"number","key":"amount","label":"Amount"},
  {"type":"textarea","key":"note","label":"Review note"}
]}
$json$, '5eed0000-0000-4000-8000-000000000101'
FROM applications.applications WHERE slug = 'hr'
ON CONFLICT (application_id, kind, key) DO NOTHING;

-- The platform-side Workflow Draft #176 validates (Forms and Application Roles it names).
-- Its content is the Studio's activity model, with each literal exactly as a hand-written
-- Draft may carry it (an array value); the executable copy is the Elsa row below, whose
-- String[] literal is the JSON text the Studio persists.
INSERT INTO applications.definitions (application_id, kind, key, draft_content, updated_by)
SELECT id, 'Workflow', 'disclosure', $json$
{"type":"Elsa.Flowchart","version":1,"name":"Disclosure","variables":[],"activities":[
  {"id":"manager-review","name":"Manager review","type":"EgxGenesis.Modules.Workflows.HumanTaskActivity","version":1,
   "taskName":{"typeName":"String","expression":{"type":"Literal","value":"Manager review"}},
   "formKey":{"typeName":"String","expression":{"type":"Literal","value":"disclosure-review"}},
   "allowedOutcomes":{"typeName":"String[]","expression":{"type":"Literal","value":["Accept","Return"]}},
   "assignmentRule":{"typeName":"String","expression":{"type":"Literal","value":"requesters-manager"}}},
  {"id":"records-review","name":"Records review","type":"EgxGenesis.Modules.Workflows.HumanTaskActivity","version":1,
   "taskName":{"typeName":"String","expression":{"type":"Literal","value":"Records review"}},
   "formKey":{"typeName":"String","expression":{"type":"Literal","value":"disclosure-review"}},
   "allowedOutcomes":{"typeName":"String[]","expression":{"type":"Literal","value":["Accept"]}},
   "assignmentRole":{"typeName":"String","expression":{"type":"Literal","value":"reviewer"}}},
  {"id":"done","name":"Done","type":"Elsa.Finish","version":1}
],"connections":[
  {"source":{"activity":"manager-review","port":"Accept"},"target":{"activity":"records-review"}},
  {"source":{"activity":"manager-review","port":"Return"},"target":{"activity":"done"}},
  {"source":{"activity":"records-review","port":"Accept"},"target":{"activity":"done"}}
]}
$json$, '5eed0000-0000-4000-8000-000000000101'
FROM applications.applications WHERE slug = 'hr'
ON CONFLICT (application_id, kind, key) DO NOTHING;

INSERT INTO applications.definitions (application_id, kind, key, draft_content, updated_by)
SELECT id, 'EntryPoint', 'disclosure',
       '{"formKey":"disclosure","workflowKey":"disclosure","recordEntity":"Disclosure"}'::jsonb,
       '5eed0000-0000-4000-8000-000000000101'
FROM applications.applications WHERE slug = 'hr'
ON CONFLICT (application_id, kind, key) DO NOTHING;

INSERT INTO applications.definitions (application_id, kind, key, draft_content, updated_by)
SELECT id, 'RolePermissions', 'requester', $json$
{"permissions":[
  {"action":"start","entity":"Workflow","field":"disclosure"},
  {"action":"create","entity":"Disclosure","field":""},
  {"action":"write","entity":"Disclosure","field":"title"},
  {"action":"write","entity":"Disclosure","field":"incidentDate"},
  {"action":"write","entity":"Disclosure","field":"amount"}
]}
$json$, '5eed0000-0000-4000-8000-000000000101'
FROM applications.applications WHERE slug = 'hr'
ON CONFLICT (application_id, kind, key) DO NOTHING;

-- The reviewer reads the whole record and writes only the review note: section E2's Save and
-- section E1's read-only fields come from these grants, never from the Form's own schema.
INSERT INTO applications.definitions (application_id, kind, key, draft_content, updated_by)
SELECT id, 'RolePermissions', 'reviewer', $json$
{"permissions":[
  {"action":"read","entity":"Disclosure","field":""},
  {"action":"read","entity":"Disclosure","field":"title"},
  {"action":"read","entity":"Disclosure","field":"incidentDate"},
  {"action":"read","entity":"Disclosure","field":"amount"},
  {"action":"read","entity":"Disclosure","field":"note"},
  {"action":"write","entity":"Disclosure","field":"note"}
]}
$json$, '5eed0000-0000-4000-8000-000000000101'
FROM applications.applications WHERE slug = 'hr'
ON CONFLICT (application_id, kind, key) DO NOTHING;

-- The Elsa Workflow Draft (IsPublished = false, IsLatest = true): exactly the row the Studio
-- saves, so Publish's WorkflowReleasePublisher publishes it and pins its Version. Writing it
-- here keeps the try-it seed to the platform's own write path instead of imitating the
-- publisher; the DefinitionId is the EntryPoint's workflowKey.
INSERT INTO "Elsa"."WorkflowDefinitions"
    ("Id", "DefinitionId", "Name", "Description", "ToolVersion", "ProviderName", "MaterializerName",
     "MaterializerContext", "StringData", "BinaryData", "IsReadonly", "Data", "UsableAsActivity",
     "CreatedAt", "Version", "IsLatest", "IsPublished", "IsSystem", "TenantId", "OriginalSource")
SELECT 'tryit-disclosure-v1', 'disclosure', 'Disclosure', 'Checkpoint 2 walkthrough: manager review, then a reviewer queue.',
       '3.7', NULL, 'Json', NULL,
       $json$
{"id":"9ceb8789cf4993e7","name":"Flowchart1","type":"Elsa.Flowchart","version":1,"metadata":{},"variables":[],
 "activities":[
  {"id":"manager-review","name":"Manager review","type":"EgxGenesis.Modules.Workflows.HumanTaskActivity","nodeId":null,"version":1,"metadata":{},
   "formKey":{"typeName":"String","expression":{"type":"Literal","value":"disclosure-review"}},
   "outcome":{"typeName":"String","memoryReference":{}},
   "recordId":null,
   "taskName":{"typeName":"String","expression":{"type":"Literal","value":"Manager review"}},
   "assigneeId":null,
   "completedAt":{"typeName":"DateTimeOffset","memoryReference":{}},
   "completedBy":{"typeName":"Guid","memoryReference":{}},
   "distinctFrom":null,"assignmentRole":null,
   "assignmentRule":{"typeName":"String","expression":{"type":"Literal","value":"requesters-manager"}},
   "escalationRole":null,
   "allowedOutcomes":{"typeName":"String[]","expression":{"type":"Literal","value":"[\"Accept\",\"Return\"]"}},
   "customProperties":{"canStartWorkflow":false,"runAsynchronously":false}},
  {"id":"records-review","name":"Records review","type":"EgxGenesis.Modules.Workflows.HumanTaskActivity","nodeId":null,"version":1,"metadata":{},
   "formKey":{"typeName":"String","expression":{"type":"Literal","value":"disclosure-review"}},
   "outcome":{"typeName":"String","memoryReference":{}},
   "recordId":null,
   "taskName":{"typeName":"String","expression":{"type":"Literal","value":"Records review"}},
   "assigneeId":null,
   "completedAt":{"typeName":"DateTimeOffset","memoryReference":{}},
   "completedBy":{"typeName":"Guid","memoryReference":{}},
   "distinctFrom":null,
   "assignmentRole":{"typeName":"String","expression":{"type":"Literal","value":"reviewer"}},
   "assignmentRule":null,"escalationRole":null,
   "allowedOutcomes":{"typeName":"String[]","expression":{"type":"Literal","value":"[\"Accept\"]"}},
   "customProperties":{"canStartWorkflow":false,"runAsynchronously":false}},
  {"id":"done","name":"Done","type":"Elsa.Finish","nodeId":null,"version":1,"metadata":{},
   "customProperties":{"canStartWorkflow":false,"runAsynchronously":false}}
 ],
 "connections":[
  {"source":{"port":"Accept","activity":"manager-review"},"target":{"activity":"records-review"},"vertices":[]},
  {"source":{"port":"Return","activity":"manager-review"},"target":{"activity":"done"},"vertices":[]},
  {"source":{"port":"Accept","activity":"records-review"},"target":{"activity":"done"},"vertices":[]}
 ],
 "customProperties":{"canStartWorkflow":false,"runAsynchronously":false,"notFoundConnections":[]}}
$json$::jsonb, NULL, false,
       '{"options":{"autoUpdateConsumingWorkflows":false},"variables":[],"inputs":[],"outputs":[],"outcomes":[],"customProperties":{},"_type":"Elsa.Persistence.EFCore.Modules.Management.EFCoreWorkflowDefinitionStore+WorkflowDefinitionState, Elsa.Persistence.EFCore"}',
       false, now(), 1, true, false, false,
       (SELECT id::text FROM applications.applications WHERE slug = 'hr'), NULL
WHERE NOT EXISTS (
    SELECT 1 FROM "Elsa"."WorkflowDefinitions" d
    WHERE d."DefinitionId" = 'disclosure'
      AND d."TenantId" = (SELECT id::text FROM applications.applications WHERE slug = 'hr')
);

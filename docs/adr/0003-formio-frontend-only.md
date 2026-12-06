---
status: proposed
---

# Form.io frontend packages only, no Form.io server

Forms are designed and rendered with the open-source Form.io frontend packages embedded in the React UI. Form schemas are stored in PostgreSQL and served by the .NET backend; the hosted Form.io service, commercial server and MongoDB are not used. The backend is authoritative: only a defined Form.io component and validation subset is supported, mapped to server-side validators, and unsupported constructs (custom JavaScript, HTML injection, remote components) are rejected at Publish. Source: spec §7.

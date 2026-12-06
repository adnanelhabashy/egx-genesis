---
status: accepted
---

# PostgreSQL as the platform store, relational columns plus JSONB

PostgreSQL holds platform metadata, Human Tasks, audit and Business Records. Identifiers, states, ownership, timestamps and relationships are relational columns; Definitions and Form Submission snapshots are JSONB. A single generic JSONB table for all business data was rejected because it cannot support indexed reporting. Files live in private S3-compatible object storage, not in the database or Workflow variables. Source: spec §15.3.

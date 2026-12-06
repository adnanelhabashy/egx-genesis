---
status: accepted
---

# Bilingual business content uses a Localised Text field type

Data Models offer a **Localised Text** field type holding an Arabic value and an English value as one field. For each such field the Creator chooses which languages are required: both, Arabic only, English only, or either. Forms render one input per language with the correct direction (RTL for Arabic, LTR for English). Grids search and sort Localised Text with Arabic-aware matching (normalising letter variants such as alef forms and ignoring diacritics).

Bilingual content is everyday reality at EGX (Disclosures are published to the market), so it is a platform field type rather than a pattern each Application re-invents.

## Considered Options

- Two separate fields per text (`title_ar`, `title_en`): inconsistent across Applications, duplicated required-rules.
- Single-language fields only: pushes translation outside the system.

## Consequences

Form.io needs a custom component (or composed inputs) for Localised Text, translated by the server-side validator (ADR-0017). PostgreSQL search needs Arabic-aware normalisation and indexing for both Storage Modes.

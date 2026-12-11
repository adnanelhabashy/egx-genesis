---
status: accepted
---

# Free and open-source software only; paid traps replaced by the best free alternative

EGX Genesis uses only software that costs nothing to use in production at EGX's size, with no licence key, no revenue cap, no per-developer fee and no field-of-use restriction. A "community edition" that is free only below a revenue or company-size limit counts as **paid**, because EGX is above such limits. When a library goes commercial, we pin the last open-source version only as a stop-gap and move to a free alternative.

**Exception:** a commercial product EGX already owns and pays for, at no extra cost, may be used where an ADR records it: Telerik Reporting (ADR-0051).

AGPL software (Grafana, Loki, Tempo) is free and allowed only as unmodified, separate services, subject to legal sign-off (ADR-0046).

Before adding any dependency, check this ADR and record the dependency, version and licence in the dependency register (Phase 0, architecture spec §7).

## Paid traps and their free replacements

| Need | Paid trap (do not use) | Free choice | Why this one |
|---|---|---|---|
| File upload in Forms | Form.io **File** component (premium, needs a Library License) | Our own **Attachment** Form.io component (MIT custom component) that uploads through the Attachment pipeline (ADR-0028) | We need our own upload path anyway for quarantine and scanning; same pattern as the Localised Text component (ADR-0038) |
| Browser login (BFF) | Duende.BFF (production licence required) | ASP.NET Core built-in OpenID Connect + cookie handlers, YARP (MIT) for API proxying | Microsoft-maintained, part of .NET, the pattern RFC 10017 recommends |
| Excel export | EPPlus (commercial), Aspose | **ClosedXML** (MIT) | Most-used free .NET Excel writer, rich formatting, active releases |
| Messaging / Elsa clustering | MassTransit v9+ (commercial) | None needed: direct Release refresh (ADR-0045); Elsa clustering uses its distributed lock, not MassTransit | Removes a component as well as a licence |
| In-process mediator | MediatR 13+ (commercial) | None: modules expose plain interfaces (ADR-0001) | Less indirection |
| Object mapping | AutoMapper 15+ (commercial) | Hand-written mapping, or **Mapperly** (Apache-2.0, source generator) where it saves real work | Compile-time, no reflection |
| Test assertions | FluentAssertions 8+ (commercial) | **Shouldly** (BSD-3) or **AwesomeAssertions** (Apache-2.0, FluentAssertions 7 fork) | **Shouldly 4.3.0 chosen** in Phase 0 (issue #52); AwesomeAssertions is the fallback |
| PDF (e.g. Submission Receipts, if needed) | QuestPDF (free only under a revenue cap), iText (AGPL/commercial) | **PDFsharp + MigraDoc** (MIT) | Mature, Arabic text needs a Phase 0 check |
| Image processing (if needed) | ImageSharp (commercial above a revenue cap) | **SkiaSharp** (MIT) | Microsoft-backed |
| Data grid | AG Grid Enterprise, MUI X Pro/Premium | TanStack Table (MIT) (ADR-0043) | Licences of the paid ones forbid low-code use |
| Charts | Highcharts | Apache ECharts (Apache-2.0) (ADR-0043) | |
| Secrets | HashiCorp Vault (BSL) | OpenBao (MPL-2.0) (ADR-0046) | |
| Object storage | MinIO (archived) | SeaweedFS (Apache-2.0) (ADR-0046) | |
| JSON Schema validation | JsonSchema.Net (maintenance-fee EULA) | Corvus.JsonSchema (Apache-2.0), only if needed (ADR-0008) | |
| Identity support | Red Hat build of Keycloak (subscription) | Community Keycloak with the upgrade routine (ADR-0014) | The paid fallback is dropped |
| Developer machines | Docker Desktop (paid for organisations above 250 staff or USD 10M revenue) | **Docker Engine inside WSL 2** (Apache-2.0) | Same engine and Compose as production (ADR-0044) |
| Arabic/English fonts | Commercial fonts | SIL Open Font License fonts (e.g. IBM Plex Sans Arabic, Noto Sans Arabic) | Bundled locally (ADR-0010) |

If EGX legal refuses the AGPL exception, the free fallback for observability is VictoriaMetrics and VictoriaLogs plus Jaeger (all Apache-2.0).

## Considered Options

- Allow paid components where they are best in class: rejected by the owner.
- Pin the last free version of libraries that went commercial: no security fixes after support ends; allowed only as a short stop-gap.

## Amendment (2026-12-11)

Two recorded exceptions: `Oracle.ManagedDataAccess.Core` for the Oracle Data Source (free of charge, not open source; ADR-0024 requires Oracle and no open-source driver exists), and Telerik Reporting per ADR-0051. The load tool is Gatling OSS (Apache-2.0); k6 is AGPL and is not used.

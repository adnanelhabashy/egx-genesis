# Observability metrics

Every platform metric is published on the `EgxGenesis.Platform` meter and exported through
OpenTelemetry (`OpenTelemetry:OtlpEndpoint`, see [deployment](deployment.md)). Alert rules in
#110 read these names.

| Metric | Type | Description |
|---|---|---|
| egx.outbox.backlog | ObservableGauge | Pending or claimed notification outbox messages. |
| egx.outbox.oldest_age_seconds | ObservableGauge | Age in seconds of the oldest pending or claimed outbox message. |
| egx.resume.failures | Counter | Failed Workflow resume attempts. |
| egx.host.refresh_failures | Counter | Failed host Release refresh attempts. |
| egx.audit.chain_breaks | Counter | Audit hash-chain breaks found by the audit job. |
| egx.audit.forward_lag_seconds | ObservableGauge | Seconds between now and the last forwarded audit record's `occurred_at`. |
| egx.idempotency.conflicts | Counter | Idempotency-Key conflicts: key reused with a different payload or request still in progress. |
| egx.incident.open | ObservableGauge | Current open Incidents, tagged `application`. |
| egx.incident.oldest_age_seconds | ObservableGauge | Seconds since the oldest open Incident was opened, tagged `application`. |

---
status: accepted
---

# Develop on GitHub; move to EGX GitLab when development is finished

During initial development the repository, issues and development CI live on GitHub. When development is finished, everything moves to EGX's GitLab, and all later changes are made there.

Guardrails:

- The move happens before production. Every production image is built by EGX GitLab CI on EGX runners, signed, given an SBOM, vulnerability-scanned and pushed to the internal registry; production accepts only signed images from that registry. Nothing built on GitHub runs in production.
- No production credentials, real Business Records (e.g. Disclosures), Partner data or EGX-internal hostnames and addresses are stored in the GitHub repository or its CI. Development CI uses test data only.
- Build, test and packaging steps live in plain scripts in the repository, called by GitHub Actions now and GitLab CI later, so the move does not rewrite the pipeline.

## Consequences

The GitHub wayfinder map, ADRs and glossary move with the code. `docs/agents/issue-tracker.md` must be switched to GitLab at the move (re-run the setup skill).

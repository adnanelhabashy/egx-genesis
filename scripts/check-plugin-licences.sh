#!/usr/bin/env bash
# Code Plugin licence gate (ADR-0050, ADR-0056, issue #163). Checks each plugin.json path
# passed as an argument against ADR-0050's explicit allowlist. AGPL-3.0 is not allowed:
# ADR-0046/ADR-0050 permit it only for unmodified separate services, and a Code Plugin is
# compiled into the platform image.
set -euo pipefail

allowed=(
  MIT Apache-2.0 BSD-2-Clause BSD-3-Clause ISC 0BSD MPL-2.0 PostgreSQL
  Unlicense WTFPL CC0-1.0 OFL-1.1
)

status=0
for manifest in "$@"; do
  if [[ ! -f "$manifest" ]]; then
    echo "plugin manifest not found: $manifest" >&2
    exit 2
  fi
  read -r plugin_id licence < <(node -e '
    const fs = require("node:fs");
    const manifest = JSON.parse(fs.readFileSync(process.argv[1], "utf8"));
    process.stdout.write(`${manifest.id ?? ""} ${manifest.licence ?? ""}\n`);
  ' "$manifest")
  allowed_licence=false
  for candidate in "${allowed[@]}"; do
    if [[ "$licence" == "$candidate" ]]; then
      allowed_licence=true
      break
    fi
  done
  if [[ "$allowed_licence" != true ]]; then
    echo "plugin ${plugin_id}: licence ${licence} is not allowed"
    status=1
  fi
done
exit "$status"

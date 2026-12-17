#!/usr/bin/env bash
# Build everything. Called by CI and developers alike (ADR-0039).
set -euo pipefail
cd "$(dirname "$0")/.."

# Telerik packages come from the licensed mirror when TELERIK_MIRROR is set (ADR-0051);
# credentials stay in the environment and the temporary NuGet config is removed on exit.
if [[ -n "${TELERIK_MIRROR:-}" ]]; then
  [[ -n "${TELERIK_NUGET_USER:-}" && -n "${TELERIK_NUGET_PASSWORD:-}" ]] ||
    { echo "build.sh: TELERIK_NUGET_USER and TELERIK_NUGET_PASSWORD are required with TELERIK_MIRROR" >&2; exit 2; }
  nuget_dir=$(mktemp -d)
  trap 'rm -rf "$nuget_dir"' EXIT
  chmod 700 "$nuget_dir"
  nuget_config="$nuget_dir/NuGet.Config"
  cat > "$nuget_config" <<'EOF'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
</configuration>
EOF
  dotnet_config=$nuget_config
  if command -v cygpath >/dev/null 2>&1; then dotnet_config=$(cygpath -w "$nuget_config"); fi
  dotnet nuget add source "$TELERIK_MIRROR" --name telerik --configfile "$dotnet_config" \
    --username "$TELERIK_NUGET_USER" --password "$TELERIK_NUGET_PASSWORD" \
    --store-password-in-clear-text >/dev/null
  if [[ -z "${TELERIK_LICENSE_PATH:-}" && -n "${TELERIK_LICENSE_FILE:-}" ]]; then
    export TELERIK_LICENSE_PATH="$TELERIK_LICENSE_FILE"
  fi
  dotnet restore src/EgxGenesis.slnx --configfile "$dotnet_config"
  dotnet build src/EgxGenesis.slnx --no-restore
else
  dotnet build src/EgxGenesis.slnx
fi
npm ci --prefix web
npm run build --prefix web

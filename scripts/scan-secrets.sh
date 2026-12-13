#!/usr/bin/env bash
# Secret scan (issue #193, ADR-0039). Fails when a credential is committed.
# GitHub Actions scans the checked-out commit and its ancestry on every pull request and push;
# GitLab CI reuses this script after the move (#112).
#
#   scripts/scan-secrets.sh             scan commits reachable from HEAD
#   scripts/scan-secrets.sh --history   scan every ref (full clone)
#
# The pinned gitleaks release is downloaded once into the user cache and
# verified by SHA-256. Set GITLEAKS_BIN to use a mirrored binary instead (the
# GitLab runners do this; the dependency register records the version).
set -euo pipefail
cd "$(dirname "$0")/.."

gitleaks_version=8.30.1
cache="${XDG_CACHE_HOME:-$HOME/.cache}/egx-genesis/gitleaks/v$gitleaks_version"

usage() {
  echo "usage: scripts/scan-secrets.sh [--history] [--source <repository>]" >&2
}

history=false
source_dir="."
while [[ $# -gt 0 ]]; do
  case "$1" in
    --history) history=true ;;
    --source)
      shift
      source_dir="${1:-}"
      [[ -n "$source_dir" ]] || { usage; exit 2; }
      ;;
    *) usage; exit 2 ;;
  esac
  shift
done

sha256() {
  if command -v sha256sum >/dev/null 2>&1; then
    sha256sum "$1" | cut -d' ' -f1
  else
    shasum -a 256 "$1" | cut -d' ' -f1
  fi
}

install_gitleaks() (
  local os arch asset expected staging
  os=$(uname -s | tr '[:upper:]' '[:lower:]')
  case "$os" in mingw*|msys*) os=windows ;; esac # Git Bash on a Windows developer box
  case "$(uname -m)" in
    x86_64|amd64) arch=x64 ;;
    arm64|aarch64) arch=arm64 ;;
    *) echo "scan-secrets: unsupported architecture $(uname -m)" >&2; exit 2 ;;
  esac

  case "$os-$arch" in
    darwin-arm64) expected=b40ab0ae55c505963e365f271a8d3846efbc170aa17f2607f13df610a9aeb6a5 ;;
    darwin-x64) expected=dfe101a4db2255fc85120ac7f3d25e4342c3c20cf749f2c20a18081af1952709 ;;
    linux-arm64) expected=e4a487ee7ccd7d3a7f7ec08657610aa3606637dab924210b3aee62570fb4b080 ;;
    linux-x64) expected=551f6fc83ea457d62a0d98237cbad105af8d557003051f41f3e7ca7b3f2470eb ;;
    windows-x64) expected=d29144deff3a68aa93ced33dddf84b7fdc26070add4aa0f4513094c8332afc4e ;;
    *) echo "scan-secrets: unsupported platform $os-$arch" >&2; exit 2 ;;
  esac
  asset="gitleaks_${gitleaks_version}_${os}_${arch}.tar.gz"
  [[ $os == windows ]] && asset="${asset%.tar.gz}.zip"

  mkdir -p "$cache"
  staging=$(mktemp -d "$cache/install.XXXXXX")
  trap 'rm -rf "$staging"' EXIT

  echo "scan-secrets: downloading gitleaks v$gitleaks_version" >&2
  curl -fsSL --retry 5 --retry-all-errors -o "$staging/$asset" \
    "https://github.com/gitleaks/gitleaks/releases/download/v$gitleaks_version/$asset"
  if [[ "$(sha256 "$staging/$asset")" != "$expected" ]]; then
    echo "scan-secrets: SHA-256 mismatch for $asset" >&2
    exit 2
  fi
  if [[ $os == windows ]]; then
    # Git Bash runs $cache/gitleaks by finding gitleaks.exe.
    unzip -q -o "$staging/$asset" gitleaks.exe -d "$staging"
    mv -f "$staging/gitleaks.exe" "$cache/gitleaks.exe"
  else
    tar -xzf "$staging/$asset" -C "$staging" gitleaks
    mv -f "$staging/gitleaks" "$cache/gitleaks"
  fi
)

if [[ -n "${GITLEAKS_BIN:-}" ]]; then
  gitleaks=$GITLEAKS_BIN
  [[ -x "$gitleaks" ]] || { echo "scan-secrets: GITLEAKS_BIN is not executable: $gitleaks" >&2; exit 2; }
else
  gitleaks="$cache/gitleaks"
  if [[ ! -x "$gitleaks" ]]; then
    install_gitleaks
  fi
fi

shallow=$(git -C "$source_dir" rev-parse --is-shallow-repository)
if [[ "$shallow" == "true" ]]; then
  echo "scan-secrets: a full clone is required; run 'git fetch --unshallow' first" >&2
  exit 2
fi

log_opts=HEAD
if $history; then
  log_opts=--all
fi

"$gitleaks" git "$source_dir" --config .gitleaks.toml \
  --log-opts="--diff-merges=first-parent $log_opts" --no-banner --redact --verbose

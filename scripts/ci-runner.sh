#!/usr/bin/env bash
# Local GitHub Actions runners (deploy/ci-runner/compose.yml): start | stop | status.
# Uses the GitHub CLI login to register; the token is never written to disk.
# Jobs go to these runners only while the repository variable CI_RUNS_ON is set:
#   gh variable set CI_RUNS_ON --body '["self-hosted","egx-local"]'   # local runners
#   gh variable delete CI_RUNS_ON                                     # back to GitHub-hosted
# A teammate's own runner: register it on this repo with its own label (e.g. egx-hossam), then
#   gh variable set CI_RUNS_ON_<github user> --body '["self-hosted","egx-hossam"]'
# and that person's pushes run there; delete the variable to share these runners again.
set -euo pipefail
cd "$(dirname "$0")/../deploy/ci-runner"
case "${1:-status}" in
  start)
    ACCESS_TOKEN="$(gh auth token)" docker compose up -d
    ;;
  stop)
    # Without a token Compose refuses the file; a placeholder is enough to stop.
    ACCESS_TOKEN=unused docker compose down
    ;;
  status)
    ACCESS_TOKEN=unused docker compose ps --format '{{.Service}} {{.State}}'
    gh api repos/adnanelhabashy/egx-genesis/actions/runners \
      -q '.runners[] | "\(.name) \(.status) busy=\(.busy)"'
    echo "CI_RUNS_ON=$(gh variable get CI_RUNS_ON 2>/dev/null || echo 'unset (GitHub-hosted)')"
    ;;
  *)
    echo "usage: $0 start|stop|status" >&2
    exit 2
    ;;
esac

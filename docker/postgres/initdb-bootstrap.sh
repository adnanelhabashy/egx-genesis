#!/bin/sh
# Dev-only initdb wrapper: supplies the throwaway verifier variables to bootstrap.sql,
# which cannot run as a bare .sql initdb script because its psql variables would be unset.
# A subshell keeps set/options and positional parameters away from the entrypoint if sourced.
(
    set -eu
    for role in applications access records workflows rules integrations endpoints audit deploy app ddl reporting audit_reader retention; do
        eval "verifier=\${EGX_${role}_PASSWORD:-egx-$(printf '%s' "$role" | tr '_' '-')-dev-only}"
        set -- "$@" -v "${role}_verifier=${verifier}"
    done
    exec psql -U "$POSTGRES_USER" -d "$POSTGRES_DB" -v ON_ERROR_STOP=1 "$@" -f /opt/egx/bootstrap.sql
)

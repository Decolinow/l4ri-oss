#!/usr/bin/env bash
# Sourced by the smoke scripts: the MongoDB settings every Compose project of the community install needs (compose.yaml requires
# MONGO_PASSWORD, MONGO_APP_PASSWORD, MONGO_BACKUP_PASSWORD and MONGO_TLS_DIR). Generates throwaway passwords and a throwaway CA
# and server certificate (scripts/mongo-tls.sh) in a temporary directory.
#   mongo_smoke_env_setup     exports the variables (call once, before the first compose command)
#   mongo_smoke_env_cleanup   removes the temporary certificates (call from the cleanup trap)

mongo_smoke_env_setup() {
    local lib_dir
    lib_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
    export MONGO_PASSWORD="$(openssl rand -hex 16)"
    export MONGO_APP_PASSWORD="$(openssl rand -hex 16)"
    export MONGO_BACKUP_PASSWORD="$(openssl rand -hex 16)"
    mongo_smoke_tls_root="$(mktemp -d)"
    "$lib_dir/mongo-tls.sh" --out "$mongo_smoke_tls_root/tls" --ca-dir "$mongo_smoke_tls_root/ca" >/dev/null 2>&1 \
        || { echo "Could not generate the MongoDB test certificates" >&2; return 1; }
    export MONGO_TLS_DIR="$mongo_smoke_tls_root/tls"
}

mongo_smoke_env_cleanup() {
    [[ -n "${mongo_smoke_tls_root:-}" ]] || return 0
    rm -f -- "$mongo_smoke_tls_root/tls/ca.pem" "$mongo_smoke_tls_root/tls/server.pem" "$mongo_smoke_tls_root/ca/ca.key"
    rmdir -- "$mongo_smoke_tls_root/tls" "$mongo_smoke_tls_root/ca" "$mongo_smoke_tls_root" 2>/dev/null || true
}

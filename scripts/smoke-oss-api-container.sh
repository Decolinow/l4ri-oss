#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
compose_file="$repo_root/Lari/Lari.AI.Api/compose.yaml"

command -v docker >/dev/null 2>&1 || { echo "docker CLI is required" >&2; exit 1; }
command -v curl >/dev/null 2>&1 || { echo "curl is required" >&2; exit 1; }
command -v openssl >/dev/null 2>&1 || { echo "openssl is required" >&2; exit 1; }
command -v python3 >/dev/null 2>&1 || { echo "python3 is required" >&2; exit 1; }
docker compose version >/dev/null

project="l4ri-api-smoke-$(date +%s)-$$-$(openssl rand -hex 4)"
image="l4ri-api:smoke-${project#l4ri-api-smoke-}"
port="$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()')"
env_file="$(mktemp)"
chmod 600 "$env_file"
source "$repo_root/scripts/lib-mongo-smoke.sh"
mongo_smoke_env_setup   # exports MONGO_PASSWORD, MONGO_APP_PASSWORD, MONGO_BACKUP_PASSWORD, MONGO_TLS_DIR
printf 'LARI_ENCRYPTION_KEY=%s\nNEO4J_PASSWORD=%s\nMONGO_PASSWORD=%s\nMONGO_APP_PASSWORD=%s\nMONGO_BACKUP_PASSWORD=%s\nMONGO_TLS_DIR=%s\nREDIS_PASSWORD=%s\nLARI_API_PORT=%s\nLARI_API_IMAGE=%s\n' \
    "$(openssl rand -hex 32)" "$(openssl rand -hex 16)" "$MONGO_PASSWORD" "$MONGO_APP_PASSWORD" "$MONGO_BACKUP_PASSWORD" "$MONGO_TLS_DIR" "$(openssl rand -hex 16)" "$port" "$image" > "$env_file"

compose=(docker compose --project-name "$project" --env-file "$env_file" --file "$compose_file")

cleanup() {
    result=$?
    if [[ $result -ne 0 ]]; then
        "${compose[@]}" logs --no-color --tail 80 api >&2 || true
    fi
    "${compose[@]}" down --remove-orphans --volumes --timeout 10 >/dev/null 2>&1 || true
    docker image rm "$image" >/dev/null 2>&1 || true
    rm -f "$env_file"
    mongo_smoke_env_cleanup
    exit "$result"
}
trap cleanup EXIT

if [[ -n "$("${compose[@]}" ps --all --quiet 2>/dev/null || true)" ]]; then
    echo "Refusing to use non-empty Compose project $project" >&2
    exit 1
fi

"${compose[@]}" up --detach --build --no-color
base_url="http://127.0.0.1:${port}"
ready=false
for attempt in $(seq 1 180); do
    if curl --fail --silent "$base_url/health/ready" >/dev/null 2>&1; then
        ready=true
        break
    fi
    sleep 1
done

if [[ "$ready" != true ]]; then
    echo "OSS API did not become ready at $base_url/health/ready" >&2
    exit 1
fi

curl --fail --silent --show-error "$base_url/api/lari/status" >/dev/null

if "${compose[@]}" exec --no-TTY api sh -c \
    'find /app -type f -iname "*enter""prise*.dll" -print -quit | grep -q .' ; then
    echo "OSS API image contains an assembly outside the community distribution" >&2
    exit 1
fi

image_id="$(docker image inspect --format '{{.Id}}' "$image")"
echo "OSS API container smoke passed: readiness and status endpoints returned 200; no assemblies outside the community distribution found."
echo "Local image ID: $image_id"

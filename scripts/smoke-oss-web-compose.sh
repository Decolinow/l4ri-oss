#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
compose_file="$repo_root/Lari/Lari.AI.Api/compose.yaml"

for command_name in docker curl openssl python3; do
    command -v "$command_name" >/dev/null 2>&1 || { echo "$command_name is required" >&2; exit 1; }
done

suffix="$(date +%s)-$$-$(openssl rand -hex 4)"
project="lari-oss-stack-smoke-$suffix"
api_image="lari-api:stack-smoke-$suffix"
frontend_image="lari-oss-web:stack-smoke-$suffix"
api_port="$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()')"
frontend_port="$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()')"
while [[ "$frontend_port" == "$api_port" ]]; do
    frontend_port="$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()')"
done

export LARI_ENCRYPTION_KEY="$(openssl rand -base64 32 | tr -d '\n')"
export NEO4J_PASSWORD="$(openssl rand -hex 16)"
source "$repo_root/scripts/lib-mongo-smoke.sh"
mongo_smoke_env_setup   # MONGO_PASSWORD (root, used only by mongo-init), MONGO_APP_PASSWORD, MONGO_BACKUP_PASSWORD, MONGO_TLS_DIR
export REDIS_PASSWORD="$(openssl rand -hex 16)"
export LARI_API_IMAGE="$api_image"
export LARI_FRONTEND_IMAGE="$frontend_image"
export LARI_API_PORT="$api_port"
export LARI_FRONTEND_PORT="$frontend_port"
export LARI_API_URL="http://localhost:$api_port"
export LARI_FRONTEND_ORIGIN="http://localhost:$frontend_port"

compose=(docker compose --file "$compose_file" --profile web --project-name "$project")
log_file="$(mktemp)"
response_file="$(mktemp)"

cleanup() {
    result=$?
    trap - EXIT
    if [[ $result -ne 0 ]]; then
        tail -n 100 "$log_file" >&2 || true
        "${compose[@]}" logs --tail 60 >&2 || true
    fi
    "${compose[@]}" down --remove-orphans --volumes >/dev/null 2>&1 || true
    docker image rm "$api_image" "$frontend_image" >/dev/null 2>&1 || true
    mongo_smoke_env_cleanup
    rm -f "$log_file" "$response_file"
    exit "$result"
}
trap cleanup EXIT

if ! "${compose[@]}" up --detach --build >"$log_file" 2>&1; then
    tail -n 100 "$log_file" >&2
    exit 1
fi

api_url="http://127.0.0.1:$api_port"
frontend_url="http://127.0.0.1:$frontend_port"
api_ready=false
for attempt in $(seq 1 180); do
    if curl --fail --silent "$api_url/health/ready" -o "$response_file" 2>/dev/null; then
        api_ready=true
        break
    fi
    sleep 1
done
if [[ "$api_ready" != true ]]; then
    echo "OSS API did not become ready at $api_url" >&2
    exit 1
fi

frontend_ready=false
for attempt in $(seq 1 60); do
    if curl --fail --silent "$frontend_url/config.js" -o "$response_file" 2>/dev/null; then
        frontend_ready=true
        break
    fi
    sleep 1
done
if [[ "$frontend_ready" != true ]]; then
    echo "OSS frontend did not serve runtime config at $frontend_url" >&2
    exit 1
fi

grep -Fq "$LARI_API_URL" "$response_file"
curl --fail --silent --show-error "$frontend_url/" -o "$response_file"
grep -Fq 'id="root"' "$response_file"
curl --fail --silent --show-error "$frontend_url/admin/storage" -o "$response_file"
grep -Fq 'id="root"' "$response_file"
curl --fail --silent --show-error "$api_url/api/lari/status" -o "$response_file"

frontend_container="$("${compose[@]}" ps --quiet frontend)"
if [[ -z "$frontend_container" ]]; then
    echo "Compose did not report a frontend container" >&2
    exit 1
fi
frontend_healthy=false
for attempt in $(seq 1 60); do
    if [[ "$(docker inspect --format '{{.State.Health.Status}}' "$frontend_container")" == "healthy" ]]; then
        frontend_healthy=true
        break
    fi
    sleep 1
done
if [[ "$frontend_healthy" != true ]]; then
    echo "OSS frontend container did not become healthy" >&2
    exit 1
fi
if [[ "$(docker inspect --format '{{.HostConfig.ReadonlyRootfs}} {{.HostConfig.CapDrop}}' "$frontend_container")" != "true [ALL]" ]]; then
    echo "OSS frontend container must run with a read-only root filesystem and all capabilities dropped" >&2
    exit 1
fi
if ! "${compose[@]}" port frontend 8080 | grep -Fq "127.0.0.1:$frontend_port"; then
    echo "OSS frontend container port 8080 is not published on 127.0.0.1:$frontend_port" >&2
    exit 1
fi

echo "OSS Compose web profile passed: API readiness/status and frontend root/deep-link returned HTTP 200 on container port 8080 (healthy, read-only root filesystem, no capabilities); runtime API URL matched the selected API port."

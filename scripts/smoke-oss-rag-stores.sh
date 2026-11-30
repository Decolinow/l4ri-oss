#!/usr/bin/env bash
# Smoke of the RAG backends of the community Compose install, without any provider key: starts a disposable Compose
# project (API, MongoDB, Qdrant, Neo4j), checks that the three stores are healthy, internal-only and hardened, that the API lists the
# qdrant and neo4j modules as enabled for the bootstrap tenant, and that creating and deleting a RAG collection through
# the API creates and removes the matching collection in Qdrant (which proves the API reaches Qdrant). Document
# ingestion needs an embedding provider and is not covered; see docs/rag/validate-locally.md.
# See docs/operations/container-smoke-tests.md.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
compose_file="$repo_root/Lari/Lari.AI.Api/compose.yaml"

for command_name in docker curl openssl python3; do
    command -v "$command_name" >/dev/null 2>&1 || { echo "$command_name is required" >&2; exit 1; }
done

suffix="$(date +%s)-$$-$(openssl rand -hex 4)"
project="lari-oss-rag-smoke-$suffix"
api_image="lari-api:rag-smoke-$suffix"
api_port="$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()')"

export LARI_ENCRYPTION_KEY="$(openssl rand -base64 32 | tr -d '\n')"
export NEO4J_PASSWORD="$(openssl rand -hex 16)"
fail() { echo "$*" >&2; exit 1; }
source "$repo_root/scripts/lib-status-smoke.sh"
source "$repo_root/scripts/lib-mongo-smoke.sh"
mongo_smoke_env_setup   # MONGO_PASSWORD (root, used only by mongo-init), MONGO_APP_PASSWORD, MONGO_BACKUP_PASSWORD, MONGO_TLS_DIR
export REDIS_PASSWORD="$(openssl rand -hex 16)"
export LARI_API_IMAGE="$api_image"
export LARI_API_PORT="$api_port"

compose=(docker compose --file "$compose_file" --project-name "$project")
log_file="$(mktemp)"

cleanup() {
    result=$?
    trap - EXIT
    if [[ $result -ne 0 ]]; then
        tail -n 100 "$log_file" >&2 || true
        "${compose[@]}" logs --no-color --tail 60 >&2 || true
    fi
    # --volumes removes the named Qdrant and Neo4j volumes of this disposable project.
    "${compose[@]}" down --remove-orphans --volumes --timeout 10 >/dev/null 2>&1 || true
    docker image rm "$api_image" >/dev/null 2>&1 || true
    mongo_smoke_env_cleanup
    rm -f "$log_file"
    exit "$result"
}
trap cleanup EXIT

if [[ -n "$("${compose[@]}" ps --all --quiet 2>/dev/null || true)" ]]; then
    echo "Refusing to use non-empty Compose project $project" >&2
    exit 1
fi

# The password is required: Compose must refuse to start without it.
if (unset NEO4J_PASSWORD; "${compose[@]}" config --quiet >/dev/null 2>&1); then
    echo "compose.yaml accepted a missing NEO4J_PASSWORD" >&2
    exit 1
fi

# `up --wait` returns when every service is running and healthy, so the health checks of both stores are exercised.
if ! "${compose[@]}" up --detach --build --wait --wait-timeout 240 >"$log_file" 2>&1; then
    tail -n 100 "$log_file" >&2
    exit 1
fi

api_url="http://127.0.0.1:$api_port"
# The container is "running" before Kestrel listens (the API creates its MongoDB indexes first), and a reset connection
# is not retried by curl itself: poll instead.
api_ready=false
for _ in $(seq 1 120); do
    if curl --fail --silent "$api_url/health/ready" -o /dev/null 2>/dev/null; then api_ready=true; break; fi
    sleep 1
done
[[ "$api_ready" == true ]] || { echo "The API did not become ready at $api_url" >&2; exit 1; }

for service in mongo qdrant neo4j; do
    container="$("${compose[@]}" ps --quiet "$service")"
    [[ -n "$container" ]] || { echo "Compose did not report a $service container" >&2; exit 1; }
    [[ "$(docker inspect --format '{{.State.Health.Status}}' "$container")" == "healthy" ]] \
        || { echo "$service container is not healthy" >&2; exit 1; }
    [[ "$(docker inspect --format '{{len .HostConfig.PortBindings}} {{.HostConfig.CapDrop}}' "$container")" == "0 [ALL]" ]] \
        || { echo "$service must publish no port and drop all capabilities" >&2; exit 1; }
    internal_only="$(docker inspect --format '{{range $name, $_ := .NetworkSettings.Networks}}{{$name}} {{end}}' "$container")"
    [[ "$internal_only" == "${project}_stores " ]] \
        || { echo "$service must be attached to the internal stores network only (found: $internal_only)" >&2; exit 1; }
done

# Qdrant REST through the container (the image has no curl: bash /dev/tcp).
qdrant_get() {
    "${compose[@]}" exec --no-TTY qdrant bash -c \
        "exec 3<>/dev/tcp/127.0.0.1/6333; printf 'GET $1 HTTP/1.0\r\nHost: localhost\r\n\r\n' >&3; cat <&3" \
        | tr -d '\r' | sed '1,/^$/d'
}
collection_count() {
    qdrant_get /collections | python3 -c 'import json,sys; print(len(json.load(sys.stdin)["result"]["collections"]))'
}

# Neo4j answers a Cypher query with the generated password.
"${compose[@]}" exec --no-TTY neo4j cypher-shell -u neo4j -p "$NEO4J_PASSWORD" 'RETURN 1 AS ok' | grep -Fq 1

# Administrator and the module list of the bootstrap tenant.
user_name="smoke-$(openssl rand -hex 6)"
password="Aa1!$(openssl rand -hex 12)"
json_field() { python3 -c 'import json,sys; print(json.load(sys.stdin)[sys.argv[1]])' "$1"; }
curl --fail --silent --show-error -o /dev/null -X POST "$api_url/api/auth/bootstrap" \
    -H 'Content-Type: application/json' \
    -d "{\"tenantId\":\"default\",\"userName\":\"$user_name\",\"email\":\"$user_name@example.test\",\"displayName\":\"$user_name\",\"password\":\"$password\"}"
token="$(curl --fail --silent --show-error -X POST "$api_url/api/auth/login" \
    -H 'Content-Type: application/json' \
    -d "{\"tenantId\":\"default\",\"identifier\":\"$user_name\",\"password\":\"$password\"}" | json_field accessToken)"
auth=(-H "Authorization: Bearer $token")

modules="$(curl --fail --silent --show-error "$api_url/api/admin/modules" "${auth[@]}")"
python3 - "$modules" <<'PY'
import json, sys
modules = {m["name"]: m for m in json.loads(sys.argv[1])}
for name in ("qdrant", "neo4j", "openrouter", "anthropic", "google-gemini", "documents", "prompts", "skills", "storage-local", "usage-analytics", "in-memory-eventbus"):
    if name not in modules:
        sys.exit("module %s is not registered in the API" % name)
    if not modules[name]["isEnabled"]:
        sys.exit("module %s is not enabled for the bootstrap tenant" % name)
if modules.get("in-memory-vector", {}).get("isEnabled"):
    sys.exit("in-memory-vector must stay off while Qdrant is installed")
PY
if grep -Fq "$NEO4J_PASSWORD" <<<"$modules"; then
    echo "The admin module list echoes the Neo4j password" >&2
    exit 1
fi

# The System status screen sees the four stores: the first administrator holds lari.platform.view, so the host section of the status
# answers with the probe of MongoDB, Redis, Qdrant and Neo4j, and the storage view with a measured Qdrant and Neo4j source.
smoke_wait_status_healthy "$api_url" "$token" mongodb redis qdrant neo4j
smoke_wait_storage_ok "$api_url" "$token" qdrant neo4j

# Creating a collection makes the API call Qdrant; deleting it removes the Qdrant collection again.
before="$(collection_count)"
collection_id="$(curl --fail --silent --show-error -X POST "$api_url/api/admin/rag/collections" "${auth[@]}" \
    -H 'Content-Type: application/json' \
    -d "{\"name\":\"smoke-$suffix\",\"description\":\"rag stores smoke\",\"isEnabled\":true}" | json_field id)"
after_create="$(collection_count)"
if [[ "$after_create" != "$((before + 1))" ]]; then
    echo "Expected one new Qdrant collection after creating a RAG collection (before=$before, after=$after_create)" >&2
    exit 1
fi
curl --fail --silent --show-error -o /dev/null -X DELETE "$api_url/api/admin/rag/collections/$collection_id" "${auth[@]}"
after_delete="$(collection_count)"
if [[ "$after_delete" != "$before" ]]; then
    echo "The Qdrant collection was not removed after deleting the RAG collection (before=$before, after=$after_delete)" >&2
    exit 1
fi

echo "OSS RAG stores smoke passed: MongoDB, Qdrant and Neo4j healthy, internal-only, no published ports, all capabilities dropped; the API lists both modules enabled; the System status reports MongoDB, Redis, Qdrant and Neo4j healthy and the storage view measures Qdrant and Neo4j; a RAG collection was created in and removed from Qdrant. Document ingestion (needs an embedding provider) and Neo4j graph writes are covered by docs/rag/validate-locally.md."

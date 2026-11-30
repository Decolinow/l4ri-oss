#!/usr/bin/env bash
# First-chat smoke of the community API container without any key or network access: starts the Compose API with the
# offline local-echo provider selected, creates the administrator, checks the default modules are enabled, sends
# one chat message and checks the streamed reply, then asks for one tool call. See docs/operations/container-smoke-tests.md.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
compose_file="$repo_root/Lari/Lari.AI.Api/compose.yaml"

for command_name in docker curl openssl python3; do
    command -v "$command_name" >/dev/null 2>&1 || { echo "$command_name is required" >&2; exit 1; }
done

suffix="$(date +%s)-$$-$(openssl rand -hex 4)"
project="lari-oss-chat-smoke-$suffix"
api_image="lari-api:chat-smoke-$suffix"
api_port="$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()')"

export LARI_ENCRYPTION_KEY="$(openssl rand -base64 32 | tr -d '\n')"
export NEO4J_PASSWORD="$(openssl rand -hex 16)"
source "$repo_root/scripts/lib-mongo-smoke.sh"
mongo_smoke_env_setup   # MONGO_PASSWORD (root, used only by mongo-init), MONGO_APP_PASSWORD, MONGO_BACKUP_PASSWORD, MONGO_TLS_DIR
export REDIS_PASSWORD="$(openssl rand -hex 16)"
export LARI_API_IMAGE="$api_image"
export LARI_API_PORT="$api_port"
# The documented keyless settings: select the offline provider and give the default agent a model name.
export DefaultAgent__ChatClientName="local-echo"
export DefaultAgent__ModelId="local-echo-1"

compose=(docker compose --file "$compose_file" --project-name "$project")
log_file="$(mktemp)"

cleanup() {
    result=$?
    trap - EXIT
    if [[ $result -ne 0 ]]; then
        tail -n 100 "$log_file" >&2 || true
        "${compose[@]}" logs --tail 80 >&2 || true
    fi
    "${compose[@]}" down --remove-orphans --volumes >/dev/null 2>&1 || true
    docker image rm "$api_image" >/dev/null 2>&1 || true
    mongo_smoke_env_cleanup
    rm -f "$log_file"
    exit "$result"
}
trap cleanup EXIT

if ! "${compose[@]}" up --detach --build >"$log_file" 2>&1; then
    tail -n 100 "$log_file" >&2
    exit 1
fi

api_url="http://127.0.0.1:$api_port"
api_ready=false
for attempt in $(seq 1 180); do
    if curl --fail --silent "$api_url/health/ready" -o /dev/null 2>/dev/null; then
        api_ready=true
        break
    fi
    sleep 1
done
if [[ "$api_ready" != true ]]; then
    echo "OSS API did not become ready at $api_url" >&2
    exit 1
fi

# Synthetic administrator, never printed and never reused.
user_name="smoke-$(openssl rand -hex 6)"
password="Aa1!$(openssl rand -hex 12)"

json_field() {
    python3 -c 'import json,sys; print(json.load(sys.stdin)[sys.argv[1]])' "$1"
}

status="$(curl --fail --silent --show-error "$api_url/api/auth/status")"
if ! grep -Fq '"requiresBootstrap":true' <<<"$status"; then
    echo "Expected a fresh API that requires the first administrator: $status" >&2
    exit 1
fi

curl --fail --silent --show-error -o /dev/null -X POST "$api_url/api/auth/bootstrap" \
    -H 'Content-Type: application/json' \
    -d "{\"tenantId\":\"default\",\"userName\":\"$user_name\",\"email\":\"$user_name@example.test\",\"displayName\":\"$user_name\",\"password\":\"$password\"}"
token="$(curl --fail --silent --show-error -X POST "$api_url/api/auth/login" \
    -H 'Content-Type: application/json' \
    -d "{\"tenantId\":\"default\",\"identifier\":\"$user_name\",\"password\":\"$password\"}" | json_field accessToken)"
auth=(-H "Authorization: Bearer $token")

# run_chat <message>: starts a default-agent run and prints the run id.
run_chat() {
    python3 -c 'import json,sys; print(json.dumps({"useDefaultAgent": True, "input": sys.argv[1]}))' "$1" \
        | curl --fail --silent --show-error -X POST "$api_url/api/lari/runs" "${auth[@]}" \
            -H 'Content-Type: application/json' --data-binary @- \
        | json_field runId
}

# wait_run <run id>: waits for the terminal event and prints the event list as JSON.
wait_run() {
    local events
    for attempt in $(seq 1 60); do
        events="$(curl --fail --silent --show-error "$api_url/api/lari/runs/$1/events" "${auth[@]}")"
        if python3 -c 'import json,sys; e=json.load(sys.stdin); sys.exit(0 if e and e[-1]["type"] in ("RunCompleted","RunFailed","RunCancelled") else 1)' <<<"$events"; then
            printf '%s' "$events"
            return 0
        fi
        sleep 1
    done
    echo "Run $1 did not reach a terminal event" >&2
    return 1
}

# The Compose install enables the default modules for the first tenant, so the selected offline provider is already on.
modules="$(curl --fail --silent --show-error "$api_url/api/admin/modules" "${auth[@]}")"
python3 - "$modules" <<'PY'
import json, sys
modules = {m["name"]: m["isEnabled"] for m in json.loads(sys.argv[1])}
for name in ("local-echo", "openrouter", "anthropic", "google-gemini", "documents", "prompts", "skills", "storage-local", "usage-analytics", "qdrant", "neo4j"):
    if not modules.get(name):
        sys.exit("default module %s is not enabled after a fresh start" % name)
if modules.get("in-memory-vector"):
    sys.exit("in-memory-vector must stay off while Qdrant is installed")
PY

events="$(wait_run "$(run_chat "hello from the smoke")")"
python3 - "$events" <<'PY'
import json, sys
events = json.loads(sys.argv[1])
if events[-1]["type"] != "RunCompleted":
    sys.exit("Run did not complete: " + events[-1]["type"])
deltas = [e["data"] for e in events if e["type"] == "OutputDeltaProduced"]
reply = "".join(deltas)
if len(deltas) < 2:
    sys.exit("Expected a streamed reply in at least two deltas, got %d" % len(deltas))
if reply != "Local echo: hello from the smoke":
    sys.exit("Unexpected reply: %r" % reply)
PY

# One tool call through the default agent: the offline provider calls the named tool once and reports its result.
tool_events="$(wait_run "$(run_chat "please run tool:generate_guid")")"
python3 - "$tool_events" <<'PY'
import json, re, sys
events = json.loads(sys.argv[1])
if events[-1]["type"] != "RunCompleted":
    sys.exit("Tool run did not complete: " + events[-1]["type"])
types = [e["type"] for e in events]
if not any(t.startswith("ToolCall") for t in types):
    sys.exit("No tool call event in the run: " + ", ".join(types))
reply = "".join(e["data"] for e in events if e["type"] == "OutputDeltaProduced")
if not re.fullmatch(r"Local echo: tool generate_guid returned [0-9a-fA-F-]{32,36}", reply):
    sys.exit("Unexpected tool reply: %r" % reply)
PY

echo "OSS local chat smoke passed: administrator created, the default modules (local-echo, the providers, Qdrant, Neo4j) already enabled, then a streamed reply and one tool call (no key, no outbound network)."

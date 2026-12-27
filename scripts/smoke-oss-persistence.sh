#!/usr/bin/env bash
# Smoke of the MongoDB persistence of the community Compose install, without any provider key: starts a disposable
# Compose project (API and MongoDB; the RAG stores are left out with compose.no-rag-stores.yaml, which must keep
# MongoDB), creates an administrator, a module setting, a secret, an agent and a chat session, restarts the API
# container, and checks that all of it is still there and that the Modules page reports MongoDB as the persistence.
# It then starts a second disposable project with compose.no-persistence.yaml and checks that the same state is NOT kept
# and that the Modules page warns about in-memory state. See docs/operations/container-smoke-tests.md.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
compose_dir="$repo_root/Lari/Lari.AI.Api"

for command_name in docker curl openssl python3; do
    command -v "$command_name" >/dev/null 2>&1 || { echo "$command_name is required" >&2; exit 1; }
done

suffix="$(date +%s)-$$-$(openssl rand -hex 4)"
api_image="lari-api:persistence-smoke-$suffix"
free_port() { python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()'; }

export LARI_ENCRYPTION_KEY="$(openssl rand -base64 32 | tr -d '\n')"
export NEO4J_PASSWORD="$(openssl rand -hex 16)"
source "$repo_root/scripts/lib-mongo-smoke.sh"
source "$repo_root/scripts/lib-status-smoke.sh"
mongo_smoke_env_setup   # MONGO_PASSWORD (root, used only by mongo-init), MONGO_APP_PASSWORD, MONGO_BACKUP_PASSWORD, MONGO_TLS_DIR
export REDIS_PASSWORD="$(openssl rand -hex 16)"
export LARI_API_IMAGE="$api_image"
# The agent below pins the offline provider, so the smoke needs no key and no provider catalog from the network.
export DefaultAgent__ChatClientName="local-echo"
export DefaultAgent__ModelId="local-echo-1"

projects=()
log_file="$(mktemp)"
cleanup() {
    result=$?
    trap - EXIT
    if [[ $result -ne 0 ]]; then
        tail -n 100 "$log_file" >&2 || true
        for project in "${projects[@]}"; do
            docker compose --file "$compose_dir/compose.yaml" --project-name "$project" logs --no-color --tail 60 >&2 2>/dev/null || true
        done
    fi
    for project in "${projects[@]}"; do
        # --volumes removes the named volumes of these disposable projects only.
        docker compose --file "$compose_dir/compose.yaml" --project-name "$project" down --remove-orphans --volumes --timeout 10 >/dev/null 2>&1 || true
    done
    docker image rm "$api_image" >/dev/null 2>&1 || true
    mongo_smoke_env_cleanup
    rm -f "$log_file"
    exit "$result"
}
trap cleanup EXIT

json_field() { python3 -c 'import json,sys; print(json.load(sys.stdin)[sys.argv[1]])' "$1"; }
fail() { echo "$*" >&2; exit 1; }
password="Aa1!$(openssl rand -hex 12)"

wait_ready() {
    for _ in $(seq 1 120); do
        curl --fail --silent -o /dev/null "$1/health/ready" 2>/dev/null && return 0
        sleep 1
    done
    fail "The API did not become ready at $1"
}

login() {
    curl --fail --silent --show-error -X POST "$1/api/auth/login" -H 'Content-Type: application/json' \
        -d "{\"tenantId\":\"default\",\"identifier\":\"$2\",\"password\":\"$password\"}" | json_field accessToken
}

configure() {
    local api_url="$1" user_name="$2"
    curl --fail --silent --show-error -o /dev/null -X POST "$api_url/api/auth/bootstrap" -H 'Content-Type: application/json' \
        -d "{\"tenantId\":\"default\",\"userName\":\"$user_name\",\"email\":\"$user_name@example.test\",\"displayName\":\"$user_name\",\"password\":\"$password\"}"
    token="$(login "$api_url" "$user_name")"
    auth=(-H "Authorization: Bearer $token" -H 'Content-Type: application/json')
    curl --fail --silent --show-error -o /dev/null -X PUT "$api_url/api/admin/modules/openrouter/parameters/Model" "${auth[@]}" -d '{"value":"vendor/smoke-model"}'
    curl --fail --silent --show-error -o /dev/null -X POST "$api_url/api/admin/secrets" "${auth[@]}" -d '{"key":"smoke-secret","value":"smoke-secret-value"}'
    agent_id="$(curl --fail --silent --show-error -X POST "$api_url/api/admin/agents" "${auth[@]}" \
        -d '{"name":"smoke-agent","description":"persistence smoke","systemPrompt":"p","chatClientName":"local-echo","modelId":"local-echo-1","temperature":0.5,"topP":1.0,"topK":40,"maxOutputTokens":256,"isEnabled":true,"toolNames":[],"knowledgeBases":[],"tags":["smoke"]}' | json_field id)"
    session_id="$(curl --fail --silent --show-error -X POST "$api_url/api/lari/sessions" "${auth[@]}" -d '{"title":"Smoke chat"}' | json_field id)"
}

assert_state_kept() {
    local api_url="$1" user_name="$2" new_token
    new_token="$(login "$api_url" "$user_name")" || fail "The administrator is gone after the restart"
    local b=(-H "Authorization: Bearer $new_token")
    curl --fail --silent --show-error "$api_url/api/admin/secrets" "${b[@]}" | grep -Fq smoke-secret || fail "The secret is gone after the restart"
    curl --fail --silent --show-error "$api_url/api/admin/modules/openrouter/parameters" "${b[@]}" | grep -Fq 'vendor/smoke-model' || fail "The module setting is gone after the restart"
    curl --fail --silent --show-error "$api_url/api/admin/agents" "${b[@]}" | grep -Fq "$agent_id" || fail "The agent is gone after the restart"
    curl --fail --silent --show-error "$api_url/api/lari/sessions" "${b[@]}" | grep -Fq "$session_id" || fail "The chat session is gone after the restart"
    # The token of the earlier API process still works: the authentication session is stored in MongoDB too.
    [[ "$(curl -s -o /dev/null -w '%{http_code}' "$api_url/api/admin/secrets" "${auth[@]}")" == "200" ]] || fail "The earlier access token stopped working after the restart"
}

# 1. Default install (MongoDB), with the RAG stores left out: the opt-out overlay must keep MongoDB.
project="lari-oss-persist-smoke-$suffix"; projects+=("$project")
api_port="$(free_port)"; export LARI_API_PORT="$api_port"
compose=(docker compose --file "$compose_dir/compose.yaml" --file "$compose_dir/compose.no-rag-stores.yaml" --project-name "$project")
if ! "${compose[@]}" up --detach --build --wait --wait-timeout 240 >"$log_file" 2>&1; then tail -n 100 "$log_file" >&2; exit 1; fi
services="$("${compose[@]}" ps --services | sort | tr '\n' ' ')"
[[ "$services" == "api mongo redis " ]] || fail "compose.no-rag-stores.yaml must leave exactly the API, MongoDB and Redis running (got: $services)"
mongo_container="$("${compose[@]}" ps --quiet mongo)"
[[ "$(docker inspect --format '{{len .HostConfig.PortBindings}} {{.HostConfig.CapDrop}} {{.HostConfig.ReadonlyRootfs}}' "$mongo_container")" == "0 [ALL] true" ]] \
    || fail "mongo must publish no port, drop all capabilities and have a read-only root filesystem"
[[ "$(docker inspect --format '{{range $name, $_ := .NetworkSettings.Networks}}{{$name}} {{end}}' "$mongo_container")" == "${project}_stores " ]] \
    || fail "mongo must be attached to the internal stores network only"

api_url="http://127.0.0.1:$api_port"
wait_ready "$api_url"
user_name="smoke-$(openssl rand -hex 6)"
configure "$api_url" "$user_name"
persistence="$(curl --fail --silent --show-error "$api_url/api/admin/modules/persistence" "${auth[@]}")"
python3 - "$persistence" <<'PY'
import json, sys
p = json.loads(sys.argv[1])
if p["backend"] != "mongodb" or not p["isDurable"] or p.get("configurationKey") != "ConnectionStrings:Mongo":
    sys.exit("the Modules page does not report MongoDB as the durable persistence: %s" % p)
PY
modules="$(curl --fail --silent --show-error "$api_url/api/admin/modules" "${auth[@]}")"
python3 - "$modules" <<'PY'
import json, sys
mods = {m["name"]: m for m in json.loads(sys.argv[1])}
m = mods.get("mongodb")
if not m or not m["isCore"] or m["category"] != "Persistence" or m.get("hostConfigurationKey") != "ConnectionStrings:Mongo":
    sys.exit("the mongodb module is missing or not a host-configured core persistence module: %s" % m)
r = mods.get("redis")
if not r or r["category"] != "Cache" or r["isCore"] or not r["isEnabled"] or r["displayName"] != "Redis (locks and cache)":
    sys.exit("redis must be an ordinary enabled Cache module labelled as locks and cache: %s" % r)
PY
if grep -Fq "$MONGO_PASSWORD" <<<"$modules$persistence"; then fail "The admin API echoes the MongoDB password"; fi

# MongoDB hardening: TLS only, the API connects as the application user (not root), and that user is limited to its database.
mongo_eval() { local pass="$1" user="$2" authdb="$3" script="$4"; docker exec -e "MP=$pass" -e "MU=$user" -e "MA=$authdb" -e "MS=$script" "$mongo_container" sh -c 'HOME=/tmp exec mongosh --quiet --tls --tlsCAFile /run/mongo-tls/ca.pem --host localhost -u "$MU" -p "$MP" --authenticationDatabase "$MA" --eval "$MS"'; }
# (a) a client without TLS is refused: the container's own plaintext attempt fails.
if docker exec "$mongo_container" sh -c 'HOME=/tmp mongosh --quiet --host localhost --eval "db.adminCommand({ping:1}).ok"' >/dev/null 2>&1; then
    fail "MongoDB accepted a connection without TLS"
fi
# (a2) a client that does not trust the CA is refused too.
if docker exec "$mongo_container" sh -c 'HOME=/tmp mongosh --quiet --tls --host localhost --eval "db.adminCommand({ping:1}).ok"' >/dev/null 2>&1; then
    fail "MongoDB accepted a TLS connection the client could not verify against the CA"
fi
# (b) the API's connections are authenticated as lari_app on the application database, never as root.
api_users="$(mongo_eval "$MONGO_PASSWORD" root admin 'JSON.stringify(db.getSiblingDB("admin").aggregate([{$currentOp:{allUsers:true,idleConnections:true}},{$match:{appName:"lari-api"}},{$project:{users:"$effectiveUsers",_id:0}}]).toArray())')"
python3 - "$api_users" <<'PY'
import json, sys
rows = json.loads(sys.argv[1])
users = {(u["user"], u["db"]) for row in rows for u in row.get("users", [])}
if not rows or users != {("lari_app", "lari")}:
    sys.exit("the API must connect to MongoDB as lari_app on lari only (connections seen: %d, users: %s)" % (len(rows), sorted(users)))
PY
# The root password never reaches the API container, and the API connection string is not root.
if docker inspect --format '{{json .Config.Env}}' "$("${compose[@]}" ps --quiet api)" | grep -Fq "$MONGO_PASSWORD"; then fail "the API container received the MongoDB root password"; fi
# (c) the application user works on its database and is refused everything else.
mongo_eval "$MONGO_APP_PASSWORD" lari_app lari 'db.getSiblingDB("lari").runCommand({ping:1}).ok' | grep -q 1 || fail "lari_app cannot use its own database"
for denied in \
    'db.getSiblingDB("smoke_other").dropDatabase()' \
    'db.getSiblingDB("smoke_other").smoke.insertOne({a:1})' \
    'db.getSiblingDB("lari").createUser({user:"smoke_evil",pwd:"x-smoke-evil",roles:["root"]})' \
    'db.getSiblingDB("admin").createUser({user:"smoke_evil",pwd:"x-smoke-evil",roles:["root"]})' \
    'db.getSiblingDB("admin").getCollection("system.users").find().toArray()' \
    'db.getSiblingDB("lari").dropUser("lari_app")'; do
    if mongo_eval "$MONGO_APP_PASSWORD" lari_app lari "$denied" >/dev/null 2>&1; then
        fail "the application user was allowed: $denied"
    fi
done
# It sees no other database (listDatabases is limited to what it may access).
[[ "$(mongo_eval "$MONGO_APP_PASSWORD" lari_app lari 'db.adminCommand({listDatabases:1,nameOnly:true}).databases.map(d => d.name).join(",")')" == "lari" ]] || fail "the application user can see databases other than lari"
# (d) mongo-init is idempotent: a second run succeeds and updates (rotates) the users.
init_out="$("${compose[@]}" run --rm mongo-init 2>&1)" || fail "mongo-init failed on its second run: $init_out"
grep -Fq 'updated lari_app on lari' <<<"$init_out" || fail "mongo-init did not update the existing application user: $init_out"
# (e) the backup user can read the application database (mongodump).
mongo_eval "$MONGO_BACKUP_PASSWORD" lari_backup admin 'db.getSiblingDB("lari").getCollectionNames().length' | grep -Eq '^[1-9]' || fail "lari_backup cannot read the application database"

"${compose[@]}" restart api >"$log_file" 2>&1
wait_ready "$api_url"
assert_state_kept "$api_url" "$user_name"
# Redis is locks and cache only (no persistence, no volume): restarting it must lose nothing the API needs.
"${compose[@]}" restart redis >"$log_file" 2>&1
wait_ready "$api_url"
assert_state_kept "$api_url" "$user_name"
"${compose[@]}" stop api mongo >"$log_file" 2>&1
"${compose[@]}" start mongo api >"$log_file" 2>&1
wait_ready "$api_url"
assert_state_kept "$api_url" "$user_name"
# After the restart journey the System status sees both stores healthy again (the probes of the new API process, host section: the first
# administrator holds lari.platform.view).
smoke_wait_status_healthy "$api_url" "$token" mongodb redis

# 2. Opt-out overlay: the same steps lose the state.
project2="lari-oss-nopersist-smoke-$suffix"; projects+=("$project2")
api_port2="$(free_port)"; export LARI_API_PORT="$api_port2"
compose2=(docker compose --file "$compose_dir/compose.yaml" --file "$compose_dir/compose.no-rag-stores.yaml" --file "$compose_dir/compose.no-persistence.yaml" --project-name "$project2")
if ! "${compose2[@]}" up --detach --build --wait --wait-timeout 240 >"$log_file" 2>&1; then tail -n 100 "$log_file" >&2; exit 1; fi
[[ "$("${compose2[@]}" ps --services | sort | tr '\n' ' ')" == "api redis " ]] || fail "compose.no-persistence.yaml must leave only the API and Redis running"
api_url2="http://127.0.0.1:$api_port2"
wait_ready "$api_url2"
user_name2="smoke-$(openssl rand -hex 6)"
configure "$api_url2" "$user_name2"
curl --fail --silent --show-error "$api_url2/api/admin/modules/persistence" "${auth[@]}" | grep -Fq '"backend":"memory"' || fail "Without MongoDB the Modules page must report in-memory persistence"
"${compose2[@]}" restart api >"$log_file" 2>&1
wait_ready "$api_url2"
if login "$api_url2" "$user_name2" >/dev/null 2>&1; then fail "The administrator survived a restart without persistence"; fi

echo "OSS persistence smoke passed: MongoDB healthy, internal-only, no published port, all capabilities dropped, read-only root filesystem; the administrator, module setting, secret, agent and chat session (and the earlier access token) survived an API restart and a MongoDB restart and the System status reports MongoDB and Redis healthy afterwards; the Modules page reports MongoDB as the durable persistence; compose.no-rag-stores.yaml keeps MongoDB; compose.no-persistence.yaml starts no MongoDB and loses the state on restart."

#!/usr/bin/env bash
# Runs the community Lari.AI stack (API, web, MongoDB persistence, Qdrant and Neo4j) from this checkout with Docker
# Compose, in one of two ways:
#
#   update    (default) Rebuild the images from this checkout and restart the containers. Nothing is deleted:
#             the keys, the volumes (MongoDB, Qdrant, Neo4j) and so everything you configured (users, modules,
#             provider keys, agents, chat sessions, run history, integration catalogs) are kept.
#   recreate  Start from nothing: stop the stack, delete its volumes and the saved keys, then build and start
#             again with new keys. Use it for a clean install test. It asks for confirmation (see --yes).
#
#   backup    Dump the MongoDB database to a timestamped file (mongodump over TLS) in $LARI_BACKUP_DIR (default $LARI_STATE_DIR/backups).
#   restore F Restore a dump into the stack (the API is stopped meanwhile); refuses to overwrite without --yes. See docs/operations/mongodb-backup-restore.md.
#
#   scripts/local-stack.sh [update|recreate|stop|status|backup|restore FILE] [options]
#
# Options:
#   --yes               do not ask for confirmation before `recreate`
#   --persistence P     which store holds the API's state: mongodb (default), postgresql or memory. Recorded in the state
#                       file. Switching an existing install to another store does NOT move its data: the script says so and
#                       refuses without --yes (the old store keeps its volume, the new one starts empty).
#   --no-persist        same as --persistence memory: the API keeps its state in memory only and loses it on restart
#   --no-rag-stores     leave Qdrant and Neo4j out (RAG then uses the in-memory vector store)
#   --no-web            do not start the web console (API only)
#   --no-build          update without rebuilding the images (restart with the images that exist)
#   --observability     add Loki, Prometheus, cAdvisor and Grafana (compose.observability.yaml) and wire the API to them: logs in Loki,
#                       metrics in Prometheus, dashboards in Grafana on http://127.0.0.1:$LARI_GRAFANA_PORT (default 3001, loopback only,
#                       user admin, password GRAFANA_ADMIN_PASSWORD in the state file). Recorded in the state file, so `update` keeps it.
#   --no-observability  turn it off again (the Loki, Prometheus and Grafana volumes are kept until `recreate`)
#                       With observability on, Prometheus also scrapes the native metrics of Qdrant (internal network, no key in this stack).
#   --mongo-exporter    with --observability and MongoDB persistence: add the Percona mongodb_exporter (profile mongo-exporter of compose.observability.yaml) and
#                       the monitoring user lari_monitor (role clusterMonitor) that mongo-init creates for it: MongoDB connections, cache and operations on the
#                       Infrastructure dashboard. Recorded in the state file (LARI_MONGO_EXPORTER, MONGO_MONITOR_PASSWORD); --no-mongo-exporter turns it off.
#   --mongo-backup      add the scheduled backup service (compose.backup.yaml): a mongodump every LARI_MONGO_BACKUP_INTERVAL_HOURS (default 24), the newest
#                       LARI_MONGO_BACKUP_KEEP (default 7) kept in the mongo-backups volume. Recorded in the state file; --no-mongo-backup turns it off.
#   --cli-agents        run the API from the image that bundles the Claude Code, Codex and OpenCode CLIs (compose.cli-agents.yaml, built from Dockerfile.cli-agents)
#                       with a Claude Code profile for the tenant LARI_CLI_TENANT (default "default") and the model LARI_CLAUDE_MODEL (default claude-haiku-5-5, the
#                       cheapest). The Anthropic key is the one configured in the Anthropic provider module (Admin > Modules, parameter ApiKey of
#                       the tenant, or Modules__anthropic__ApiKey of the host): the profile's connection is `provider:anthropic` and the API reads it when each CLI
#                       attempt starts, so nothing is needed in the shell. Set ANTHROPIC_API_KEY (or LARI_CLI_API_KEY) for this command only as an explicit
#                       override (it then reaches the API container as environment; it is never written to a file of this script). Recorded in the state file
#                       (LARI_CLI_AGENTS), so `update` keeps it; --no-cli-agents turns it off (the standard image comes back).
#   --cli-workspace     with --cli-agents: also enable the typed workspace tools and attachments of the profile (the tool and approval scenarios of the `cli`
#                       real-test suite need them; run it with LARI_CLI_WORKSPACE=1). Recorded as LARI_CLI_AGENTS_WORKSPACE.
#   --keep N            backup: keep the newest N dumps in the backup directory (default 10, 0 keeps all)
#   --into-new-db NAME  restore into a new database NAME; the application database is not touched
#
# State: LARI_ENCRYPTION_KEY, NEO4J_PASSWORD, MONGO_PASSWORD (root: used only by mongo-init and the backup), MONGO_APP_PASSWORD (the API connects as lari_app), MONGO_BACKUP_PASSWORD (lari_backup), LARI_MONGO_BACKUP (scheduled backup on or off), POSTGRES_PASSWORD, REDIS_PASSWORD and LARI_PERSISTENCE (the chosen store), plus LARI_OBSERVABILITY (on or off) and, once observability is on, GRAFANA_ADMIN_PASSWORD, are generated or recorded once and saved in $LARI_STATE_DIR/env
# (default ~/.local/state/lari-local/env, mode 600). `update` reuses them, which matters: stored secrets are encrypted
# with the key and the Neo4j, MongoDB and PostgreSQL volumes are bound to the password they were first created with. Redis is locks and cache (no volume). Edit that
# file to change settings such as DefaultAgent__ChatClientName (a pin; empty keeps the DefaultAgent automatic: it follows the providers you configure in Admin > Modules), DefaultAgent__ProviderPreference or Lari__Providers__LocalEcho__Enabled=true (the offline echo provider, last fallback), or LARI_MCP_ALLOWED_HOSTS=host1,host2 (the hosts a remote MCP server URL may use; empty means none); LARI_MCP_OAUTH_ENABLED=true with LARI_MCP_OAUTH_ALLOWED_HOSTS and LARI_MCP_OAUTH_PUBLIC_BASE_URL (OAuth sign-in for remote MCP servers; also LARI_MCP_OAUTH_ALLOW_DYNAMIC_REGISTRATION, LARI_MCP_OAUTH_ATTEMPT_LIFETIME_MINUTES, LARI_MCP_OAUTH_REFRESH_SKEW_SECONDS); a line there overrides the defaults of this script.
# Never commit it. A state file that lacks one of these keys (it was written by an older version of this script) is not repaired:
# `update` stops and asks for `recreate`.
# MongoDB TLS: the CA and the server certificate are generated once (scripts/mongo-tls.sh) in $LARI_STATE_DIR/mongo-tls (the CA key in mongo-tls-ca, never mounted) and renewed by `update` when they expire within 30 days.
# Optional tuning in the same state file (all have safe defaults in compose.yaml, none is required): LARI_ACCESS_CACHE_MODE (auto, off, process or redis; auto is redis here because this stack has Redis), LARI_ACCESS_CACHE_STRICT, LARI_ACCESS_CACHE_L1_TTL_SECONDS, LARI_ACCESS_CACHE_L2_TTL_SECONDS (and the other LARI_ACCESS_CACHE_* keys of compose.yaml),
# LARI_MODULE_STORE_CACHE_ENABLED and LARI_MODULE_STORE_CACHE_TTL_SECONDS, LARI_RATE_LIMIT_STORE (process or redis), LARI_RUNS_EVENT_BUS, LARI_RUNS_ORCHESTRATION, LARI_RUNS_SEQUENCE_ALLOCATOR and LARI_BILLING_HOLDS_MODE. The access cache values are authenticated with a key derived from LARI_ENCRYPTION_KEY, which this script already generates.
# Ports: LARI_API_PORT (8080), LARI_FRONTEND_PORT (3000) and LARI_GRAFANA_PORT (3001, with --observability), bound to 127.0.0.1.
# Several stacks on one machine: set COMPOSE_PROJECT_NAME, LARI_STATE_DIR, the two ports and LARI_API_IMAGE /
# LARI_FRONTEND_IMAGE to different values for each.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
compose_dir="$repo_root/Lari/Lari.AI.Api"
state_dir="${LARI_STATE_DIR:-${XDG_STATE_HOME:-$HOME/.local/state}/lari-local}"
state_file="$state_dir/env"

mode="update"
assume_yes=false
provider=""
rag_stores=true
web=true
build=true
obs_flag=""
exporter_flag=""
backup_flag=""
cli_flag=""
cli_ws_flag=""
keep=""
into_new_db=""
restore_file=""

usage() { sed -n '2,60p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

while [[ $# -gt 0 ]]; do
    case "$1" in
        update|recreate|stop|status|backup) mode="$1" ;;
        restore) mode=restore; if [[ $# -gt 1 && "$2" != -* ]]; then shift; restore_file="$1"; fi ;;
        --yes|-y) assume_yes=true ;;
        --persistence) shift; provider="${1:-}" ;;
        --persistence=*) provider="${1#*=}" ;;
        --no-persist) provider=memory ;;
        --no-rag-stores) rag_stores=false ;;
        --no-web) web=false ;;
        --no-build) build=false ;;
        --observability) obs_flag=on ;;
        --no-observability) obs_flag=off ;;
        --mongo-exporter) exporter_flag=on ;;
        --no-mongo-exporter) exporter_flag=off ;;
        --mongo-backup) backup_flag=on ;;
        --no-mongo-backup) backup_flag=off ;;
        --cli-agents) cli_flag=on ;;
        --cli-workspace) cli_flag=on; cli_ws_flag=on ;;
        --no-cli-agents) cli_flag=off; cli_ws_flag=off ;;
        --keep) shift; keep="${1:-}" ;;
        --into-new-db) shift; into_new_db="${1:-}" ;;
        -h|--help) usage; exit 0 ;;
        *) echo "Unknown argument: $1" >&2; usage >&2; exit 2 ;;
    esac
    shift
done

case "$provider" in ""|mongodb|postgresql|memory) ;; *) echo "--persistence must be mongodb, postgresql or memory (got '$provider')" >&2; exit 2 ;; esac

command -v docker >/dev/null 2>&1 || { echo "docker is required" >&2; exit 1; }
command -v openssl >/dev/null 2>&1 || { echo "openssl is required" >&2; exit 1; }
command -v curl >/dev/null 2>&1 || { echo "curl is required" >&2; exit 1; }

files=(--file "$compose_dir/compose.yaml")
$rag_stores || files+=(--file "$compose_dir/compose.no-rag-stores.yaml")
# `recreate` and `stop` must see every service, whatever options this run uses, so no volume is left behind.
all_files=(--file "$compose_dir/compose.yaml" --file "$compose_dir/compose.postgres.yaml" --file "$compose_dir/compose.observability.yaml" --file "$compose_dir/compose.backup.yaml")
profiles=()
$web && profiles=(--profile web)
compose() { docker compose "${files[@]}" ${profiles[@]+"${profiles[@]}"} "$@"; }
compose_all() { docker compose "${all_files[@]}" --profile '*' "$@"; }
project="${COMPOSE_PROJECT_NAME:-$(basename "$compose_dir" | tr -d "._-" | tr "[:upper:]" "[:lower:]")}"
project_volumes() { docker volume ls --filter "label=com.docker.compose.project=$project" --format "{{.Name}}"; }
# The volumes this stack keeps data in (Redis is locks and cache: it has none).
data_volume_pattern='(^|_)(api-data|mongo-data|postgres-data|mongo-backups|qdrant-storage|neo4j-data|loki-data|prometheus-data|grafana-data)$'

# The compose overlay that selects the store (none for MongoDB, the default).
provider_overlay() {
    case "$1" in
        postgresql) echo "$compose_dir/compose.postgres.yaml" ;;
        memory) echo "$compose_dir/compose.no-persistence.yaml" ;;
    esac
}
use_provider() {
    local overlay
    overlay="$(provider_overlay "$1")"
    files=(--file "$compose_dir/compose.yaml")
    # The optional MongoDB exporter is a profile of the observability overlay: on only with observability, MongoDB and its switch.
    profiles=()
    $web && profiles=(--profile web)
    [[ "${LARI_OBSERVABILITY:-off}" != on || "${LARI_MONGO_EXPORTER:-off}" != on || "$1" != mongodb ]] || profiles+=(--profile mongo-exporter)
    # Tempo is the `tracing` profile of the observability overlay. The explicit --profile flags above would override the
    # COMPOSE_PROFILES variable, so the profile is carried over here: COMPOSE_PROFILES=tracing starts Tempo (docs/observability).
    [[ "${LARI_OBSERVABILITY:-off}" != on || ",${COMPOSE_PROFILES:-}," != *,tracing,* ]] || profiles+=(--profile tracing)
    [[ -z "$overlay" ]] || files+=(--file "$overlay")
    $rag_stores || files+=(--file "$compose_dir/compose.no-rag-stores.yaml")
    [[ "${LARI_OBSERVABILITY:-off}" != on ]] || files+=(--file "$compose_dir/compose.observability.yaml")
    [[ "$1" != mongodb || "${LARI_MONGO_BACKUP:-off}" != on ]] || files+=(--file "$compose_dir/compose.backup.yaml")
    # The CLI-agents overlay swaps the API image and adds the Claude Code profile. It needs LARI_CLI_TENANT to parse, so the default is exported here
    # (stop and recreate use compose_all, which never includes it).
    if [[ "${LARI_CLI_AGENTS:-off}" == on ]]; then
        files+=(--file "$compose_dir/compose.cli-agents.yaml")
        export LARI_CLI_TENANT="${LARI_CLI_TENANT:-default}" LARI_CLAUDE_MODEL="${LARI_CLAUDE_MODEL:-claude-haiku-5-5}"
        export LARI_CLI_WORKSPACE_ENABLED=false
        [[ "${LARI_CLI_AGENTS_WORKSPACE:-off}" != on ]] || LARI_CLI_WORKSPACE_ENABLED=true
    fi
}

api_port="${LARI_API_PORT:-8080}"
web_port="${LARI_FRONTEND_PORT:-3000}"
grafana_port="${LARI_GRAFANA_PORT:-3001}"
# MongoDB TLS material (scripts/mongo-tls.sh): the directory mounted into the containers and the CA key beside it (never mounted).
tls_dir="$state_dir/mongo-tls"
tls_ca_dir="$state_dir/mongo-tls-ca"
export MONGO_TLS_DIR="$tls_dir"
backup_dir="${LARI_BACKUP_DIR:-$state_dir/backups}"

create_state() {
    mkdir -p "$state_dir"
    chmod 700 "$state_dir"
    umask 077
    {
        echo "LARI_ENCRYPTION_KEY=$(openssl rand -base64 32 | tr -d '\n')"
        echo "NEO4J_PASSWORD=$(openssl rand -hex 16)"
        # MongoDB root password. Hex. Used only by mongo-init (users) and the backup tools, never by the API.
        echo "MONGO_PASSWORD=$(openssl rand -hex 16)"
        # The API connects as lari_app (readWrite and dbAdmin on the application database only) and the backups as lari_backup. Hex: they go into connection strings.
        echo "MONGO_APP_PASSWORD=$(openssl rand -hex 16)"
        echo "MONGO_BACKUP_PASSWORD=$(openssl rand -hex 16)"
        echo "LARI_MONGO_BACKUP=${backup_flag:-off}"
        echo "POSTGRES_PASSWORD=$(openssl rand -hex 16)"
        # Redis password (hex). Locks and cache.
        echo "REDIS_PASSWORD=$(openssl rand -hex 16)"
        echo "LARI_PERSISTENCE=${provider:-mongodb}"
        echo "LARI_OBSERVABILITY=${obs_flag:-off}"
        # Grafana admin password (hex), only when observability is on from the start; `update --observability` adds it later.
        [[ "${obs_flag:-}" != on ]] || echo "GRAFANA_ADMIN_PASSWORD=$(openssl rand -hex 16)"
    } > "$state_file"
    echo "Created $state_file (keys and defaults; keep it, it is what lets 'update' keep your data)."
}

load_state() {
    [[ -f "$state_file" ]] || return 1
    # Never inherit a MONGO_PASSWORD from the caller's environment: the state file decides.
    unset MONGO_PASSWORD MONGO_APP_PASSWORD MONGO_BACKUP_PASSWORD LARI_MONGO_BACKUP POSTGRES_PASSWORD REDIS_PASSWORD LARI_PERSISTENCE LARI_OBSERVABILITY GRAFANA_ADMIN_PASSWORD LARI_MONGO_EXPORTER MONGO_MONITOR_PASSWORD LARI_CLI_AGENTS LARI_CLI_AGENTS_WORKSPACE
    set -a
    # shellcheck disable=SC1090
    . "$state_file"
    set +a
}

# Picks the observability switch of this run: --observability / --no-observability, else the recorded one. The choice is
# recorded, and the Grafana password is generated the first time it is on (create_state writes it only when it starts on).
resolve_observability() {
    local recorded="${LARI_OBSERVABILITY:-off}"
    [[ -n "${obs_flag:-}" ]] || obs_flag="$recorded"
    if [[ "$obs_flag" != "$recorded" ]]; then
        sed -i "s/^LARI_OBSERVABILITY=.*/LARI_OBSERVABILITY=$obs_flag/" "$state_file"
    fi
    if [[ "$obs_flag" == on ]] && ! grep -q '^GRAFANA_ADMIN_PASSWORD=.' "$state_file"; then
        [[ -z "$(tail -c1 "$state_file")" ]] || echo >> "$state_file"
        sed -i '/^GRAFANA_ADMIN_PASSWORD=$/d' "$state_file"
        echo "GRAFANA_ADMIN_PASSWORD=$(openssl rand -hex 16)" >> "$state_file"
    fi
    load_state
}

# Picks the MongoDB exporter switch of this run (--mongo-exporter / --no-mongo-exporter, else the recorded one) and records it. It needs
# observability and MongoDB persistence: asked for explicitly without them it stops, recorded but without them it is simply off. The password of
# the monitoring user is generated the first time the exporter is on and kept.
resolve_mongo_exporter() {
    local recorded="${LARI_MONGO_EXPORTER:-off}" explicit="${exporter_flag:-}"
    [[ -n "$explicit" ]] || exporter_flag="$recorded"
    if [[ "$exporter_flag" == on ]] && { [[ "${LARI_OBSERVABILITY:-off}" != on ]] || [[ "${LARI_PERSISTENCE:-mongodb}" != mongodb ]]; }; then
        if [[ "$explicit" == on ]]; then
            echo "--mongo-exporter needs --observability and MongoDB persistence." >&2
            return 1
        fi
        exporter_flag=off
    fi
    if grep -q "^LARI_MONGO_EXPORTER=" "$state_file"; then
        [[ "$exporter_flag" == "$recorded" ]] || sed -i "s/^LARI_MONGO_EXPORTER=.*/LARI_MONGO_EXPORTER=$exporter_flag/" "$state_file"
    else
        [[ -z "$(tail -c1 "$state_file")" ]] || echo >> "$state_file"
        echo "LARI_MONGO_EXPORTER=$exporter_flag" >> "$state_file"
    fi
    if [[ "$exporter_flag" == on ]] && ! grep -q "^MONGO_MONITOR_PASSWORD=." "$state_file"; then
        [[ -z "$(tail -c1 "$state_file")" ]] || echo >> "$state_file"
        sed -i "/^MONGO_MONITOR_PASSWORD=$/d" "$state_file"
        echo "MONGO_MONITOR_PASSWORD=$(openssl rand -hex 16)" >> "$state_file"
    fi
    load_state
}

# Picks the scheduled-backup switch of this run (--mongo-backup / --no-mongo-backup, else the recorded one) and records it.
resolve_backup() {
    local recorded="${LARI_MONGO_BACKUP:-off}"
    [[ -n "${backup_flag:-}" ]] || backup_flag="$recorded"
    if [[ "$backup_flag" != "$recorded" ]]; then
        sed -i "s/^LARI_MONGO_BACKUP=.*/LARI_MONGO_BACKUP=$backup_flag/" "$state_file"
    fi
    load_state
}

# Writes KEY=VALUE into the state file: replaces the line when there is one, appends it (after a newline) when there is not. Never used for a key.
record_state_value() {
    if grep -q "^$1=" "$state_file"; then
        sed -i "s/^$1=.*/$1=$2/" "$state_file"
    else
        [[ -z "$(tail -c1 "$state_file")" ]] || echo >> "$state_file"
        echo "$1=$2" >> "$state_file"
    fi
}

# Picks the CLI-agents switches of this run (--cli-agents, --cli-workspace, --no-cli-agents, else the recorded ones) and records them. The keys are append-if-missing
# on purpose: an older state file stays valid (no recreate), and the provider key is never written.
resolve_cli_agents() {
    local recorded="${LARI_CLI_AGENTS:-off}" recorded_ws="${LARI_CLI_AGENTS_WORKSPACE:-off}"
    [[ -n "${cli_flag:-}" ]] || cli_flag="$recorded"
    [[ -n "${cli_ws_flag:-}" ]] || cli_ws_flag="$recorded_ws"
    [[ "$cli_flag" == on ]] || cli_ws_flag=off
    if [[ "$cli_flag" != "$recorded" ]] || ! grep -q "^LARI_CLI_AGENTS=" "$state_file"; then record_state_value LARI_CLI_AGENTS "$cli_flag"; fi
    if [[ "$cli_ws_flag" != "$recorded_ws" ]] || ! grep -q "^LARI_CLI_AGENTS_WORKSPACE=" "$state_file"; then record_state_value LARI_CLI_AGENTS_WORKSPACE "$cli_ws_flag"; fi
    load_state
}

# With CLI agents on, the key is the Anthropic provider module's ApiKey (compose.cli-agents.yaml defaults the connection to `provider:anthropic`), so no key is required
# in the shell. ANTHROPIC_API_KEY or LARI_CLI_API_KEY in the environment of this run is an explicit override. It is never in the state file, and this script never
# prints it: it only says where the key comes from.
note_cli_key() {
    [[ "${LARI_CLI_AGENTS:-off}" == on ]] || return 0
    if [[ -n "${ANTHROPIC_API_KEY:-}${LARI_CLI_API_KEY:-}" ]]; then
        echo "CLI agents: the key of this shell (ANTHROPIC_API_KEY or LARI_CLI_API_KEY) overrides the Anthropic provider module; it is not recorded." >&2
    else
        echo "CLI agents: the key is the ApiKey of the Anthropic provider module (Admin > Modules, tenant ${LARI_CLI_TENANT:-default}); set it there before running the cli suite." >&2
    fi
}

# Generates the MongoDB CA and server certificate when they are missing or expire within 30 days (scripts/mongo-tls.sh).
# Sets tls_status to generated, renewed or unchanged: mongod reads the certificate at start, so after generated/renewed
# a running MongoDB and API are restarted by the caller.
ensure_mongo_tls() {
    tls_status="$(bash "$repo_root/scripts/mongo-tls.sh" --out "$tls_dir" --ca-dir "$tls_ca_dir")" || { echo "Could not create the MongoDB TLS certificates." >&2; return 1; }
    [[ "$tls_status" == unchanged ]] || echo "MongoDB TLS certificates $tls_status in $tls_dir (the CA key is in $tls_ca_dir and is never mounted into a container)." >&2
}

# Picks the store of this run: --persistence, else the recorded one. A different store than the recorded one on an install
# that has data is refused without --yes, because nothing is migrated.
resolve_provider() {
    local recorded="${LARI_PERSISTENCE:-mongodb}"
    case "$recorded" in mongodb|postgresql|memory) ;; *) echo "LARI_PERSISTENCE in $state_file must be mongodb, postgresql or memory (got '$recorded')" >&2; return 1 ;; esac
    if [[ -z "$provider" || "$provider" == "$recorded" ]]; then provider="$recorded"; return 0; fi
    echo "Switching the persistence store from $recorded to $provider: the API's data (users, module settings, secrets, agents, chats," >&2
    echo "run history) is NOT migrated. $recorded keeps its volume untouched and $provider starts empty; switching back finds the old data." >&2
    if ! $assume_yes; then
        echo "Run again with --yes to switch." >&2
        return 1
    fi
    sed -i "s/^LARI_PERSISTENCE=.*/LARI_PERSISTENCE=$provider/" "$state_file"
}

wait_ready() {
    echo "Waiting for the API on http://localhost:$api_port ..."
    for _ in $(seq 1 90); do
        if curl -fsS -o /dev/null "http://localhost:$api_port/health/ready"; then
            echo "API ready."
            return 0
        fi
        sleep 3
    done
    echo "The API did not become ready; recent logs:" >&2
    compose logs --tail 60 api >&2 || true
    return 1
}

# With observability on, waits for Grafana's health endpoint (the overlay's healthcheck is not used by curl-less hosts).
wait_grafana() {
    [[ "${LARI_OBSERVABILITY:-off}" == on ]] || return 0
    for _ in $(seq 1 40); do
        if curl -fsS -o /dev/null "http://127.0.0.1:$grafana_port/api/health"; then echo "Grafana ready on http://127.0.0.1:$grafana_port (user admin)."; return 0; fi
        sleep 3
    done
    echo "Grafana did not become ready; recent logs:" >&2
    compose logs --tail 40 grafana >&2 || true
    return 1
}

# Values that make compose parse every service while stopping or deleting a stack whose state file is gone.
placeholder_state() {
    export LARI_ENCRYPTION_KEY="$1-only-$1-only-$1-only-$1-only" NEO4J_PASSWORD="$1-only-pass" MONGO_PASSWORD="$1-only-pass" MONGO_APP_PASSWORD="$1-only-pass" MONGO_BACKUP_PASSWORD="$1-only-pass" POSTGRES_PASSWORD="$1-only-pass" REDIS_PASSWORD="$1-only-pass" GRAFANA_ADMIN_PASSWORD="$1-only-pass"
}

# The keys create_state writes. A state file that lacks one was written by an older version of this script and is not repaired.
required_state_keys="LARI_ENCRYPTION_KEY NEO4J_PASSWORD MONGO_PASSWORD MONGO_APP_PASSWORD MONGO_BACKUP_PASSWORD LARI_MONGO_BACKUP POSTGRES_PASSWORD REDIS_PASSWORD LARI_PERSISTENCE LARI_OBSERVABILITY"

# Prints the required keys that the state file lacks (or leaves empty), one per line.
missing_state_keys() {
    local key
    for key in $required_state_keys; do
        grep -q "^$key=." "$state_file" || echo "$key"
    done
}

# Stops with one message when the state file is incomplete: `recreate` is the way out, nothing is migrated.
require_state_keys() {
    local missing
    missing="$(missing_state_keys | tr '\n' ' ')"
    [[ -z "$missing" ]] || {
        echo "This state file is incomplete ($state_file lacks: ${missing% }): run recreate." >&2
        echo "recreate DELETES the data volumes and writes a new state file; nothing is migrated." >&2
        return 1
    }
}

# Stopping or deleting needs no real password, only values that make compose parse every service. A state file that is missing,
# or incomplete (recreate is the way out of that), is replaced by placeholders: they never reach a volume.
teardown_state() {
    if load_state && [[ -z "$(missing_state_keys)" ]]; then
        # Observability off writes no Grafana password and the overlay needs one to parse.
        export GRAFANA_ADMIN_PASSWORD="${GRAFANA_ADMIN_PASSWORD:-$1-only-pass}"
    else
        placeholder_state "$1"
    fi
}

# MongoDB hardening summary for `status`: TLS (certificate validity, and whether the running mongod requires it), the
# application user and the newest backup.
mongo_status() {
    local ca="$tls_dir/ca.pem" cert="$tls_dir/server.pem" container="" cmd="" latest=""
    if [[ -s "$cert" ]]; then
        echo "MongoDB TLS certificate: valid until $(openssl x509 -in "$cert" -noout -enddate | cut -d= -f2) (CA $ca)."
    else
        echo "MongoDB TLS certificate: none yet (run update)."
    fi
    container="$(compose ps --quiet mongo 2>/dev/null | head -n1 || true)"
    if [[ -n "$container" ]]; then
        cmd="$(docker inspect --format '{{join .Config.Cmd " "}}' "$container" 2>/dev/null || true)"
        if [[ "$cmd" == *requireTLS* ]]; then echo "MongoDB TLS: on (requireTLS); the API connects as the application user lari_app."; else echo "MongoDB TLS: OFF in the running container (run update)."; fi
    else
        echo "MongoDB TLS: the MongoDB container is not running."
    fi
    latest="$(ls -1t "$backup_dir"/lari-*.archive.gz 2>/dev/null | head -n1 || true)"
    if [[ -n "$latest" ]]; then echo "Last backup: $(basename "$latest") ($(date -r "$latest" '+%Y-%m-%d %H:%M:%S'), in $backup_dir)."; else echo "Last backup: none in $backup_dir (run: scripts/local-stack.sh backup)."; fi
    echo "Scheduled backup service: ${LARI_MONGO_BACKUP:-off} (--mongo-backup / --no-mongo-backup)."
}

case "$mode" in
    backup)
        load_state || { echo "No state file ($state_file): there is nothing to back up. Run 'update' first." >&2; exit 1; }
        keep_args=(); [[ -z "$keep" ]] || keep_args+=(--keep "$keep")
        LARI_STATE_DIR="$state_dir" COMPOSE_PROJECT_NAME="$project" LARI_BACKUP_DIR="$backup_dir" bash "$repo_root/scripts/backup-mongo.sh" ${keep_args[@]+"${keep_args[@]}"}
        ;;
    restore)
        [[ -n "$restore_file" ]] || { echo "restore needs the backup file: scripts/local-stack.sh restore <file> [--yes] [--into-new-db NAME]" >&2; exit 2; }
        load_state || { echo "No state file ($state_file): run 'update' first." >&2; exit 1; }
        restore_args=("$restore_file"); [[ -z "$into_new_db" ]] || restore_args+=(--into-new-db "$into_new_db")
        if [[ -z "$into_new_db" ]]; then
            echo "restore REPLACES the collections of the application database with the contents of $restore_file."
            if ! $assume_yes; then
                if [[ -t 0 ]]; then
                    read -r -p "Type 'restore' to continue: " answer
                    [[ "$answer" == "restore" ]] || { echo "Cancelled."; exit 1; }
                else
                    echo "Refusing to overwrite without --yes (or use --into-new-db NAME to restore beside the live data)." >&2
                    exit 1
                fi
            fi
            restore_args+=(--yes)
            use_provider mongodb
            echo "Stopping the API while the data is replaced ..."
            compose stop api >/dev/null
            restored=true
        fi
        status=0
        LARI_STATE_DIR="$state_dir" COMPOSE_PROJECT_NAME="$project" bash "$repo_root/scripts/restore-mongo.sh" "${restore_args[@]}" || status=$?
        if [[ "${restored:-false}" == true ]]; then
            if [[ "$status" -ne 0 ]]; then
                # The data may be half replaced: leave the API stopped rather than serve it.
                echo "The restore failed (exit $status); the API stays STOPPED so that it does not run on partly replaced data." >&2
                echo "Fix the cause and run the restore again, or start the API anyway with: scripts/local-stack.sh update" >&2
            else
                compose start api >/dev/null
                wait_ready || status=1
            fi
        fi
        exit "$status"
        ;;
    status)
        if load_state; then echo "State file: $state_file"; else echo "No state file ($state_file): run 'update' or 'recreate'."; fi
        teardown_state status
        use_provider "${LARI_PERSISTENCE:-mongodb}"
        compose ps || true
        if [[ "${LARI_OBSERVABILITY:-off}" == on ]]; then
            echo "Observability: on. Grafana http://127.0.0.1:$grafana_port (user admin, password GRAFANA_ADMIN_PASSWORD in $state_file); dashboards in the Lari folder."
        else
            echo "Observability: off (add --observability to update or recreate)."
        fi
        echo "MongoDB exporter: ${LARI_MONGO_EXPORTER:-off} (--mongo-exporter / --no-mongo-exporter, with observability)."
        echo "CLI agents: ${LARI_CLI_AGENTS:-off}, workspace tools: ${LARI_CLI_AGENTS_WORKSPACE:-off} (--cli-agents / --cli-workspace / --no-cli-agents; the key is the Anthropic provider module's ApiKey unless ANTHROPIC_API_KEY or LARI_CLI_API_KEY is set in the shell)."
        mongo_status
        project_volumes | grep -E "$data_volume_pattern" || echo "No data volumes."
        ;;
    stop)
        teardown_state stop
        compose_all down --remove-orphans
        echo "Stopped. Volumes and keys are kept; 'update' starts it again with your data."
        ;;
    recreate)
        if ! $assume_yes; then
            echo "recreate stops the stack and DELETES its volumes (MongoDB, Qdrant, Neo4j), the saved keys and the MongoDB TLS certificates (backups in $backup_dir are kept)."
            read -r -p "Type 'recreate' to continue: " answer
            [[ "$answer" == "recreate" ]] || { echo "Cancelled."; exit 1; }
        fi
        teardown_state down
        if ! compose_all down --volumes --remove-orphans; then
            echo "Could not remove the stack; the keys were not touched. Fix that and run recreate again." >&2
            exit 1
        fi
        if project_volumes | grep -Eq "$data_volume_pattern"; then
            echo "Data volumes are still there after down; refusing to change the keys they were created with." >&2
            exit 1
        fi
        rm -f "$state_file" "$tls_dir/ca.pem" "$tls_dir/server.pem" "$tls_ca_dir/ca.key"
        rmdir "$tls_dir" "$tls_ca_dir" 2>/dev/null || true
        provider="${provider:-mongodb}"
        create_state
        load_state
        resolve_mongo_exporter || exit 1
        resolve_cli_agents
        note_cli_key
        ensure_mongo_tls
        use_provider "$provider"
        compose up --build -d --remove-orphans
        wait_ready
        wait_grafana
        echo "Clean install ready: web http://localhost:$web_port  API http://localhost:$api_port (create the administrator on first access)."
        ;;
    update)
        if ! load_state; then
            if project_volumes | grep -Eq '(^|_)(neo4j-data|mongo-data|postgres-data)$'; then
                echo "Data volumes exist but $state_file does not, so the keys they were created with are unknown." >&2
                echo "Restore that file, or run 'recreate' to start clean." >&2
                exit 1
            fi
            provider="${provider:-mongodb}"
            create_state
            load_state
        else
            require_state_keys || exit 1
            resolve_provider || exit 1
        fi
        resolve_observability
        resolve_mongo_exporter || exit 1
        resolve_backup
        resolve_cli_agents
        note_cli_key
        ensure_mongo_tls || exit 1
        use_provider "$provider"
        # A renewed certificate is read by mongod at start and the CA by the API: restart MongoDB first (so mongo-init and the API see the
        # new certificate), the API after the update.
        renewed_tls=false
        if [[ "$tls_status" == renewed && "$provider" == mongodb ]] && [[ -n "$(compose ps --quiet mongo 2>/dev/null)" ]]; then renewed_tls=true; compose restart mongo >/dev/null; fi
        if $build; then compose up --build -d --remove-orphans; else compose up -d --remove-orphans; fi
        if $renewed_tls; then compose restart api >/dev/null; fi
        wait_ready
        wait_grafana
        echo "Updated with your data kept: web http://localhost:$web_port  API http://localhost:$api_port."
        ;;
esac

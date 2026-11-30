#!/usr/bin/env bash
# Tests the state-file handling of scripts/local-stack.sh (the generated keys, the required-keys check, the persistence store, observability,
# the scheduled backup overlay and the MongoDB TLS certificates) without touching Docker: the volume lister is stubbed.
# The project is not migrated: a state file that lacks a key stops with the recreate hint, and no legacy code path is left in the script.
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
SCRIPT="${SCRIPT_DIR}/../local-stack.sh"

TMP_PARENT="${TMPDIR:-/tmp}"
TMP_ROOT="$(mktemp -d "${TMP_PARENT%/}/lari-local-stack-tests.XXXXXX")"
state_file="${TMP_ROOT}/env"
cleanup() {
    local status=$?
    set +e
    rm -f -- "${state_file}" "${TMP_ROOT}/mongo-tls/ca.pem" "${TMP_ROOT}/mongo-tls/server.pem" "${TMP_ROOT}/mongo-tls-ca/ca.key" "${TMP_ROOT}/renew.msg" "${TMP_ROOT}/err.txt"
    rmdir -- "${TMP_ROOT}/mongo-tls" "${TMP_ROOT}/mongo-tls-ca" 2>/dev/null
    rmdir -- "${TMP_ROOT}" 2>/dev/null
    exit "${status}"
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
assert_equal() { [[ "$2" == "$1" ]] || fail "$3: expected '$1', got '$2'"; printf '[ok] %s\n' "$3"; }

# Pull in only the state functions of the script (the volume pattern, create_state .. before wait_ready, the required-keys check and teardown).
eval "$(sed -n '/^data_volume_pattern=/p' "${SCRIPT}")"
eval "$(sed -n '/^create_state() {/,/^wait_ready() {/p' "${SCRIPT}" | sed '$d')"
eval "$(sed -n '/^placeholder_state() {/,/^}/p;/^required_state_keys=/p;/^missing_state_keys() {/,/^}/p;/^require_state_keys() {/,/^}/p;/^teardown_state() {/,/^}/p' "${SCRIPT}")"
eval "$(sed -n '/^provider_overlay() {/,/^}/p;/^use_provider() {/,/^}/p' "${SCRIPT}")"
compose_dir="/compose"; rag_stores=true; web=true; obs_flag=""; exporter_flag=""; backup_flag=""; cli_flag=""; cli_ws_flag=""
state_dir="${TMP_ROOT}"
repo_root="$(cd -- "${SCRIPT_DIR}/../.." && pwd)"
tls_dir="${TMP_ROOT}/mongo-tls"; tls_ca_dir="${TMP_ROOT}/mongo-tls-ca"
volumes=""
provider=""; assume_yes=false
project_volumes() { printf '%s' "${volumes}"; }

# A complete state file (what create_state writes), used as the starting point of the cases below.
write_complete_state() {
    printf 'LARI_ENCRYPTION_KEY=k\nNEO4J_PASSWORD=n\nMONGO_PASSWORD=m1\nMONGO_APP_PASSWORD=a1\nMONGO_BACKUP_PASSWORD=b1\nLARI_MONGO_BACKUP=off\nPOSTGRES_PASSWORD=p1\nREDIS_PASSWORD=r1\nLARI_PERSISTENCE=mongodb\nLARI_OBSERVABILITY=off\n' > "${state_file}"
}

# --- No legacy code is left in the script -----------------------------------------------------------------------------------------
if grep -Eq 'redis-data|legacy_redis|ensure_state_keys|ensure_mongo_password|ensure_line|notice_legacy|Redis-based' "${SCRIPT}"; then
    fail "scripts/local-stack.sh still carries legacy compatibility code"
fi
printf '[ok] %s\n' "scripts/local-stack.sh has no legacy compatibility code"
assert_equal "0" "$(find "${repo_root}/Lari/Lari.AI.Api" -name 'compose.redis.yaml' | wc -l | tr -d ' ')" "the Redis persistence overlay does not exist"

# --- The data volume pattern ------------------------------------------------------------------------------------------------------
volumes=$'proj_mongo-data\nproj_qdrant-storage\nproj_neo4j-data\nproj_neo4j-logs\nproj_mongo-backups\nproj_redis-data\n'
assert_equal "4" "$(project_volumes | grep -Ec "${data_volume_pattern}")" "mongo, qdrant, neo4j and backup volumes are data volumes; redis has none"

# --- A new state file -------------------------------------------------------------------------------------------------------------
rm -f -- "${state_file}"
create_state >/dev/null
[[ "$(grep -c '^MONGO_PASSWORD=[0-9a-f]\{32\}$' "${state_file}")" == "1" ]] || fail "create_state must write a generated MONGO_PASSWORD"
printf '[ok] %s\n' "a new state file carries a generated MONGO_PASSWORD"
assert_equal "1" "$(grep -Ec '^REDIS_PASSWORD=[0-9a-f]{32}$' "${state_file}")" "a new state file has a generated REDIS_PASSWORD"
assert_equal "1" "$(grep -Ec '^POSTGRES_PASSWORD=[0-9a-f]{32}$' "${state_file}")" "a new state file has a generated POSTGRES_PASSWORD"
assert_equal "1" "$(grep -c '^LARI_PERSISTENCE=mongodb$' "${state_file}")" "a new state file records MongoDB as the store"
assert_equal "" "$(missing_state_keys)" "a new state file has every required key"
require_state_keys
printf '[ok] %s\n' "a new state file passes the required-keys check"

# --- An incomplete state file stops with the recreate hint (no repair, no migration) ----------------------------------------------
# IncompleteStateFileStopsWithRecreateHint
printf 'LARI_ENCRYPTION_KEY=k\nNEO4J_PASSWORD=n\nREDIS_PASSWORD=oldredis' > "${state_file}"   # no trailing newline on purpose
before_incomplete="$(cat "${state_file}")"
if require_state_keys 2>"${TMP_ROOT}/err.txt"; then fail "an incomplete state file must stop"; fi
err="$(cat "${TMP_ROOT}/err.txt")"
[[ "${err}" == *"incomplete"* && "${err}" == *"MONGO_PASSWORD"* && "${err}" == *"MONGO_APP_PASSWORD"* && "${err}" == *"run recreate"* ]] || fail "the message must name the missing keys and say 'run recreate': ${err}"
printf '[ok] %s\n' "an incomplete state file stops with the missing keys and the recreate hint"
assert_equal "${before_incomplete}" "$(cat "${state_file}")" "the incomplete state file is not rewritten"
# An empty value counts as missing.
write_complete_state
sed -i 's/^MONGO_APP_PASSWORD=.*/MONGO_APP_PASSWORD=/' "${state_file}"
assert_equal "MONGO_APP_PASSWORD" "$(missing_state_keys)" "an empty key counts as missing"
if require_state_keys 2>/dev/null; then fail "an empty key must stop"; fi
write_complete_state
require_state_keys
printf '[ok] %s\n' "a complete state file passes"

# --- Teardown: compose needs every variable to parse, so an incomplete or missing file is replaced by placeholders -------------------
printf 'LARI_ENCRYPTION_KEY=k\nNEO4J_PASSWORD=n\nREDIS_PASSWORD=oldredis\n' > "${state_file}"
unset MONGO_PASSWORD MONGO_APP_PASSWORD MONGO_BACKUP_PASSWORD
teardown_state down
assert_equal "down-only-pass" "${MONGO_PASSWORD}" "teardown on an incomplete state file gets placeholders"
assert_equal "down-only-pass" "${MONGO_APP_PASSWORD}" "teardown supplies a placeholder MONGO_APP_PASSWORD"
assert_equal "down-only-pass" "${MONGO_BACKUP_PASSWORD}" "teardown supplies a placeholder MONGO_BACKUP_PASSWORD"
assert_equal "0" "$(grep -c '^MONGO_PASSWORD=' "${state_file}")" "teardown writes nothing to the state file"
rm -f -- "${state_file}"
unset MONGO_PASSWORD GRAFANA_ADMIN_PASSWORD
teardown_state stop
assert_equal "stop-only-pass" "${MONGO_PASSWORD}" "teardown without a state file gets placeholders"
assert_equal "stop-only-pass" "${GRAFANA_ADMIN_PASSWORD}" "teardown supplies a placeholder Grafana password"
write_complete_state
teardown_state down
assert_equal "m1" "${MONGO_PASSWORD}" "teardown keeps the real keys of a complete state file"
assert_equal "down-only-pass" "${GRAFANA_ADMIN_PASSWORD}" "a complete state file without a Grafana password gets a placeholder for the overlay"

# --- Choosing the store: the recorded one by default, a different one only with --yes, and nothing is migrated ----------------------
write_complete_state
load_state
# RedisPersistenceIsRejectedAsAnUnknownValue: Redis is not a store; a recorded redis value is rejected like the option, with no rewrite.
LARI_PERSISTENCE=redis; provider=""; assume_yes=true
if resolve_provider 2>"${TMP_ROOT}/err.txt"; then fail "a recorded persistence redis must be rejected"; fi
grep -q "must be mongodb, postgresql or memory" "${TMP_ROOT}/err.txt" || fail "the rejection must list the allowed stores"
if grep -qi "migrat\|earlier\|legacy" "${TMP_ROOT}/err.txt"; then fail "the rejection must be the generic message, without a migration text"; fi
printf '[ok] %s\n' "persistence redis is rejected as an unknown value"
if bash "${SCRIPT}" status --persistence redis >"${TMP_ROOT}/err.txt" 2>&1; then fail "--persistence redis must be rejected"; fi
grep -q "must be mongodb, postgresql or memory (got 'redis')" "${TMP_ROOT}/err.txt" || fail "--persistence redis must fail with the generic message"
printf '[ok] %s\n' "--persistence redis fails with the generic message"
LARI_PERSISTENCE=mongodb
assume_yes=false; provider=""
resolve_provider
assert_equal "mongodb" "${provider}" "no --persistence uses the recorded store"
provider=postgresql
if resolve_provider 2>"${TMP_ROOT}/err.txt"; then fail "switching the store without --yes must be refused"; fi
grep -q "NOT migrated" "${TMP_ROOT}/err.txt" || fail "the refusal must say the data is not migrated"
assert_equal "mongodb" "$(grep '^LARI_PERSISTENCE=' "${state_file}" | cut -d= -f2)" "a refused switch does not change the record"
assume_yes=true; provider=postgresql
resolve_provider 2>/dev/null
assert_equal "postgresql" "$(grep '^LARI_PERSISTENCE=' "${state_file}" | cut -d= -f2)" "--yes records the new store"
provider=""; load_state
resolve_provider
assert_equal "postgresql" "${provider}" "the recorded store is used on the next run"

# --- Observability ---------------------------------------------------------------------------------------------------------------
write_complete_state
load_state
obs_flag=""; resolve_observability
assert_equal "off" "${obs_flag}" "no flag keeps the recorded observability off"
assert_equal "0" "$(grep -c '^GRAFANA_ADMIN_PASSWORD=' "${state_file}")" "off: no Grafana password is generated"
use_provider mongodb
assert_equal "2" "${#files[@]}" "observability off adds no compose overlay"

# --observability turns it on, records it, generates the Grafana password once and adds the overlay.
obs_flag=on; resolve_observability
assert_equal "on" "$(grep '^LARI_OBSERVABILITY=' "${state_file}" | cut -d= -f2)" "--observability is recorded in the state file"
[[ "${GRAFANA_ADMIN_PASSWORD}" =~ ^[0-9a-f]{32}$ ]] || fail "the Grafana password must be generated as 32 hex characters"
printf '[ok] %s\n' "--observability generates a hex Grafana password"
grafana_first="${GRAFANA_ADMIN_PASSWORD}"
use_provider mongodb
assert_equal "/compose/compose.observability.yaml" "${files[-1]}" "observability on adds the overlay"
obs_flag=""; load_state; resolve_observability
assert_equal "on" "${obs_flag}" "no flag keeps the recorded observability setting"
assert_equal "${grafana_first}" "${GRAFANA_ADMIN_PASSWORD}" "update keeps the Grafana password"
assert_equal "1" "$(grep -c '^GRAFANA_ADMIN_PASSWORD=' "${state_file}")" "the Grafana password appears once"
assert_equal "1" "$(grep -c '^LARI_OBSERVABILITY=' "${state_file}")" "LARI_OBSERVABILITY appears once"

# --no-observability turns it off again and keeps the password for a later --observability.
obs_flag=off; resolve_observability
assert_equal "off" "$(grep '^LARI_OBSERVABILITY=' "${state_file}" | cut -d= -f2)" "--no-observability is recorded"
use_provider postgresql
assert_equal "4" "${#files[@]}" "observability off drops the overlay (the postgres overlay stays)"
obs_flag=on; load_state; resolve_observability
assert_equal "${grafana_first}" "${GRAFANA_ADMIN_PASSWORD}" "turning it on again reuses the Grafana password"

# --- MongoDB exporter (optional: needs observability and MongoDB) --------------------------------------------------------------------
has_profile() { local p; for p in "${profiles[@]}"; do [[ "$p" != "$1" ]] || return 0; done; return 1; }
write_complete_state
load_state
obs_flag=on; resolve_observability
exporter_flag=""; resolve_mongo_exporter
assert_equal "off" "${exporter_flag}" "no flag keeps the exporter off"
assert_equal "1" "$(grep -c '^LARI_MONGO_EXPORTER=off$' "${state_file}")" "off is recorded once"
assert_equal "0" "$(grep -c '^MONGO_MONITOR_PASSWORD=.' "${state_file}")" "off: no monitoring password is generated"
use_provider mongodb
if has_profile mongo-exporter; then fail "the exporter profile must be off by default"; fi
printf '[ok] %s\n' "exporter off: no mongo-exporter profile"

exporter_flag=on; resolve_mongo_exporter
assert_equal "on" "$(grep '^LARI_MONGO_EXPORTER=' "${state_file}" | cut -d= -f2)" "--mongo-exporter is recorded"
[[ "${MONGO_MONITOR_PASSWORD}" =~ ^[0-9a-f]{32}$ ]] || fail "the monitoring password must be generated as 32 hex characters"
printf '[ok] %s\n' "--mongo-exporter generates a hex monitoring password"
monitor_first="${MONGO_MONITOR_PASSWORD}"
use_provider mongodb
has_profile mongo-exporter || fail "the exporter profile must be on with observability and MongoDB"
printf '[ok] %s\n' "exporter on adds the mongo-exporter profile"
use_provider postgresql
if has_profile mongo-exporter; then fail "no exporter profile without MongoDB"; fi
printf '[ok] %s\n' "no exporter profile with another store"
exporter_flag=""; load_state; resolve_mongo_exporter
assert_equal "on" "${exporter_flag}" "no flag keeps the recorded exporter setting"
assert_equal "${monitor_first}" "${MONGO_MONITOR_PASSWORD}" "update keeps the monitoring password"
assert_equal "1" "$(grep -c '^MONGO_MONITOR_PASSWORD=' "${state_file}")" "the monitoring password appears once"
exporter_flag=off; resolve_mongo_exporter
assert_equal "off" "$(grep '^LARI_MONGO_EXPORTER=' "${state_file}" | cut -d= -f2)" "--no-mongo-exporter is recorded"
exporter_flag=on; resolve_mongo_exporter
assert_equal "${monitor_first}" "${MONGO_MONITOR_PASSWORD}" "turning it on again reuses the monitoring password"

# Without observability an explicit --mongo-exporter stops; a recorded one is simply off.
obs_flag=off; resolve_observability
exporter_flag=on
if resolve_mongo_exporter 2>"${TMP_ROOT}/err.txt"; then fail "--mongo-exporter without observability must stop"; fi
grep -q 'needs --observability' "${TMP_ROOT}/err.txt" || fail "the refusal must name the requirement"
printf '[ok] %s\n' "--mongo-exporter without observability is refused"
exporter_flag=""; resolve_mongo_exporter
assert_equal "off" "${exporter_flag}" "a recorded exporter is off while observability is off"

write_complete_state
load_state

# An empty GRAFANA_ADMIN_PASSWORD= line is replaced, not duplicated.
write_complete_state
printf 'GRAFANA_ADMIN_PASSWORD=\n' >> "${state_file}"
load_state; obs_flag=on; resolve_observability
assert_equal "1" "$(grep -c '^GRAFANA_ADMIN_PASSWORD=' "${state_file}")" "an empty Grafana password line is replaced, not duplicated"
[[ "${GRAFANA_ADMIN_PASSWORD}" =~ ^[0-9a-f]{32}$ ]] || fail "an empty Grafana password must be replaced by a generated one"

# A new state file with --observability carries the password; without it, off and no password.
rm -f -- "${state_file}"; provider=""; obs_flag=on
create_state >/dev/null
assert_equal "1" "$(grep -Ec '^GRAFANA_ADMIN_PASSWORD=[0-9a-f]{32}$' "${state_file}")" "a new state file with --observability has a Grafana password"
assert_equal "1" "$(grep -c '^LARI_OBSERVABILITY=on$' "${state_file}")" "a new state file records observability on"
rm -f -- "${state_file}"; obs_flag=""
create_state >/dev/null
assert_equal "1" "$(grep -c '^LARI_OBSERVABILITY=off$' "${state_file}")" "a new state file defaults to observability off"
assert_equal "0" "$(grep -c '^GRAFANA_ADMIN_PASSWORD=' "${state_file}")" "a new state file without --observability has no Grafana password"

# --- MongoDB hardening: the application and backup users, TLS, the scheduled backup overlay ---------------------------------------

# Fresh install: generated hex passwords for the application and backup users (they go into connection strings), backup off.
rm -f -- "${state_file}"; provider=""; obs_flag=""; backup_flag=""
create_state >/dev/null
assert_equal "1" "$(grep -Ec '^MONGO_APP_PASSWORD=[0-9a-f]{32}$' "${state_file}")" "a new state file has a generated MONGO_APP_PASSWORD"
assert_equal "1" "$(grep -Ec '^MONGO_BACKUP_PASSWORD=[0-9a-f]{32}$' "${state_file}")" "a new state file has a generated MONGO_BACKUP_PASSWORD"
assert_equal "1" "$(grep -c '^LARI_MONGO_BACKUP=off$' "${state_file}")" "a new state file has the scheduled backup off"
app_pw="$(grep '^MONGO_APP_PASSWORD=' "${state_file}" | cut -d= -f2)"; root_pw="$(grep '^MONGO_PASSWORD=' "${state_file}" | cut -d= -f2)"
[[ "${app_pw}" != "${root_pw}" ]] || fail "the application password must differ from the root password"
printf '[ok] %s\n' "the application and root passwords differ"
assert_equal "600" "$(stat -c %a "${state_file}")" "the state file is mode 600"
rm -f -- "${state_file}"; backup_flag=on
create_state >/dev/null
assert_equal "1" "$(grep -c '^LARI_MONGO_BACKUP=on$' "${state_file}")" "--mongo-backup is recorded in a new state file"
backup_flag=""

# The scheduled backup overlay is added only with the MongoDB store and only when it is on.
write_complete_state
load_state; backup_flag=on; resolve_backup
assert_equal "on" "$(grep '^LARI_MONGO_BACKUP=' "${state_file}" | cut -d= -f2)" "--mongo-backup is recorded"
assert_equal "1" "$(grep -c '^LARI_MONGO_BACKUP=' "${state_file}")" "LARI_MONGO_BACKUP appears once"
use_provider mongodb
assert_equal "/compose/compose.backup.yaml" "${files[-1]}" "the backup overlay is added with MongoDB"
use_provider postgresql
case " ${files[*]} " in *compose.backup.yaml*) fail "the backup overlay must not be added for another store" ;; esac
printf '[ok] %s\n' "no backup overlay for another store"
backup_flag=""; load_state; resolve_backup
assert_equal "on" "${backup_flag}" "no flag keeps the recorded backup setting"
backup_flag=off; resolve_backup
assert_equal "off" "$(grep '^LARI_MONGO_BACKUP=' "${state_file}" | cut -d= -f2)" "--no-mongo-backup is recorded"
backup_flag=""

# CLI agents (opt-in): recorded append-if-missing (an older state file stays valid), the overlay is added only when on, the key is never recorded.
write_complete_state
cli_flag=""; cli_ws_flag=""; load_state; resolve_cli_agents
assert_equal "off" "$(grep '^LARI_CLI_AGENTS=' "${state_file}" | cut -d= -f2)" "an older state file gets LARI_CLI_AGENTS=off appended, without a recreate"
use_provider mongodb
case " ${files[*]} " in *compose.cli-agents.yaml*) fail "the CLI overlay must not be added when off" ;; esac
printf '[ok] %s
' "no CLI overlay when it is off"
cli_flag=on; cli_ws_flag=""; resolve_cli_agents
assert_equal "on" "$(grep '^LARI_CLI_AGENTS=' "${state_file}" | cut -d= -f2)" "--cli-agents is recorded"
assert_equal "1" "$(grep -c '^LARI_CLI_AGENTS=' "${state_file}")" "LARI_CLI_AGENTS appears once"
use_provider mongodb
assert_equal "/compose/compose.cli-agents.yaml" "${files[-1]}" "the CLI overlay is added when on"
assert_equal "default" "${LARI_CLI_TENANT}" "the CLI tenant defaults to default (the overlay needs it to parse)"
assert_equal "claude-haiku-5-5" "${LARI_CLAUDE_MODEL}" "the CLI model defaults to the cheapest Haiku"
assert_equal "false" "${LARI_CLI_WORKSPACE_ENABLED}" "the workspace tools are off with --cli-agents alone"
cli_flag=""; cli_ws_flag=on; resolve_cli_agents
use_provider mongodb
assert_equal "true" "${LARI_CLI_WORKSPACE_ENABLED}" "--cli-workspace turns the workspace tools and attachments on"
cli_flag=""; cli_ws_flag=""; load_state; resolve_cli_agents
assert_equal "on" "${cli_flag}" "no flag keeps the recorded CLI setting"
unset ANTHROPIC_API_KEY LARI_CLI_API_KEY
note_cli_key 2>"${TMP_ROOT}/err.txt" || fail "CLI agents on without a key in the shell must not stop: the key is the Anthropic provider module's"
grep -q 'Anthropic provider module' "${TMP_ROOT}/err.txt" || fail "without a shell key the script must say the module's ApiKey is used"
if grep -q 'overrides' "${TMP_ROOT}/err.txt"; then fail "without a shell key nothing is overridden"; fi
printf '[ok] %s
' "CLI agents on do not need a key in the shell: the Anthropic provider module's ApiKey is used"
ANTHROPIC_API_KEY=sk-ant-test-not-a-real-key-0000 note_cli_key 2>"${TMP_ROOT}/err.txt" || fail "a key in the environment must be accepted"
grep -q 'overrides' "${TMP_ROOT}/err.txt" || fail "a shell key is announced as an override"
if grep -q 'sk-ant' "${TMP_ROOT}/err.txt"; then fail "the script must never print the key"; fi
if grep -Eq 'sk-ant|ANTHROPIC_API_KEY=' "${state_file}"; then fail "the key must never be written to the state file"; fi
printf '[ok] %s
' "a shell key is an announced override and is never printed or written to the state file"
unset ANTHROPIC_API_KEY
grep -q 'LARI_CLI_KEY_FALLBACK-provider:anthropic' "${repo_root}/Lari/Lari.AI.Api/compose.cli-agents.yaml" || fail "the overlay must default the connection key to provider:anthropic"
printf '[ok] %s
' "the CLI overlay defaults the connection key to provider:anthropic"
cli_flag=off; cli_ws_flag=""; resolve_cli_agents
assert_equal "off" "$(grep '^LARI_CLI_AGENTS_WORKSPACE=' "${state_file}" | cut -d= -f2)" "--no-cli-agents also turns the workspace off"
use_provider mongodb
case " ${files[*]} " in *compose.cli-agents.yaml*) fail "the CLI overlay must go away with --no-cli-agents" ;; esac
printf '[ok] %s
' "--no-cli-agents brings the standard image back"
cli_flag=""; cli_ws_flag=""

# TLS material (needs openssl): generated once with the right modes, unchanged on the next run, renewed when expiring or missing.
if command -v openssl >/dev/null 2>&1; then
    ensure_mongo_tls 2>/dev/null
    assert_equal "generated" "${tls_status}" "the first run generates the CA and server certificate"
    assert_equal "600" "$(stat -c %a "${tls_ca_dir}/ca.key")" "the CA key is mode 600"
    assert_equal "700" "$(stat -c %a "${tls_ca_dir}")" "the CA key directory is mode 700"
    [[ ! -e "${tls_dir}/ca.key" ]] || fail "the CA key must not be in the mounted directory"
    printf '[ok] %s\n' "the CA key is outside the mounted directory"
    openssl verify -CAfile "${tls_dir}/ca.pem" "${tls_dir}/server.pem" >/dev/null || fail "the server certificate must verify against the CA"
    printf '[ok] %s\n' "the server certificate verifies against the CA"
    sans="$(openssl x509 -in "${tls_dir}/server.pem" -noout -ext subjectAltName)"
    [[ "${sans}" == *"DNS:mongo"* && "${sans}" == *"DNS:localhost"* && "${sans}" == *"127.0.0.1"* ]] || fail "the certificate must name mongo, localhost and 127.0.0.1"
    printf '[ok] %s\n' "the certificate names mongo, localhost and 127.0.0.1"
    openssl x509 -in "${tls_dir}/server.pem" -noout -checkend $((700 * 86400)) >/dev/null || fail "the server certificate must be valid for about two years"
    printf '[ok] %s\n' "the server certificate is valid for about two years"
    before="$(sha256sum "${tls_dir}/server.pem")"
    ensure_mongo_tls 2>/dev/null
    assert_equal "unchanged" "${tls_status}" "a second run leaves valid certificates alone"
    assert_equal "${before}" "$(sha256sum "${tls_dir}/server.pem")" "the server certificate file is untouched"
    # Expiring server certificate (a 1-day certificate): renewed under the same CA, with a message.
    "${repo_root}/scripts/mongo-tls.sh" --out "${tls_dir}" --ca-dir "${tls_ca_dir}" --force --server-days 1 >/dev/null 2>&1
    ca_before="$(sha256sum "${tls_dir}/ca.pem")"
    ensure_mongo_tls 2>"${TMP_ROOT}/renew.msg"
    renew_msg="$(cat "${TMP_ROOT}/renew.msg")"; rm -f -- "${TMP_ROOT}/renew.msg"
    assert_equal "renewed" "${tls_status}" "an expiring server certificate is renewed"
    [[ "${renew_msg}" == *"renewed"* ]] || fail "a renewal must say so"
    assert_equal "${ca_before}" "$(sha256sum "${tls_dir}/ca.pem")" "renewing the server certificate keeps the CA"
    openssl x509 -in "${tls_dir}/server.pem" -noout -checkend $((700 * 86400)) >/dev/null || fail "the renewed certificate must be valid for about two years"
    # A missing CA key (or CA certificate) means a new CA.
    rm -f -- "${tls_ca_dir}/ca.key"
    ensure_mongo_tls 2>/dev/null
    assert_equal "renewed" "${tls_status}" "a missing CA key issues a new CA and server certificate"
    [[ -s "${tls_ca_dir}/ca.key" ]] || fail "the new CA key must be written"
    printf '[ok] %s\n' "a missing CA key is replaced"
else
    echo "[skip] openssl not found: TLS material tests skipped"
fi
echo "local-stack state tests passed"

#!/usr/bin/env bash
# Tests the status polling helpers of scripts/lib-status-smoke.sh (used by smoke-oss-rag-stores.sh and smoke-oss-persistence.sh) with a stubbed
# curl and no Docker: they must wait until the stores are healthy, and fail with the names of the stores that are not.
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
LIB="${SCRIPT_DIR}/../lib-status-smoke.sh"
TMP_PARENT="${TMPDIR:-/tmp}"
TMP_ROOT="$(mktemp -d "${TMP_PARENT%/}/lari-status-smoke-tests.XXXXXX")"
trap 'rm -rf -- "${TMP_ROOT}"' EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }
ok() { printf '[ok] %s\n' "$1"; }

# Hosts without a python3 (Git Bash on Windows) get a shim to python.
if ! python3 -c 'import json' >/dev/null 2>&1; then
    command -v python >/dev/null 2>&1 || { echo "[skip] python3 not found: status helper tests skipped"; exit 0; }
    mkdir -p "${TMP_ROOT}/bin"
    printf '#!/usr/bin/env bash\nexec python "$@"\n' > "${TMP_ROOT}/bin/python3"
    chmod +x "${TMP_ROOT}/bin/python3"
    export PATH="${TMP_ROOT}/bin:${PATH}"
fi

# The stubbed API: curl prints the next body of $STATUS_BODIES / $STORAGE_BODIES (files with one body per line; the last one repeats).
counter="${TMP_ROOT}/counter"
curl() {
    local url="" arg bodies line n
    for arg in "$@"; do [[ "${arg}" == http* ]] && url="${arg}"; done
    case "${url}" in
        */api/admin/system/status) bodies="${TMP_ROOT}/status.bodies" ;;
        */api/admin/system/storage) bodies="${TMP_ROOT}/storage.bodies" ;;
        *) return 22 ;;
    esac
    [[ -s "${bodies}" ]] || return 22
    n="$(cat "${counter}" 2>/dev/null || echo 0)"; echo $((n + 1)) > "${counter}"
    line="$(sed -n "$((n + 1))p" "${bodies}")"
    [[ -n "${line}" ]] || line="$(tail -n 1 "${bodies}")"
    printf '%s' "${line}"
}
sleep() { :; }
export SMOKE_STATUS_POLLS=4
messages="${TMP_ROOT}/messages"
fail() { echo "$*" >"${messages}"; return 1; }   # the library's `fail` stops the smoke; the test inspects the message
# shellcheck disable=SC1090
source "${LIB}"

health() { printf '{"host":{"health":{"items":[%s]}}}' "$1"; }
item() { printf '{"name":"%s","state":"%s"}' "$1" "$2"; }

# Healthy at once.
echo 0 > "${counter}"
health "$(item mongodb healthy),$(item redis healthy),$(item qdrant healthy),$(item neo4j healthy)" > "${TMP_ROOT}/status.bodies"
smoke_wait_status_healthy http://api token mongodb redis qdrant neo4j || fail "healthy stores must pass"
ok "all stores healthy passes"

# Qdrant is unknown on the first two polls, then healthy: the helper waits.
echo 0 > "${counter}"
{
    health "$(item mongodb healthy),$(item redis healthy),$(item qdrant unknown),$(item neo4j healthy)"; echo
    health "$(item mongodb healthy),$(item redis healthy),$(item qdrant unhealthy),$(item neo4j healthy)"; echo
    health "$(item mongodb healthy),$(item redis healthy),$(item qdrant healthy),$(item neo4j healthy)"; echo
} > "${TMP_ROOT}/status.bodies"
smoke_wait_status_healthy http://api token mongodb redis qdrant neo4j || fail "the helper must wait until the store turns healthy"
[[ "$(cat "${counter}")" == "3" ]] || fail "expected three polls, got $(cat "${counter}")"
ok "waits while a store is unknown or unhealthy"

# A store that never becomes healthy, and one that is missing, are named in the failure.
echo 0 > "${counter}"; : > "${messages}"
health "$(item mongodb healthy),$(item redis degraded)" > "${TMP_ROOT}/status.bodies"
if smoke_wait_status_healthy http://api token mongodb redis qdrant; then fail "a degraded or missing store must fail"; fi
grep -Fq 'redis=degraded' "${messages}" && grep -Fq 'qdrant=missing' "${messages}" || fail "the failure must name the stores: $(cat "${messages}")"
ok "a degraded and a missing store are named"

# A body without the host section (no platform permission) fails instead of passing.
echo 0 > "${counter}"; : > "${messages}"
printf '{"health":{}}' > "${TMP_ROOT}/status.bodies"
if smoke_wait_status_healthy http://api token mongodb; then fail "a response without the host section must fail"; fi
ok "a response without the host section fails"

# The storage sources.
echo 0 > "${counter}"
printf '{"host":{"sources":[{"key":"qdrant","state":"ok"},{"key":"neo4j","state":"ok"},{"key":"mongodb","state":"partial"}]}}' > "${TMP_ROOT}/storage.bodies"
smoke_wait_storage_ok http://api token qdrant neo4j || fail "ok sources must pass"
ok "qdrant and neo4j storage sources in state ok pass"
echo 0 > "${counter}"; : > "${messages}"
printf '{"host":{"sources":[{"key":"qdrant","state":"ok"},{"key":"neo4j","state":"unavailable"}]}}' > "${TMP_ROOT}/storage.bodies"
if smoke_wait_storage_ok http://api token qdrant neo4j; then fail "an unavailable source must fail"; fi
grep -Fq 'neo4j=unavailable' "${messages}" || fail "the failure must name the source: $(cat "${messages}")"
ok "an unavailable storage source is named"

# An unreachable API fails with a message.
echo 0 > "${counter}"; : > "${messages}"
: > "${TMP_ROOT}/status.bodies"
if smoke_wait_status_healthy http://api token mongodb; then fail "an unreachable API must fail"; fi
grep -Fq 'no answer' "${messages}" || fail "the failure must say there was no answer"
ok "an unreachable API fails"
echo "status smoke helper tests passed"

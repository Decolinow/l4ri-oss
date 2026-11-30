#!/usr/bin/env bash
# Sourced by the smoke scripts: polls the System status endpoints of the API with the first administrator (who holds lari.platform.view, so
# the host section is returned) until the stores answer. Needs curl and python3; the caller defines `fail`.
#   smoke_wait_status_healthy URL TOKEN NAME...   GET /api/admin/system/status until host.health.items has every NAME with state healthy (60 s)
#   smoke_wait_storage_ok URL TOKEN KEY...        GET /api/admin/system/storage until host.sources has every KEY with state ok (60 s)

# smoke_poll_json URL TOKEN PATH PYTHON_CHECK : fetches the JSON for 60 seconds until PYTHON_CHECK (reads `data` and `wanted`) prints nothing.
smoke_poll_json() {
    local url="$1" token="$2" path="$3" check="$4" wanted="$5" body="" problem=""
    for _ in $(seq 1 "${SMOKE_STATUS_POLLS:-30}"); do
        body="$(curl --fail --silent --show-error "$url$path" -H "Authorization: Bearer $token" 2>/dev/null || true)"
        if [[ -n "$body" ]]; then
            problem="$(python3 -c "
import json, sys
data = json.loads(sys.argv[1]); wanted = sys.argv[2].split()
$check" "$body" "$wanted" 2>&1 || true)"
            [[ -z "$problem" ]] && return 0
        else
            problem="no answer from $path"
        fi
        sleep 2
    done
    fail "$path did not report the expected state within 60 seconds: $problem"
}

smoke_wait_status_healthy() {
    local url="$1" token="$2"
    shift 2
    smoke_poll_json "$url" "$token" /api/admin/system/status '
items = {i["name"]: i.get("state") for i in ((data.get("host") or {}).get("health") or {}).get("items", [])}
bad = [n for n in wanted if items.get(n) != "healthy"]
if bad:
    print("not healthy: " + ", ".join("%s=%s" % (n, items.get(n, "missing")) for n in bad))
' "$*"
}

smoke_wait_storage_ok() {
    local url="$1" token="$2"
    shift 2
    smoke_poll_json "$url" "$token" /api/admin/system/storage '
sources = {s["key"]: s.get("state") for s in ((data.get("host") or {}).get("sources") or [])}
bad = [n for n in wanted if sources.get(n) != "ok"]
if bad:
    print("not ok: " + ", ".join("%s=%s" % (n, sources.get(n, "missing")) for n in bad))
' "$*"
}

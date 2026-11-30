#!/usr/bin/env bash
# Samples the resource usage of a compose project (docker stats) or of a Kubernetes namespace (kubectl top) into a CSV every N seconds.
# Feed the CSV to summarize-resources.mjs to get recommended Kubernetes requests and limits.
#
#   scripts/observability/monitor-resources.sh --project lariaiapi --interval 10 --output resources.csv
#   scripts/observability/monitor-resources.sh --kubectl --namespace lari --interval 15 --output resources.csv
#
# Options:
#   --project NAME     compose project to sample (default: $COMPOSE_PROJECT_NAME, else lariaiapi)
#   --kubectl          sample pods with `kubectl top pods --containers` instead of docker stats
#   --namespace NS     namespace for --kubectl (default: the current context's namespace)
#   --selector SEL     label selector for --kubectl, for example app.kubernetes.io/part-of=lari
#   --interval N       seconds between samples (default 10)
#   --duration N       stop after N seconds (default: run until interrupted with Ctrl+C or SIGTERM)
#   --output FILE      CSV file (default resources-<timestamp>.csv); appended to when it exists
#
# CSV columns: timestamp (UTC ISO 8601), container, cpu_percent (100 = one core), mem_usage_bytes, mem_limit_bytes,
# net_rx_bytes, net_tx_bytes, block_read_bytes, block_write_bytes. In --kubectl mode the network and block columns are 0 (kubectl top
# does not report them) and mem_limit_bytes is 0 unless the metrics API includes it.
# Read-only: the script only reads container statistics.
set -euo pipefail

project="${COMPOSE_PROJECT_NAME:-lariaiapi}"
mode=docker
namespace=""
selector=""
interval=10
duration=0
output=""

usage() { sed -n '2,22p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }

while [[ $# -gt 0 ]]; do
    case "$1" in
        --project) shift; project="${1:?--project needs a value}" ;;
        --kubectl) mode=kubectl ;;
        --namespace) shift; namespace="${1:?--namespace needs a value}" ;;
        --selector) shift; selector="${1:?--selector needs a value}" ;;
        --interval) shift; interval="${1:?--interval needs a value}" ;;
        --duration) shift; duration="${1:?--duration needs a value}" ;;
        --output) shift; output="${1:?--output needs a value}" ;;
        -h|--help) usage; exit 0 ;;
        *) echo "Unknown argument: $1" >&2; usage >&2; exit 2 ;;
    esac
    shift
done

[[ "$interval" =~ ^[0-9]+$ && "$interval" -ge 1 ]] || { echo "--interval must be a whole number of seconds" >&2; exit 2; }
[[ "$duration" =~ ^[0-9]+$ ]] || { echo "--duration must be a whole number of seconds" >&2; exit 2; }
[[ -n "$output" ]] || output="resources-$(date -u +%Y%m%dT%H%M%SZ).csv"

if [[ "$mode" == docker ]]; then
    command -v docker >/dev/null 2>&1 || { echo "docker is required" >&2; exit 1; }
else
    command -v kubectl >/dev/null 2>&1 || { echo "kubectl is required for --kubectl" >&2; exit 1; }
fi

[[ -s "$output" ]] || echo "timestamp,container,cpu_percent,mem_usage_bytes,mem_limit_bytes,net_rx_bytes,net_tx_bytes,block_read_bytes,block_write_bytes" > "$output"

# Converts "12.5MiB", "1.2kB", "3GiB", "0B" to bytes (docker prints memory in binary units and network/block in decimal units).
awk_units='
function tobytes(s,   n, u) {
    if (s == "" || s == "--") return 0
    n = s + 0
    u = s; sub(/^[0-9.eE+-]+/, "", u)
    if (u == "B" || u == "") return n
    if (u == "kB" || u == "KB") return n * 1000
    if (u == "MB") return n * 1000 * 1000
    if (u == "GB") return n * 1000 * 1000 * 1000
    if (u == "TB") return n * 1000 * 1000 * 1000 * 1000
    if (u == "KiB" || u == "Ki") return n * 1024
    if (u == "MiB" || u == "Mi") return n * 1024 * 1024
    if (u == "GiB" || u == "Gi") return n * 1024 * 1024 * 1024
    if (u == "TiB" || u == "Ti") return n * 1024 * 1024 * 1024 * 1024
    return n
}'

sample_docker() {
    local ts ids
    ts="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    ids="$(docker ps --filter "label=com.docker.compose.project=$project" --format '{{.ID}}')"
    [[ -n "$ids" ]] || { echo "No running containers for compose project '$project'." >&2; return 0; }
    # shellcheck disable=SC2086
    docker stats --no-stream --format '{{.Name}}|{{.CPUPerc}}|{{.MemUsage}}|{{.NetIO}}|{{.BlockIO}}' $ids \
        | awk -F'|' -v ts="$ts" "$awk_units"'
            {
                cpu = $2; sub(/%/, "", cpu)
                split($3, mem, " / "); split($4, net, " / "); split($5, blk, " / ")
                printf "%s,%s,%.2f,%.0f,%.0f,%.0f,%.0f,%.0f,%.0f\n", ts, $1, cpu, tobytes(mem[1]), tobytes(mem[2]), tobytes(net[1]), tobytes(net[2]), tobytes(blk[1]), tobytes(blk[2])
            }' >> "$output"
}

sample_kubectl() {
    local ts args=(top pods --containers --no-headers)
    ts="$(date -u +%Y-%m-%dT%H:%M:%SZ)"
    [[ -z "$namespace" ]] || args+=(--namespace "$namespace")
    [[ -z "$selector" ]] || args+=(--selector "$selector")
    # Columns: POD NAME CPU(cores) MEMORY(bytes), for example "lari-api-5d9c7-x2k4p api 12m 180Mi".
    kubectl "${args[@]}" \
        | awk -v ts="$ts" "$awk_units"'
            function millicores(s) { if (s ~ /m$/) return s + 0; if (s ~ /n$/) return (s + 0) / 1000000; return (s + 0) * 1000 }
            NF >= 4 { printf "%s,%s/%s,%.2f,%.0f,0,0,0,0,0\n", ts, $1, $2, millicores($3) / 10, tobytes($4) }' >> "$output"
}

echo "Sampling every ${interval}s into $output ($mode mode, $([[ "$mode" == docker ]] && echo "project $project" || echo "namespace ${namespace:-current}")). Ctrl+C to stop." >&2
started="$(date +%s)"
trap 'echo "Stopped. Samples: $(( $(wc -l < "$output") - 1 )) rows in $output" >&2; exit 0' INT TERM
while true; do
    if [[ "$mode" == docker ]]; then sample_docker; else sample_kubectl; fi
    if [[ "$duration" -gt 0 && $(( $(date +%s) - started )) -ge "$duration" ]]; then break; fi
    sleep "$interval"
done
echo "Done. Samples: $(( $(wc -l < "$output") - 1 )) rows in $output" >&2

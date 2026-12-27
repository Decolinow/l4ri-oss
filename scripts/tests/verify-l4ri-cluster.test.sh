#!/usr/bin/env bash
# Dry-run tests of scripts/verify-l4ri-cluster.sh: the usage text, the refusal of an existing cluster name, the memory check, the commands each
# subcommand would run, and the values layers the install uses. No cluster, no Docker: docker, k3d, kubectl, helm, jq and node are mocks that
# log every call and fail on anything that is not a read-only cluster listing.
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/../.." && pwd)"
SCRIPT="${REPO_ROOT}/scripts/verify-l4ri-cluster.sh"
TMP_PARENT="${TMPDIR:-/tmp}"
TEST_ROOT="$(mktemp -d "${TMP_PARENT%/}/l4ri-verify-tests.XXXXXX")"
FAKE_BIN="${TEST_ROOT}/bin"
CALL_LOG="${TEST_ROOT}/calls.log"
OUTPUT="${TEST_ROOT}/output.txt"
trap 'rm -rf -- "${TEST_ROOT}"' EXIT

fail() { echo "FAIL: $*" >&2; [[ ! -f "${OUTPUT}" ]] || cat "${OUTPUT}" >&2; exit 1; }
ok() { printf '[ok] %s\n' "$1"; }
contains() { grep -Fq -- "$1" "${OUTPUT}" || fail "$2: missing '$1'"; }
absent() { if grep -Fq -- "$1" "${OUTPUT}"; then fail "$2: unexpected '$1'"; fi; }

mkdir -p "${FAKE_BIN}"
: >"${CALL_LOG}"
cat >"${FAKE_BIN}/k3d" <<'MOCK'
#!/usr/bin/env bash
printf 'k3d %s\n' "$*" >>"${CALL_LOG}"
if [[ "${1:-} ${2:-}" == "cluster list" ]]; then printf '%s\n' ${FAKE_CLUSTERS:-}; exit 0; fi
exit 97
MOCK
for tool in docker kubectl helm jq node; do
  cat >"${FAKE_BIN}/${tool}" <<MOCK
#!/usr/bin/env bash
printf '${tool} %s\n' "\$*" >>"\${CALL_LOG}"
exit 97
MOCK
done
chmod +x "${FAKE_BIN}"/*
export CALL_LOG FAKE_CLUSTERS=""
export PATH="${FAKE_BIN}:${PATH}"
export HOME="${TEST_ROOT}/home"
mkdir -p "${HOME}"
big_mem="${TEST_ROOT}/meminfo-big"; small_mem="${TEST_ROOT}/meminfo-small"
printf 'MemTotal:       12582912 kB\n' >"${big_mem}"
printf 'MemTotal:        4194304 kB\n' >"${small_mem}"
export L4RI_VERIFY_MEMINFO_FILE="${big_mem}"
out_dir="${TEST_ROOT}/report"

# ---- usage and argument checks ----------------------------------------------------------------------------------------------------
bash "${SCRIPT}" --help >"${OUTPUT}" 2>&1 || fail "--help must exit 0"
for expected in 'up ' 'install' 'netpol' 'resources' 'down' '--dry-run' '--cluster NAME' '12GB'; do contains "${expected}" 'the usage text'; done
ok "the usage text names every subcommand, the options and the 12GB requirement"
if bash "${SCRIPT}" >"${OUTPUT}" 2>&1; then fail "no subcommand must fail"; fi
contains 'verify-l4ri-cluster.sh up' 'no subcommand prints the usage'
if bash "${SCRIPT}" frobnicate >"${OUTPUT}" 2>&1; then fail "an unknown subcommand must fail"; fi
contains "unknown subcommand 'frobnicate'" 'an unknown subcommand is named'
if bash "${SCRIPT}" up --dry-run --bogus >"${OUTPUT}" 2>&1; then fail "an unknown option must fail"; fi
ok "no subcommand, an unknown subcommand and an unknown option fail"
if bash "${SCRIPT}" down --cluster other-cluster >"${OUTPUT}" 2>&1; then fail "a cluster name outside l4ri- must be refused"; fi
contains "must start with 'l4ri-'" 'the cluster name guard'
if bash "${SCRIPT}" install --dry-run --namespace default >"${OUTPUT}" 2>&1; then fail "the default namespace must be refused"; fi
contains "refusing to use the shared 'default' namespace" 'the namespace guard'
ok "only l4ri- clusters and non-shared namespaces are accepted"

# ---- up --------------------------------------------------------------------------------------------------------------------------
: >"${CALL_LOG}"
FAKE_CLUSTERS="l4ri-verify" bash "${SCRIPT}" up --dry-run --out "${out_dir}" --tag abc12345 >"${OUTPUT}" 2>&1 && fail "an existing cluster name must be refused"
contains "refusing to replace the existing k3d cluster 'l4ri-verify'" 'the existing cluster is refused'
if grep -q 'k3d cluster create' "${CALL_LOG}"; then fail "nothing may be created when the name exists"; fi
ok "up refuses an existing cluster name"

: >"${CALL_LOG}"
FAKE_CLUSTERS="some-other" bash "${SCRIPT}" up --dry-run --out "${out_dir}" --tag abc12345 >"${OUTPUT}" 2>&1 || fail "up --dry-run must succeed for a new name"
contains 'L4RI_IMAGE_TAG=abc12345 bash scripts/build-l4ri-images.sh' 'the build step'
contains 'k3d cluster create l4ri-verify --servers 1 --agents 2 --image rancher/k3s:v1.35.5-k3s1' 'one server and two agents on the pinned k3s'
contains '--kubeconfig-update-default=false --kubeconfig-switch-context=false' 'the kubeconfig stays out of the default locations'
contains '--k3s-arg --disable=traefik@server:0 --k3s-arg --disable=servicelb@server:0' 'Traefik and the service load balancer are disabled'
contains 'k3d image import lari-api:abc12345 lari-oss-web:abc12345 -c l4ri-verify' 'the images are imported'
contains 'k3d image import busybox:1.37.0 -c l4ri-verify' 'the NetworkPolicy probe image is imported'
contains "kubeconfig get l4ri-verify > ${out_dir}/kubeconfig" 'the kubeconfig goes to the report folder'
if grep -Eq '^(docker|helm|kubectl|node|jq) ' "${CALL_LOG}"; then fail "a dry run must not call docker, helm, kubectl, node or jq"; fi
[[ ! -e "${out_dir}" ]] || fail "a dry run must not create the report folder"
if grep -Eq '^k3d (cluster create|cluster delete|image|kubeconfig)' "${CALL_LOG}"; then fail "a dry run must not change anything"; fi
ok "up --dry-run prints the build, cluster and import commands and changes nothing"

: >"${CALL_LOG}"
L4RI_VERIFY_MEMINFO_FILE="${small_mem}" bash "${SCRIPT}" up --dry-run --out "${out_dir}" --tag abc12345 >"${OUTPUT}" 2>&1 && fail "a host with too little memory must be refused"
contains '12GB' 'the memory message names the required size'
L4RI_VERIFY_MIN_MEMORY_KB=1000000 L4RI_VERIFY_MEMINFO_FILE="${small_mem}" bash "${SCRIPT}" up --dry-run --out "${out_dir}" --tag abc12345 >"${OUTPUT}" 2>&1 || fail "a lowered minimum must be accepted"
ok "the memory check refuses a host below 12GB and can be lowered explicitly"

bash "${SCRIPT}" up --dry-run --no-build --out "${out_dir}" --tag abc12345 >"${OUTPUT}" 2>&1 || fail "--no-build"
absent 'build-l4ri-images.sh' '--no-build skips the image build'
ok "--no-build skips the image build"

# ---- install ---------------------------------------------------------------------------------------------------------------------
bash "${SCRIPT}" install --dry-run --out "${out_dir}" --tag abc12345 >"${OUTPUT}" 2>&1 || fail "install --dry-run"
for layer in defaults k3d-verification observability mongodb-backup; do contains "${layer}" "the install layers ${layer}"; done
contains 'port-forward svc/l4ri-api 8080:8080' 'the API port-forward is printed'
contains 'port-forward svc/l4ri-frontend 3000:80' 'the web port-forward is printed'
for layer in defaults k3d-verification observability mongodb-backup; do
  [[ -f "${REPO_ROOT}/helm/l4ri-app/values-examples/${layer}.yaml" ]] || fail "values-examples/${layer}.yaml does not exist"
  grep -Fq -- "\${EXAMPLES}/${layer}.yaml" "${SCRIPT}" || fail "the script does not pass values-examples/${layer}.yaml"
done
grep -Fq -- '--set-string "api.image.tag=${TAG}" --set-string "web.image.tag=${TAG}"' "${SCRIPT}" || fail "the install must set both image tags"
ok "install layers defaults, k3d-verification, observability and mongodb-backup and sets both image tags"

# ---- netpol ----------------------------------------------------------------------------------------------------------------------
bash "${SCRIPT}" netpol --dry-run --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "netpol --dry-run"
for row in 'mongodb|27017|allow|deny|deny' 'qdrant|6334|allow|deny|deny' 'qdrant|6333|deny|deny|deny' 'neo4j|7687|allow|deny|deny' 'redis|6379|allow|deny|deny' \
  'loki|3100|allow|deny|deny' 'prometheus|9090|allow|deny|deny' 'tempo|4317|allow|deny|deny' 'tempo|4318|allow|deny|deny' 'grafana|3000|allow|allow|deny' \
  'api|8080|allow|allow|allow' 'api-metrics|9464|deny|deny|deny'; do
  contains "${row}" "the matrix row ${row}"
done
contains 'grafana->tempo|3200|/ready' 'the Grafana pod rows'
contains '03-netpol.txt' 'the matrix report file'
bash "${SCRIPT}" netpol --dry-run --control --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "netpol --control --dry-run"
contains '--set networkPolicy.enabled=false' 'the positive control turns the policies off'
contains '03-netpol-control.txt' 'the positive control has its own report'
ok "netpol lists the twelve matrix rows, the Grafana rows and the positive control"
absent 'collector|4317' 'no collector row without --collector'
bash "${SCRIPT}" netpol --dry-run --collector --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "netpol --collector --dry-run"
contains 'collector|4317|allow|deny|deny' 'the collector gRPC row'
contains 'collector|4318|allow|deny|deny' 'the collector HTTP row'
bash "${SCRIPT}" install --dry-run --collector --out "${out_dir}" --tag abc12345 >"${OUTPUT}" 2>&1 || fail "install --collector --dry-run"
contains '--set observability.stack.collector.enabled=true' 'the install turns the collector on'
ok "--collector installs the collector and adds its matrix rows"

# ---- resources -------------------------------------------------------------------------------------------------------------------
if bash "${SCRIPT}" resources --dry-run --out "${out_dir}" >"${OUTPUT}" 2>&1; then fail "resources without a profile must fail"; fi
if bash "${SCRIPT}" resources --dry-run --profile rag-full --out "${out_dir}" >"${OUTPUT}" 2>&1; then fail "a profile without a built-in load needs --with"; fi
bash "${SCRIPT}" resources --dry-run --profile load5 --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "resources load5"
contains 'monitor-resources.sh --kubectl --namespace l4ri --interval 15 --duration 600' 'the sampling command'
contains 'node scripts/load-local-echo-runs.mjs --url http://localhost:8080 --clients 5 --seconds 600' 'the load5 preset'
bash "${SCRIPT}" resources --dry-run --profile load20 --seconds 300 --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "resources load20"
contains '--clients 20 --seconds 300' 'the load20 preset with its own duration'
bash "${SCRIPT}" resources --dry-run --profile idle --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "resources idle"
contains '--duration 900' 'idle samples for 15 minutes'
bash "${SCRIPT}" resources --dry-run --profile rag-full --seconds 1800 --with "node scripts/real-tests/run.mjs --suite rag --corpus full" --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "resources with --with"
contains 'resources-rag-full.csv' 'the CSV is named after the profile'
absent 'LARI_TEST_PASSWORD' 'no credential is printed'
ok "resources builds the sampling and load commands for the presets and a custom load"

# ---- down ------------------------------------------------------------------------------------------------------------------------
: >"${CALL_LOG}"
bash "${SCRIPT}" down --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "down of a missing cluster is not an error"
contains 'nothing to delete' 'a missing cluster is reported'
FAKE_CLUSTERS="l4ri-verify" bash "${SCRIPT}" down --dry-run --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "down --dry-run"
contains '+ k3d cluster delete l4ri-verify' 'the delete command is printed'
if grep -q 'k3d cluster delete' "${CALL_LOG}"; then fail "a dry run must not delete the cluster"; fi
ok "down deletes only the named l4ri- cluster and does nothing in a dry run"

# ---- static: no credential or key reaches the script -------------------------------------------------------------------------------
if grep -Eq 'sk-[A-Za-z0-9]|api[_-]?key *=|password *= *[^"$ ]' "${SCRIPT}"; then fail "the script must not carry a credential"; fi
ok "the script carries no credential"
echo "verify-l4ri-cluster dry-run tests passed."

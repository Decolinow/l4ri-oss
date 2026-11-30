#!/usr/bin/env bash
# Dry-run tests of scripts/k3d-replicas.sh: the usage text, the refusals, the commands each subcommand would run, the values layers the
# install uses, the single-node variant of scenario 9 and the scenario table. No cluster, no Docker: docker, k3d, kubectl, helm, jq and node are
# mocks that log every call and fail on anything that is not a read-only cluster listing.
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/../.." && pwd)"
SCRIPT="${REPO_ROOT}/scripts/k3d-replicas.sh"
TMP_PARENT="${TMPDIR:-/tmp}"
TEST_ROOT="$(mktemp -d "${TMP_PARENT%/}/l4ri-replicas-tests.XXXXXX")"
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
for expected in 'up ' 'nfs' 'install' 'scenarios' 'down' '--dry-run' '--cluster NAME' '12GB' 'ReadWriteMany'; do contains "${expected}" 'the usage text'; done
ok "the usage text names every subcommand, the options and the 12GB requirement"
if bash "${SCRIPT}" >"${OUTPUT}" 2>&1; then fail "no subcommand must fail"; fi
contains 'k3d-replicas.sh up' 'no subcommand prints the usage'
if bash "${SCRIPT}" frobnicate >"${OUTPUT}" 2>&1; then fail "an unknown subcommand must fail"; fi
contains "unknown subcommand 'frobnicate'" 'an unknown subcommand is named'
if bash "${SCRIPT}" up --dry-run --bogus >"${OUTPUT}" 2>&1; then fail "an unknown option must fail"; fi
if bash "${SCRIPT}" down --cluster other-cluster >"${OUTPUT}" 2>&1; then fail "a cluster name outside l4ri- must be refused"; fi
contains "must start with 'l4ri-'" 'the cluster name guard'
if bash "${SCRIPT}" install --dry-run --namespace default >"${OUTPUT}" 2>&1; then fail "the default namespace must be refused"; fi
contains "refusing to use the shared 'default' namespace" 'the namespace guard'
if bash "${SCRIPT}" scenarios --scenario 15 >"${OUTPUT}" 2>&1; then fail "scenario 15 does not exist"; fi
ok "arguments are validated and only l4ri- clusters and non-shared namespaces are accepted"

# ---- up --------------------------------------------------------------------------------------------------------------------------
: >"${CALL_LOG}"
FAKE_CLUSTERS="l4ri-replicas" bash "${SCRIPT}" up --dry-run --out "${out_dir}" --tag abc12345 >"${OUTPUT}" 2>&1 && fail "an existing cluster name must be refused"
contains "refusing to replace the existing k3d cluster 'l4ri-replicas'" 'the existing cluster is refused'
FAKE_CLUSTERS="l4ri-verify" bash "${SCRIPT}" up --dry-run --out "${out_dir}" --tag abc12345 >"${OUTPUT}" 2>&1 || fail "the single-replica cluster must not block this one"
contains 'k3d cluster create l4ri-replicas --servers 1 --agents 2 --image rancher/k3s:v1.35.5-k3s1' 'one server and two agents on the pinned k3s'
contains '--kubeconfig-update-default=false --kubeconfig-switch-context=false' 'the kubeconfig stays out of the default locations'
contains 'k3d image import lari-api:abc12345 lari-oss-web:abc12345 -c l4ri-replicas' 'the images are imported'
[[ ! -e "${out_dir}" ]] || fail "a dry run must not create the report folder"
if grep -Eq '^(docker|helm|kubectl|node|jq) ' "${CALL_LOG}"; then fail "a dry run must not call docker, helm, kubectl, node or jq"; fi
L4RI_VERIFY_MEMINFO_FILE="${small_mem}" bash "${SCRIPT}" up --dry-run --out "${out_dir}" --tag abc12345 >"${OUTPUT}" 2>&1 && fail "a host with too little memory must be refused"
contains '12GB' 'the memory message names the size'
ok "up creates the three-node cluster, imports the images and refuses a small host or an existing name"

# ---- nfs -------------------------------------------------------------------------------------------------------------------------
bash "${SCRIPT}" nfs --dry-run --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "nfs --dry-run"
contains 'nfs-server-provisioner' 'the NFS provisioner chart'
contains 'storageClass.name=nfs-rwx' 'the StorageClass name matches values-examples/replicated.yaml'
contains 'two-pod write test' 'the write test is announced'
grep -Fq 'storageClassName: nfs-rwx' "${REPO_ROOT}/helm/l4ri-app/values-examples/replicated.yaml" || fail "replicated.yaml must use the class the script installs"
bash "${SCRIPT}" nfs --dry-run --no-test --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "nfs --no-test"
absent 'two-pod write test' '--no-test skips the write test'
ok "nfs installs the user-space NFS provisioner under the class name the replicated profile uses"

# ---- install ---------------------------------------------------------------------------------------------------------------------
bash "${SCRIPT}" install --dry-run --out "${out_dir}" --tag abc12345 >"${OUTPUT}" 2>&1 || fail "install --dry-run"
for layer in defaults k3d-verification observability replicated; do
  contains "${layer}" "the install layers ${layer}"
  [[ -f "${REPO_ROOT}/helm/l4ri-app/values-examples/${layer}.yaml" ]] || fail "values-examples/${layer}.yaml does not exist"
  grep -Fq -- "\${EXAMPLES}/${layer}.yaml" "${SCRIPT}" || fail "the script does not pass values-examples/${layer}.yaml"
done
grep -Fq -- '--set-string "api.image.tag=${TAG}" --set-string "web.image.tag=${TAG}"' "${SCRIPT}" || fail "the install must set both image tags"
contains 'get pod -l app.kubernetes.io/component=api -o wide' 'the placement check is printed'
absent 'singleNodeCluster' 'the default install is the ReadWriteMany one'
bash "${SCRIPT}" install --dry-run --single-node --out "${out_dir}" --tag abc12345 >"${OUTPUT}" 2>&1 || fail "install --single-node"
contains 'singleNodeCluster=true' 'the single-node variant of scenario 9'
contains 'ReadWriteOnce' 'the single-node variant uses ReadWriteOnce'
ok "install layers defaults, k3d-verification, observability and replicated, sets both tags, and has the single-node variant"

# ---- scenarios -------------------------------------------------------------------------------------------------------------------
bash "${SCRIPT}" scenarios --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "scenarios"
for n in $(seq 1 14); do contains "Scenario ${n}:" "scenario ${n} is printed"; done
contains 'verification-<date>-replicas.md' 'the record page is named'
bash "${SCRIPT}" scenarios --scenario 9 --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "scenarios --scenario 9"
contains 'Scenario 9:' 'scenario 9 is printed'
absent 'Scenario 8:' 'only the requested scenario is printed'
ok "scenarios prints the fourteen scenarios of the spec, or the one asked for"

# ---- down ------------------------------------------------------------------------------------------------------------------------
: >"${CALL_LOG}"
bash "${SCRIPT}" down --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "down of a missing cluster is not an error"
contains 'nothing to delete' 'a missing cluster is reported'
FAKE_CLUSTERS="l4ri-replicas" bash "${SCRIPT}" down --dry-run --out "${out_dir}" >"${OUTPUT}" 2>&1 || fail "down --dry-run"
contains '+ k3d cluster delete l4ri-replicas' 'the delete command is printed'
if grep -q 'k3d cluster delete' "${CALL_LOG}"; then fail "a dry run must not delete the cluster"; fi
ok "down deletes only the named l4ri- cluster and does nothing in a dry run"

# ---- static: no credential or key reaches the script -------------------------------------------------------------------------------
if grep -Eq 'sk-[A-Za-z0-9]|api[_-]?key *=|password *= *[^"$ ]' "${SCRIPT}"; then fail "the script must not carry a credential"; fi
ok "the script carries no credential"
echo "k3d-replicas dry-run tests passed."

#!/usr/bin/env bash
# The two-replica k3d verification of the application chart: one server and two
# agents, a user-space NFS provisioner for the ReadWriteMany workspace volume, the chart installed with the replicated profile, and the
# commands of the fourteen scenarios. It prepares and prints; it never judges a scenario. Run it on a Linux Docker host with at least 12GB of memory available to Docker
# after the single-replica baseline (scripts/verify-l4ri-cluster.sh) has passed. Every command it
# runs is printed first and logged to $OUT/commands.log; nothing is installed on the host and the cluster is deleted by `down`. The
# kubeconfig stays in $OUT, never in the default locations.
#
#   bash scripts/k3d-replicas.sh up         build and import the images, create the cluster (l4ri-replicas) and wait for the nodes
#   bash scripts/k3d-replicas.sh nfs        install the NFS provisioner (StorageClass nfs-rwx) and prove it: write on one node, read on the other
#   bash scripts/k3d-replicas.sh install    install helm/l4ri-app: defaults + k3d-verification + observability + replicated (two replicas)
#   bash scripts/k3d-replicas.sh scenarios  print the commands of scenarios 1 to 14 for this cluster (--scenario N prints one)
#   bash scripts/k3d-replicas.sh down       delete the cluster (the report folder $OUT is kept)
#
# Options (all subcommands): --cluster NAME (default l4ri-replicas, must start with l4ri-), --namespace NS (l4ri), --release REL (l4ri),
#   --out DIR (default $HOME/l4ri-replicas-<UTC date>), --tag TAG (the image tag, default the short commit id), --dry-run (print the commands, run none).
# up: --no-build reuses the images that already exist.  nfs: --no-test skips the two-pod write test.
# Environment: L4RI_VERIFY_MIN_MEMORY_KB lowers the memory check (default 11534336, about 11 GiB of the 12GB the Docker host must provide).
# If the NFS provisioner cannot be made to work on the host kernel, scenario 9 runs in two parts (single-node ReadWriteOnce here, the real
# ReadWriteMany case on EKS with EFS) and the record says so: install with --single-node for the first part.
# The provider keys are never an argument: you enter them in the admin console after the bootstrap.
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/.." && pwd)"
CHART="${REPO_ROOT}/helm/l4ri-app"
EXAMPLES="${CHART}/values-examples"
NFS_CHART_REPO="https://kubernetes-sigs.github.io/nfs-ganesha-server-and-external-provisioner/"
NFS_CHART_VERSION="${L4RI_NFS_CHART_VERSION:-1.8.0}"
NFS_CLASS="nfs-rwx"

usage() { sed -n '2,22p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }
fail() { echo "Error: $*" >&2; exit 1; }

COMMAND="${1:-}"
case "${COMMAND}" in
  up|nfs|install|scenarios|down) shift ;;
  -h|--help|help) usage; exit 0 ;;
  '') usage >&2; exit 2 ;;
  *) echo "Error: unknown subcommand '${COMMAND}'." >&2; usage >&2; exit 2 ;;
esac

CLUSTER="l4ri-replicas"
NS="l4ri"
REL="l4ri"
OUT="${HOME:-/tmp}/l4ri-replicas-$(date -u +%Y%m%d)"
TAG=""
DRY_RUN=false
BUILD=true
RUN_NFS_TEST=true
SINGLE_NODE=false
SCENARIO=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --cluster) [[ $# -ge 2 ]] || fail "--cluster needs a name."; CLUSTER="$2"; shift 2 ;;
    --namespace) [[ $# -ge 2 ]] || fail "--namespace needs a name."; NS="$2"; shift 2 ;;
    --release) [[ $# -ge 2 ]] || fail "--release needs a name."; REL="$2"; shift 2 ;;
    --out) [[ $# -ge 2 ]] || fail "--out needs a directory."; OUT="$2"; shift 2 ;;
    --tag) [[ $# -ge 2 ]] || fail "--tag needs an image tag."; TAG="$2"; shift 2 ;;
    --dry-run) DRY_RUN=true; shift ;;
    --no-build) BUILD=false; shift ;;
    --no-test) RUN_NFS_TEST=false; shift ;;
    --single-node) SINGLE_NODE=true; shift ;;
    --scenario) [[ $# -ge 2 && "$2" =~ ^([1-9]|1[0-4])$ ]] || fail "--scenario needs a number from 1 to 14."; SCENARIO="$2"; shift 2 ;;
    -h|--help) usage; exit 0 ;;
    *) echo "Error: unknown argument '$1'." >&2; usage >&2; exit 2 ;;
  esac
done

[[ "${CLUSTER}" =~ ^l4ri-[a-z0-9.-]+$ ]] || fail "the cluster name must start with 'l4ri-' and contain only lowercase letters, digits, dots and hyphens (this script deletes it)."
[[ "${NS}" =~ ^[a-z0-9]([-a-z0-9]*[a-z0-9])?$ && ${#NS} -le 50 ]] || fail "the namespace must be a valid Kubernetes DNS label."
[[ "${REL}" =~ ^[a-z0-9]([-a-z0-9]*[a-z0-9])?$ && ${#REL} -le 40 ]] || fail "the release name must be a valid Helm release name."
case "${NS}" in default|kube-system|kube-public|kube-node-lease) fail "refusing to use the shared '${NS}' namespace." ;; esac
if [[ -z "${TAG}" ]]; then
  TAG="$(git -C "${REPO_ROOT}" rev-parse --short=8 HEAD 2>/dev/null || true)"
  [[ -n "${TAG}" ]] || fail "could not derive the image tag from git; pass --tag."
fi
[[ "${TAG}" =~ ^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$ ]] || fail "the image tag is not a valid Docker tag: '${TAG}'."

KUBECONFIG_FILE="${OUT}/kubeconfig"
COMMAND_LOG="${OUT}/commands.log"

need_tools() {
  local tool
  for tool in "$@"; do
    command -v "${tool}" >/dev/null 2>&1 || fail "${tool} is required for '${COMMAND}'."
  done
}

out_dir() {
  [[ "${DRY_RUN}" == true ]] || { mkdir -p "${OUT}"; chmod 700 "${OUT}"; }
}

say() {
  printf '+ %s\n' "$*"
  [[ "${DRY_RUN}" == true || ! -d "${OUT}" ]] || printf '%s\n' "$*" >>"${COMMAND_LOG}"
}
run() {
  say "$@"
  [[ "${DRY_RUN}" == true ]] || "$@"
}
kc() { KUBECONFIG="${KUBECONFIG_FILE}" kubectl "$@"; }
krun() {
  say "kubectl $*"
  [[ "${DRY_RUN}" == true ]] || kc "$@"
}

cluster_exists() { k3d cluster list --no-headers 2>/dev/null | awk '{print $1}' | grep -Fxq -- "${CLUSTER}"; }

check_memory() {
  local file="${L4RI_VERIFY_MEMINFO_FILE:-/proc/meminfo}" minimum="${L4RI_VERIFY_MIN_MEMORY_KB:-11534336}" total
  [[ -r "${file}" ]] || { echo "Note: ${file} is not readable; the memory check is skipped."; return 0; }
  total="$(awk '/^MemTotal:/ { print $2; exit }' "${file}")"
  [[ "${total}" =~ ^[0-9]+$ ]] || { echo "Note: no MemTotal in ${file}; the memory check is skipped."; return 0; }
  if [[ "${total}" -lt "${minimum}" ]]; then
    fail "this machine has ${total} kB of memory; a three-node cluster with two API replicas needs at least 12GB of memory available to the Docker host (on a virtual machine, raise its memory limit). Lower L4RI_VERIFY_MIN_MEMORY_KB only if you know why."
  fi
  echo "Memory: ${total} kB available to this host (minimum ${minimum} kB)."
}

# ---- up --------------------------------------------------------------------------------------------------------------------------

cmd_up() {
  need_tools docker k3d kubectl helm jq
  if cluster_exists; then
    fail "refusing to replace the existing k3d cluster '${CLUSTER}'. Run 'down' first or choose another --cluster."
  fi
  check_memory
  out_dir
  echo "Image tag: ${TAG}; report folder: ${OUT}"
  if [[ "${BUILD}" == true ]]; then
    say "L4RI_IMAGE_TAG=${TAG} bash scripts/build-l4ri-images.sh"
    [[ "${DRY_RUN}" == true ]] || L4RI_IMAGE_TAG="${TAG}" bash "${REPO_ROOT}/scripts/build-l4ri-images.sh"
  fi
  run k3d cluster create "${CLUSTER}" --servers 1 --agents 2 --image rancher/k3s:v1.35.5-k3s1 \
    --kubeconfig-update-default=false --kubeconfig-switch-context=false \
    --k3s-arg "--disable=traefik@server:0" --k3s-arg "--disable=servicelb@server:0" --wait --timeout 4m
  say "k3d kubeconfig get ${CLUSTER} > ${KUBECONFIG_FILE}"
  if [[ "${DRY_RUN}" != true ]]; then
    k3d kubeconfig get "${CLUSTER}" >"${KUBECONFIG_FILE}"
    chmod 600 "${KUBECONFIG_FILE}"
  fi
  krun wait --for=condition=Ready nodes --all --timeout=3m
  run k3d image import "lari-api:${TAG}" "lari-oss-web:${TAG}" -c "${CLUSTER}"
  echo "Cluster ${CLUSTER} is up. Next: bash scripts/k3d-replicas.sh nfs --out ${OUT}"
}

# ---- nfs -------------------------------------------------------------------------------------------------------------------------

# The user-space NFS server (NFS-Ganesha) needs no kernel nfsd module, which some host kernels lack inside the k3d nodes. It is proven
# before anything depends on it: a pod on one node writes a file through a ReadWriteMany claim, a pod on the other node reads it back.
nfs_test_manifest() {
  cat <<MANIFEST
apiVersion: v1
kind: PersistentVolumeClaim
metadata:
  name: nfs-write-test
  namespace: ${NS}
spec:
  accessModes: [ReadWriteMany]
  storageClassName: ${NFS_CLASS}
  resources:
    requests:
      storage: 64Mi
MANIFEST
}

nfs_test_pod() {
  local name="$1" node="$2" command="$3"
  cat <<MANIFEST
apiVersion: v1
kind: Pod
metadata:
  name: ${name}
  namespace: ${NS}
spec:
  restartPolicy: Never
  nodeName: ${node}
  containers:
    - name: test
      image: busybox:1.37.0
      imagePullPolicy: IfNotPresent
      command: ["sh", "-c", "${command}"]
      volumeMounts:
        - name: data
          mountPath: /data
  volumes:
    - name: data
      persistentVolumeClaim:
        claimName: nfs-write-test
MANIFEST
}

cmd_nfs() {
  need_tools helm kubectl
  [[ "${DRY_RUN}" == true || -s "${KUBECONFIG_FILE}" ]] || fail "no kubeconfig at ${KUBECONFIG_FILE}: run 'up' with the same --out first."
  out_dir
  say "helm repo add nfs-ganesha ${NFS_CHART_REPO}"
  [[ "${DRY_RUN}" == true ]] || KUBECONFIG="${KUBECONFIG_FILE}" helm repo add nfs-ganesha "${NFS_CHART_REPO}" --force-update >/dev/null
  say "helm upgrade --install nfs-server nfs-ganesha/nfs-server-provisioner --version ${NFS_CHART_VERSION} -n nfs-system --create-namespace --set storageClass.name=${NFS_CLASS} --set persistence.enabled=true --set persistence.size=10Gi --wait --timeout 5m"
  if [[ "${DRY_RUN}" != true ]]; then
    KUBECONFIG="${KUBECONFIG_FILE}" helm upgrade --install nfs-server nfs-ganesha/nfs-server-provisioner --version "${NFS_CHART_VERSION}" \
      -n nfs-system --create-namespace --set "storageClass.name=${NFS_CLASS}" --set persistence.enabled=true --set persistence.size=10Gi --wait --timeout 5m
  fi
  if [[ "${RUN_NFS_TEST}" != true ]]; then
    echo "The write check between the two nodes was skipped (--no-test). Run it before the chart is installed: the workspace claim depends on it."
    return 0
  fi
  say "two-pod write test: a pod on each agent node, one writes, the other reads (namespace ${NS}, claim nfs-write-test)"
  if [[ "${DRY_RUN}" == true ]]; then
    return 0
  fi
  kc create namespace "${NS}" >/dev/null 2>&1 || true
  local nodes first second
  nodes="$(kc get nodes -l '!node-role.kubernetes.io/control-plane' -o jsonpath='{.items[*].metadata.name}')"
  first="$(tr ' ' '\n' <<<"${nodes}" | sed -n 1p)"
  second="$(tr ' ' '\n' <<<"${nodes}" | sed -n 2p)"
  [[ -n "${first}" && -n "${second}" && "${first}" != "${second}" ]] || fail "the test needs two agent nodes; found '${nodes}'."
  nfs_test_manifest | kc apply -f - >/dev/null
  nfs_test_pod nfs-writer "${first}" "echo shared-ok > /data/probe.txt && sync" | kc apply -f - >/dev/null
  kc -n "${NS}" wait --for=jsonpath='{.status.phase}'=Succeeded pod/nfs-writer --timeout=3m
  nfs_test_pod nfs-reader "${second}" "cat /data/probe.txt" | kc apply -f - >/dev/null
  kc -n "${NS}" wait --for=jsonpath='{.status.phase}'=Succeeded pod/nfs-reader --timeout=3m
  local content
  content="$(kc -n "${NS}" logs pod/nfs-reader)"
  kc -n "${NS}" delete pod nfs-writer nfs-reader --now --wait=false >/dev/null 2>&1 || true
  kc -n "${NS}" delete pvc nfs-write-test --wait=false >/dev/null 2>&1 || true
  if [[ "${content}" == "shared-ok" ]]; then
    echo "NFS check passed: the file written on ${first} was read on ${second}. Next: bash scripts/k3d-replicas.sh install --out ${OUT} --tag ${TAG}"
  else
    fail "the file written on ${first} was not readable on ${second} (read '${content}'). Scenario 9 then runs in two parts: see the header of this script."
  fi
}

# ---- install ---------------------------------------------------------------------------------------------------------------------

cmd_install() {
  need_tools helm kubectl
  [[ "${DRY_RUN}" == true || -s "${KUBECONFIG_FILE}" ]] || fail "no kubeconfig at ${KUBECONFIG_FILE}: run 'up' with the same --out first."
  out_dir
  local extra=()
  if [[ "${SINGLE_NODE}" == true ]]; then
    # Scenario 9, first part: both replicas on one node and ReadWriteOnce volumes (the chart's singleNodeCluster switches).
    extra=(--set api.storage.persistence.singleNodeCluster=true --set api.workspace.persistence.singleNodeCluster=true
           --set "api.storage.persistence.storageClassName=" --set "api.workspace.persistence.storageClassName=" \
           --set "api.storage.persistence.accessModes={ReadWriteOnce}" --set "api.workspace.persistence.accessModes={ReadWriteOnce}")
  fi
  say "KUBECONFIG=${KUBECONFIG_FILE} helm upgrade --install ${REL} helm/l4ri-app -n ${NS} --create-namespace (defaults, k3d-verification, observability, replicated) ${extra[*]:-}"
  if [[ "${DRY_RUN}" != true ]]; then
    KUBECONFIG="${KUBECONFIG_FILE}" helm upgrade --install "${REL}" "${CHART}" -n "${NS}" --create-namespace \
      -f "${EXAMPLES}/defaults.yaml" \
      -f "${EXAMPLES}/k3d-verification.yaml" \
      -f "${EXAMPLES}/observability.yaml" \
      -f "${EXAMPLES}/replicated.yaml" \
      --set-string "api.image.tag=${TAG}" --set-string "web.image.tag=${TAG}" ${extra[@]+"${extra[@]}"} --wait --timeout 10m
  fi
  echo "Installed with two API replicas. Check the placement (two different nodes) and write it to the record:"
  echo "  KUBECONFIG=${KUBECONFIG_FILE} kubectl -n ${NS} get pod -l app.kubernetes.io/component=api -o wide"
  echo "Then reach it: the Service for balanced calls, one port-forward per pod for a call to a chosen replica:"
  echo "  KUBECONFIG=${KUBECONFIG_FILE} kubectl -n ${NS} port-forward svc/${REL}-api 8080:8080 &"
  echo "  bash scripts/k3d-replicas.sh scenarios --out ${OUT}"
}

# ---- scenarios -------------------------------------------------------------------------------------------------------------------

# The table of the scenarios, one by one: title, the commands to run (placeholders in <>), the pass criterion.
print_scenario() {
  local n="$1" api_label="app.kubernetes.io/component=api"
  local K="kubectl -n ${NS}"
  case "${n}" in
    1) cat <<TEXT
Scenario 1: a run on replica A, the events route and SignalR on replica B
  ${K} get pod -l ${api_label} -o name                                   # pod A and pod B
  ${K} port-forward pod/<A> 8081:8080 &   ${K} port-forward pod/<B> 8082:8080 &
  start a run through :8081; read GET :8082/api/runs/<id>/events and subscribe to the hub through :8082 (WebSockets, no /negotiate request)
  passes when: B shows the same ordered events live and after the run; the browser client sends no negotiate request
TEXT
    ;;
    2) cat <<TEXT
Scenario 2: the approval pauses the run on A, the decision arrives at B
  run an agent with a tool that requires approval through :8081, then POST the decision to :8082 (the approvals route)
  passes when: one ApprovalDecided event with a unique sequence, the run completes once, the tool runs once
TEXT
    ;;
    3) cat <<TEXT
Scenario 3: cancel a run through B that runs on A
  start a long run through :8081, cancel it through :8082 (POST /api/runs/<id>/cancel)
  passes when: A cancels the run within the watcher interval
TEXT
    ;;
    4) cat <<TEXT
Scenario 4: kill the pod that runs a run
  ${K} delete pod <A> --grace-period=0 --force
  passes when: after the lease expires the other pod finishes or fails the run with one terminal event, and no step runs twice
TEXT
    ;;
    5) cat <<TEXT
Scenario 5: two users on two replicas against one token budget near its limit
  create a token budget near its limit; set Lari__Billing__Holds__Mode=redis (then durable) with: helm upgrade ${REL} helm/l4ri-app -n ${NS} --reuse-values --set api.config.holds.mode=redis; drive both replicas
  then scale Redis to zero mid-run: ${K} scale deploy/${REL}-redis --replicas=0
  passes when: the overshoot stays inside the bound of the matching row of the budget-hold table and that row's signal appears
TEXT
    ;;
    6) cat <<TEXT
Scenario 6: one scheduled trigger, two replicas
  create a trigger that fires every minute; count the runs it created over five minutes
  passes when: exactly one run per interval
TEXT
    ;;
    7) cat <<TEXT
Scenario 7: a background action created on A, a burst past the pending cap from both replicas
  create background actions through :8081 and :8082 until the pending cap is passed
  passes when: each action is executed once, by one replica, with unique event sequences, and the cap is not exceeded
TEXT
    ;;
    8) cat <<TEXT
Scenario 8: the rate limit across two replicas
  with Lari:RateLimiting:Store=redis (api.config.rateLimiting.store=redis), send 60 requests through the Service against a limit of 30 per minute; repeat with Store=process
  passes when: at most 30 pass with redis; at most 60 with process (documented behaviour)
TEXT
    ;;
    9) cat <<TEXT
Scenario 9: upload on A, a tool on B reads the same bytes; a long chat input saved on A, read on B; the caps shared
  upload a file through :8081; run an agent tool that reads it through :8082 and compare the bytes (sha256sum)
  send a chat message above the long-input threshold through :8081 and read the saved file on B
  fire two parallel uploads, one per replica, that together pass the quota cap
  passes when: the same bytes, one counter, and the two parallel uploads cannot pass the cap
  (if the NFS check failed, run this scenario in two parts and say so in the record: install --single-node here, the real ReadWriteMany case on EKS)
TEXT
    ;;
    10) cat <<TEXT
Scenario 10: a rolling restart of both replicas under load
  node scripts/load-local-echo-runs.mjs --url http://localhost:8080 --clients 5 --seconds 300 &
  ${K} rollout restart deployment/${REL}-api
  read wouldBlockNextCall and estimatedNextCallTokens of a budget near its limit before and after, from each replica:
  node scripts/compare-budget-progress.mjs --url http://localhost:8081 --url http://localhost:8082 --save before.json, then --compare before.json
  passes when: markers survive, no failed request lasts longer than the readiness gap, and wouldBlockNextCall is unchanged
TEXT
    ;;
    11) cat <<TEXT
Scenario 11: the autoscaler from one to three replicas under local-echo load and back
  helm upgrade ${REL} helm/l4ri-app -n ${NS} --reuse-values --set api.autoscaling.enabled=true --set api.autoscaling.minReplicas=1 --set api.autoscaling.maxReplicas=3
  node scripts/load-local-echo-runs.mjs --url http://localhost:8080 --clients 20 --seconds 600
  passes when: no failed run, no duplicate event and no lost event while the replica count moves up and back
TEXT
    ;;
    12) cat <<TEXT
Scenario 12: PostgreSQL as the store (an external PostgreSQL pod in another namespace)
  install with values-examples/postgres-persistence.yaml; restart the replicas; kill a running run's pod
  passes when: the four durable stores survive a restart and agree across replicas, and the distributed orchestrator recovers the killed run
TEXT
    ;;
    13) cat <<TEXT
Scenario 13: the Redis pod deleted while runs are active
  ${K} exec deploy/${REL}-redis -- redis-cli -a "\$(${K} get secret ${REL}-redis -o jsonpath='{.data.password}' | base64 -d)" --scan --pattern 'lari:lock:epoch:*'   # epochs before
  ${K} delete pod -l app.kubernetes.io/component=redis ; read the epochs again
  passes when: runs continue or recover, the lock epochs after the restart are higher than before, and budget holds rebuild from the durable store
TEXT
    ;;
    14) cat <<TEXT
Scenario 14: Redis memory pressure
  helm upgrade ${REL} helm/l4ri-app -n ${NS} --reuse-values --set redis.eventBus.maxmemory=64mb ; start 20 concurrent long runs
  passes when: lari_redis_memory_used_ratio crosses 0.80 and the alert fires, above 85 percent lari_redis_bus_shed_total rises, locks keep working and no run fails
TEXT
    ;;
  esac
}

cmd_scenarios() {
  echo "Namespace ${NS}, release ${REL}. Record per run: replica count and node placement, chart and image ids, pass or fail per scenario, the resource"
  echo "figures of both replicas and of Redis (scripts/observability/monitor-resources.sh --kubectl), INFO memory of Redis before and after, and every"
  echo "divergence between replicas, in docs/operations/verification-<date>-replicas.md."
  echo
  local n
  if [[ -n "${SCENARIO}" ]]; then
    print_scenario "${SCENARIO}"
    return 0
  fi
  for n in $(seq 1 14); do
    print_scenario "${n}"
    echo
  done
}

# ---- down ------------------------------------------------------------------------------------------------------------------------

cmd_down() {
  need_tools k3d
  if ! cluster_exists; then
    echo "The k3d cluster '${CLUSTER}' does not exist; nothing to delete."
    return 0
  fi
  run k3d cluster delete "${CLUSTER}"
  echo "Cluster ${CLUSTER} deleted. The report folder ${OUT} is kept (it holds the kubeconfig of the deleted cluster; remove it when done)."
}

"cmd_${COMMAND}"

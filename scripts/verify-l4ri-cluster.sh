#!/usr/bin/env bash
# The k3d cluster run of the application chart: one server and two agents, the chart
# installed with the verification profile, the NetworkPolicy matrix, the resource samples, and the cleanup. Run it on a Linux Docker host with at least 12GB of memory available to Docker.
# Every command it runs is printed first and logged to
# $OUT/commands.log; nothing is installed on the host and the cluster is deleted by `down`. The kubeconfig stays in $OUT, never in the
# default locations.
#
#   bash scripts/verify-l4ri-cluster.sh up        build and import the images, create the cluster (l4ri-verify) and wait for the nodes
#   bash scripts/verify-l4ri-cluster.sh install   install helm/l4ri-app: defaults + k3d-verification + observability + mongodb-backup
#   bash scripts/verify-l4ri-cluster.sh netpol    the NetworkPolicy matrix (results in $OUT/03-netpol.txt); --control runs the positive control
#   bash scripts/verify-l4ri-cluster.sh resources --profile NAME --seconds N [--with COMMAND]   sample CPU and memory into $OUT/resources-NAME.csv
#   bash scripts/verify-l4ri-cluster.sh down      delete the cluster (the report folder $OUT is kept)
#
# Options (all subcommands): --cluster NAME (default l4ri-verify, must start with l4ri-), --namespace NS (l4ri), --release REL (l4ri),
#   --out DIR (default $HOME/l4ri-verify-<UTC date>), --tag TAG (the image tag, default the short commit id), --dry-run (print the commands, run none).
# install and netpol: --collector also installs the tail-sampling collector and adds its two rows to the matrix.
# up: --no-build reuses the images that already exist.  resources presets: idle (no load), load5 and load20 (scripts/load-local-echo-runs.mjs
#   with 5 or 20 clients; LARI_TEST_USER and LARI_TEST_PASSWORD from the environment). Other profile names need --with.
# Environment: L4RI_VERIFY_MIN_MEMORY_KB lowers the memory check (default 11534336, about 11 GiB of the 12GB the Docker host must provide).
# The provider keys are never an argument: the owner enters them in the admin console after the bootstrap.
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/.." && pwd)"
CHART="${REPO_ROOT}/helm/l4ri-app"
EXAMPLES="${CHART}/values-examples"

usage() { sed -n '2,20p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; }
fail() { echo "Error: $*" >&2; exit 1; }

COMMAND="${1:-}"
case "${COMMAND}" in
  up|install|netpol|resources|down) shift ;;
  -h|--help|help) usage; exit 0 ;;
  '') usage >&2; exit 2 ;;
  *) echo "Error: unknown subcommand '${COMMAND}'." >&2; usage >&2; exit 2 ;;
esac

CLUSTER="l4ri-verify"
NS="l4ri"
REL="l4ri"
OUT="${HOME:-/tmp}/l4ri-verify-$(date -u +%Y%m%d)"
TAG=""
DRY_RUN=false
BUILD=true
CONTROL=false
COLLECTOR=false
PROFILE=""
SECONDS_TO_SAMPLE=""
WITH_COMMAND=""
while [[ $# -gt 0 ]]; do
  case "$1" in
    --cluster) [[ $# -ge 2 ]] || fail "--cluster needs a name."; CLUSTER="$2"; shift 2 ;;
    --namespace) [[ $# -ge 2 ]] || fail "--namespace needs a name."; NS="$2"; shift 2 ;;
    --release) [[ $# -ge 2 ]] || fail "--release needs a name."; REL="$2"; shift 2 ;;
    --out) [[ $# -ge 2 ]] || fail "--out needs a directory."; OUT="$2"; shift 2 ;;
    --tag) [[ $# -ge 2 ]] || fail "--tag needs an image tag."; TAG="$2"; shift 2 ;;
    --dry-run) DRY_RUN=true; shift ;;
    --no-build) BUILD=false; shift ;;
    --control) CONTROL=true; shift ;;
    --collector) COLLECTOR=true; shift ;;
    --profile) [[ $# -ge 2 ]] || fail "--profile needs a name."; PROFILE="$2"; shift 2 ;;
    --seconds) [[ $# -ge 2 && "$2" =~ ^[0-9]+$ && "$2" -ge 1 ]] || fail "--seconds needs a whole number of seconds."; SECONDS_TO_SAMPLE="$2"; shift 2 ;;
    --with) [[ $# -ge 2 ]] || fail "--with needs a command."; WITH_COMMAND="$2"; shift 2 ;;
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

# out_dir: creates the report folder (not in a dry run).
out_dir() {
  [[ "${DRY_RUN}" == true ]] || { mkdir -p "${OUT}"; chmod 700 "${OUT}"; }
}

# say CMD... : prints the command (and logs it); run CMD... : prints it, then runs it unless this is a dry run.
say() {
  printf '+ %s\n' "$*"
  [[ "${DRY_RUN}" == true || ! -d "${OUT}" ]] || printf '%s\n' "$*" >>"${COMMAND_LOG}"
}
run() {
  say "$@"
  [[ "${DRY_RUN}" == true ]] || "$@"
}
# kc ARGS... : kubectl with the cluster's kubeconfig (never the default one).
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
    fail "this machine has ${total} kB of memory; a three-node cluster with the whole stack needs at least 12GB of memory available to the Docker host (on a virtual machine, raise its memory limit). Lower L4RI_VERIFY_MIN_MEMORY_KB only if you know why."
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
  # The NetworkPolicy probe pods run this image with imagePullPolicy Never, so it is imported once.
  run docker pull busybox:1.37.0
  run k3d image import busybox:1.37.0 -c "${CLUSTER}"
  echo "Cluster ${CLUSTER} is up. Next: bash scripts/verify-l4ri-cluster.sh install --out ${OUT} --tag ${TAG}"
}

# ---- install ---------------------------------------------------------------------------------------------------------------------

cmd_install() {
  need_tools helm kubectl
  [[ "${DRY_RUN}" == true || -s "${KUBECONFIG_FILE}" ]] || fail "no kubeconfig at ${KUBECONFIG_FILE}: run 'up' with the same --out first."
  out_dir
  say "KUBECONFIG=${KUBECONFIG_FILE} helm upgrade --install ${REL} helm/l4ri-app -n ${NS} --create-namespace (defaults, k3d-verification, observability, mongodb-backup)$([[ "${COLLECTOR}" == true ]] && echo ' --set observability.stack.collector.enabled=true' || true)"
  local extra=()
  [[ "${COLLECTOR}" != true ]] || extra=(--set observability.stack.collector.enabled=true)
  if [[ "${DRY_RUN}" != true ]]; then
    KUBECONFIG="${KUBECONFIG_FILE}" helm upgrade --install "${REL}" "${CHART}" -n "${NS}" --create-namespace \
      -f "${EXAMPLES}/defaults.yaml" \
      -f "${EXAMPLES}/k3d-verification.yaml" \
      -f "${EXAMPLES}/observability.yaml" \
      -f "${EXAMPLES}/mongodb-backup.yaml" \
      --set-string "api.image.tag=${TAG}" --set-string "web.image.tag=${TAG}" ${extra[@]+"${extra[@]}"} --wait --timeout 10m
  fi
  echo "Installed. Reach it with two port-forwards (keep them running):"
  echo "  KUBECONFIG=${KUBECONFIG_FILE} kubectl -n ${NS} port-forward svc/${REL}-api 8080:8080 &"
  echo "  KUBECONFIG=${KUBECONFIG_FILE} kubectl -n ${NS} port-forward svc/${REL}-frontend 3000:80 &"
  echo "Then bootstrap the administrator (LARI_BOOTSTRAP_USER and LARI_BOOTSTRAP_PASSWORD in the environment):"
  echo "  node scripts/real-tests/bootstrap.mjs --url http://localhost:8080"
}

# ---- netpol ----------------------------------------------------------------------------------------------------------------------

# The NetworkPolicy matrix: component|port|api-labelled|plain|foreign. Targets are found by label.
NETPOL_MATRIX=(
  'mongodb|27017|allow|deny|deny'
  'qdrant|6334|allow|deny|deny'
  'qdrant|6333|deny|deny|deny'
  'neo4j|7687|allow|deny|deny'
  'redis|6379|allow|deny|deny'
  'loki|3100|allow|deny|deny'
  'prometheus|9090|allow|deny|deny'
  'tempo|4317|allow|deny|deny'
  'tempo|4318|allow|deny|deny'
  'grafana|3000|allow|allow|deny'
  'api|8080|allow|allow|allow'
  'api-metrics|9464|deny|deny|deny'
)
# The Grafana pod itself must reach these (the second allowed caller of the matrix): component|port|path.
NETPOL_GRAFANA_ROWS=('loki|3100|/ready' 'prometheus|9090|/-/ready' 'tempo|3200|/ready')

netpol_service() {
  local component="$1" port="$2"
  kc -n "${NS}" get svc -l "app.kubernetes.io/instance=${REL},app.kubernetes.io/component=${component}" -o json \
    | jq -r --argjson p "${port}" '[.items[] | select(any(.spec.ports[]; .port == $p))][0].metadata.name // empty'
}

netpol_pod_node() {
  local component="$1"
  kc -n "${NS}" get pod -l "app.kubernetes.io/instance=${REL},app.kubernetes.io/component=${component}" -o jsonpath='{.items[0].spec.nodeName}'
}

# probe CALLER-KIND NAMESPACE NODE HOST PORT : starts a busybox pod, waits for its end and prints connect or timeout.
probe() {
  local kind="$1" namespace="$2" node="$3" host="$4" port="$5" name phase labels="" overrides
  name="probe-${kind}-$(date +%s)-${RANDOM}"
  if [[ "${kind}" == api ]]; then
    labels="app.kubernetes.io/name=l4ri-app,app.kubernetes.io/instance=${REL},app.kubernetes.io/component=api"
  fi
  overrides="{\"spec\":{\"nodeName\":\"${node}\"}}"
  local args=(-n "${namespace}" run "${name}" --image=busybox:1.37.0 --image-pull-policy=Never --restart=Never --overrides="${overrides}")
  [[ -z "${labels}" ]] || args+=(--labels="${labels}")
  args+=(-- nc -zvw3 "${host}" "${port}")
  kc "${args[@]}" >/dev/null 2>&1 || { echo error; return; }
  for _ in $(seq 1 40); do
    phase="$(kc -n "${namespace}" get pod "${name}" -o jsonpath='{.status.phase}' 2>/dev/null || true)"
    [[ "${phase}" == Succeeded || "${phase}" == Failed ]] && break
    sleep 1
  done
  kc -n "${namespace}" delete pod "${name}" --now --wait=false >/dev/null 2>&1 || true
  case "${phase}" in
    Succeeded) echo connect ;;
    Failed) echo timeout ;;
    *) echo error ;;
  esac
}

cmd_netpol() {
  need_tools kubectl jq helm
  [[ "${DRY_RUN}" == true || -s "${KUBECONFIG_FILE}" ]] || fail "no kubeconfig at ${KUBECONFIG_FILE}: run 'up' with the same --out first."
  out_dir
  local report="${OUT}/03-netpol.txt" foreign="${NS}-foreign"
  if [[ "${CONTROL}" == true ]]; then
    report="${OUT}/03-netpol-control.txt"
    krun -n "${NS}" get networkpolicy
    say "helm upgrade ${REL} helm/l4ri-app -n ${NS} --reuse-values --set networkPolicy.enabled=false --wait --timeout 10m   # positive control"
    [[ "${DRY_RUN}" == true ]] || KUBECONFIG="${KUBECONFIG_FILE}" helm upgrade "${REL}" "${CHART}" -n "${NS}" --reuse-values --set networkPolicy.enabled=false --wait --timeout 10m
  fi
  # The collector is admitted from the API pods only (obs-networkpolicy.yaml).
  [[ "${COLLECTOR}" != true ]] || NETPOL_MATRIX+=('collector|4317|allow|deny|deny' 'collector|4318|allow|deny|deny')
  say "matrix: ${#NETPOL_MATRIX[@]} targets x 3 callers x 2 placements (same node as the target, another node), written to ${report}"
  if [[ "${DRY_RUN}" == true ]]; then
    printf '  %s\n' "${NETPOL_MATRIX[@]}" "${NETPOL_GRAFANA_ROWS[@]/#/grafana->}"
    return 0
  fi
  {
    echo "# NetworkPolicy matrix, $(date -u +%Y-%m-%dT%H:%M:%SZ), policies $([[ "${CONTROL}" == true ]] && echo OFF '(positive control: every cell must connect)' || echo ON)"
    kc version 2>/dev/null | head -2 || true
    echo "# caller placement target:port expected actual result"
  } >"${report}"
  kc get namespace "${foreign}" >/dev/null 2>&1 || kc create namespace "${foreign}" >/dev/null
  local failures=0 row component port e_api e_plain e_foreign service node other host kind expected actual result placement caller_ns caller_node
  local nodes
  nodes="$(kc get nodes -o jsonpath='{.items[*].metadata.name}')"
  for row in "${NETPOL_MATRIX[@]}"; do
    IFS='|' read -r component port e_api e_plain e_foreign <<<"${row}"
    service="$(netpol_service "${component}" "${port}")"
    if [[ -z "${service}" && "${component}" == qdrant && "${port}" == 6333 ]]; then
      service="$(netpol_service qdrant 6334)"   # the REST port is closed by the policy, not by the Service: reach it through the same Service name
    fi
    if [[ -z "${service}" ]]; then
      echo "MISSING no Service with component=${component} exposing ${port}" | tee -a "${report}"
      failures=$((failures + 1))
      continue
    fi
    node="$(netpol_pod_node "${component/api-metrics/api}")"
    other="$(tr ' ' '\n' <<<"${nodes}" | grep -vFx -- "${node}" | head -1)"
    host="${service}.${NS}.svc.cluster.local"
    for kind in api plain foreign; do
      case "${kind}" in api) expected="${e_api}" ;; plain) expected="${e_plain}" ;; foreign) expected="${e_foreign}" ;; esac
      [[ "${CONTROL}" == true ]] && expected=allow
      caller_ns="${NS}"; [[ "${kind}" == foreign ]] && caller_ns="${foreign}"
      for placement in same other; do
        caller_node="${node}"; [[ "${placement}" == other ]] && caller_node="${other}"
        actual="$(probe "${kind}" "${caller_ns}" "${caller_node}" "${host}" "${port}")"
        if [[ "${expected}" == allow && "${actual}" == connect ]] || [[ "${expected}" == deny && "${actual}" == timeout ]]; then result=PASS; else result=FAIL; failures=$((failures + 1)); fi
        printf '%s %s-node %s:%s expected=%s actual=%s %s\n' "${kind}" "${placement}" "${component}" "${port}" "${expected}" "${actual}" "${result}" | tee -a "${report}"
      done
    done
  done
  local grafana_pod
  grafana_pod="$(kc -n "${NS}" get pod -l "app.kubernetes.io/instance=${REL},app.kubernetes.io/component=grafana" -o jsonpath='{.items[0].metadata.name}' 2>/dev/null || true)"
  for row in "${NETPOL_GRAFANA_ROWS[@]}"; do
    IFS='|' read -r component port path <<<"${row}"
    service="$(netpol_service "${component}" "${port}")"
    if [[ -n "${grafana_pod}" && -n "${service}" ]] && kc -n "${NS}" exec "${grafana_pod}" -- wget -q -T 3 -O /dev/null "http://${service}.${NS}.svc.cluster.local:${port}${path}" >/dev/null 2>&1; then
      result=PASS; actual=connect
    else
      result=FAIL; actual=timeout; failures=$((failures + 1))
    fi
    printf 'grafana-pod %s:%s expected=allow actual=%s %s\n' "${component}" "${port}" "${actual}" "${result}" | tee -a "${report}"
  done
  kc delete namespace "${foreign}" --wait=false >/dev/null 2>&1 || true
  if [[ "${CONTROL}" == true ]]; then
    say "helm upgrade ${REL} helm/l4ri-app -n ${NS} --reuse-values --set networkPolicy.enabled=true --wait --timeout 10m   # policies back on"
    KUBECONFIG="${KUBECONFIG_FILE}" helm upgrade "${REL}" "${CHART}" -n "${NS}" --reuse-values --set networkPolicy.enabled=true --wait --timeout 10m
  fi
  echo "k3s controller: docker logs k3d-${CLUSTER}-server-0 2>&1 | grep -i 'network policy'   (add the line to the report)"
  echo "Matrix written to ${report}: ${failures} failing cell(s)."
  [[ "${failures}" -eq 0 ]] || fail "${failures} cell(s) differ from the matrix; a denied path that connects means the policy or the cluster is wrong."
}

# ---- resources -------------------------------------------------------------------------------------------------------------------

cmd_resources() {
  need_tools kubectl node
  [[ -n "${PROFILE}" ]] || fail "resources needs --profile NAME (idle, load5, load20, or any name with --with)."
  [[ "${PROFILE}" =~ ^[a-z0-9][a-z0-9-]*$ ]] || fail "the profile name must be lowercase letters, digits and hyphens."
  local seconds="${SECONDS_TO_SAMPLE}" with="${WITH_COMMAND}" clients=""
  case "${PROFILE}" in
    idle) : "${seconds:=900}" ;;
    load5) clients=5; : "${seconds:=600}" ;;
    load20) clients=20; : "${seconds:=600}" ;;
    *) [[ -n "${with}" ]] || fail "the profile '${PROFILE}' has no built-in load: pass --with COMMAND (for example the real-tests run of the full RAG corpus)." ; [[ -n "${seconds}" ]] || fail "pass --seconds N for the profile '${PROFILE}'." ;;
  esac
  if [[ -n "${clients}" && -z "${with}" ]]; then
    with="node scripts/load-local-echo-runs.mjs --url http://localhost:8080 --clients ${clients} --seconds ${seconds}"
  fi
  out_dir
  local csv="${OUT}/resources-${PROFILE}.csv"
  say "bash scripts/observability/monitor-resources.sh --kubectl --namespace ${NS} --interval 15 --duration ${seconds} --output ${csv}"
  if [[ -n "${with}" ]]; then say "${with}   # runs while the samples are taken (output in ${OUT}/resources-${PROFILE}-load.txt)"; fi
  say "node scripts/observability/summarize-resources.mjs ${csv}"
  [[ "${DRY_RUN}" == true ]] && return 0
  [[ -s "${KUBECONFIG_FILE}" ]] || fail "no kubeconfig at ${KUBECONFIG_FILE}: run 'up' with the same --out first."
  local load_pid=""
  if [[ -n "${with}" ]]; then
    (cd "${REPO_ROOT}" && bash -c "${with}") >"${OUT}/resources-${PROFILE}-load.txt" 2>&1 &
    load_pid=$!
  fi
  KUBECONFIG="${KUBECONFIG_FILE}" bash "${REPO_ROOT}/scripts/observability/monitor-resources.sh" --kubectl --namespace "${NS}" --interval 15 --duration "${seconds}" --output "${csv}"
  if [[ -n "${load_pid}" ]]; then
    wait "${load_pid}" || echo "Note: the load command ended with a failure; see ${OUT}/resources-${PROFILE}-load.txt" >&2
  fi
  node "${REPO_ROOT}/scripts/observability/summarize-resources.mjs" "${csv}" | tee "${OUT}/resources-${PROFILE}-summary.txt"
  echo "Also record from Prometheus (port-forward to ${REL}-prometheus:9090): the CPU throttling ratio and container_memory_working_set_bytes, and"
  echo "  kubectl -n ${NS} get pod -o json | jq '.items[].status.containerStatuses[] | {name, restartCount, last: .lastState.terminated.reason}'"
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

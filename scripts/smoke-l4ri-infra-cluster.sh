#!/usr/bin/env bash
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/.." && pwd)"
CHART="${REPO_ROOT}/helm/l4ri-infra"
LOCAL_VALUES="${CHART}/values-local.yaml"
DEFAULT_CLUSTER_NAME="l4ri-infra-smoke"
RELEASE_NAME="l4ri-infra-smoke"
OBJECT_STORAGE_NAME="l4ri-object-storage"
BUCKET_JOB="${OBJECT_STORAGE_NAME}-bucket-bootstrap"
# Synthetic, disposable credentials for the local profile only.
OBJECT_STORAGE_USER="l4ri-local"
OBJECT_STORAGE_PASSWORD="l4ri-local-dev-only"
NEO4J_PASSWORD="l4ri-local-dev-only"
# Hard upper bound for every individual check (seconds).
CHECK_TIMEOUT="${L4RI_SMOKE_CHECK_TIMEOUT:-120}"
WITH_UPSTREAM=false
SOAK_SECONDS=0
CLUSTER_NAME="${DEFAULT_CLUSTER_NAME}"
CLUSTER_CREATED=false
KUBECONFIG_FILE=""
HELM_TMP=""
REMOVE_GENERATED_CHARTS=false

usage() {
  cat <<'EOF'
Usage: smoke-l4ri-infra-cluster.sh [--with-upstream-charts] [--soak SECONDS] [cluster-name]

Creates a disposable k3d cluster, installs helm/l4ri-infra with values-local.yaml and verifies
MongoDB, Redis, Kafka (KRaft) and S3-compatible object storage. The cluster is always deleted.

  --with-upstream-charts  Also enable the Qdrant and Neo4j dependency charts (downloaded) and
                          verify Qdrant over HTTP and Neo4j over Bolt.
  --soak SECONDS          After all checks pass, wait this long and assert that no container
                          restarted (default 0, no wait).
  cluster-name            New k3d cluster name (default l4ri-infra-smoke); must not exist.
EOF
}

while [[ $# -gt 0 ]]; do
  case "$1" in
    --with-upstream-charts) WITH_UPSTREAM=true; shift ;;
    --soak)
      [[ $# -ge 2 && "$2" =~ ^[0-9]+$ ]] || { echo "Error: --soak needs a number of seconds." >&2; exit 1; }
      SOAK_SECONDS="$2"; shift 2 ;;
    -h|--help) usage; exit 0 ;;
    -*) echo "Error: unknown option '$1'." >&2; usage >&2; exit 1 ;;
    *) CLUSTER_NAME="$1"; shift ;;
  esac
done

case "${CLUSTER_NAME}" in
  *[!a-z0-9.-]*|'')
    echo "Error: cluster name must contain only lowercase letters, digits, dots, or hyphens." >&2
    exit 1
    ;;
esac
for required in docker helm k3d kubectl timeout; do
  command -v "${required}" >/dev/null 2>&1 || {
    echo "Error: ${required} is required to run the disposable cluster smoke test." >&2
    exit 1
  }
done

if k3d cluster list --no-headers | awk '{print $1}' | grep -Fxq -- "${CLUSTER_NAME}"; then
  echo "Error: refusing to replace existing k3d cluster '${CLUSTER_NAME}'. Choose a new name." >&2
  exit 1
fi

KUBECONFIG_FILE="$(mktemp /tmp/l4ri-infra-kubeconfig.XXXXXX)"
HELM_TMP="$(mktemp -d /tmp/l4ri-infra-smoke.XXXXXX)"
export HELM_CONFIG_HOME="${HELM_TMP}/config"
export HELM_CACHE_HOME="${HELM_TMP}/cache"
export HELM_DATA_HOME="${HELM_TMP}/data"
mkdir -p "${HELM_CONFIG_HOME}" "${HELM_CACHE_HOME}" "${HELM_DATA_HOME}"
if [[ -z "$(find "${CHART}/charts" -maxdepth 1 -type f -name '*.tgz' -print -quit 2>/dev/null)" ]]; then
  REMOVE_GENERATED_CHARTS=true
fi

cleanup() {
  status=$?
  set +e
  if [[ "${status}" -ne 0 && "${CLUSTER_CREATED}" == true && -s "${KUBECONFIG_FILE}" ]]; then
    echo "---- diagnostics (smoke failed) ----" >&2
    KUBECONFIG="${KUBECONFIG_FILE}" kubectl get pods,jobs,svc -o wide >&2
    for pod in $(KUBECONFIG="${KUBECONFIG_FILE}" kubectl get pods -o name 2>/dev/null); do
      echo "-- describe ${pod}" >&2
      KUBECONFIG="${KUBECONFIG_FILE}" kubectl describe "${pod}" 2>&1 | tail -25 >&2
      echo "-- logs ${pod}" >&2
      KUBECONFIG="${KUBECONFIG_FILE}" kubectl logs "${pod}" --all-containers --tail=40 >&2
    done
  fi
  if [[ "${CLUSTER_CREATED}" == true ]]; then
    if [[ -s "${KUBECONFIG_FILE}" ]]; then
      KUBECONFIG="${KUBECONFIG_FILE}" helm uninstall "${RELEASE_NAME}" --ignore-not-found --wait --timeout 2m
    fi
    k3d cluster delete "${CLUSTER_NAME}"
  fi
  [[ -z "${KUBECONFIG_FILE}" ]] || rm -f -- "${KUBECONFIG_FILE}"
  if [[ "${REMOVE_GENERATED_CHARTS}" == true ]]; then
    rm -f -- "${CHART}"/charts/*.tgz
    rmdir -- "${CHART}/charts" 2>/dev/null
  fi
  if [[ -n "${HELM_TMP}" ]]; then
    case "${HELM_TMP}" in
      /tmp/l4ri-infra-smoke.*) rm -rf -- "${HELM_TMP}" ;;
      *) echo "Refusing to remove unexpected temporary directory '${HELM_TMP}'." >&2 ;;
    esac
  fi
  exit "${status}"
}
trap cleanup EXIT

fail() {
  echo "Error: $*" >&2
  exit 1
}

# kexec POD CONTAINER-COMMAND... : run a command in a pod under the per-check timeout.
kexec() {
  local pod="$1"
  shift
  timeout "${CHECK_TIMEOUT}s" kubectl exec "${pod}" -- "$@"
}

# wait_statefulset NAME : wait until readyReplicas is 1, with a hard timeout.
wait_statefulset() {
  local name="$1" deadline ready
  deadline=$((SECONDS + CHECK_TIMEOUT * 3))
  while true; do
    ready="$(kubectl get statefulset "${name}" -o jsonpath='{.status.readyReplicas}' 2>/dev/null || true)"
    if [[ "${ready}" == "1" ]]; then
      echo "statefulset/${name}: readyReplicas=1 (${SECONDS}s into the run)"
      return 0
    fi
    [[ "${SECONDS}" -lt "${deadline}" ]] || fail "statefulset/${name} did not report readyReplicas=1 in time (found '${ready}')."
    sleep 3
  done
}

# assert_node_ports SERVICE PORT... : the Service keeps the documented NodePorts.
assert_node_ports() {
  local service="$1" expected actual
  shift
  expected="$*"
  actual="$(kubectl get service "${service}" -o jsonpath='{.spec.ports[*].nodePort}')"
  [[ "${actual}" == "${expected}" ]] || fail "service/${service} exposes NodePorts '${actual}', expected '${expected}'."
  echo "service/${service}: NodePorts ${actual}"
}

# The upstream chart archives are needed to render the release even when both are disabled.
helm repo add qdrant https://qdrant.github.io/qdrant-helm >/dev/null
helm repo add neo4j https://helm.neo4j.com/neo4j >/dev/null
helm dependency build "${CHART}" --skip-refresh

echo "Creating disposable k3d cluster '${CLUSTER_NAME}'."
k3d cluster create "${CLUSTER_NAME}" \
  --servers 1 \
  --agents 0 \
  --kubeconfig-update-default=false \
  --kubeconfig-switch-context=false \
  --k3s-arg "--disable=traefik@server:0" \
  --k3s-arg "--disable=servicelb@server:0" \
  --wait \
  --timeout 3m
CLUSTER_CREATED=true
k3d kubeconfig get "${CLUSTER_NAME}" >"${KUBECONFIG_FILE}"
export KUBECONFIG="${KUBECONFIG_FILE}"
kubectl wait --for=condition=Ready nodes --all --timeout=3m

upstream_args=(--set qdrant.enabled=false --set neo4j.enabled=false)
if [[ "${WITH_UPSTREAM}" == true ]]; then
  upstream_args=(--set "neo4j.neo4j.password=${NEO4J_PASSWORD}")
fi

helm upgrade --install "${RELEASE_NAME}" "${CHART}" \
  --values "${LOCAL_VALUES}" \
  "${upstream_args[@]}" \
  --set objectStorage.persistence.enabled=false \
  --set "objectStorage.auth.rootUser=${OBJECT_STORAGE_USER}" \
  --set "objectStorage.auth.rootPassword=${OBJECT_STORAGE_PASSWORD}" \
  --wait \
  --timeout 8m

echo "== StatefulSets"
for workload in l4ri-mongodb l4ri-redis l4ri-kafka "${OBJECT_STORAGE_NAME}"; do
  wait_statefulset "${workload}"
done
kubectl get statefulset

echo "== Service names and NodePorts"
assert_node_ports l4ri-mongodb 30305
assert_node_ports l4ri-redis 30353
assert_node_ports l4ri-kafka-external 30092
assert_node_ports "${OBJECT_STORAGE_NAME}" 30900
kubectl get service l4ri-kafka >/dev/null || fail "service/l4ri-kafka (in-cluster client name) is missing."

echo "== MongoDB"
mongo_out="$(kexec l4ri-mongodb-0 mongosh --quiet --eval 'JSON.stringify(db.runCommand({ping:1}))')"
printf 'MongoDB ping: %s\n' "${mongo_out}"
grep -Eq '"ok":[[:space:]]*1' <<<"${mongo_out}" || fail "MongoDB ping did not return ok: 1."
echo "MongoDB ping: ok"

echo "== Redis"
# The password is generated by the chart and kept in the Secret l4ri-redis-auth: read it from there, never from a value.
redis_password="$(kubectl get secret l4ri-redis-auth -o jsonpath='{.data.password}' | base64 -d)"
[[ "${redis_password}" =~ ^[A-Za-z0-9]{32}$ ]] || fail "the Secret l4ri-redis-auth does not hold a generated 32-character alphanumeric password."
redis_noauth="$(kexec l4ri-redis-0 redis-cli ping 2>&1 || true)"
printf 'Redis PING without a password: %s\n' "${redis_noauth}"
[[ "${redis_noauth}" == *NOAUTH* ]] || fail "Redis answered a client without a password (expected NOAUTH)."
redis_cli() { kexec l4ri-redis-0 env "REDISCLI_AUTH=${redis_password}" redis-cli "$@"; }
redis_ping="$(redis_cli ping)"
printf 'Redis PING with the password: %s\n' "${redis_ping}"
[[ "${redis_ping}" == "PONG" ]] || fail "Redis did not answer PONG with the password."
echo "Redis PONG"
redis_key="l4ri:smoke:$$"
[[ "$(redis_cli set "${redis_key}" smoke-value)" == "OK" ]] || fail "Redis SET failed."
redis_value="$(redis_cli get "${redis_key}")"
[[ "${redis_value}" == "smoke-value" ]] || fail "Redis GET returned '${redis_value}'."
echo "Redis SET/GET: ok"

echo "== Kafka (KRaft)"
kafka_bin=/opt/kafka/bin
kafka_bootstrap=localhost:9092
quorum="$(kexec l4ri-kafka-0 "${kafka_bin}/kafka-metadata-quorum.sh" --bootstrap-server "${kafka_bootstrap}" describe --status)"
printf '%s\n' "${quorum}"
grep -Eq '^LeaderId:[[:space:]]+[0-9]+' <<<"${quorum}" || fail "Kafka quorum reports no leader."
voters_line="$(grep -E '^CurrentVoters:' <<<"${quorum}" || true)"
voter_count="$(grep -Eo '"id"[[:space:]]*:[[:space:]]*[0-9]+' <<<"${voters_line}" | wc -l | tr -d ' ')"
if [[ "${voter_count}" == "0" ]]; then
  voter_count="$(grep -Eo '[0-9]+' <<<"${voters_line#CurrentVoters:}" | wc -l | tr -d ' ')"
fi
[[ "${voter_count}" == "1" ]] || fail "Kafka quorum reports ${voter_count} voters, expected 1."
echo "Kafka KRaft quorum: leader present, 1 voter"

# The topics are created by a Job that helm --wait does not wait for: list them only after it ends.
kubectl wait --for=condition=complete "job/l4ri-kafka-topics" --timeout="${CHECK_TIMEOUT}s"
topic_list="$(kexec l4ri-kafka-0 "${kafka_bin}/kafka-topics.sh" --bootstrap-server "${kafka_bootstrap}" --list)"
printf '%s\n' "${topic_list}"
assert_topic() {
  local topic="$1" partitions="$2" description
  grep -Fxq -- "${topic}" <<<"${topic_list}" || fail "Kafka did not list topic '${topic}'."
  description="$(kexec l4ri-kafka-0 "${kafka_bin}/kafka-topics.sh" --bootstrap-server "${kafka_bootstrap}" --describe --topic "${topic}")"
  printf '%s\n' "${description}" | head -1
  grep -Eq "PartitionCount:[[:space:]]*${partitions}([[:space:]]|\$)" <<<"${description}" \
    || fail "Kafka topic '${topic}' does not have ${partitions} partition(s)."
  echo "Kafka topic ${topic}: ${partitions} partition(s)"
}
assert_topic lari.run.events 3
assert_topic lari.system.audit 1

message="l4ri-smoke-message-$$"
printf '%s\n' "${message}" | timeout "${CHECK_TIMEOUT}s" kubectl exec -i l4ri-kafka-0 -- \
  "${kafka_bin}/kafka-console-producer.sh" --bootstrap-server "${kafka_bootstrap}" --topic lari.run.events
consumed="$(kexec l4ri-kafka-0 "${kafka_bin}/kafka-console-consumer.sh" --bootstrap-server "${kafka_bootstrap}" \
  --topic lari.run.events --from-beginning --max-messages 1 --timeout-ms 60000 2>/dev/null)"
[[ "${consumed}" == "${message}" ]] || fail "Kafka consumed '${consumed}', expected '${message}'."
echo "Kafka produce/consume on lari.run.events: ok (${message})"

echo "== Object storage"
kubectl wait --for=condition=complete "job/${BUCKET_JOB}" --timeout=5m
bucket_log="$(kubectl logs "job/${BUCKET_JOB}" -c verify-buckets)"
printf '%s\n' "${bucket_log}"
for bucket in lari-objects lari-artifacts; do
  grep -Fq -- "${bucket}" <<<"${bucket_log}" || fail "S3-compatible storage did not report bootstrapped bucket '${bucket}'."
done
echo "Object storage buckets lari-objects and lari-artifacts: ok"

verified="MongoDB, Redis, Kafka and object storage"
if [[ "${WITH_UPSTREAM}" == true ]]; then
  echo "== Qdrant"
  wait_statefulset l4ri-qdrant
  assert_node_ports l4ri-qdrant 30349 30453
  qdrant_status="$(timeout "${CHECK_TIMEOUT}s" kubectl run qdrant-check --rm -i --restart=Never --quiet \
    --image=curlimages/curl:8.12.1 --command -- \
    curl -sS -o /dev/null -w '%{http_code}' --max-time 30 http://l4ri-qdrant:6333/readyz)"
  printf 'Qdrant GET /readyz: HTTP %s\n' "${qdrant_status}"
  [[ "${qdrant_status}" == "200" ]] || fail "Qdrant /readyz answered HTTP ${qdrant_status}."

  echo "== Neo4j"
  wait_statefulset l4ri-neo4j
  assert_node_ports l4ri-neo4j-lb-neo4j 30687
  neo4j_out="$(kexec l4ri-neo4j-0 cypher-shell -a bolt://localhost:7687 -u neo4j -p "${NEO4J_PASSWORD}" --format plain 'RETURN 1 AS ok')"
  printf 'Neo4j RETURN 1:\n%s\n' "${neo4j_out}"
  [[ "$(tail -1 <<<"${neo4j_out}" | tr -d '[:space:]')" == "1" ]] || fail "Neo4j did not return 1 over Bolt."
  verified="${verified}, Qdrant and Neo4j"
fi

echo "== Pod images and resources"
kubectl get pods -A -o jsonpath='{range .items[*]}{.metadata.namespace}{"/"}{.metadata.name}{"\t"}{range .status.containerStatuses[*]}{.image}{" "}{.imageID}{" "}{end}{"\n"}{end}'

if [[ "${SOAK_SECONDS}" -gt 0 ]]; then
  echo "Waiting ${SOAK_SECONDS}s to confirm that no container restarts."
  sleep "${SOAK_SECONDS}"
fi
kubectl top pods 2>&1 || echo "kubectl top unavailable (metrics-server not ready)."
kubectl get pods
restarts="$(kubectl get pods -o jsonpath='{range .items[*]}{range .status.containerStatuses[*]}{.restartCount}{"\n"}{end}{end}' | awk '$1 > 0' | wc -l | tr -d ' ')"
[[ "${restarts}" == "0" ]] || fail "${restarts} container(s) restarted."

echo "L4ri infra cluster smoke passed: verified ${verified}; Mongo ping ok, Redis NOAUTH without and PONG with the generated password and SET/GET, one-voter KRaft quorum, lari.run.events (3 partitions) and lari.system.audit (1 partition), Kafka produce/consume, both generic buckets, documented NodePorts, no container restarts."

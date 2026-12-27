#!/usr/bin/env bash
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/.." && pwd)"
CHART="${REPO_ROOT}/helm/l4ri-infra"
CHARTS_DIR="${CHART}/charts"
LOCAL_VALUES="${CHART}/values-local.yaml"
DEFAULT_RENDER="$(mktemp)"
LOCAL_RENDER="$(mktemp)"
EXISTING_SECRET_RENDER="$(mktemp)"
EXISTING_SECRET_VALUES="$(mktemp)"
EXTERNAL_RENDER="$(mktemp)"
EXTERNAL_VALUES="$(mktemp)"
INVALID_EXTERNAL_VALUES="$(mktemp)"
OPTIONAL_AUTH_RENDER="$(mktemp)"
CONFLICTING_KAFKA_VALUES="$(mktemp)"
HELM_TMP="$(mktemp -d "${TMPDIR:-/tmp}/l4ri-helm-validation.XXXXXX")"
REMOVE_GENERATED_CHARTS=false
case "${HELM_TMP}" in
  /tmp/l4ri-helm-validation.*) ;;
  *) echo "Error: unsafe temporary Helm directory: ${HELM_TMP}" >&2; exit 1 ;;
esac
export HELM_CONFIG_HOME="${HELM_TMP}/config"
export HELM_CACHE_HOME="${HELM_TMP}/cache"
export HELM_DATA_HOME="${HELM_TMP}/data"
mkdir -p "${HELM_CONFIG_HOME}" "${HELM_CACHE_HOME}" "${HELM_DATA_HOME}"

if [[ -L "${CHARTS_DIR}" ]]; then
  echo "Error: refusing to build dependencies through a symlink: ${CHARTS_DIR}" >&2
  exit 1
fi
if [[ -z "$(find "${CHARTS_DIR}" -maxdepth 1 -type f -name '*.tgz' -print -quit 2>/dev/null)" ]]; then
  REMOVE_GENERATED_CHARTS=true
fi

FAKE_API_PID=""
cleanup() {
  [[ -n "${FAKE_API_PID}" ]] && kill "${FAKE_API_PID}" 2>/dev/null || true
  rm -f -- "${DEFAULT_RENDER}" "${LOCAL_RENDER}" "${EXISTING_SECRET_RENDER}" \
    "${EXISTING_SECRET_VALUES}" "${EXTERNAL_RENDER}" "${EXTERNAL_VALUES}" \
    "${INVALID_EXTERNAL_VALUES}" "${OPTIONAL_AUTH_RENDER}" "${CONFLICTING_KAFKA_VALUES}"
  if [[ "${REMOVE_GENERATED_CHARTS}" == true ]]; then
    rm -f -- "${CHARTS_DIR}"/*.tgz
    rmdir -- "${CHARTS_DIR}" 2>/dev/null || true
  fi
  rm -rf -- "${HELM_TMP}"
}
trap cleanup EXIT

command -v helm >/dev/null 2>&1 || {
  echo "Error: Helm 3 is required to validate ${CHART}." >&2
  exit 1
}

helm repo add qdrant https://qdrant.github.io/qdrant-helm
helm repo add neo4j https://helm.neo4j.com/neo4j
helm dependency build "${CHART}" --skip-refresh
helm lint "${CHART}"
helm lint "${CHART}" --values "${LOCAL_VALUES}"

helm template l4ri-default "${CHART}" >"${DEFAULT_RENDER}"
if grep -q '^kind:' "${DEFAULT_RENDER}"; then
  echo "Error: the default chart must not install optional infrastructure." >&2
  exit 1
fi

helm template l4ri-local "${CHART}" --values "${LOCAL_VALUES}" >"${LOCAL_RENDER}"
if grep -Eiq 'scylla|clickhouse|iceberg|flink|mlflow' "${LOCAL_RENDER}"; then
  echo "Error: the community local render contains domain-only infrastructure." >&2
  exit 1
fi

for service in l4ri-mongodb l4ri-redis l4ri-qdrant l4ri-kafka l4ri-neo4j l4ri-object-storage; do
  if ! grep -Fq "name: ${service}" "${LOCAL_RENDER}"; then
    echo "Error: expected local service '${service}' is missing from the render." >&2
    exit 1
  fi
done

cat >"${EXISTING_SECRET_VALUES}" <<'VALUES'
objectStorage:
  enabled: true
  mode: embedded
  fullnameOverride: l4ri-object-storage
  auth:
    existingSecret: l4ri-shared-s3-secret
VALUES
helm template l4ri-existing-secret-storage "${CHART}" --values "${EXISTING_SECRET_VALUES}" >"${EXISTING_SECRET_RENDER}"
if grep -q '^kind: Secret$' "${EXISTING_SECRET_RENDER}"; then
  echo "Error: object-storage credentials from an existing Secret must not be rendered into a new Secret." >&2
  exit 1
fi
if ! grep -Fq 'name: l4ri-shared-s3-secret' "${EXISTING_SECRET_RENDER}"; then
  echo "Error: the existing object-storage Secret is not referenced by the embedded workload." >&2
  exit 1
fi
if grep -Fq 'l4ri-local-dev-only' "${EXISTING_SECRET_RENDER}"; then
  echo "Error: local-only synthetic credentials leaked into the existing-Secret render." >&2
  exit 1
fi

cat >"${EXTERNAL_VALUES}" <<'VALUES'
objectStorage:
  enabled: true
  mode: external
  fullnameOverride: l4ri-object-storage
  bucketBootstrap:
    enabled: false
  external:
    endpoint: https://s3.example.invalid
    existingSecret: l4ri-shared-s3-secret
    accessKey: L4RI_SENTINEL_S3_ACCESS_KEY_MUST_NOT_RENDER
    secretKey: L4RI_SENTINEL_S3_SECRET_KEY_MUST_NOT_RENDER
    secretKeys:
      accessKey: s3AccessKeyField
      secretKey: s3SecretKeyField
kafka:
  enabled: false
  mode: external
  fullnameOverride: l4ri-kafka
  external:
    endpoint: kafka.example.invalid:9092
    existingSecret: l4ri-shared-kafka-secret
    username: L4RI_SENTINEL_KAFKA_USERNAME_MUST_NOT_RENDER
    password: L4RI_SENTINEL_KAFKA_PASSWORD_MUST_NOT_RENDER
    secretKeys:
      securityProtocol: kafkaSecurityProtocolField
      saslMechanism: kafkaSaslMechanismField
      username: kafkaUsernameField
      password: kafkaPasswordField
      caCertificate: kafkaCaCertificateField
VALUES
helm template l4ri-external-providers "${CHART}" --values "${EXTERNAL_VALUES}" >"${EXTERNAL_RENDER}"
if grep -Eq '^kind: (Secret|Service|StatefulSet|Job|Deployment)$' "${EXTERNAL_RENDER}"; then
  echo "Error: external-provider mode must not install embedded workloads or Secrets." >&2
  exit 1
fi
external_resources="$(grep -c '^kind:' "${EXTERNAL_RENDER}" || true)"
if [[ "${external_resources}" -ne 2 ]]; then
  echo "Error: external-provider mode must render exactly the two connection ConfigMaps; found ${external_resources} resources." >&2
  exit 1
fi
for provider in kafka objectStorage; do
  if ! grep -Fq "lari.dev/external-provider: ${provider}" "${EXTERNAL_RENDER}"; then
    echo "Error: external ${provider} connection contract is missing." >&2
    exit 1
  fi
done
for secret in l4ri-shared-s3-secret l4ri-shared-kafka-secret; do
  if ! grep -Fq "${secret}" "${EXTERNAL_RENDER}"; then
    echo "Error: external Secret reference '${secret}' is missing." >&2
    exit 1
  fi
done
for secret_key in \
  s3AccessKeyField s3SecretKeyField \
  kafkaSecurityProtocolField kafkaSaslMechanismField kafkaUsernameField \
  kafkaPasswordField kafkaCaCertificateField; do
  if ! grep -Fq "${secret_key}" "${EXTERNAL_RENDER}"; then
    echo "Error: external Secret key-name reference '${secret_key}' is missing." >&2
    exit 1
  fi
done
if ! grep -Fq 'endpoint: "https://s3.example.invalid"' "${EXTERNAL_RENDER}" \
  || ! grep -Fq 'endpoint: "kafka.example.invalid:9092"' "${EXTERNAL_RENDER}"; then
  echo "Error: external provider endpoints are missing from their ConfigMaps." >&2
  exit 1
fi
for sentinel in \
  L4RI_SENTINEL_S3_ACCESS_KEY_MUST_NOT_RENDER \
  L4RI_SENTINEL_S3_SECRET_KEY_MUST_NOT_RENDER \
  L4RI_SENTINEL_KAFKA_USERNAME_MUST_NOT_RENDER \
  L4RI_SENTINEL_KAFKA_PASSWORD_MUST_NOT_RENDER; do
  if grep -Fq "${sentinel}" "${EXTERNAL_RENDER}"; then
    echo "Error: external credential sentinel '${sentinel}' leaked into rendered resources." >&2
    exit 1
  fi
done

expect_template_rejected() {
  local release_name="$1"
  local expected_error="$2"
  local output
  if output="$(helm template "${release_name}" "${CHART}" --values "${INVALID_EXTERNAL_VALUES}" 2>&1)"; then
    echo "Error: invalid external-provider configuration '${release_name}' rendered successfully." >&2
    exit 1
  fi
  if ! grep -Fq -- "${expected_error}" <<<"${output}"; then
    echo "Error: '${release_name}' failed for an unexpected reason; expected '${expected_error}'." >&2
    printf '%s\n' "${output}" >&2
    exit 1
  fi
}

expect_optional_external_key_name_omitted() {
  local release_name="$1"
  local provider="$2"
  local secret_key="$3"
  local config_key="$4"
  if [[ "${provider}" == kafka ]]; then
    cat >"${INVALID_EXTERNAL_VALUES}" <<VALUES
kafka:
  enabled: false
  mode: external
  external:
    endpoint: kafka.example.invalid:9092
    existingSecret: l4ri-shared-kafka-secret
    secretKeys:
      ${secret_key}: ""
VALUES
  else
    cat >"${INVALID_EXTERNAL_VALUES}" <<VALUES
objectStorage:
  enabled: true
  mode: external
  external:
    endpoint: https://s3.example.invalid
    existingSecret: l4ri-shared-s3-secret
    secretKeys:
      ${secret_key}: ""
VALUES
  fi
  if ! helm template "${release_name}" "${CHART}" --values "${INVALID_EXTERNAL_VALUES}" >"${OPTIONAL_AUTH_RENDER}" 2>&1; then
    echo "Error: optional external Secret key-name field made '${release_name}' fail to render." >&2
    cat "${OPTIONAL_AUTH_RENDER}" >&2
    exit 1
  fi
  local rendered_resources
  rendered_resources="$(grep -c '^kind:' "${OPTIONAL_AUTH_RENDER}" || true)"
  if [[ "${rendered_resources}" -ne 1 ]] \
    || grep -Eq '^kind: (Secret|Service|StatefulSet|Job|Deployment)$' "${OPTIONAL_AUTH_RENDER}"; then
    echo "Error: optional external key-name scenario '${release_name}' rendered unexpected resources." >&2
    exit 1
  fi
  if grep -Fq -- "${config_key}:" "${OPTIONAL_AUTH_RENDER}"; then
    echo "Error: blank optional key-name '${provider}.external.secretKeys.${secret_key}' was not omitted." >&2
    exit 1
  fi
}

cat >"${INVALID_EXTERNAL_VALUES}" <<'VALUES'
kafka:
  enabled: false
  mode: unsupported
VALUES
expect_template_rejected l4ri-invalid-kafka-mode 'kafka.mode must be embedded or external'

cat >"${INVALID_EXTERNAL_VALUES}" <<'VALUES'
objectStorage:
  mode: unsupported
VALUES
expect_template_rejected l4ri-invalid-object-storage-mode 'objectStorage.mode must be embedded or external'

cat >"${INVALID_EXTERNAL_VALUES}" <<'VALUES'
objectStorage:
  enabled: true
  mode: external
  external:
    endpoint: ""
    existingSecret: l4ri-shared-s3-secret
VALUES
expect_template_rejected l4ri-invalid-s3-endpoint 'objectStorage.external.endpoint is required when objectStorage.mode=external'

cat >"${INVALID_EXTERNAL_VALUES}" <<'VALUES'
objectStorage:
  enabled: true
  mode: external
  external:
    endpoint: https://s3.example.invalid
    existingSecret: ""
VALUES
expect_template_rejected l4ri-invalid-s3-secret 'objectStorage.external.existingSecret is required when objectStorage.mode=external'

expect_optional_external_key_name_omitted l4ri-s3-without-access-key-name objectStorage accessKey accessKeySecretKey
expect_optional_external_key_name_omitted l4ri-s3-without-secret-key-name objectStorage secretKey secretKeySecretKey

cat >"${INVALID_EXTERNAL_VALUES}" <<'VALUES'
objectStorage:
  enabled: true
  mode: external
  bucketBootstrap:
    enabled: true
  external:
    endpoint: https://s3.example.invalid
    existingSecret: l4ri-shared-s3-secret
VALUES
expect_template_rejected l4ri-invalid-s3-bootstrap 'objectStorage.bucketBootstrap.enabled must be false when objectStorage.mode=external'

cat >"${INVALID_EXTERNAL_VALUES}" <<'VALUES'
objectStorage:
  enabled: true
  mode: external
  uploadCleanup:
    enabled: true
  external:
    endpoint: https://s3.example.invalid
    existingSecret: l4ri-shared-s3-secret
VALUES
expect_template_rejected l4ri-invalid-s3-upload-cleanup 'objectStorage.uploadCleanup.enabled must be false when objectStorage.mode=external'

cat >"${INVALID_EXTERNAL_VALUES}" <<'VALUES'
objectStorage:
  enabled: true
  uploadCleanup:
    enabled: true
    olderThan: 7d
VALUES
expect_template_rejected l4ri-invalid-upload-cleanup-age 'objectStorage.uploadCleanup.olderThan must be a positive duration'

cat >"${INVALID_EXTERNAL_VALUES}" <<'VALUES'
objectStorage:
  enabled: true
  mode: external
  lifecycleWorker:
    enabled: true
  external:
    endpoint: https://s3.example.invalid
    existingSecret: l4ri-shared-s3-secret
VALUES
expect_template_rejected l4ri-invalid-s3-lifecycle-worker 'objectStorage.lifecycleWorker.enabled must be false when objectStorage.mode=external'

cat >"${INVALID_EXTERNAL_VALUES}" <<'VALUES'
objectStorage:
  enabled: true
  lifecycleWorker:
    enabled: true
    interval: 1d
VALUES
expect_template_rejected l4ri-invalid-lifecycle-interval 'objectStorage.lifecycleWorker.interval must be a positive duration'

cat >"${INVALID_EXTERNAL_VALUES}" <<'VALUES'
kafka:
  enabled: false
  mode: external
  external:
    endpoint: ""
    existingSecret: l4ri-shared-kafka-secret
VALUES
expect_template_rejected l4ri-invalid-kafka-endpoint 'kafka.external.endpoint is required when kafka.mode=external'

cat >"${INVALID_EXTERNAL_VALUES}" <<'VALUES'
kafka:
  enabled: false
  mode: external
  external:
    endpoint: kafka.example.invalid:9092
    existingSecret: ""
VALUES
expect_template_rejected l4ri-invalid-kafka-secret 'kafka.external.existingSecret is required when kafka.mode=external'

expect_optional_external_key_name_omitted l4ri-kafka-without-security-protocol-key-name kafka securityProtocol securityProtocolSecretKey
expect_optional_external_key_name_omitted l4ri-kafka-without-sasl-mechanism-key-name kafka saslMechanism saslMechanismSecretKey
expect_optional_external_key_name_omitted l4ri-kafka-without-username-key-name kafka username usernameSecretKey
expect_optional_external_key_name_omitted l4ri-kafka-without-password-key-name kafka password passwordSecretKey
expect_optional_external_key_name_omitted l4ri-kafka-without-ca-certificate-key-name kafka caCertificate caCertificateSecretKey

cat >"${CONFLICTING_KAFKA_VALUES}" <<'VALUES'
kafka:
  enabled: true
  mode: external
  external:
    endpoint: kafka.example.invalid:9092
    existingSecret: l4ri-shared-kafka-secret
VALUES
cp -- "${CONFLICTING_KAFKA_VALUES}" "${INVALID_EXTERNAL_VALUES}"
expect_template_rejected l4ri-conflicting-kafka 'kafka.enabled must be false when kafka.mode=external'

for bucket in lari-objects lari-artifacts; do
  if ! grep -Fq -- "create_bucket \"${bucket}\"" "${LOCAL_RENDER}"; then
    echo "Error: expected generic object-storage bucket '${bucket}' is missing from the render." >&2
    exit 1
  fi
done

for topic in lari.run.events lari.system.audit; do
  if ! grep -Fq -- "--topic ${topic}" "${LOCAL_RENDER}"; then
    echo "Error: expected generic Kafka topic '${topic}' is missing from the render." >&2
    exit 1
  fi
done

# The local profile must use maintained upstream images, never the frozen Bitnami archive,
# and keep the stable NodePorts and the Kafka advertised listeners.
if grep -Eiq 'image:.*bitnami' "${LOCAL_RENDER}"; then
  echo "Error: the local render references a Bitnami image." >&2
  exit 1
fi
for expected_image in 'image: "mongo:' 'image: "redis:' 'image: "apache/kafka:'; do
  if ! grep -Fq -- "${expected_image}" "${LOCAL_RENDER}"; then
    echo "Error: expected local image '${expected_image}' is missing from the render." >&2
    exit 1
  fi
done
for node_port in 30305 30353 30092; do
  if ! grep -Fq "nodePort: ${node_port}" "${LOCAL_RENDER}"; then
    echo "Error: expected local NodePort ${node_port} is missing from the render." >&2
    exit 1
  fi
done
if ! grep -Fq 'EXTERNAL://localhost:30092' "${LOCAL_RENDER}"; then
  echo "Error: the local Kafka external listener is not advertised on localhost:30092." >&2
  exit 1
fi

# The infra Redis always requires a password: the local profile renders the generated Secret, starts redis-server with
# --requirepass from that Secret and authenticates the readiness probe; a Secret the operator manages replaces the generated
# one; no render has a Redis without --requirepass.
assert_redis_requires_password() {
  local render_file="$1" label="$2"
  grep -Fq -- '--requirepass "$REDIS_PASSWORD"' "${render_file}" \
    || { echo "Error: the Redis workload does not start with --requirepass (${label})." >&2; exit 1; }
  grep -Fq 'REDISCLI_AUTH="$REDIS_PASSWORD" redis-cli ping' "${render_file}" \
    || { echo "Error: the Redis readiness probe is not authenticated (${label})." >&2; exit 1; }
}
assert_redis_requires_password "${LOCAL_RENDER}" 'local profile'
grep -Fq 'name: l4ri-redis-auth' "${LOCAL_RENDER}" \
  || { echo "Error: the local profile renders no l4ri-redis-auth Secret." >&2; exit 1; }
REDIS_EXISTING_RENDER="${HELM_TMP}/redis-existing-secret-render.yaml"
helm template l4ri-redis-existing "${CHART}" --set redis.enabled=true \
  --set-string redis.auth.existingSecret=team-redis --set-string redis.auth.passwordKey=pw >"${REDIS_EXISTING_RENDER}"
assert_redis_requires_password "${REDIS_EXISTING_RENDER}" 'existing Secret'
if ! grep -Fq 'name: team-redis' "${REDIS_EXISTING_RENDER}" || ! grep -Fq 'key: pw' "${REDIS_EXISTING_RENDER}"; then
  echo "Error: redis.auth.existingSecret and passwordKey are not read by the workload." >&2
  exit 1
fi
if grep -Fq 'kind: Secret' "${REDIS_EXISTING_RENDER}"; then
  echo "Error: the chart renders a Redis Secret although redis.auth.existingSecret is set." >&2
  exit 1
fi
REDIS_FIXED_RENDER="${HELM_TMP}/redis-fixed-password-render.yaml"
helm template l4ri-redis-fixed "${CHART}" --set redis.enabled=true --set-string redis.auth.password=FixedPass123 >"${REDIS_FIXED_RENDER}"
if ! grep -Fq "$(printf 'FixedPass123' | base64)" "${REDIS_FIXED_RENDER}"; then
  echo "Error: redis.auth.password is not stored in the Secret." >&2
  exit 1
fi

# The cleanup of abandoned multipart uploads is opt-in: no CronJob unless objectStorage.uploadCleanup.enabled.
if grep -q '^kind: CronJob' "${LOCAL_RENDER}"; then
  echo "Error: the local profile renders a CronJob although the upload cleanup is off by default." >&2
  exit 1
fi

# Every workload container (init containers and the bootstrap Jobs included) has explicit requests and limits, in the defaults of each
# chart-owned workload and in the local profile.
assert_all_containers_have_resources() {
  local render_file="$1" label="$2" problems
  problems="$(awk '
    function check() { if (cname != "" && !skip && !(req && lim)) { printf "%s %s: container %s\n", kind, name, cname } cname = "" }
    { sub(/\r$/, "") }
    /^---$/ { check(); incont = 0; kind = ""; name = ""; skip = 0; next }
    /helm.sh.hook.*test/ { skip = 1 }
    /^kind: / { kind = $2 }
    /^  name: / && name == "" { name = $2 }
    {
      match($0, /^ */); ind = RLENGTH
      if ($0 ~ /^ *(containers|initContainers):$/) { check(); cind = ind; incont = 1; next }
      if (incont) {
        if ($0 !~ /^ *$/ && ind <= cind) { check(); incont = 0 }
        else if (ind == cind + 2 && $0 ~ /^ *- name: /) { check(); cname = $3; req = 0; lim = 0 }
        else if (cname != "") { if ($0 ~ /^ *requests:$/) req = 1; if ($0 ~ /^ *limits:$/) lim = 1 }
      }
    }
    END { check() }' "${render_file}")"
  if [[ -n "${problems}" ]]; then
    echo "Error: containers without resource requests and limits (${label}):" >&2
    printf '%s\n' "${problems}" >&2
    exit 1
  fi
}
ALL_ENABLED_RENDER="${HELM_TMP}/all-enabled-render.yaml"
helm template l4ri-resources "${CHART}" --set mongodb.enabled=true --set redis.enabled=true --set kafka.enabled=true \
  --set-json 'kafka.topics=[{"name":"t1"}]' --set objectStorage.enabled=true --set-json 'objectStorage.buckets=["b1"]' \
  --set objectStorage.bucketBootstrap.enabled=true --set objectStorage.uploadCleanup.enabled=true --set objectStorage.lifecycleWorker.enabled=true --set-string objectStorage.auth.rootUser=synthetic --set-string objectStorage.auth.rootPassword=synthetic-password >"${ALL_ENABLED_RENDER}"
assert_all_containers_have_resources "${ALL_ENABLED_RENDER}" 'every chart-owned workload enabled'
assert_all_containers_have_resources "${LOCAL_RENDER}" 'local profile'
if ! grep -q '^kind: CronJob' "${ALL_ENABLED_RENDER}" \
  || ! grep -Fq 's3.clean.uploads -timeAgo=24h' "${ALL_ENABLED_RENDER}"; then
  echo "Error: objectStorage.uploadCleanup.enabled does not render the upload cleanup CronJob." >&2
  exit 1
fi

# The lifecycle worker is opt-in: no sidecar unless objectStorage.lifecycleWorker.enabled.
if grep -Fq 'name: lifecycle-worker' "${LOCAL_RENDER}" \
  || ! grep -Fq 's3.lifecycle.run-shard -shards 0-15 -s3 localhost:19000' "${ALL_ENABLED_RENDER}"; then
  echo "Error: the lifecycle worker must render only when objectStorage.lifecycleWorker.enabled." >&2
  exit 1
fi

# volumeClaimTemplates are immutable: a new install carries no version-dependent label, and an upgrade keeps the labels of
# the installed StatefulSet (read by lookup from a stand-in API server, or given by claimTemplateChartLabel).
claim_template_of() { sed -n '/^  volumeClaimTemplates:/,/^      spec:/p' "$1"; }
if claim_template_of "${ALL_ENABLED_RENDER}" | grep -Fq 'helm.sh/chart' \
  || ! claim_template_of "${ALL_ENABLED_RENDER}" | grep -Fq 'app.kubernetes.io/name: object-storage'; then
  echo "Error: a new object-storage claim template must carry the stable labels and no chart version." >&2
  exit 1
fi
OLD_LABEL=l4ri-infra-0.1.0-beta-01
CLAIM_RENDER="${HELM_TMP}/claim-label-render.yaml"
helm template l4ri-old "${CHART}" --set objectStorage.enabled=true \
  --set-string "objectStorage.persistence.claimTemplateChartLabel=${OLD_LABEL}" >"${CLAIM_RENDER}"
claim_template_of "${CLAIM_RENDER}" | grep -Fq "helm.sh/chart: ${OLD_LABEL}" \
  || { echo "Error: claimTemplateChartLabel is not rendered on the claim template." >&2; exit 1; }
python3 "${SCRIPT_DIR}/tests/fake-statefulset-api.py" "${HELM_TMP}/api-port" l4ri-old-object-storage "${OLD_LABEL}" &
FAKE_API_PID=$!
for _ in $(seq 50); do [[ -s "${HELM_TMP}/api-port" ]] && break; sleep 0.1; done
helm template l4ri-old "${CHART}" --set objectStorage.enabled=true --dry-run=server \
  --kube-apiserver "http://127.0.0.1:$(cat "${HELM_TMP}/api-port")" --kubeconfig /dev/null >"${CLAIM_RENDER}"
kill "${FAKE_API_PID}"
claim_template_of "${CLAIM_RENDER}" | grep -Fq "helm.sh/chart: ${OLD_LABEL}" \
  || { echo "Error: an upgrade does not keep the claim template labels of the installed StatefulSet." >&2; exit 1; }

resource_count="$(grep -c '^kind:' "${LOCAL_RENDER}" || true)"
external_resource_count="$(grep -c '^kind:' "${EXTERNAL_RENDER}" || true)"
printf 'L4ri infra validation passed: default resources=0; local resources=%s; external resources=%s (ConfigMaps only); endpoint/Secret/nonempty-key-name references checked; credential sentinels absent; invalid modes and external configurations rejected; domain-only resources=0.\n' \
  "${resource_count}" "${external_resource_count}"

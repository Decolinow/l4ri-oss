#!/usr/bin/env bash
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/.." && pwd)"
CHART="${REPO_ROOT}/helm/l4ri-app"
HELM_TMP="$(mktemp -d "/tmp/l4ri-app-validation.XXXXXX")"
OSS_VALUES="${HELM_TMP}/oss-values.yaml"
CONSUMER_VALUES="${HELM_TMP}/consumer-values.yaml"
API_ONLY_VALUES="${HELM_TMP}/api-only-values.yaml"
INVALID_VALUES="${HELM_TMP}/invalid-ingress-values.yaml"
INVALID_RESERVED_ENV_VALUES="${HELM_TMP}/invalid-reserved-env-values.yaml"
INVALID_REDIS_ENV_VALUES="${HELM_TMP}/invalid-redis-env-values.yaml"
INVALID_REQUIRED_REDIS_VALUES="${HELM_TMP}/invalid-required-redis-values.yaml"
INVALID_REQUIRED_MONGO_VALUES="${HELM_TMP}/invalid-required-mongo-values.yaml"
INVALID_MONGO_DATABASE_VALUES="${HELM_TMP}/invalid-mongo-database-values.yaml"
INVALID_MONGO_ENV_VALUES="${HELM_TMP}/invalid-mongo-env-values.yaml"
INVALID_WEB_ENV_VALUES="${HELM_TMP}/invalid-web-env-values.yaml"
INVALID_WEB_CAP_VALUES="${HELM_TMP}/invalid-web-capability-values.yaml"
INVALID_INLINE_SECRET_VALUES="${HELM_TMP}/invalid-inline-secret-values.yaml"
INVALID_NEO4J_VALUES="${HELM_TMP}/invalid-neo4j-values.yaml"
INVALID_NEO4J_URI_VALUES="${HELM_TMP}/invalid-neo4j-uri-values.yaml"
INVALID_OTEL_VALUES="${HELM_TMP}/invalid-otel-values.yaml"
OSS_RENDER="${HELM_TMP}/oss-render.yaml"
SECRET_ROTATION_RENDER="${HELM_TMP}/secret-rotation-render.yaml"
EXTENSION_ROTATION_RENDER="${HELM_TMP}/extension-rotation-render.yaml"
CONSUMER_RENDER="${HELM_TMP}/consumer-render.yaml"
API_ONLY_RENDER="${HELM_TMP}/api-only-render.yaml"

case "${HELM_TMP}" in
  /tmp/l4ri-app-validation.*) ;;
  *) echo "Error: unsafe temporary Helm directory: ${HELM_TMP}" >&2; exit 1 ;;
esac
export HELM_CONFIG_HOME="${HELM_TMP}/config"
export HELM_CACHE_HOME="${HELM_TMP}/cache"
export HELM_DATA_HOME="${HELM_TMP}/data"
mkdir -p "${HELM_CONFIG_HOME}" "${HELM_CACHE_HOME}" "${HELM_DATA_HOME}"
trap 'rm -rf -- "${HELM_TMP}"' EXIT

command -v helm >/dev/null 2>&1 || {
  echo "Error: Helm 3 is required to validate ${CHART}." >&2
  exit 1
}

cat >"${OSS_VALUES}" <<'VALUES'
nameOverride: lari
api:
  image:
    tag: synthetic-api
  config:
    allowedHosts: api.example.invalid
    openTelemetry:
      enabled: true
    persistence:
      mongo:
        required: true
        database: synthetic_db
      redis:
        required: true
    modules:
      qdrant:
        host: qdrant.example.invalid
        port: 6334
        https: true
      neo4j:
        uri: bolt://neo4j.example.invalid:7687
        user: synthetic-neo4j-user
  secrets:
    encryptionKey: synthetic-encryption-key-for-render-only-1234567890
    openrouterApiKey: synthetic-openrouter-key
    neo4jPassword: synthetic-neo4j-password
    qdrantApiKey: synthetic-qdrant-api-key
    openTelemetryOtlpEndpoint: http://otel.example.invalid:4317
    mongoConnectionString: mongodb://synthetic-user:synthetic-mongo-password@mongo.example.invalid:27017/?authSource=admin&tls=true
    redisConnectionString: redis.example.invalid:6379,password=synthetic-redis-password,abortConnect=false
web:
  image:
    tag: synthetic-web
  config:
    apiUrl: https://api.example.invalid
VALUES

cat >"${CONSUMER_VALUES}" <<'VALUES'
nameOverride: consumer
qdrant:
  enabled: false
api:
  fullnameOverride: consumer-api
  image:
    repository: consumer-api
    tag: synthetic-consumer-api
  config:
    allowedHosts: consumer.example.invalid
    openTelemetry:
      enabled: true
    persistence:
      redis:
        required: true
    modules:
      neo4j:
        uri: bolt://neo4j.consumer.example.invalid:7687
        user: consumer-neo4j-user
  workspace:
    persistence:
      existingClaim: consumer-shared-workspace
      existingClaimAccessMode: ReadWriteMany
  autoscaling:
    enabled: true
  secrets:
    existingSecret: consumer-shared-api-secrets
  storage:
    objectStorageOnly: true
    persistence:
      enabled: false
  workspace:
    persistence:
      existingClaim: consumer-workspace
      existingClaimAccessMode: ReadWriteMany
  extraEnv:
    - name: Product__FeatureEnabled
      value: "true"
  extraEnvFrom:
    - configMapRef:
        name: consumer-product-config
    - secretRef:
        name: consumer-product-secrets
  ingress:
    enabled: true
    className: nginx
    annotations:
      nginx.ingress.kubernetes.io/proxy-read-timeout: "3600"
    hosts:
      - host: api.consumer.example.invalid
        paths:
          - path: /
            pathType: Prefix
web:
  fullnameOverride: consumer-web
  image:
    repository: consumer-web
    tag: synthetic-consumer-web
  autoscaling:
    enabled: true
  config:
    apiUrl: https://api.consumer.example.invalid
  ingress:
    enabled: true
    className: nginx
    hosts:
      - host: app.consumer.example.invalid
        paths:
          - path: /
            pathType: Prefix
VALUES

cat >"${API_ONLY_VALUES}" <<'VALUES'
api:
  image:
    tag: synthetic-api
web:
  enabled: false
VALUES

cat >"${INVALID_RESERVED_ENV_VALUES}" <<'VALUES'
api:
  image:
    tag: synthetic-api
  extraEnv:
    - name: LARI_ENCRYPTION_KEY
      value: synthetic-must-not-override
web:
  enabled: false
VALUES

cat >"${INVALID_WEB_ENV_VALUES}" <<'VALUES'
api:
  enabled: false
web:
  image:
    tag: synthetic-web
  extraEnv:
    - name: LARI_RUNTIME_CONFIG_MODE
      value: environment
VALUES

cat >"${INVALID_VALUES}" <<'VALUES'
api:
  image:
    tag: synthetic-api
  ingress:
    enabled: true
    hosts: []
web:
  enabled: false
VALUES

helm lint "${CHART}" --values "${OSS_VALUES}"
helm lint "${CHART}" --values "${CONSUMER_VALUES}"
helm template lari "${CHART}" --values "${OSS_VALUES}" >"${OSS_RENDER}"
helm template lari "${CHART}" --values "${OSS_VALUES}" \
  --set-string api.secrets.rolloutNonce=synthetic-secret-rotation >"${SECRET_ROTATION_RENDER}"
helm template lari "${CHART}" --values "${OSS_VALUES}" \
  --set-string api.extensionRolloutNonce=synthetic-extension-rotation >"${EXTENSION_ROTATION_RENDER}"
helm template consumer "${CHART}" --values "${CONSUMER_VALUES}" >"${CONSUMER_RENDER}"
helm template lari "${CHART}" --values "${API_ONLY_VALUES}" >"${API_ONLY_RENDER}"

read_annotation() {
  local render_path="$1"
  local annotation_name="$2"
  grep -F "${annotation_name}:" "${render_path}" | head -n 1 | awk '{print $2}'
}

base_secret_checksum="$(read_annotation "${OSS_RENDER}" "checksum/secrets-ref")"
rotated_secret_checksum="$(read_annotation "${SECRET_ROTATION_RENDER}" "checksum/secrets-ref")"
base_extension_checksum="$(read_annotation "${OSS_RENDER}" "checksum/extensions-ref")"
secret_rotation_extension_checksum="$(read_annotation "${SECRET_ROTATION_RENDER}" "checksum/extensions-ref")"
rotated_extension_checksum="$(read_annotation "${EXTENSION_ROTATION_RENDER}" "checksum/extensions-ref")"
extension_rotation_secret_checksum="$(read_annotation "${EXTENSION_ROTATION_RENDER}" "checksum/secrets-ref")"
if [[ -z "${base_secret_checksum}" || -z "${base_extension_checksum}" \
  || "${base_secret_checksum}" == "${rotated_secret_checksum}" \
  || "${base_extension_checksum}" != "${secret_rotation_extension_checksum}" \
  || "${base_extension_checksum}" == "${rotated_extension_checksum}" \
  || "${base_secret_checksum}" != "${extension_rotation_secret_checksum}" ]]; then
  echo "Error: Secret and extension nonces must rotate only their respective pod-template annotations." >&2
  exit 1
fi

oss_resource_count="$(grep -c '^kind:' "${OSS_RENDER}" || true)"
if [[ "${oss_resource_count}" -ne 9 ]]; then
  echo "Error: expected the standalone chart to render exactly its nine base resources (two ConfigMaps, two Deployments, two Services, the Secret, the storage and the workspace claim); found ${oss_resource_count}." >&2
  exit 1
fi
if grep -q 'synthetic-encryption-key-for-render-only' "${OSS_RENDER}" \
  || grep -q 'synthetic-openrouter-key' "${OSS_RENDER}" \
  || grep -q 'synthetic-neo4j-password' "${OSS_RENDER}" \
  || grep -q 'synthetic-qdrant-api-key' "${OSS_RENDER}" \
  || grep -q 'synthetic-redis-password' "${OSS_RENDER}" \
  || grep -q 'synthetic-mongo-password' "${OSS_RENDER}" \
  || grep -q 'http://otel.example.invalid:4317' "${OSS_RENDER}"; then
  echo "Error: a synthetic credential was rendered in plaintext." >&2
  exit 1
fi
mongo_secret_key_count="$(grep -c 'ConnectionStrings__Mongo:' "${OSS_RENDER}" || true)"
if [[ "${mongo_secret_key_count}" -ne 1 ]]; then
  echo "Error: the managed MongoDB connection string must render once as Secret data." >&2
  exit 1
fi
redis_secret_key_count="$(grep -c 'ConnectionStrings__Redis:' "${OSS_RENDER}" || true)"
if [[ "${redis_secret_key_count}" -ne 1 ]]; then
  echo "Error: the managed Redis connection string must render once as Secret data." >&2
  exit 1
fi
for expected in \
  'name: lari-api' 'name: lari-api-config' 'name: lari-api-secrets' \
  'name: lari-api-storage' 'name: lari-frontend' 'name: lari-frontend-config' \
  'app.kubernetes.io/name: lari' 'app.kubernetes.io/instance: lari' \
  'AllowedHosts: "api.example.invalid"' \
  'OpenTelemetry__Exporter__Otlp__Enabled: "true"' \
  'Lari__Persistence__Redis__Required: "true"' \
  'Lari__Persistence__Mongo__Required: "true"' 'Lari__Persistence__Mongo__Database: "synthetic_db"' \
  'ConnectionStrings__Mongo:' \
  'Modules__neo4j__Uri: "bolt://neo4j.example.invalid:7687"' \
  'Modules__neo4j__User: "synthetic-neo4j-user"' \
  'Modules__qdrant__Host: "qdrant.example.invalid"' 'Modules__qdrant__Port: "6334"' 'Modules__qdrant__Https: "true"' \
  'Modules__qdrant__ApiKey:' \
  'Modules__neo4j__Password:' 'OpenTelemetry__Exporter__Otlp__Endpoint:' \
  'ConnectionStrings__Redis:' \
  'checksum/secrets-ref:' 'checksum/extensions-ref:' \
  'path: "/health/live"' 'path: "/health/ready"' 'LARI_RUNTIME_CONFIG_MODE' \
  'https://api.example.invalid'; do
  grep -Fq -- "${expected}" "${OSS_RENDER}" || {
    echo "Error: expected OSS render contract is missing: ${expected}" >&2
    exit 1
  }
done
if awk 'BEGIN { in_configmap = 0; found = 0 } /^kind: ConfigMap$/ { in_configmap = 1; next } /^---$/ { in_configmap = 0 } in_configmap && /ConnectionStrings__Redis/ { found = 1 } END { exit !found }' "${OSS_RENDER}"; then
  echo "Error: the Redis connection string must stay out of the API ConfigMap." >&2
  exit 1
fi
if awk 'BEGIN { in_configmap = 0; found = 0 } /^kind: ConfigMap$/ { in_configmap = 1; next } /^---$/ { in_configmap = 0 } in_configmap && /ConnectionStrings__Mongo/ { found = 1 } END { exit !found }' "${OSS_RENDER}"; then
  echo "Error: the MongoDB connection string must stay out of the API ConfigMap." >&2
  exit 1
fi
if grep -Fq -- 'checksum/secret-config:' "${OSS_RENDER}" \
  || grep -Fq -- 'checksum/extensions:' "${OSS_RENDER}"; then
  echo "Error: the API pod template must not contain a digest of Secret or literal extension values." >&2
  exit 1
fi

if grep -Fq 'name: lari-frontend' "${API_ONLY_RENDER}" \
  || grep -Fq 'app.kubernetes.io/component: frontend' "${API_ONLY_RENDER}"; then
  echo "Error: API-only mode still renders frontend resources." >&2
  exit 1
fi
for expected in \
  'name: consumer-api' 'name: consumer-api-config' \
  'name: consumer-web' 'name: consumer-web-config' \
  'kind: HorizontalPodAutoscaler' \
  'app.kubernetes.io/name: consumer' 'app.kubernetes.io/instance: consumer' \
  'AllowedHosts: "consumer.example.invalid"' \
  'OpenTelemetry__Exporter__Otlp__Enabled: "true"' \
  'Lari__Persistence__Redis__Required: "true"' \
  'Modules__neo4j__Uri: "bolt://neo4j.consumer.example.invalid:7687"' \
  'Modules__neo4j__User: "consumer-neo4j-user"' \
  'name: consumer-shared-api-secrets' 'name: consumer-product-config' \
  'name: consumer-product-secrets' 'Product__FeatureEnabled' \
  'proxy-read-timeout: "3600"'; do
  grep -Fq -- "${expected}" "${CONSUMER_RENDER}" || {
    echo "Error: generic consumer extension contract is missing: ${expected}" >&2
    exit 1
  }
done
if grep -q '^kind: Secret$' "${CONSUMER_RENDER}" \
  || grep -q '^kind: PersistentVolumeClaim$' "${CONSUMER_RENDER}"; then
  echo "Error: external Secret/storage mode rendered a base Secret or PVC." >&2
  exit 1
fi
for kind in Deployment Service Ingress HorizontalPodAutoscaler; do
  count="$(grep -c "^kind: ${kind}$" "${CONSUMER_RENDER}" || true)"
  if [[ "${count}" -ne 2 ]]; then
    echo "Error: expected one API and one web ${kind} for the generic consumer; found ${count}." >&2
    exit 1
  fi
done
if helm template lari "${CHART}" --values "${INVALID_VALUES}" >/dev/null 2>&1; then
  echo "Error: enabling API ingress without a host must fail rendering." >&2
  exit 1
fi
if helm template lari "${CHART}" --values "${INVALID_RESERVED_ENV_VALUES}" >/dev/null 2>&1; then
  echo "Error: api.extraEnv must not override the encryption-key contract." >&2
  exit 1
fi
cat >"${INVALID_REDIS_ENV_VALUES}" <<'VALUES'
api:
  image:
    tag: synthetic-api
  extraEnv:
    - name: ConnectionStrings__Redis
      value: redis.example.invalid:6379,password=synthetic-password
web:
  enabled: false
VALUES
if helm template lari "${CHART}" --values "${INVALID_REDIS_ENV_VALUES}" >/dev/null 2>&1; then
  echo "Error: api.extraEnv must not bypass the Redis Secret contract." >&2
  exit 1
fi
if helm template lari "${CHART}" --values "${INVALID_WEB_ENV_VALUES}" >/dev/null 2>&1; then
  echo "Error: web.extraEnv must not override the mounted-runtime-config mode." >&2
  exit 1
fi

cat >"${INVALID_WEB_CAP_VALUES}" <<'VALUES'
api:
  image:
    tag: synthetic-api
web:
  image:
    tag: synthetic-web
  securityContext:
    capabilities:
      add:
        - NET_BIND_SERVICE
VALUES
if helm template lari "${CHART}" --values "${INVALID_WEB_CAP_VALUES}" >/dev/null 2>&1; then
  echo "Error: web.securityContext.capabilities.add must be rejected." >&2
  exit 1
fi

cat >"${INVALID_INLINE_SECRET_VALUES}" <<'VALUES'
api:
  image:
    tag: synthetic-api
  secrets:
    existingSecret: external-api-secrets
    neo4jPassword: synthetic-password
    redisConnectionString: redis.example.invalid:6379,password=synthetic-password
web:
  image:
    tag: synthetic-web
VALUES
if helm template lari "${CHART}" --values "${INVALID_INLINE_SECRET_VALUES}" >/dev/null 2>&1; then
  echo "Error: api.secrets.existingSecret must reject credentials passed inline through Helm values." >&2
  exit 1
fi

cat >"${INVALID_NEO4J_VALUES}" <<'VALUES'
api:
  image:
    tag: synthetic-api
  secrets:
    neo4jPassword: synthetic-password
web:
  image:
    tag: synthetic-web
VALUES
if helm template lari "${CHART}" --values "${INVALID_NEO4J_VALUES}" >/dev/null 2>&1; then
  echo "Error: a Neo4j password without a configured URI must fail rendering." >&2
  exit 1
fi

cat >"${INVALID_NEO4J_URI_VALUES}" <<'VALUES'
api:
  image:
    tag: synthetic-api
  config:
    modules:
      neo4j:
        uri: bolt://synthetic-user:synthetic-password@neo4j.example.invalid:7687
web:
  image:
    tag: synthetic-web
VALUES
if helm template lari "${CHART}" --values "${INVALID_NEO4J_URI_VALUES}" >/dev/null 2>&1; then
  echo "Error: Neo4j URI user-info credentials must fail rendering." >&2
  exit 1
fi

for qdrant_case in \
  "host: http://qdrant.example.invalid" \
  "host: qdrant.example.invalid:6334" \
  "host: qdrant.example.invalid
        port: 70000" \
  "host: qdrant.example.invalid
        port: abc"; do
  cat >"${HELM_TMP}/invalid-qdrant-values.yaml" <<VALUES
api:
  image:
    tag: synthetic-api
  config:
    modules:
      qdrant:
        ${qdrant_case}
web:
  image:
    tag: synthetic-web
VALUES
  if helm template lari "${CHART}" --values "${HELM_TMP}/invalid-qdrant-values.yaml" >/dev/null 2>&1; then
    echo "Error: an invalid Qdrant endpoint must fail rendering: ${qdrant_case}" >&2
    exit 1
  fi
done

cat >"${HELM_TMP}/invalid-qdrant-key-values.yaml" <<'VALUES'
api:
  image:
    tag: synthetic-api
  config:
    modules:
      qdrant:
        host: qdrant.example.invalid
        https: false
  secrets:
    qdrantApiKey: synthetic-qdrant-api-key
web:
  image:
    tag: synthetic-web
VALUES
if helm template lari "${CHART}" --values "${HELM_TMP}/invalid-qdrant-key-values.yaml" >/dev/null 2>&1; then
  echo "Error: a Qdrant API key over plain HTTP must fail rendering." >&2
  exit 1
fi

cat >"${INVALID_REQUIRED_REDIS_VALUES}" <<'VALUES'
api:
  image:
    tag: synthetic-api
  config:
    persistence:
      redis:
        required: true
web:
  enabled: false
VALUES
if helm template lari "${CHART}" --values "${INVALID_REQUIRED_REDIS_VALUES}" >/dev/null 2>&1; then
  echo "Error: required Redis persistence without connection settings must fail rendering." >&2
  exit 1
fi

cat >"${INVALID_REQUIRED_MONGO_VALUES}" <<'VALUES'
api:
  image:
    tag: synthetic-api
  config:
    persistence:
      mongo:
        required: true
mongodb:
  enabled: false
web:
  enabled: false
VALUES
if helm template lari "${CHART}" --values "${INVALID_REQUIRED_MONGO_VALUES}" >/dev/null 2>&1; then
  echo "Error: required MongoDB persistence without connection settings must fail rendering." >&2
  exit 1
fi

cat >"${INVALID_MONGO_DATABASE_VALUES}" <<'VALUES'
api:
  image:
    tag: synthetic-api
  config:
    persistence:
      mongo:
        database: "not a database.name"
web:
  enabled: false
VALUES
if helm template lari "${CHART}" --values "${INVALID_MONGO_DATABASE_VALUES}" >/dev/null 2>&1; then
  echo "Error: an invalid MongoDB database name must fail rendering." >&2
  exit 1
fi

cat >"${INVALID_MONGO_ENV_VALUES}" <<'VALUES'
api:
  image:
    tag: synthetic-api
  extraEnv:
    - name: ConnectionStrings__Mongo
      value: mongodb://user:synthetic-password@mongo.example.invalid:27017
web:
  enabled: false
VALUES
if helm template lari "${CHART}" --values "${INVALID_MONGO_ENV_VALUES}" >/dev/null 2>&1; then
  echo "Error: api.extraEnv must not bypass the MongoDB Secret contract." >&2
  exit 1
fi

cat >"${INVALID_OTEL_VALUES}" <<'VALUES'
api:
  image:
    tag: synthetic-api
  config:
    openTelemetry:
      enabled: true
web:
  image:
    tag: synthetic-web
VALUES
if helm template lari "${CHART}" --values "${INVALID_OTEL_VALUES}" >/dev/null 2>&1; then
  echo "Error: enabling OTLP export without an endpoint or external Secret must fail rendering." >&2
  exit 1
fi

# OAuth for remote MCP servers: the switch needs the MCP hosts, the authorization server hosts and an https public base URL.
MCP_OAUTH_OK=(--set api.image.tag=synthetic-api --set web.enabled=false --set 'api.config.mcp.allowedHosts={mcp.example.invalid}'   --set api.config.mcp.oauth.enabled=true --set 'api.config.mcp.oauth.allowedAuthorizationServerHosts={auth.example.invalid}'   --set api.config.mcp.oauth.publicBaseUrl=https://console.example.invalid)
mcp_oauth_render="$(helm template lari "${CHART}" "${MCP_OAUTH_OK[@]}")"
for expected in 'Lari__Runtime__Mcp__OAuth__Enabled: "true"' 'Lari__Runtime__Mcp__OAuth__AllowedAuthorizationServerHosts: "auth.example.invalid"' 'Lari__Runtime__Mcp__OAuth__PublicBaseUrl: "https://console.example.invalid"'; do
  if ! grep -qF "${expected}" <<<"${mcp_oauth_render}"; then
    echo "Error: the MCP OAuth settings must render into the API ConfigMap (missing ${expected})." >&2
    exit 1
  fi
done
for invalid in   'api.config.mcp.allowedHosts={}'   'api.config.mcp.oauth.allowedAuthorizationServerHosts={}'   'api.config.mcp.oauth.publicBaseUrl='   'api.config.mcp.oauth.publicBaseUrl=http://console.example.invalid'   'api.config.mcp.oauth.publicBaseUrl=https://user@console.example.invalid'   'api.config.mcp.oauth.attemptLifetimeMinutes=31'   'api.config.mcp.oauth.refreshSkewSeconds=601'; do
  if helm template lari "${CHART}" "${MCP_OAUTH_OK[@]}" --set "${invalid}" >/dev/null 2>&1; then
    echo "Error: invalid MCP OAuth values must fail rendering: ${invalid}" >&2
    exit 1
  fi
done

# Probe values, rollout checksum and web scheduling and security values.
PROBE_VALUES="${HELM_TMP}/probe-values.yaml"
PROBE_RENDER="${HELM_TMP}/probe-render.yaml"
ENV_RENDER="${HELM_TMP}/env-render.yaml"
cat >"${PROBE_VALUES}" <<'VALUES'
api:
  image:
    tag: synthetic-api
  probes:
    startup:
      initialDelaySeconds: 3
    readiness:
      path: /api/lari/status
      periodSeconds: 30
web:
  image:
    tag: synthetic-web
  probes:
    liveness:
      path: /healthz
      periodSeconds: 45
  nodeSelector:
    synthetic.example.invalid/pool: web
  tolerations:
    - key: synthetic.example.invalid/dedicated
      operator: Exists
      effect: NoSchedule
  affinity:
    podAntiAffinity:
      preferredDuringSchedulingIgnoredDuringExecution:
        - weight: 100
          podAffinityTerm:
            topologyKey: kubernetes.io/hostname
            labelSelector:
              matchLabels:
                app.kubernetes.io/component: frontend
  serviceAccountName: synthetic-web-sa
  podSecurityContext:
    runAsNonRoot: true
    seccompProfile:
      type: Unconfined
  securityContext:
    readOnlyRootFilesystem: true
    allowPrivilegeEscalation: false
VALUES
helm template lari "${CHART}" --values "${PROBE_VALUES}" >"${PROBE_RENDER}"
helm template lari "${CHART}" --values "${OSS_VALUES}" --set-string api.environment=Staging >"${ENV_RENDER}"

# Extracts one workload document (api or frontend Deployment) from a render.
read_deployment() {
  awk -v component="$2" '
    /^---$/ { if (doc ~ /\nkind: Deployment\n/ && doc ~ ("app.kubernetes.io/component: " component "\n")) { printf "%s", doc; exit } doc = ""; next }
    { doc = doc $0 "\n" }
    END { if (doc ~ /\nkind: Deployment\n/ && doc ~ ("app.kubernetes.io/component: " component "\n")) printf "%s", doc }
  ' "$1"
}
# Returns the probe block that follows a probe key inside a document.
read_probe() {
  printf '%s\n' "$1" | awk -v key="$2" '$1 == key ":" { found = 1; next } found && /^          [a-zA-Z]/ { exit } found { print }'
}
assert_contains() {
  local haystack="$1" needle="$2" message="$3"
  # A here-string, not a pipe: with pipefail, grep -q closing the pipe early would fail the pipeline on a large render.
  grep -Fq -- "${needle}" <<<"${haystack}" || {
    echo "Error: ${message}: missing ${needle}" >&2
    exit 1
  }
}
assert_absent() {
  local haystack="$1" needle="$2" message="$3"
  if grep -Fq -- "${needle}" <<<"${haystack}"; then
    echo "Error: ${message}: unexpected ${needle}" >&2
    exit 1
  fi
}

oss_api="$(read_deployment "${OSS_RENDER}" api)"
oss_web="$(read_deployment "${OSS_RENDER}" frontend)"
probe_api="$(read_deployment "${PROBE_RENDER}" api)"
probe_web="$(read_deployment "${PROBE_RENDER}" frontend)"

# Default API probes: liveness and startup on /health/live, readiness on /health/ready, previous timings.
startup="$(read_probe "${oss_api}" startupProbe)"
readiness="$(read_probe "${oss_api}" readinessProbe)"
liveness="$(read_probe "${oss_api}" livenessProbe)"
assert_contains "${startup}" 'path: "/health/live"' 'default API startup probe path'
assert_contains "${startup}" 'periodSeconds: 5' 'default API startup period'
assert_contains "${startup}" 'failureThreshold: 36' 'default API startup failure threshold'
assert_absent "${startup}" 'initialDelaySeconds' 'default API startup probe has no initial delay'
assert_contains "${readiness}" 'path: "/health/ready"' 'default API readiness probe path'
assert_contains "${readiness}" 'initialDelaySeconds: 15' 'default API readiness initial delay'
assert_contains "${readiness}" 'periodSeconds: 10' 'default API readiness period'
assert_contains "${liveness}" 'path: "/health/live"' 'default API liveness probe path'
assert_contains "${liveness}" 'initialDelaySeconds: 30' 'default API liveness initial delay'
assert_contains "${liveness}" 'periodSeconds: 20' 'default API liveness period'

# Overridden API probes render exactly as set.
readiness="$(read_probe "${probe_api}" readinessProbe)"
startup="$(read_probe "${probe_api}" startupProbe)"
assert_contains "${readiness}" 'path: "/api/lari/status"' 'overridden API readiness path'
assert_contains "${readiness}" 'periodSeconds: 30' 'overridden API readiness period'
assert_contains "${readiness}" 'initialDelaySeconds: 15' 'API readiness keeps default initial delay'
assert_contains "${startup}" 'initialDelaySeconds: 3' 'overridden API startup initial delay'
assert_contains "$(read_probe "${probe_api}" livenessProbe)" 'path: "/health/live"' 'API liveness keeps default path'

# Checksum: identical values give identical annotations; an environment-only change alters it.
oss_repeat_render="${HELM_TMP}/oss-repeat-render.yaml"
helm template lari "${CHART}" --values "${OSS_VALUES}" >"${oss_repeat_render}"
base_config_checksum="$(read_annotation "${OSS_RENDER}" "checksum/config")"
repeat_config_checksum="$(read_annotation "${oss_repeat_render}" "checksum/config")"
env_config_checksum="$(read_annotation "${ENV_RENDER}" "checksum/config")"
if [[ -z "${base_config_checksum}" || "${base_config_checksum}" != "${repeat_config_checksum}" \
  || "${base_config_checksum}" == "${env_config_checksum}" ]]; then
  echo "Error: api.environment must change the API checksum/config annotation and identical values must not." >&2
  exit 1
fi

# Web defaults: no scheduling keys, hardened container, overridable probes.
for key in nodeSelector: tolerations: affinity: serviceAccountName:; do
  assert_absent "${oss_web}" "      ${key}" "default web Deployment scheduling keys"
done
assert_contains "${oss_web}" 'allowPrivilegeEscalation: false' 'default web container security context'
assert_contains "${oss_web}" '- ALL' 'default web container drops capabilities'
assert_contains "${oss_web}" 'type: RuntimeDefault' 'default web pod seccomp profile'
assert_contains "${oss_web}" 'containerPort: 8080' 'default web container port'
assert_contains "${oss_web}" 'runAsNonRoot: true' 'default web runs as non-root'
assert_contains "${oss_web}" 'runAsUser: 101' 'default web numeric user'
assert_contains "${oss_web}" 'runAsGroup: 101' 'default web numeric group'
assert_contains "${oss_web}" 'readOnlyRootFilesystem: true' 'default web read-only root filesystem'
assert_contains "${oss_web}" 'mountPath: /tmp' 'default web /tmp volume'
assert_contains "${oss_web}" 'emptyDir:' 'default web /tmp emptyDir'
assert_contains "${oss_web}" 'mountPath: /tmp/lari-runtime/config.js' 'default web runtime config mount'
assert_absent "${oss_web}" 'add:' 'default web container adds no capability'
assert_contains "$(read_probe "${oss_web}" readinessProbe)" 'port: http' 'default web readiness probe targets the named port'
assert_contains "$(read_probe "${oss_web}" livenessProbe)" 'port: http' 'default web liveness probe targets the named port'
assert_contains "$(cat "${OSS_RENDER}")" 'targetPort: http' 'web Service targets the named container port'
# The runtime-config path is one contract across nginx, the entrypoint script, the Dockerfile and the chart.
assert_contains "$(cat "${REPO_ROOT}/frontend/apps/oss-web/nginx.conf")" 'alias /tmp/lari-runtime/config.js;' 'nginx serves config.js from the runtime directory'
assert_contains "$(cat "${REPO_ROOT}/frontend/apps/oss-web/nginx.conf")" 'listen 8080;' 'nginx listens on the unprivileged port'
assert_contains "$(cat "${REPO_ROOT}/frontend/apps/oss-web/scripts/render-runtime-config.sh")" 'LARI_RUNTIME_CONFIG_DIR:-/tmp/lari-runtime' 'entrypoint script default runtime directory'
assert_contains "$(cat "${REPO_ROOT}/frontend/apps/oss-web/Dockerfile")" 'ENV LARI_RUNTIME_CONFIG_DIR=/tmp/lari-runtime' 'Dockerfile runtime directory'
assert_contains "$(cat "${REPO_ROOT}/frontend/apps/oss-web/Dockerfile")" 'EXPOSE 8080' 'Dockerfile exposes only the unprivileged port'
assert_contains "$(read_probe "${oss_web}" livenessProbe)" 'path: "/"' 'default web liveness path'

# Web overrides render as set.
assert_contains "${probe_web}" 'synthetic.example.invalid/pool: web' 'web nodeSelector'
assert_contains "${probe_web}" 'synthetic.example.invalid/dedicated' 'web tolerations'
assert_contains "${probe_web}" 'podAntiAffinity:' 'web affinity'
assert_contains "${probe_web}" 'serviceAccountName: "synthetic-web-sa"' 'web serviceAccountName'
assert_contains "${probe_web}" 'readOnlyRootFilesystem: true' 'web container securityContext override'
assert_contains "${probe_web}" 'runAsNonRoot: true' 'web podSecurityContext override'
liveness="$(read_probe "${probe_web}" livenessProbe)"
assert_contains "${liveness}" 'path: "/healthz"' 'overridden web liveness path'
assert_contains "${liveness}" 'periodSeconds: 45' 'overridden web liveness period'
assert_contains "$(read_probe "${probe_web}" readinessProbe)" 'path: "/"' 'web readiness keeps default path'

# Reference API observability: off by default, opt-in keys render only when enabled, the optional scrape port adds
# one container and Service port, and the probes and the default port are untouched.
OBS_RENDER="${HELM_TMP}/observability-render.yaml"
OBS_PORT_RENDER="${HELM_TMP}/observability-port-render.yaml"
assert_contains "$(cat "${OSS_RENDER}")" 'Lari__Observability__Enabled: "false"' 'default observability switch'
assert_absent "$(cat "${OSS_RENDER}")" 'Lari__Observability__Metrics__Scrape' 'default render has no scrape settings'
assert_absent "$(cat "${OSS_RENDER}")" 'name: metrics' 'default render has no metrics port'
assert_contains "$(cat "${OSS_RENDER}")" 'ASPNETCORE_HTTP_PORTS: "8080"' 'default API port list'
helm template lari "${CHART}" --values "${OSS_VALUES}" \
  --set api.config.observability.enabled=true \
  --set api.config.observability.scrape.enabled=true \
  --set-string api.config.observability.metricsMode=scrape >"${OBS_RENDER}"
assert_contains "$(cat "${OBS_RENDER}")" 'Lari__Observability__Enabled: "true"' 'enabled observability switch'
assert_contains "$(cat "${OBS_RENDER}")" 'Lari__Observability__Metrics__Mode: "scrape"' 'metrics mode'
assert_contains "$(cat "${OBS_RENDER}")" 'Lari__Observability__Metrics__Scrape__Enabled: "true"' 'scrape switch'
assert_contains "$(cat "${OBS_RENDER}")" 'Lari__Observability__Metrics__Scrape__Path: "/metrics"' 'scrape path'
assert_absent "$(cat "${OBS_RENDER}")" 'Lari__Observability__Metrics__Scrape__Port' 'no scrape port unless set'
assert_absent "$(cat "${OBS_RENDER}")" 'name: metrics' 'no metrics port unless the scrape port is set'
helm template lari "${CHART}" --values "${OSS_VALUES}" \
  --set api.config.observability.enabled=true \
  --set api.config.observability.scrape.enabled=true \
  --set-string api.config.observability.scrape.port=9464 \
  --set-string api.config.observability.scrape.path=/internal/metrics >"${OBS_PORT_RENDER}"
assert_contains "$(cat "${OBS_PORT_RENDER}")" 'ASPNETCORE_HTTP_PORTS: "8080;9464"' 'API listens on the scrape port'
assert_contains "$(cat "${OBS_PORT_RENDER}")" 'Lari__Observability__Metrics__Scrape__Port: "9464"' 'scrape port setting'
assert_contains "$(cat "${OBS_PORT_RENDER}")" 'Lari__Observability__Metrics__Scrape__Path: "/internal/metrics"' 'custom scrape path'
obs_api="$(read_deployment "${OBS_PORT_RENDER}" api)"
assert_contains "${obs_api}" 'containerPort: 9464' 'metrics container port'
assert_contains "$(read_probe "${obs_api}" startupProbe)" 'path: "/health/live"' 'probes unchanged with observability'
assert_contains "$(cat "${OBS_PORT_RENDER}")" 'targetPort: metrics' 'metrics Service port'
for invalid in \
  'api.config.observability.scrape.enabled=true' \
  'api.config.observability.metricsMode=bogus' \
  'api.config.observability.enabled=true,api.config.observability.scrape.enabled=true,api.config.observability.scrape.port=8080' \
  'api.config.observability.enabled=true,api.config.observability.scrape.enabled=true,api.config.observability.scrape.path=metrics'; do
  if helm template lari "${CHART}" --values "${OSS_VALUES}" --set "${invalid}" >/dev/null 2>&1; then
    echo "Error: invalid observability values must fail rendering: ${invalid}" >&2
    exit 1
  fi
done

# Bundled Qdrant and Neo4j, default module seeding and the values examples.
EXAMPLES="${CHART}/values-examples"
render_example() {
  helm template lari "${CHART}" --values "$1" "${@:2}"
}
# Every shipped example lints and renders (with the one value each asks you to supply).
helm lint "${CHART}" --values "${EXAMPLES}/defaults.yaml" >/dev/null
helm lint "${CHART}" --values "${EXAMPLES}/chat-provider-only.yaml" >/dev/null
helm lint "${CHART}" --values "${EXAMPLES}/memory-persistence.yaml" >/dev/null
helm lint "${CHART}" --values "${EXAMPLES}/replicated.yaml" >/dev/null
helm lint "${CHART}" --values "${EXAMPLES}/eks-efs.yaml" >/dev/null
helm lint "${CHART}" --values "${EXAMPLES}/defaults.yaml" --values "${EXAMPLES}/mongodb-backup.yaml" >/dev/null
helm lint "${CHART}" --values "${EXAMPLES}/external-mongodb.yaml" --set-string mongodb.external.uri=mongodb://u:p@mongo.example.invalid:27017/?authSource=admin >/dev/null
helm lint "${CHART}" --values "${EXAMPLES}/postgres-persistence.yaml" --set-string api.secrets.postgresConnectionString='Host=pg.example.invalid;Database=lari' >/dev/null
helm lint "${CHART}" --values "${EXAMPLES}/external-stores.yaml" --set api.secrets.neo4jPassword=synthetic >/dev/null
DEFAULT_RENDER="$(render_example "${EXAMPLES}/defaults.yaml")"
assert_contains "${DEFAULT_RENDER}" 'Lari__Modules__SeedDefaults: "true"' 'default module seeding switch'
assert_contains "${DEFAULT_RENDER}" 'Modules__qdrant__Host: "lari-qdrant"' 'API points at the bundled Qdrant'
assert_contains "${DEFAULT_RENDER}" 'Modules__neo4j__Uri: "bolt://lari-neo4j:7687"' 'API points at the bundled Neo4j'
assert_contains "${DEFAULT_RENDER}" 'Rag__DefaultEmbeddingModule: "openrouter"' 'default embedding module'
assert_contains "${DEFAULT_RENDER}" 'Rag__EmbeddingDimensions: "1536"' 'default embedding dimension'
assert_contains "${DEFAULT_RENDER}" 'image: "qdrant/qdrant:v1.20.2"' 'pinned Qdrant image'
assert_contains "${DEFAULT_RENDER}" 'image: "neo4j:2026.10.2-community"' 'pinned Neo4j image'
assert_contains "${DEFAULT_RENDER}" 'name: Modules__neo4j__Password' 'API reads the Neo4j password from a Secret reference'
assert_contains "${DEFAULT_RENDER}" 'name: lari-neo4j-auth' 'generated Neo4j auth Secret'
if [[ "$(printf '%s\n' "${DEFAULT_RENDER}" | grep -c '^kind: StatefulSet$')" -ne 3 ]]; then
  echo "Error: the default render must contain exactly the MongoDB, Qdrant and Neo4j StatefulSets." >&2
  exit 1
fi


# Bundled MongoDB (default): StatefulSet, headless Service, generated Secret, NetworkPolicy, and the API wiring by secretKeyRef.
MONGO_DEFAULT="${DEFAULT_RENDER}"
assert_contains "${MONGO_DEFAULT}" 'image: "mongo:8.0.32"' 'pinned MongoDB image (the compose tag)'
assert_contains "${MONGO_DEFAULT}" 'name: lari-mongodb-auth' 'generated MongoDB auth Secret'
assert_contains "${MONGO_DEFAULT}" '--auth' 'bundled MongoDB requires authentication'
assert_contains "${MONGO_DEFAULT}" '- --wiredTigerCacheSizeGB' 'MongoDB cache size flag'
assert_contains "${MONGO_DEFAULT}" '- "0.5"' 'MongoDB cache size default'
assert_contains "${MONGO_DEFAULT}" 'name: MONGO_INITDB_ROOT_PASSWORD' 'root password from the Secret'
assert_contains "${MONGO_DEFAULT}" 'runAsUser: 999' 'MongoDB runs as the image user'
assert_contains "${MONGO_DEFAULT}" 'readOnlyRootFilesystem: true' 'read-only root filesystem'
assert_contains "${MONGO_DEFAULT}" 'mountPath: /data/configdb' 'writable configdb emptyDir'
assert_contains "${MONGO_DEFAULT}" 'mountPath: /data/db' 'data volume'
assert_contains "${MONGO_DEFAULT}" 'clusterIP: None' 'headless MongoDB Service'
assert_contains "${MONGO_DEFAULT}" 'port: 27017' 'MongoDB NetworkPolicy and Service port'
assert_contains "${MONGO_DEFAULT}" 'auth("root",process.env.MONGO_INITDB_ROOT_PASSWORD)' 'authenticated MongoDB probes'
assert_contains "${MONGO_DEFAULT}" 'name: wait-for-mongo' 'API waits for the bundled MongoDB'
assert_contains "${MONGO_DEFAULT}" 'name: ConnectionStrings__Mongo' 'API connection string comes from a Secret reference'
assert_contains "${MONGO_DEFAULT}" 'key: "connection-string"' 'API reads the connection-string key of the MongoDB Secret'
assert_contains "${MONGO_DEFAULT}" 'Lari__Persistence__Provider: "mongodb"' 'default provider'
assert_contains "${MONGO_DEFAULT}" 'Lari__Persistence__Mongo__Required: "true"' 'MongoDB required by default'
mongo_sts="$(printf '%s\n' "${MONGO_DEFAULT}" | awk '/^---$/ { if (doc ~ /\nkind: StatefulSet\n/ && doc ~ /component: mongodb\n/) { printf "%s", doc; exit } doc = ""; next } { doc = doc $0 "\n" } END { if (doc ~ /\nkind: StatefulSet\n/ && doc ~ /component: mongodb\n/) printf "%s", doc }')"
if [[ "${mongo_sts}" == *'-p "$MONGO'* ]]; then echo "FAIL: a MongoDB probe puts the password on the command line" >&2; exit 1; fi
assert_contains "${mongo_sts}" '- ALL' 'MongoDB drops every capability'
assert_contains "${mongo_sts}" 'allowPrivilegeEscalation: false' 'MongoDB cannot escalate'
assert_contains "${mongo_sts}" 'storage: 5Gi' 'MongoDB data volume size'
# The ConfigMap carries no connection string; the Secret/Deployment references do.
if awk 'BEGIN { c = 0; f = 0 } /^kind: ConfigMap$/ { c = 1; next } /^---$/ { c = 0 } c && /ConnectionStrings__Mongo|mongodb:\/\/root/ { f = 1 } END { exit !f }' <<<"${MONGO_DEFAULT}"; then
  echo "Error: the bundled MongoDB connection string must stay out of every ConfigMap." >&2
  exit 1
fi
# The MongoDB policy admits only the API pods on 27017.
mongo_np="$(printf '%s\n' "${MONGO_DEFAULT}" | awk '/^---$/ { if (doc ~ /\nkind: NetworkPolicy\n/ && doc ~ /name: lari-mongodb\n/) { printf "%s", doc; exit } doc = ""; next } { doc = doc $0 "\n" } END { if (doc ~ /\nkind: NetworkPolicy\n/ && doc ~ /name: lari-mongodb\n/) printf "%s", doc }')"
assert_contains "${mongo_np}" 'app.kubernetes.io/component: api' 'MongoDB policy selects the API pods'
assert_contains "${mongo_np}" 'port: 27017' 'MongoDB policy port'
# A generated Secret is kept; a special-character password is percent-encoded in the connection string (and not rendered in plaintext).
MONGO_PW_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set-string 'mongodb.auth.appPassword=p@ss:w/o rd+%#')"
mongo_cs_b64="$(printf '%s\n' "${MONGO_PW_RENDER}" | awk '/connection-string:/ && !seen { gsub(/"/, "", $2); print $2; seen = 1 }')"
mongo_cs="$(printf '%s' "${mongo_cs_b64}" | base64 -d)"
if [[ "${mongo_cs}" != 'mongodb://lari_app:p%40ss%3Aw%2Fo%20rd%2B%25%23@lari-mongodb:27017/lari?authSource=lari&appName=lari-api&tls=true' ]]; then
  echo "Error: the MongoDB password must be percent-encoded in the connection string; got ${mongo_cs}" >&2
  exit 1
fi
assert_absent "${MONGO_PW_RENDER}" 'p@ss:w/o rd' 'MongoDB password rendered in plaintext'
# Application user and TLS: the API connects as lari_app (never root) over TLS, the init container creates the users, the root password never reaches the API.
assert_contains "${MONGO_DEFAULT}" 'name: mongodb-init' 'idempotent MongoDB user setup init container on the API pods'
assert_contains "${MONGO_DEFAULT}" 'name: mongo-init' 'mongodb-init script volume'
assert_contains "${MONGO_DEFAULT}" 'init-users.js: |' 'MongoDB user setup script ConfigMap'
assert_contains "${MONGO_DEFAULT}" '--tlsMode' 'bundled MongoDB requires TLS by default'
assert_contains "${MONGO_DEFAULT}" 'requireTLS' 'bundled MongoDB requireTLS'
assert_contains "${MONGO_DEFAULT}" 'name: lari-mongodb-tls' 'generated MongoDB TLS Secret'
assert_contains "${MONGO_DEFAULT}" 'name: Lari__Persistence__Mongo__TlsCaFile' 'API is told which CA to trust'
assert_contains "${MONGO_DEFAULT}" 'checksum/mongodb-tls:' 'pods restart when the certificate is renewed'
assert_contains "${MONGO_DEFAULT}" 'server.pem:' 'server certificate and key in the TLS Secret'
assert_contains "${MONGO_DEFAULT}" 'secretName: lari-mongodb-tls' 'TLS Secret mounted'
mongo_cs_default="$(printf '%s\n' "${MONGO_DEFAULT}" | awk '/connection-string:/ && !d { gsub(/"/, "", $2); print $2; d = 1 }' | base64 -d)"
case "${mongo_cs_default}" in
  'mongodb://lari_app:'*'@lari-mongodb:27017/lari?authSource=lari&appName=lari-api&tls=true') ;;
  *) echo "Error: the API connection string must name the application user, the application database and tls=true; got $(printf '%s' "${mongo_cs_default}" | sed 's/:[^:@]*@/:***@/')" >&2; exit 1 ;;
esac
# The API container never receives the root password (only the init container does).
api_container="$(printf '%s\n' "${MONGO_DEFAULT}" | awk '/^        - name: api$/ { p = 1 } /^      volumes:$/ { p = 0 } p { print }')"
[[ -n "${api_container}" ]] || { echo "Error: could not extract the API container from the default render." >&2; exit 1; }
assert_absent "${api_container}" 'MONGO_ROOT_PASSWORD' 'the API container must not receive the root password'
if grep -A1 'name: lari-mongodb-auth' <<<"${api_container}" | grep 'key:' | grep -vq 'connection-string'; then
  echo 'Error: the API container may read only the connection-string key of the MongoDB Secret.' >&2
  exit 1
fi
init_container="$(printf '%s\n' "${MONGO_DEFAULT}" | awk '/^        - name: mongodb-init$/ { p = 1 } /^      containers:$/ { p = 0 } p { print }')"
assert_contains "${init_container}" 'MONGO_ROOT_PASSWORD' 'the init container uses the root password'
assert_contains "${init_container}" '--tlsCAFile /etc/lari/mongo-tls/ca.crt' 'the init container connects over TLS with the CA'
assert_contains "${init_container}" 'readOnlyRootFilesystem: true' 'the init container is hardened'
assert_absent "${MONGO_DEFAULT}" 'mongodb://root:' 'no root connection string is rendered'
assert_absent "${MONGO_DEFAULT}" 'kind: CronJob' 'the MongoDB backup is off by default'
# The private key stays out of every ConfigMap.
if awk 'BEGIN { c = 0; f = 0 } /^kind: ConfigMap$/ { c = 1; next } /^---$/ { c = 0 } c && /BEGIN (RSA )?PRIVATE KEY|server\.pem/ { f = 1 } END { exit !f }' <<<"${MONGO_DEFAULT}"; then
  echo "Error: the MongoDB private key must stay out of every ConfigMap." >&2
  exit 1
fi
# Opt-out of TLS: no TLS Secret, no flag, no CA path, and the connection string without tls=true.
MONGO_NOTLS_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set mongodb.tls.enabled=false)"
assert_absent "${MONGO_NOTLS_RENDER}" 'requireTLS' 'mongodb.tls.enabled=false removes requireTLS'
assert_absent "${MONGO_NOTLS_RENDER}" 'lari-mongodb-tls' 'mongodb.tls.enabled=false renders no TLS Secret'
assert_absent "${MONGO_NOTLS_RENDER}" 'Lari__Persistence__Mongo__TlsCaFile' 'mongodb.tls.enabled=false sends no CA path'
case "$(printf '%s\n' "${MONGO_NOTLS_RENDER}" | awk '/connection-string:/ && !d { gsub(/"/, "", $2); print $2; d = 1 }' | base64 -d)" in
  *tls=true*) echo "Error: mongodb.tls.enabled=false must not put tls=true in the connection string." >&2; exit 1 ;;
esac
# Existing TLS Secret: the chart renders none of its own and references yours.
MONGO_TLS_EXISTING_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set mongodb.tls.existingSecret=team-mongo-tls)"
assert_absent "${MONGO_TLS_EXISTING_RENDER}" 'name: lari-mongodb-tls' 'mongodb.tls.existingSecret replaces the generated TLS Secret'
assert_contains "${MONGO_TLS_EXISTING_RENDER}" 'secretName: team-mongo-tls' 'the existing TLS Secret is mounted'
# Backup CronJob (opt-in): mongodump over TLS as the backup user into a PVC with retention; the policy admits it.
MONGO_BACKUP_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --values "${EXAMPLES}/mongodb-backup.yaml")"
assert_contains "${MONGO_BACKUP_RENDER}" 'kind: CronJob' 'mongodb.backup.enabled renders a CronJob'
assert_contains "${MONGO_BACKUP_RENDER}" 'schedule: "17 3 * * *"' 'backup schedule'
assert_contains "${MONGO_BACKUP_RENDER}" 'mongodump --config /tmp/mongodump.yml' 'backup uses mongodump with a config file (no password on the command line)'
assert_contains "${MONGO_BACKUP_RENDER}" '--username lari_backup' 'backup runs as the backup user'
assert_contains "${MONGO_BACKUP_RENDER}" '--sslCAFile /etc/lari/mongo-tls/ca.crt' 'backup connects over TLS'
assert_contains "${MONGO_BACKUP_RENDER}" 'claimName: lari-mongodb-backup' 'backup PVC'
assert_contains "${MONGO_BACKUP_RENDER}" 'tail -n +8' 'backup retention keeps the newest 7 files'
assert_contains "${MONGO_BACKUP_RENDER}" 'app.kubernetes.io/component: mongodb-backup' 'backup pods are labelled for the NetworkPolicy'
# The System status screen reads the dumps only on opt-in, with a claim the operator made ReadWriteMany.
assert_absent "${MONGO_BACKUP_RENDER}" 'System__Status__Backup__Directory' 'the backup claim is not mounted into the API by default'
MONGO_BACKUP_STATUS_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --values "${EXAMPLES}/mongodb-backup.yaml" \
  --set mongodb.backup.apiStatus.enabled=true --set mongodb.backup.persistence.existingClaim=shared-dumps)"
assert_contains "${MONGO_BACKUP_STATUS_RENDER}" 'System__Status__Backup__Directory: /var/lib/lari/backups' 'the API is told where the dumps are'
assert_contains "${MONGO_BACKUP_STATUS_RENDER}" 'mountPath: /var/lib/lari/backups' 'the API mounts the dumps'
assert_contains "${MONGO_BACKUP_STATUS_RENDER}" 'claimName: shared-dumps' 'the API mounts the claim of the backup'
if render_example "${EXAMPLES}/defaults.yaml" --values "${EXAMPLES}/mongodb-backup.yaml" --set mongodb.backup.apiStatus.enabled=true >/dev/null 2>&1; then
  echo "Error: mongodb.backup.apiStatus.enabled without an existingClaim must fail rendering." >&2
  exit 1
fi
if render_example "${EXAMPLES}/defaults.yaml" --set mongodb.backup.apiStatus.enabled=true --set mongodb.backup.persistence.existingClaim=shared-dumps >/dev/null 2>&1; then
  echo "Error: mongodb.backup.apiStatus.enabled without the scheduled backup must fail rendering." >&2
  exit 1
fi
if render_example "${EXAMPLES}/defaults.yaml" --set mongodb.backup.enabled=true --set mongodb.enabled=false >/dev/null 2>&1; then
  echo "Error: mongodb.backup.enabled without the bundled MongoDB must fail rendering." >&2
  exit 1
fi
if render_example "${EXAMPLES}/defaults.yaml" --set mongodb.backup.enabled=true --set mongodb.backup.keep=0 >/dev/null 2>&1; then
  echo "Error: mongodb.backup.keep=0 must fail rendering." >&2
  exit 1
fi
# The init script shipped in the chart is the one of the Compose install.
if ! diff -q "${REPO_ROOT}/Lari/Lari.AI.Api/mongo/init-users.js" "${CHART}/files/mongodb-init-users.js" >/dev/null; then
  echo "Error: helm/l4ri-app/files/mongodb-init-users.js must be identical to Lari/Lari.AI.Api/mongo/init-users.js." >&2
  exit 1
fi
# GitOps: an existing auth Secret replaces the generated one; the API still reads the connection string from it.
MONGO_EXISTING_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set mongodb.auth.existingSecret=team-mongodb --set mongodb.auth.connectionStringKey=uri)"
assert_absent "${MONGO_EXISTING_RENDER}" 'name: lari-mongodb-auth' 'mongodb.auth.existingSecret replaces the generated Secret'
assert_contains "${MONGO_EXISTING_RENDER}" 'name: team-mongodb' 'the existing MongoDB Secret is referenced'
assert_contains "${MONGO_EXISTING_RENDER}" 'key: "uri"' 'the existing MongoDB Secret connection-string key'
# Storage knobs.
MONGO_STORAGE_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set mongodb.persistence.size=20Gi --set mongodb.persistence.storageClassName=fast --set mongodb.wiredTigerCacheSizeGB=1)"
assert_contains "${MONGO_STORAGE_RENDER}" 'storage: 20Gi' 'configurable MongoDB volume size'
assert_contains "${MONGO_STORAGE_RENDER}" 'storageClassName: "fast"' 'configurable MongoDB storage class'
assert_contains "${MONGO_STORAGE_RENDER}" '- "1"' 'configurable MongoDB cache size'
if render_example "${EXAMPLES}/defaults.yaml" --set mongodb.wiredTigerCacheSizeGB=lots >/dev/null 2>&1; then
  echo "Error: a non-numeric mongodb.wiredTigerCacheSizeGB must fail rendering." >&2
  exit 1
fi

# External MongoDB: nothing bundled, the URI only in the API Secret, and no MongoDB at all is a render error (no memory fallback).
if helm template lari "${CHART}" --values "${EXAMPLES}/external-mongodb.yaml" >/dev/null 2>&1; then
  echo "Error: the external MongoDB example must fail rendering without a connection string." >&2
  exit 1
fi
if render_example "${EXAMPLES}/defaults.yaml" --set mongodb.enabled=false >/dev/null 2>&1; then
  echo "Error: provider mongodb with the bundled MongoDB disabled and no connection string must fail rendering, not fall back to memory." >&2
  exit 1
fi
MONGO_RENDER="$(render_example "${EXAMPLES}/external-mongodb.yaml" --set-string mongodb.external.uri=mongodb://synthetic-user:synthetic-mongo-password@mongo.example.invalid/?authSource=admin)"
assert_contains "${MONGO_RENDER}" 'Lari__Persistence__Provider: "mongodb"' 'external MongoDB keeps the mongodb provider'
assert_contains "${MONGO_RENDER}" 'Lari__Persistence__Mongo__Required: "true"' 'MongoDB persistence is required'
assert_contains "${MONGO_RENDER}" 'Lari__Persistence__Mongo__Database: "lari"' 'MongoDB database name'
assert_contains "${MONGO_RENDER}" 'ConnectionStrings__Mongo:' 'MongoDB connection string in the API Secret'
assert_absent "${MONGO_RENDER}" 'synthetic-mongo-password' 'external MongoDB credentials rendered in plaintext'
assert_absent "${MONGO_RENDER}" 'component: mongodb' 'no bundled MongoDB with an external connection string'
assert_absent "${MONGO_RENDER}" 'wait-for-mongo' 'no wait init container for an external MongoDB'
# The older value still works and, with the bundled MongoDB left enabled, disables it.
OLD_MONGO_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set-string api.secrets.mongoConnectionString=mongodb://synthetic-user:synthetic-mongo-password@mongo.example.invalid/?authSource=admin)"
assert_absent "${OLD_MONGO_RENDER}" 'component: mongodb' 'api.secrets.mongoConnectionString disables the bundled MongoDB'
assert_absent "${OLD_MONGO_RENDER}" 'synthetic-mongo-password' 'api.secrets.mongoConnectionString rendered in plaintext'
if render_example "${EXAMPLES}/external-mongodb.yaml" --set-string mongodb.external.uri=notmongo://x >/dev/null 2>&1; then
  echo "Error: mongodb.external.uri must be a mongodb:// URI." >&2
  exit 1
fi
if render_example "${EXAMPLES}/external-mongodb.yaml" --set-string mongodb.external.uri=mongodb://x --set api.secrets.existingSecret=team-api >/dev/null 2>&1; then
  echo "Error: mongodb.external.uri cannot be combined with api.secrets.existingSecret." >&2
  exit 1
fi
# An existing API Secret owns ConnectionStrings__Mongo and disables the bundled MongoDB, unless an existing MongoDB auth Secret is named.
EXISTING_API_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set api.secrets.existingSecret=team-api)"
assert_absent "${EXISTING_API_RENDER}" 'component: mongodb' 'api.secrets.existingSecret disables the bundled MongoDB'
EXISTING_BOTH_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set api.secrets.existingSecret=team-api --set mongodb.auth.existingSecret=team-mongodb)"
assert_contains "${EXISTING_BOTH_RENDER}" 'name: team-mongodb' 'GitOps: bundled MongoDB with existing API and MongoDB Secrets'
assert_absent "${EXISTING_BOTH_RENDER}" 'name: lari-mongodb-auth' 'GitOps: no generated MongoDB Secret'

# Provider selection: the provider reaches the API, its connection string only the Secret, and a bad or unsupplied one is refused.
if helm template lari "${CHART}" --values "${EXAMPLES}/postgres-persistence.yaml" >/dev/null 2>&1; then
  echo "Error: provider postgresql without a connection string must fail rendering, not fall back to memory." >&2
  exit 1
fi
POSTGRES_RENDER="$(render_example "${EXAMPLES}/postgres-persistence.yaml" \
  --set-string api.secrets.postgresConnectionString='Host=pg.example.invalid;Database=lari;Username=lari;Password=synthetic-postgres-password')"
assert_contains "${POSTGRES_RENDER}" 'Lari__Persistence__Provider: "postgresql"' 'PostgreSQL provider reaches the API'
assert_contains "${POSTGRES_RENDER}" 'Lari__Persistence__Mongo__Required: "false"' 'MongoDB is not required with another provider'
assert_contains "${POSTGRES_RENDER}" 'ConnectionStrings__Postgres:' 'PostgreSQL connection string in the API Secret'
assert_absent "${POSTGRES_RENDER}" 'component: mongodb' 'no bundled MongoDB with the postgresql provider'
assert_absent "${POSTGRES_RENDER}" 'wait-for-mongo' 'no MongoDB wait with the postgresql provider'
assert_absent "${POSTGRES_RENDER}" 'synthetic-postgres-password' 'PostgreSQL connection string rendered in plaintext'
MEMORY_RENDER="$(render_example "${EXAMPLES}/memory-persistence.yaml")"
assert_contains "${MEMORY_RENDER}" 'Lari__Persistence__Provider: "memory"' 'memory provider reaches the API'
assert_absent "${MEMORY_RENDER}" 'component: mongodb' 'no bundled MongoDB with the memory provider'
assert_absent "${MEMORY_RENDER}" 'ConnectionStrings__Mongo' 'no MongoDB connection string with the memory provider'
assert_contains "${MEMORY_RENDER}" 'Memory__Audit__RequireDurable: "false"' 'memory provider lets the durable memory stores start with an in-memory audit'
assert_absent "${DEFAULT_RENDER}" 'Memory__Audit__RequireDurable' 'a durable provider keeps the audit check strict'
if helm template lari "${CHART}" --values "${EXAMPLES}/external-mongodb.yaml" --set api.config.persistence.provider=sqlite --set-string mongodb.external.uri=mongodb://x >/dev/null 2>&1; then
  echo "Error: an unknown persistence provider must fail rendering." >&2
  exit 1
fi
# Redis is locks and cache, never a persistence provider: the value is rejected and the error lists the allowed ones.
if helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" --set api.config.persistence.provider=redis   --set-string api.secrets.redisConnectionString=redis.example.invalid:6379,password=x >/dev/null 2>&1; then
  echo "Error: provider redis must fail rendering (Redis is not a persistence provider)." >&2
  exit 1
fi
REDIS_PROVIDER_ERR="$(helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" --set api.config.persistence.provider=redis 2>&1 || true)"
assert_contains "${REDIS_PROVIDER_ERR}" 'must be one of mongodb, postgresql, memory' 'provider redis names the allowed providers'

# Replica guard: several API pods need a durable store, Redis, a volume every pod can mount and no process-local runs.
REPLICAS_ARGS=(--set replicaCount=2)
if helm template lari "${CHART}" --values "${EXAMPLES}/memory-persistence.yaml" "${REPLICAS_ARGS[@]}" >/dev/null 2>&1; then
  echo "Error: replicas2_memory_fails: two replicas with the memory provider must fail rendering." >&2
  exit 1
fi
REPLICAS_ERR="$(helm template lari "${CHART}" --values "${EXAMPLES}/memory-persistence.yaml" "${REPLICAS_ARGS[@]}" 2>&1 || true)"
assert_contains "${REPLICAS_ERR}" 'api.config.persistence.provider' 'the memory provider failure names the key'
if helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" "${REPLICAS_ARGS[@]}" --set redis.enabled=false >/dev/null 2>&1; then
  echo "Error: replicas2_noRedis_fails: two replicas without Redis must fail rendering." >&2
  exit 1
fi
assert_contains "$(helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" "${REPLICAS_ARGS[@]}" --set redis.enabled=false 2>&1 || true)" 'api.config.persistence.redis.required' 'the missing Redis failure names the key'
if helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" "${REPLICAS_ARGS[@]}" >/dev/null 2>&1; then
  echo "Error: replicas2_rwoVolume_fails: two replicas on the default ReadWriteOnce volume must fail rendering." >&2
  exit 1
fi
assert_contains "$(helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" "${REPLICAS_ARGS[@]}" 2>&1 || true)" 'api.storage.persistence.accessModes' 'the ReadWriteOnce failure names the key'
if helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" --set api.autoscaling.enabled=true >/dev/null 2>&1; then
  echo "Error: autoscaling_rwoVolume_fails: autoscaling on the default ReadWriteOnce volume must fail rendering." >&2
  exit 1
fi
if helm template lari "${CHART}" --values "${EXAMPLES}/replicated.yaml" "${REPLICAS_ARGS[@]}" --set api.config.deployment.mode=single >/dev/null 2>&1; then
  echo "Error: modeSingle_replicas2_fails: mode single with two replicas must fail rendering." >&2
  exit 1
fi
if helm template lari "${CHART}" --values "${EXAMPLES}/replicated.yaml" --set api.config.runs.eventBus=memory >/dev/null 2>&1; then
  echo "Error: a replicated release with the memory event bus must fail rendering." >&2
  exit 1
fi
SINGLE_NODE_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" "${REPLICAS_ARGS[@]}" --set api.storage.persistence.singleNodeCluster=true --set api.workspace.persistence.singleNodeCluster=true)"
assert_contains "${SINGLE_NODE_RENDER}" 'Lari__Deployment__MultiReplica: "true"' 'replicas2_singleNodeAck_passes'
REPLICATED_RENDER="$(render_example "${EXAMPLES}/replicated.yaml")"
assert_contains "${REPLICATED_RENDER}" 'Lari__Deployment__MultiReplica: "true"' 'replicated_example_passes'
assert_contains "${REPLICATED_RENDER}" 'Lari__DataProtection__KeysPath: "/var/lib/lari/workspace/.dataprotection"' 'the replicated key ring lives on the shared workspace volume'
assert_contains "${REPLICATED_RENDER}" '- ReadWriteMany' 'the replicated claim is ReadWriteMany'
assert_absent "${DEFAULT_RENDER}" 'Lari__Deployment__MultiReplica' 'replicas1_default_unchanged'
assert_absent "${DEFAULT_RENDER}" 'Lari__DataProtection__KeysPath' 'replicas1_default_unchanged'
assert_absent "${DEFAULT_RENDER}" 'Runtime__CliAgents' 'replicas1_default_unchanged: no CLI agent keys unless enabled'
assert_absent "${DEFAULT_RENDER}" 'Lari__Chat__QuotaStore' 'replicas1_default_unchanged: the quota store selection is automatic'

# The shared workspace volume: the workspace claim is the volume every replica mounts.
workspace_claim() {
  # The PersistentVolumeClaim document whose name ends in -workspace (empty when the chart creates none).
  awk '
    function flush() { if (doc ~ /kind: PersistentVolumeClaim/ && doc ~ /name: [^\n]*-workspace/) printf "%s", doc; doc = "" }
    /^---$/ { flush(); next }
    { doc = doc $0 "\n" }
    END { flush() }
  ' <<<"$1"
}
assert_contains "${DEFAULT_RENDER}" 'Agent__WorkspaceDirectory: "/var/lib/lari/workspace"' 'workspace_default_is_outside_the_storage_root'
assert_contains "${DEFAULT_RENDER}" 'STORAGE_LOCAL_ROOT_PATH: "/var/lib/lari/storage"' 'workspace_default_is_outside_the_storage_root'
assert_contains "$(workspace_claim "${DEFAULT_RENDER}")" '- ReadWriteOnce' 'the single-replica workspace claim stays ReadWriteOnce'
WORKSPACE_RWX_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set 'api.workspace.persistence.accessModes={ReadWriteMany}' --set api.workspace.persistence.storageClassName=efs-sc --set api.workspace.persistence.size=50Gi)"
WORKSPACE_RWX_CLAIM="$(workspace_claim "${WORKSPACE_RWX_RENDER}")"
assert_contains "${WORKSPACE_RWX_CLAIM}" '- ReadWriteMany' 'workspace_generated_claim_has_the_declared_access_modes'
assert_absent "${WORKSPACE_RWX_CLAIM}" '- ReadWriteOnce' 'workspace_generated_claim_has_the_declared_access_modes'
assert_contains "${WORKSPACE_RWX_CLAIM}" 'storageClassName: "efs-sc"' 'workspace_generated_claim_has_the_declared_access_modes'
assert_contains "${WORKSPACE_RWX_CLAIM}" 'storage: "50Gi"' 'workspace_generated_claim_has_the_declared_access_modes'
EXISTING_CLAIM_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set api.workspace.persistence.existingClaim=team-workspace)"
assert_absent "$(workspace_claim "${EXISTING_CLAIM_RENDER}")" 'kind: PersistentVolumeClaim' 'existingClaim_creates_no_pvc_and_mounts_it'
assert_contains "${EXISTING_CLAIM_RENDER}" 'claimName: team-workspace' 'existingClaim_creates_no_pvc_and_mounts_it'
SUBPATH_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set api.workspace.persistence.subPath=lari/prod)"
assert_contains "${SUBPATH_RENDER}" 'subPath: "lari/prod"' 'the workspace subPath is mounted'
assert_absent "${DEFAULT_RENDER}" 'subPath: "' 'no workspace subPath unless set (the web config.js mount has its own, unquoted subPath)'
if helm template lari "${CHART}" --values "${EXAMPLES}/replicated.yaml" --set 'api.workspace.persistence.accessModes={ReadWriteOnce}' >/dev/null 2>&1; then
  echo "Error: replicated_workspace_rwo_fails: two replicas on a ReadWriteOnce workspace must fail rendering." >&2
  exit 1
fi
assert_contains "$(helm template lari "${CHART}" --values "${EXAMPLES}/replicated.yaml" --set 'api.workspace.persistence.accessModes={ReadWriteOnce}' 2>&1 || true)" 'api.workspace.persistence.accessModes' 'the ReadWriteOnce workspace failure names the key'
assert_contains "$(helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" "${REPLICAS_ARGS[@]}" 2>&1 || true)" 'api.workspace.persistence.accessModes' 'the default claim failure names the workspace key as well as the storage key'
if helm template lari "${CHART}" --values "${EXAMPLES}/replicated.yaml" --set api.workspace.persistence.enabled=false >/dev/null 2>&1; then
  echo "Error: replicated_workspace_disabled_fails: two replicas on a per-pod emptyDir workspace must fail rendering." >&2
  exit 1
fi
if helm template lari "${CHART}" --values "${EXAMPLES}/replicated.yaml" --set api.workspace.persistence.existingClaim=team-workspace >/dev/null 2>&1; then
  echo "Error: replicated_existingClaim_without_declared_mode_fails: an existing workspace claim without a declared access mode must fail rendering." >&2
  exit 1
fi
assert_contains "$(helm template lari "${CHART}" --values "${EXAMPLES}/replicated.yaml" --set api.workspace.persistence.existingClaim=team-workspace 2>&1 || true)" 'existingClaimAccessMode' 'the undeclared claim failure names existingClaimAccessMode'
if helm template lari "${CHART}" --values "${EXAMPLES}/replicated.yaml" --set api.workspace.persistence.existingClaim=team-workspace --set api.workspace.persistence.existingClaimAccessMode=ReadWriteOnce >/dev/null 2>&1; then
  echo "Error: a replicated release with an existing ReadWriteOnce workspace claim must fail rendering." >&2
  exit 1
fi
DECLARED_CLAIM_RENDER="$(render_example "${EXAMPLES}/replicated.yaml" --set api.workspace.persistence.existingClaim=team-workspace --set api.workspace.persistence.existingClaimAccessMode=ReadWriteMany)"
assert_contains "${DECLARED_CLAIM_RENDER}" 'claimName: team-workspace' 'replicated_existingClaim_with_declared_mode_passes'
assert_absent "$(workspace_claim "${DECLARED_CLAIM_RENDER}")" 'kind: PersistentVolumeClaim' 'replicated_existingClaim_with_declared_mode_passes'
if helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" --set api.workspace.persistence.existingClaimAccessMode=ReadWriteMany >/dev/null 2>&1; then
  echo "Error: existingClaimAccessMode without an existingClaim must fail rendering." >&2
  exit 1
fi
if helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" --set api.workspace.persistence.existingClaim=c --set api.workspace.persistence.existingClaimAccessMode=Anything >/dev/null 2>&1; then
  echo "Error: an unknown existingClaimAccessMode must fail rendering." >&2
  exit 1
fi
if helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" --set api.config.workspacePath=/var/lib/lari/storage/shared >/dev/null 2>&1; then
  echo "Error: mountPath_under_storageRoot_fails: a workspace path inside the storage root must fail rendering." >&2
  exit 1
fi
if helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" --set api.workspace.persistence.subPath=../other >/dev/null 2>&1; then
  echo "Error: a workspace subPath with '..' must fail rendering." >&2
  exit 1
fi
EKS_EFS_RENDER="$(render_example "${EXAMPLES}/eks-efs.yaml")"
EKS_EFS_CLAIM="$(workspace_claim "${EKS_EFS_RENDER}")"
assert_contains "${EKS_EFS_RENDER}" 'Lari__Deployment__MultiReplica: "true"' 'eks_efs_example_passes'
assert_contains "${EKS_EFS_CLAIM}" '- ReadWriteMany' 'eks_efs_example_passes'
assert_contains "${EKS_EFS_CLAIM}" 'storageClassName: "efs-sc"' 'eks_efs_example_passes'
assert_contains "${EKS_EFS_RENDER}" 'Lari__DataProtection__KeysPath: "/var/lib/lari/workspace/.dataprotection"' 'eks_efs_example_passes'
assert_absent "${EKS_EFS_RENDER}" 'lari-api-storage' 'eks_efs_example_passes: no storage-local volume with object storage only'
# CLI agents: a per-pod emptyDir for the attempts and the sealed sessions on the shared workspace volume; rendered only when enabled.
CLI_RENDER="$(render_example "${EXAMPLES}/replicated.yaml" --set api.config.cliAgents.enabled=true)"
assert_contains "${CLI_RENDER}" 'Runtime__CliAgents__Enabled: "true"' 'cliAgents_enabled_renders_an_emptyDir_workspace_and_a_shared_sessions_root'
assert_contains "${CLI_RENDER}" 'Runtime__CliAgents__WorkspaceRoot: "/var/lib/lari/cli"' 'cliAgents_enabled_renders_an_emptyDir_workspace_and_a_shared_sessions_root'
assert_contains "${CLI_RENDER}" 'Runtime__CliAgents__SessionsRoot: "/var/lib/lari/workspace/cli-sessions"' 'cliAgents_enabled_renders_an_emptyDir_workspace_and_a_shared_sessions_root'
assert_contains "${CLI_RENDER}" 'name: cli-workspace' 'cliAgents_enabled_renders_an_emptyDir_workspace_and_a_shared_sessions_root'
if helm template lari "${CHART}" --values "${EXAMPLES}/replicated.yaml" --set api.config.cliAgents.enabled=true --set api.config.cliAgents.sessionsRoot=/var/lib/lari/cli/sessions >/dev/null 2>&1; then
  echo "Error: a sessionsRoot outside the shared workspace volume must fail rendering." >&2
  exit 1
fi
if helm template lari "${CHART}" --values "${EXAMPLES}/replicated.yaml" --set api.config.cliAgents.enabled=true --set api.config.cliAgents.workspaceRoot=/var/lib/lari/workspace/cli >/dev/null 2>&1; then
  echo "Error: a CLI workspaceRoot inside the shared workspace volume must fail rendering." >&2
  exit 1
fi
# The chat input quota store: automatic by default, never process-local with replicas.
if helm template lari "${CHART}" --values "${EXAMPLES}/replicated.yaml" --set api.config.chat.quotaStore=local >/dev/null 2>&1; then
  echo "Error: a replicated release with chat.quotaStore=local must fail rendering." >&2
  exit 1
fi
assert_contains "$(render_example "${EXAMPLES}/defaults.yaml" --set api.config.chat.quotaStore=durable)" 'Lari__Chat__QuotaStore: "durable"' 'the durable quota store is rendered'

# Usage rollups, retention and the Parquet export: untouched defaults render nothing, the export needs a Secret for the user keys,
# and raw-row retention needs the rollups and an export of the ledger and generation datasets.
assert_absent "${DEFAULT_RENDER}" 'Billing__Export__Enabled' 'the usage export stays unrendered by default'
assert_absent "${DEFAULT_RENDER}" 'Billing__Analytics__Retention__RawDays' 'the raw-row retention stays unrendered by default'
if helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" --set api.config.billing.export.enabled=true >/dev/null 2>&1; then
  echo "Error: an enabled usage export without userKeySecretRef must fail rendering." >&2
  exit 1
fi
if helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" --set api.config.billing.analytics.retentionRawDays=45 >/dev/null 2>&1; then
  echo "Error: raw-row retention without the rollups and the export must fail rendering." >&2
  exit 1
fi
if helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" --set api.config.billing.analytics.rollupsEnabled=true --set api.config.billing.export.enabled=true --set api.config.billing.export.userKeySecretRef.name=usage-export --set api.config.billing.export.userKeySecretRef.key=secret --set api.config.billing.export.datasets=rollup --set api.config.billing.analytics.retentionRawDays=30 >/dev/null 2>&1; then
  echo "Error: raw-row retention with an export that lacks the ledger and generation datasets must fail rendering." >&2
  exit 1
fi
if helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" --set api.config.billing.export.enabled=true --set api.config.billing.export.userKeySecretRef.name=usage-export --set api.config.billing.export.userKeySecretRef.key=secret --set api.config.billing.export.compression=gzip >/dev/null 2>&1; then
  echo "Error: an unknown usage export compression must fail rendering." >&2
  exit 1
fi
if helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" --set api.config.billing.analytics.rollupsEnabled=true --set api.config.billing.analytics.retentionRawDays=30 --set api.config.billing.export.enabled=true --set api.config.billing.export.userKeySecretRef.name=usage-export --set api.config.billing.export.userKeySecretRef.key=secret >/dev/null 2>&1; then
  echo "Error: raw-row retention below 31 days must fail rendering." >&2
  exit 1
fi
USAGE_EXPORT_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set api.config.billing.analytics.rollupsEnabled=true --set api.config.billing.analytics.retentionRawDays=31 --set api.config.billing.export.enabled=true --set api.config.billing.export.userKeySecretRef.name=usage-export --set api.config.billing.export.userKeySecretRef.key=secret)"
assert_contains "${USAGE_EXPORT_RENDER}" 'Billing__Export__Enabled: "true"' 'the usage export is rendered when enabled'
assert_contains "${USAGE_EXPORT_RENDER}" 'Billing__Analytics__Retention__RawDays: "31"' 'the raw-row retention is rendered'
assert_contains "${USAGE_EXPORT_RENDER}" 'name: Billing__Export__UserKeySecret' 'the user key secret is wired by reference'
assert_absent "${USAGE_EXPORT_RENDER}" 'Billing__Export__UserKeySecret: ' 'the user key secret is never a ConfigMap value'

# Redis memory: a replicated release sizes the bundled Redis for the run event bus; the alert rules are opt-in.
assert_contains "${REPLICATED_RENDER}" '--maxmemory 512mb' 'a replicated release gives the bundled Redis the event bus memory'
assert_contains "${DEFAULT_RENDER}" '--maxmemory 64mb' 'a single-replica release keeps the small Redis'
assert_absent "${DEFAULT_RENDER}" 'rule_files' 'no alert rules by default'
ALERTS_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --values "${EXAMPLES}/observability.yaml" --set observability.alerts.enabled=true)"
assert_contains "${ALERTS_RENDER}" 'rule_files:' 'the bundled Prometheus loads the alert rules'
assert_contains "${ALERTS_RENDER}" 'alert: LariRedisMemoryHigh' 'Redis memory alert rule'
assert_contains "${ALERTS_RENDER}" 'alert: LariRedisFeedLagHigh' 'Redis feed lag alert rule'
assert_absent "${ALERTS_RENDER}" 'kind: PrometheusRule' 'no PrometheusRule unless requested'
if [[ "$(printf '%s
' "${ALERTS_RENDER}" | grep -c 'alert: Lari')" -ne "$((5 + $(grep -c 'alert: Lari' "${CHART}/files/observability/alerts/lari-alerts.yaml")))" ]]; then
  echo "Error: the alert rules must contain the five Redis alerts and every alert of files/observability/alerts/lari-alerts.yaml." >&2
  exit 1
fi
assert_contains "${ALERTS_RENDER}" 'alert: LariApiDown' 'the platform alert groups are rendered with the alerts'
assert_contains "${ALERTS_RENDER}" 'lari-alerts.yaml:' 'the generated alert file is in the rules ConfigMap'
assert_contains "${ALERTS_RENDER}" 'summary: '"'"'A container is CPU throttled more than 25 percent of the time: {{ $labels.service }}'"'"'' 'the Prometheus label templates reach the rules file unexpanded'
assert_absent "${DEFAULT_RENDER}" 'alert: LariApiDown' 'no alert rules by default'
OBS_DEFAULT_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --values "${EXAMPLES}/observability.yaml")"
assert_contains "${OBS_DEFAULT_RENDER}" 'record: lari:container_cpu_cores:rate5m' 'the recording rules of the Rightsizing dashboard are always loaded with the bundled Prometheus'
assert_absent "${OBS_DEFAULT_RENDER}" 'alert: Lari' 'the alert rules are off by default, even with the bundled Prometheus'
if render_example "${EXAMPLES}/defaults.yaml" --values "${EXAMPLES}/observability.yaml" --set observability.alerts.enabled=true --set observability.alerts.prometheusRule.enabled=true >/dev/null 2>&1; then
  echo "Error: a PrometheusRule without the monitoring.coreos.com/v1 API must fail rendering." >&2
  exit 1
fi
PROMETHEUS_RULE_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --values "${EXAMPLES}/observability.yaml" --set observability.alerts.enabled=true --set observability.alerts.prometheusRule.enabled=true --set observability.alerts.prometheusRule.forceRender=true)"
assert_contains "${PROMETHEUS_RULE_RENDER}" 'kind: PrometheusRule' 'forceRender renders the PrometheusRule'
if render_example "${EXAMPLES}/defaults.yaml" --set observability.alerts.enabled=true >/dev/null 2>&1; then
  echo "Error: alert rules without a Prometheus must fail rendering." >&2
  exit 1
fi

# The bundled Qdrant requires a generated API key that the API reads from the same Secret; the plain-HTTP hop is acknowledged.
assert_contains "${DEFAULT_RENDER}" 'name: lari-qdrant-auth' 'generated Qdrant auth Secret'
assert_contains "${DEFAULT_RENDER}" 'name: QDRANT__SERVICE__API_KEY' 'Qdrant requires an API key'
assert_contains "${DEFAULT_RENDER}" 'name: Modules__qdrant__ApiKey' 'API reads the Qdrant key from a Secret reference'
assert_contains "${DEFAULT_RENDER}" 'Modules__qdrant__AllowInsecureApiKey: "true"' 'API may send the key over the in-cluster HTTP hop'
# Ingress to both stores is limited to the API pods, and the switch removes the policies.
if [[ "$(printf '%s\n' "${DEFAULT_RENDER}" | grep -c '^kind: NetworkPolicy$')" -ne 4 ]]; then
  echo "Error: the default render must contain one NetworkPolicy each for MongoDB, Qdrant, Neo4j and Redis." >&2
  exit 1
fi
assert_contains "${DEFAULT_RENDER}" 'port: 6334' 'Qdrant policy allows the gRPC port'
assert_contains "${DEFAULT_RENDER}" 'port: 7687' 'Neo4j policy allows the Bolt port'
assert_contains "${DEFAULT_RENDER}" 'port: 6379' 'Redis policy allows the Redis port'
assert_contains "${DEFAULT_RENDER}" 'name: lari-redis-auth' 'generated Redis auth Secret'
assert_contains "${DEFAULT_RENDER}" '--appendonly no' 'bundled Redis is ephemeral'
assert_contains "${DEFAULT_RENDER}" '--maxmemory-policy noeviction' 'bundled Redis never evicts lock keys'
assert_contains "${DEFAULT_RENDER}" 'name: ConnectionStrings__Redis' 'API is wired to the bundled Redis'
assert_contains "${DEFAULT_RENDER}" 'Lari__Persistence__Provider: "mongodb"' 'the default provider is the bundled MongoDB'
if [[ "$(printf '%s\n' "${DEFAULT_RENDER}" | grep -c 'app.kubernetes.io/component: api$')" -lt 2 ]]; then
  echo "Error: the store NetworkPolicies must select the API pods." >&2
  exit 1
fi
NO_POLICY_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set networkPolicy.enabled=false)"
assert_absent "${NO_POLICY_RENDER}" 'kind: NetworkPolicy' 'networkPolicy.enabled=false removes the store policies'
# The k3d verification profile (scripts/verify-l4ri-cluster.sh install) lints and renders with the layers the recipe uses.
K3D_ARGS=(--values "${EXAMPLES}/defaults.yaml" --values "${EXAMPLES}/k3d-verification.yaml" --values "${EXAMPLES}/observability.yaml" --values "${EXAMPLES}/mongodb-backup.yaml" --set-string api.image.tag=k3dtag --set-string web.image.tag=k3dtag)
helm lint "${CHART}" "${K3D_ARGS[@]}" >/dev/null
K3D_RENDER="$(helm template lari "${CHART}" "${K3D_ARGS[@]}")"
assert_contains "${K3D_RENDER}" 'Lari__Providers__LocalEcho__Enabled: "true"' 'k3d profile registers the offline local-echo provider'
assert_contains "${K3D_RENDER}" 'Lari__RateLimiting__Runs__PermitPerMinute: "600"' 'k3d profile raises the run rate limit'
assert_contains "${K3D_RENDER}" 'Lari__RateLimiting__Store: "process"' 'the rate-limit windows stay in each pod by default'
assert_contains "$(helm template lari "${CHART}" --values "${EXAMPLES}/defaults.yaml" --set api.config.rateLimiting.store=redis)" 'Lari__RateLimiting__Store: "redis"' 'api.config.rateLimiting.store=redis reaches the host'
assert_contains "${K3D_RENDER}" 'Rag__DefaultEmbeddingModule: "google-gemini"' 'k3d profile embeds with Google Gemini'
assert_contains "${K3D_RENDER}" 'Rag__EmbeddingDimensions: "1536"' 'k3d profile embedding dimension'
assert_contains "${K3D_RENDER}" 'DefaultAgent__ChatClientName: ""' 'k3d profile leaves the default agent automatic'
assert_contains "${K3D_RENDER}" 'window.__LARI_CONFIG__.apiUrl = "http://localhost:8080"' 'k3d profile points the web console at the port-forward'
assert_contains "${K3D_RENDER}" 'kind: NetworkPolicy' 'k3d profile keeps the NetworkPolicies on'
# Generated Secrets are kept on uninstall unless secrets.keepOnUninstall is false.
if [[ "$(printf '%s\n' "${DEFAULT_RENDER}" | grep -c 'helm.sh/resource-policy: keep')" -ne 6 ]]; then
  echo "Error: the API, MongoDB (credentials and TLS), Neo4j, Qdrant and Redis generated Secrets must carry helm.sh/resource-policy: keep." >&2
  exit 1
fi
assert_absent "$(render_example "${EXAMPLES}/defaults.yaml" --set secrets.keepOnUninstall=false)" 'helm.sh/resource-policy' 'secrets.keepOnUninstall=false'
NO_QDRANT_AUTH_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set qdrant.auth.enabled=false)"
assert_absent "${NO_QDRANT_AUTH_RENDER}" 'QDRANT__SERVICE__API_KEY' 'qdrant.auth.enabled=false'
assert_absent "${NO_QDRANT_AUTH_RENDER}" 'Modules__qdrant__ApiKey' 'qdrant.auth.enabled=false'
EXISTING_QDRANT_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set qdrant.auth.existingSecret=team-qdrant --set qdrant.auth.apiKeyKey=key)"
assert_absent "${EXISTING_QDRANT_RENDER}" 'name: lari-qdrant-auth' 'qdrant.auth.existingSecret replaces the generated Secret'
assert_contains "${EXISTING_QDRANT_RENDER}" 'name: team-qdrant' 'the existing Qdrant Secret is referenced'
if render_example "${EXAMPLES}/defaults.yaml" --set api.secrets.qdrantApiKey=synthetic >/dev/null 2>&1; then
  echo "Error: an inline Qdrant key must be rejected with the bundled Qdrant." >&2
  exit 1
fi

CHAT_RENDER="$(render_example "${EXAMPLES}/chat-provider-only.yaml")"
assert_contains "${CHAT_RENDER}" 'Lari__Modules__DefaultEnabled: "openrouter,prompts,skills,documents,usage-analytics,storage-local,in-memory-eventbus,in-memory-vector"' 'explicit default module list'
assert_contains "${CHAT_RENDER}" 'Modules__qdrant__Host: ""' 'no Qdrant endpoint without the bundled store'
assert_absent "${CHAT_RENDER}" 'component: qdrant' 'no bundled Qdrant in the chat-only example'
assert_absent "${CHAT_RENDER}" 'component: neo4j' 'no bundled Neo4j in the chat-only example'

EXTERNAL_RENDER="$(render_example "${EXAMPLES}/external-stores.yaml" --set api.secrets.neo4jPassword=synthetic-neo4j-password)"
assert_contains "${EXTERNAL_RENDER}" 'Modules__qdrant__Host: "qdrant.data.svc.cluster.local"' 'external Qdrant host'
assert_contains "${EXTERNAL_RENDER}" 'Modules__neo4j__Uri: "bolt://neo4j.data.svc.cluster.local:7687"' 'external Neo4j URI'
assert_contains "${EXTERNAL_RENDER}" 'Modules__anthropic__Enabled: "false"' 'per-module enablement override'
assert_absent "${EXTERNAL_RENDER}" 'component: qdrant' 'no bundled Qdrant with an external endpoint'
assert_absent "${EXTERNAL_RENDER}" 'component: neo4j' 'no bundled Neo4j with an external endpoint'
assert_absent "${EXTERNAL_RENDER}" 'synthetic-neo4j-password' 'external Neo4j password rendered in plaintext'
if render_example "${EXAMPLES}/external-stores.yaml" >/dev/null 2>&1; then
  echo "Error: an external Neo4j without a password or existing Secret must fail rendering." >&2
  exit 1
fi
# The shipped external-stores example must put both credentials into the API Secret (the endpoints come from qdrant.external.*
# and neo4j.external.*, not from api.config.modules.*), otherwise the API crashes at startup or silently drops the Qdrant key.
EXTERNAL_KEYED_RENDER="$(render_example "${EXAMPLES}/external-stores.yaml" \
  --set api.secrets.neo4jPassword=synthetic-neo4j-password \
  --set api.secrets.qdrantApiKey=synthetic-qdrant-api-key \
  --set qdrant.external.https=true)"
EXTERNAL_SECRET="$(printf '%s\n' "${EXTERNAL_KEYED_RENDER}" | awk '
  /^---$/ { if (doc ~ /\nkind: Secret\n/) { printf "%s", doc; exit } doc = ""; next }
  { doc = doc $0 "\n" }
  END { if (doc ~ /\nkind: Secret\n/) printf "%s", doc }')"
assert_contains "${EXTERNAL_SECRET}" 'Modules__neo4j__Password:' 'external-stores API Secret carries the Neo4j password'
assert_contains "${EXTERNAL_SECRET}" 'Modules__qdrant__ApiKey:' 'external-stores API Secret carries the Qdrant key'
assert_contains "${EXTERNAL_SECRET}" 'LARI_ENCRYPTION_KEY:' 'external-stores API Secret carries the encryption key'
assert_absent "${EXTERNAL_KEYED_RENDER}" 'synthetic-qdrant-api-key' 'external Qdrant key rendered in plaintext'
assert_absent "${EXTERNAL_KEYED_RENDER}" 'component: qdrant' 'no Qdrant policy or workload with an external endpoint'
assert_absent "${EXTERNAL_KEYED_RENDER}" 'QDRANT__SERVICE__API_KEY' 'no bundled Qdrant with an external endpoint'

PARAM_RENDER="$(helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y \
  --set modules.openrouter.parameters.Model=synthetic/model --set modules.openrouter.enabled=true)"
assert_contains "${PARAM_RENDER}" 'Modules__openrouter__Model: "synthetic/model"' 'module parameter overrides the chart default'
assert_contains "${PARAM_RENDER}" 'Modules__openrouter__Enabled: "true"' 'module enablement value'
if helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y \
  --set modules.openrouter.parameters.ApiKey=synthetic >/dev/null 2>&1; then
  echo "Error: a credential-like module parameter must fail rendering." >&2
  exit 1
fi
# Plain numeric parameters whose names merely contain "token" must pass; names that are credentials must not.
for parameter in MaxOutputTokens ThinkingBudgetTokens; do
  helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y \
    --set "modules.anthropic.parameters.${parameter}=4096" >/dev/null || {
    echo "Error: modules.anthropic.parameters.${parameter} is not a credential and must render." >&2
    exit 1
  }
done
for parameter in ApiKey api_key SessionToken AccessToken ClientSecret Password SecretKey ConnectionString AccessKeyId SecretAccessKey ServiceToken JsonCredentialsPath AppSecret VerifyToken AuthToken AccessKey; do
  if helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y \
    --set "modules.anthropic.parameters.${parameter}=x" >/dev/null 2>&1; then
    echo "Error: modules.anthropic.parameters.${parameter} looks like a credential and must fail rendering." >&2
    exit 1
  fi
done

# Observability: disabled renders nothing new; the telemetry keys are values; the optional bundled stack and the ServiceMonitor render only
# when asked; no secret value reaches a ConfigMap; high-cardinality Loki labels are refused; every container has requests and limits.
DEFAULT_OBS_RENDER="$(helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y)"
for absent in 'kind: ServiceMonitor' 'component: loki' 'component: prometheus' 'component: grafana' 'component: tempo' 'component: collector' 'tail_sampling' \
  'Logging__Loki__Url' 'Lari__Observability__Otlp' 'Lari__Observability__Traces' 'prometheus.io/scrape' 'api-metrics' 'OTEL_EXPORTER_OTLP_HEADERS'; do
  assert_absent "${DEFAULT_OBS_RENDER}" "${absent}" 'observability disabled renders nothing new'
done

# Explicit telemetry values without the bundled stack.
TELEMETRY_RENDER="$(helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y \
  --set api.config.observability.enabled=true --set-string api.config.observability.environment=staging \
  --set-string api.config.observability.logLevel=Warning --set-string api.config.observability.traces.samplingRatio=0.25 \
  --set-string api.config.observability.otlp.protocol=http/protobuf \
  --set-string api.config.observability.otlp.tracesEndpoint=http://collector.example.invalid:4318 \
  --set-string api.config.observability.loki.url=http://loki.example.invalid:3100 \
  --set 'api.config.observability.loki.labels={service_name,level}' --set-string api.config.observability.loki.tenantId=team-a \
  --set api.config.observability.scrape.enabled=true --set api.config.observability.scrape.annotations=true \
  --set-string api.config.observability.otlp.headersSecretRef.name=otlp-auth --set-string api.config.observability.otlp.headersSecretRef.key=headers \
  --set-string api.config.observability.otlp.endpointSecretRef.name=otlp-endpoint --set-string api.config.observability.otlp.endpointSecretRef.key=url)"
assert_contains "${TELEMETRY_RENDER}" 'Lari__Observability__Environment: "staging"' 'telemetry environment value'
assert_contains "${TELEMETRY_RENDER}" 'Logging__LogLevel__Default: "Warning"' 'minimum log level value'
assert_contains "${TELEMETRY_RENDER}" 'Lari__Observability__Traces__SamplingRatio: "0.25"' 'sampling ratio value'
assert_contains "${TELEMETRY_RENDER}" 'Lari__Observability__Otlp__Protocol: "http/protobuf"' 'OTLP protocol value'
assert_contains "${TELEMETRY_RENDER}" 'Lari__Observability__Otlp__Traces__Endpoint: "http://collector.example.invalid:4318"' 'traces endpoint value'
assert_contains "${TELEMETRY_RENDER}" 'Logging__Loki__Url: "http://loki.example.invalid:3100"' 'Loki sink URL value'
assert_contains "${TELEMETRY_RENDER}" 'Logging__Loki__Labels: "service_name,level"' 'Loki labels value'
assert_contains "${TELEMETRY_RENDER}" 'Logging__Loki__TenantId: "team-a"' 'Loki tenant value'
assert_contains "${TELEMETRY_RENDER}" 'prometheus.io/scrape: "true"' 'scrape annotation'
assert_contains "${TELEMETRY_RENDER}" 'prometheus.io/port: "8080"' 'scrape annotation port without a dedicated port'
assert_contains "${TELEMETRY_RENDER}" 'prometheus.io/path: "/metrics"' 'scrape annotation path'
assert_contains "${TELEMETRY_RENDER}" 'name: OTEL_EXPORTER_OTLP_HEADERS' 'OTLP headers come from a Secret'
assert_contains "${TELEMETRY_RENDER}" 'name: "otlp-auth"' 'OTLP headers Secret name'
assert_contains "${TELEMETRY_RENDER}" 'name: Lari__Observability__Otlp__Endpoint' 'OTLP endpoint comes from a Secret'
assert_absent "${TELEMETRY_RENDER}" 'component: loki' 'external Loki renders no bundled Loki'
CONFIGMAP_DOC="$(printf '%s\n' "${TELEMETRY_RENDER}" | awk '
  /^---$/ { if (doc ~ /\nkind: ConfigMap\n/ && doc ~ /-api-config/) { printf "%s", doc } doc = ""; next }
  { doc = doc $0 "\n" }')"
assert_absent "${CONFIGMAP_DOC}" 'OTEL_EXPORTER_OTLP_HEADERS' 'the OTLP headers never reach the ConfigMap'
assert_absent "${CONFIGMAP_DOC}" 'Lari__Observability__Otlp__Endpoint' 'a Secret-held OTLP endpoint never reaches the ConfigMap'

# The bundled stack example.
OBS_STACK_RENDER="$(render_example "${EXAMPLES}/observability.yaml" --set api.image.tag=x --set web.image.tag=y)"
for present in 'component: loki' 'component: prometheus' 'component: grafana' 'component: tempo' 'image: "grafana/loki:3.6.11"' \
  'image: "prom/prometheus:v3.15.1"' 'image: "grafana/grafana:12.4.16"' 'image: "grafana/tempo:2.9.0"' \
  'Logging__Loki__Url: "http://lari-loki:3100"' 'Lari__Observability__Otlp__Traces__Endpoint: "http://lari-tempo:4317"' \
  'Lari__Observability__Metrics__Scrape__Port: "9464"' 'clusterIP: None' 'kubelet-cadvisor' 'kind: ClusterRole' \
  'name: lari-grafana-auth' 'name: lari-grafana-dash-lari-overview' 'name: lari-grafana-dash-lari-agents' 'name: lari-grafana-dash-lari-models' \
  'name: lari-grafana-dash-lari-infra' 'name: lari-grafana-dash-lari-rag' 'name: lari-grafana-dash-lari-api' 'name: lari-grafana-dash-lari-logs' \
  'name: lari-grafana-dash-lari-rightsizing' 'lari-overview.json: |' 'lari-agents.json: |' 'lari-models.json: |' 'lari-infra.json: |' \
  'lari-rag.json: |' 'lari-api.json: |' 'lari-logs.json: |' 'lari-rightsizing.json: |' 'disableDeletion: false' \
  'GF_DASHBOARDS_DEFAULT_HOME_DASHBOARD_PATH' '/var/lib/grafana/dashboards/lari-overview.json' 'projected:' \
  '--storage.tsdb.retention.time=15d' '--enable-feature=exemplar-storage' 'job_name: prometheus' '/etc/prometheus-rules/*.yaml' \
  'target_label: environment' 'replacement: "test"' 'name: lari-prometheus-rules' 'optional: true' \
  'Application started' 'secretKeyRef' 'readOnlyRootFilesystem: true' 'runAsNonRoot: true'; do
  assert_contains "${OBS_STACK_RENDER}" "${present}" 'bundled stack example'
done
assert_contains "${OBS_STACK_RENDER}" 'helm.sh/resource-policy: keep' 'generated Grafana Secret is kept like the others'
for retired in 'lari-resources.json' 'lari-errors.json' 'lari-telemetry-quality.json' 'name: lari-grafana-dashboards'; do
  assert_absent "${OBS_STACK_RENDER}" "${retired}" 'the four retired dashboards and their single ConfigMap are not rendered'
done
assert_contains "${OBS_STACK_RENDER}" 'type: ClusterIP' 'Grafana is a ClusterIP Service'
assert_absent "${OBS_STACK_RENDER}" 'type: NodePort' 'no NodePort for the bundled stack'
assert_absent "${OBS_STACK_RENDER}" 'type: LoadBalancer' 'no LoadBalancer for the bundled stack'
assert_absent "${OBS_STACK_RENDER}" 'kind: ServiceMonitor' 'the stack alone renders no ServiceMonitor'
assert_contains "${OBS_STACK_RENDER}" 'name: lari-loki' 'Loki NetworkPolicy and Service'
GRAFANA_DOC="$(printf '%s\n' "${OBS_STACK_RENDER}" | awk '
  /^---$/ { if (doc ~ /\nkind: Deployment\n/ && doc ~ /name: lari-grafana\n/) { printf "%s", doc } doc = ""; next }
  { doc = doc $0 "\n" }')"
assert_contains "${GRAFANA_DOC}" 'GF_SECURITY_ADMIN_PASSWORD' 'Grafana admin password variable'
assert_contains "${GRAFANA_DOC}" 'secretKeyRef' 'Grafana admin password from the generated Secret'
# No credential in any ConfigMap of the stack render: the generated Grafana password exists only in its Secret.
GRAFANA_PASSWORD="$(printf '%s\n' "${OBS_STACK_RENDER}" | awk '/^  admin-password: /{gsub(/"/,"",$2); print $2}' | head -n1 | base64 -d)"
if [[ -n "${GRAFANA_PASSWORD}" ]]; then
  CONFIGMAPS="$(printf '%s\n' "${OBS_STACK_RENDER}" | awk '
    /^---$/ { if (doc ~ /\nkind: ConfigMap\n/) printf "%s", doc; doc = ""; next }
    { doc = doc $0 "\n" }')"
  assert_absent "${CONFIGMAPS}" "${GRAFANA_PASSWORD}" 'the Grafana password in a ConfigMap'
fi
assert_absent "${OBS_STACK_RENDER}" 'hostNetwork' 'no host networking'
assert_absent "${OBS_STACK_RENDER}" 'privileged: true' 'no privileged container'

# The System status screen probes Prometheus: the API learns its URL only with the bundled stack (or an explicit URL) and the
# Prometheus NetworkPolicy admits the API on 9090 next to Grafana.
assert_contains "${OBS_STACK_RENDER}" 'System__Status__Probes__PrometheusUrl: "http://lari-prometheus:9090"' 'the API probes the bundled Prometheus'
PROMETHEUS_POLICY_DOC="$(printf '%s\n' "${OBS_STACK_RENDER}" | awk '
  /^---$/ { if (doc ~ /\nkind: NetworkPolicy\n/ && doc ~ /name: lari-prometheus\n/) { printf "%s", doc } doc = ""; next }
  { doc = doc $0 "\n" }')"
assert_contains "${PROMETHEUS_POLICY_DOC}" 'app.kubernetes.io/component: grafana' 'the Prometheus policy admits Grafana'
assert_contains "${PROMETHEUS_POLICY_DOC}" 'app.kubernetes.io/component: api' 'the Prometheus policy admits the API probe'
NO_STACK_STATUS_RENDER="$(render_example "${EXAMPLES}/defaults.yaml")"
assert_absent "${NO_STACK_STATUS_RENDER}" 'System__Status__Probes__PrometheusUrl' 'no Prometheus probe without a Prometheus'
EXPLICIT_PROMETHEUS_RENDER="$(render_example "${EXAMPLES}/defaults.yaml" --set api.config.status.probes.prometheusUrl=http://prometheus.monitoring:9090)"
assert_contains "${EXPLICIT_PROMETHEUS_RENDER}" 'System__Status__Probes__PrometheusUrl: "http://prometheus.monitoring:9090"' 'an explicit Prometheus URL is passed to the API'

# Disabled components stay out, even with the stack on.
NO_TEMPO_RENDER="$(render_example "${EXAMPLES}/observability.yaml" --set api.image.tag=x --set web.image.tag=y \
  --set observability.stack.tempo.enabled=false --set observability.stack.prometheus.kubeletScrape.enabled=false)"
assert_absent "${NO_TEMPO_RENDER}" 'component: tempo' 'Tempo is optional'
assert_absent "${NO_TEMPO_RENDER}" 'Otlp__Traces__Endpoint' 'no traces endpoint without Tempo or an explicit one'
assert_absent "${NO_TEMPO_RENDER}" 'kind: ClusterRole' 'the kubelet scrape RBAC is opt-in'
assert_absent "${NO_TEMPO_RENDER}" 'kubelet-cadvisor' 'the kubelet scrape is opt-in'

# kube-state-metrics (off by default) and the kubelet volume statistics: the stack example alone renders neither; the kubelet switch adds the
# volume job with its three kept series, kube-state-metrics adds its Deployment, ClusterRole, Service and policy and the Prometheus job that scrapes it.
assert_absent "${OBS_STACK_RENDER}" 'app.kubernetes.io/component: kube-state-metrics' 'kube-state-metrics is opt-in (the dashboards name it in panel descriptions)'
assert_absent "${OBS_STACK_RENDER}" 'job_name: kube-state-metrics' 'kube-state-metrics is not scraped by default'
assert_absent "${NO_TEMPO_RENDER}" 'kubelet_volume_stats_(capacity_bytes|available_bytes|used_bytes)' 'the kubelet volume scrape is opt-in (the stack example switches the kubelet scrape on, so the case with it off is checked)'
KSM_RENDER="$(render_example "${EXAMPLES}/observability.yaml" --set api.image.tag=x --set web.image.tag=y \
  --set observability.stack.kubeStateMetrics.enabled=true --set observability.stack.prometheus.kubeletScrape.enabled=true)"
for present in 'component: kube-state-metrics' 'name: lari-kube-state-metrics' 'job_name: kube-state-metrics' 'job_name: kubelet' \
  'kubelet_volume_stats_(capacity_bytes|available_bytes|used_bytes)' '--resources=pods,nodes,horizontalpodautoscalers' 'horizontalpodautoscalers' \
  'readOnlyRootFilesystem: true' 'runAsNonRoot: true'; do
  assert_contains "${KSM_RENDER}" "${present}" 'kube-state-metrics and the kubelet volume job'
done
if render_example "${EXAMPLES}/defaults.yaml" --set observability.stack.kubeStateMetrics.enabled=true >/dev/null 2>&1; then
  assert_absent "$(render_example "${EXAMPLES}/defaults.yaml" --set observability.stack.kubeStateMetrics.enabled=true)" 'name: lari-kube-state-metrics' 'kube-state-metrics needs the bundled Prometheus'
fi

# The optional tail-sampling collector (off by default): the bundled stack example alone renders none; with it the ConfigMap, Service,
# Deployment and NetworkPolicy appear, the API sends its traces to the collector at ratio 1 and Tempo admits the collector.
assert_absent "${OBS_STACK_RENDER}" 'component: collector' 'the stack example renders no collector'
assert_absent "${OBS_STACK_RENDER}" 'tail_sampling' 'the stack example has no tail sampling'
COLLECTOR_RENDER="$(render_example "${EXAMPLES}/observability.yaml" --set api.image.tag=x --set web.image.tag=y --set observability.stack.collector.enabled=true)"
for present in 'component: collector' 'name: lari-collector' 'name: lari-collector-config' 'image: "otel/opentelemetry-collector-contrib:0.165.0"' \
  'tail_sampling:' 'decision_wait: 10s' 'num_traces: 50000' 'threshold_ms: 30000' 'sampling_percentage: 10' 'status_codes: [ERROR]' \
  'endpoint: lari-tempo:4317' 'checksum/config' 'kind: NetworkPolicy' 'Lari__Observability__Otlp__Traces__Endpoint: "http://lari-collector:4317"' \
  'Lari__Observability__Traces__SamplingRatio: "1"' 'readOnlyRootFilesystem: true' 'runAsNonRoot: true' 'replicas: 1'; do
  assert_contains "${COLLECTOR_RENDER}" "${present}" 'tail-sampling collector'
done
assert_absent "${COLLECTOR_RENDER}" 'http://lari-tempo:4317' 'the API no longer sends traces straight to Tempo while the collector is on'
COLLECTOR_POLICY_DOC="$(printf '%s\n' "${COLLECTOR_RENDER}" | awk '
  /^---$/ { if (doc ~ /\nkind: NetworkPolicy\n/ && doc ~ /name: lari-collector\n/) { printf "%s", doc } doc = ""; next }
  { doc = doc $0 "\n" }')"
assert_contains "${COLLECTOR_POLICY_DOC}" 'app.kubernetes.io/component: api' 'the collector policy admits the API'
assert_contains "${COLLECTOR_POLICY_DOC}" 'port: 4317' 'the collector policy admits OTLP gRPC'
TEMPO_POLICY_DOC="$(printf '%s\n' "${COLLECTOR_RENDER}" | awk '
  /^---$/ { if (doc ~ /\nkind: NetworkPolicy\n/ && doc ~ /name: lari-tempo\n/) { printf "%s", doc } doc = ""; next }
  { doc = doc $0 "\n" }')"
assert_contains "${TEMPO_POLICY_DOC}" 'app.kubernetes.io/component: collector' 'the Tempo policy admits the collector'
# A shared OTLP endpoint (logs and metrics) does not take the traces away from the collector.
COLLECTOR_SHARED_ENDPOINT="$(render_example "${EXAMPLES}/observability.yaml" --set api.image.tag=x --set web.image.tag=y \
  --set observability.stack.collector.enabled=true --set-string api.config.observability.otlp.endpoint=http://shared.example.invalid:4317)"
assert_contains "${COLLECTOR_SHARED_ENDPOINT}" 'Lari__Observability__Otlp__Traces__Endpoint: "http://lari-collector:4317"' 'the collector keeps the traces when a shared endpoint is set'
COLLECTOR_TUNED="$(render_example "${EXAMPLES}/observability.yaml" --set api.image.tag=x --set web.image.tag=y \
  --set observability.stack.collector.enabled=true --set observability.stack.collector.keepRatio=0.25 \
  --set observability.stack.collector.decisionWaitSeconds=20 --set observability.stack.collector.maxTraces=100000 \
  --set observability.stack.collector.slowThresholdMs=5000)"
for present in 'sampling_percentage: 25' 'decision_wait: 20s' 'num_traces: 100000' 'threshold_ms: 5000'; do
  assert_contains "${COLLECTOR_TUNED}" "${present}" 'tail-sampling collector numbers come from the values'
done
helm lint "${CHART}" --values "${EXAMPLES}/observability.yaml" --set api.image.tag=x --set web.image.tag=y --set observability.stack.collector.enabled=true >/dev/null
for invalid in \
  'observability.stack.collector.enabled=true' \
  'observability.stack.enabled=true,observability.stack.tempo.enabled=false,observability.stack.collector.enabled=true' \
  'observability.stack.enabled=true,observability.stack.tempo.enabled=true,observability.stack.collector.enabled=true,api.config.observability.traces.samplingRatio=0.5' \
  'observability.stack.enabled=true,observability.stack.tempo.enabled=true,observability.stack.collector.enabled=true,api.config.observability.otlp.tracesEndpoint=http://external.example.invalid:4317' \
  'observability.stack.enabled=true,observability.stack.tempo.enabled=true,observability.stack.collector.enabled=true,observability.stack.collector.keepRatio=2' \
  'observability.stack.enabled=true,observability.stack.tempo.enabled=true,observability.stack.collector.enabled=true,observability.stack.collector.decisionWaitSeconds=0' \
  'observability.stack.enabled=true,observability.stack.tempo.enabled=true,observability.stack.collector.enabled=true,observability.stack.collector.decisionWaitSeconds=121' \
  'observability.stack.enabled=true,observability.stack.tempo.enabled=true,observability.stack.collector.enabled=true,observability.stack.collector.maxTraces=999' \
  'observability.stack.enabled=true,observability.stack.tempo.enabled=true,observability.stack.collector.enabled=true,observability.stack.collector.maxTraces=1000001' \
  'observability.stack.enabled=true,observability.stack.tempo.enabled=true,observability.stack.collector.enabled=true,observability.stack.collector.image.tag=' \
  'observability.stack.enabled=true,observability.stack.tempo.enabled=true,observability.stack.collector.enabled=true,observability.stack.collector.image.tag=latest'; do
  if helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y --set "${invalid}" >/dev/null 2>&1; then
    echo "Error: invalid collector values must fail rendering: ${invalid}" >&2
    exit 1
  fi
done

# Qdrant native metrics (on by default with the bundled stack): the Prometheus job sends the Qdrant API key from a file that is one item of
# the existing Secret (the key itself is never rendered), the Qdrant policy admits Prometheus on 6333 next to the API on 6334, and
# qdrantScrape.enabled=false removes all of it.
for present in 'job_name: qdrant' 'metrics_path: /metrics' 'api-key:' '/etc/prometheus-qdrant/api-key' 'name: qdrant-key' 'path: api-key' 'lari-qdrant.default.svc:6333'; do
  assert_contains "${OBS_STACK_RENDER}" "${present}" 'the bundled Prometheus scrapes Qdrant with its API key'
done
QDRANT_POLICY_DOC="$(printf '%s\n' "${OBS_STACK_RENDER}" | awk '
  /^---$/ { if (doc ~ /\nkind: NetworkPolicy\n/ && doc ~ /name: lari-qdrant\n/) { printf "%s", doc } doc = ""; next }
  { doc = doc $0 "\n" }')"
assert_contains "${QDRANT_POLICY_DOC}" 'app.kubernetes.io/component: prometheus' 'the Qdrant policy admits Prometheus'
assert_contains "${QDRANT_POLICY_DOC}" 'port: 6333' 'the Qdrant policy admits the metrics port'
assert_contains "${QDRANT_POLICY_DOC}" 'port: 6334' 'the Qdrant policy still admits the API on gRPC'
NO_QDRANT_SCRAPE="$(render_example "${EXAMPLES}/observability.yaml" --set api.image.tag=x --set web.image.tag=y --set observability.stack.prometheus.qdrantScrape.enabled=false)"
assert_absent "${NO_QDRANT_SCRAPE}" 'job_name: qdrant' 'qdrantScrape.enabled=false removes the Qdrant job'
assert_absent "${NO_QDRANT_SCRAPE}" 'name: qdrant-key' 'and the mounted key'
NO_QDRANT_POLICY_DOC="$(printf '%s\n' "${NO_QDRANT_SCRAPE}" | awk '
  /^---$/ { if (doc ~ /\nkind: NetworkPolicy\n/ && doc ~ /name: lari-qdrant\n/) { printf "%s", doc } doc = ""; next }
  { doc = doc $0 "\n" }')"
assert_absent "${NO_QDRANT_POLICY_DOC}" 'port: 6333' 'and the policy rule (the Service still names its own port)'

# The optional MongoDB exporter (off by default): its Deployment, Service, policy, the Prometheus job, the monitoring-user password in the
# generated Secret and the policy rule on MongoDB appear only with it; the password reaches the pod from the Secret.
assert_absent "${OBS_STACK_RENDER}" 'mongodb-exporter' 'the exporter is opt-in'
assert_absent "${OBS_STACK_RENDER}" 'monitor-password:' 'no monitoring user password in the Secret without the exporter (the StatefulSet reads the key as optional)'
MONGO_EXPORTER_RENDER="$(render_example "${EXAMPLES}/observability.yaml" --set api.image.tag=x --set web.image.tag=y --set observability.exporters.mongodb.enabled=true)"
for present in 'name: lari-mongodb-exporter' 'component: mongodb-exporter' 'job_name: mongodb-exporter' 'lari-mongodb-exporter.default.svc:9216' \
  'image: "percona/mongodb_exporter:' '--collector.diagnosticdata' 'name: MONGO_MONITOR_PASSWORD' 'key: "monitor-password"' 'name: MONGODB_URI' \
  'mongodb://lari_monitor:$(MONGO_MONITOR_PASSWORD)@lari-mongodb:27017/admin?authSource=admin' 'tlsCAFile=/etc/lari/mongo-tls/ca.crt' \
  'readOnlyRootFilesystem: true' 'runAsNonRoot: true' 'optional: true'; do
  assert_contains "${MONGO_EXPORTER_RENDER}" "${present}" 'the MongoDB exporter'
done
MONGO_POLICY_DOC="$(printf '%s\n' "${MONGO_EXPORTER_RENDER}" | awk '
  /^---$/ { if (doc ~ /\nkind: NetworkPolicy\n/ && doc ~ /name: lari-mongodb\n/) { printf "%s", doc } doc = ""; next }
  { doc = doc $0 "\n" }')"
assert_contains "${MONGO_POLICY_DOC}" 'app.kubernetes.io/component: mongodb-exporter' 'the MongoDB policy admits the exporter'
for invalid in \
  'observability.exporters.mongodb.enabled=true' \
  'observability.stack.enabled=true,observability.exporters.mongodb.enabled=true,observability.exporters.mongodb.image.tag=' \
  'observability.stack.enabled=true,observability.exporters.mongodb.enabled=true,observability.exporters.mongodb.image.tag=latest' \
  'observability.stack.enabled=true,observability.exporters.mongodb.enabled=true,mongodb.enabled=false'; do
  if helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y --set "${invalid}" >/dev/null 2>&1; then
    echo "Error: invalid MongoDB exporter values must fail rendering: ${invalid}" >&2
    exit 1
  fi
done

# ServiceMonitor: only with the CRD or an explicit flag.
SM_VALUES=(--set api.config.observability.enabled=true --set api.config.observability.scrape.enabled=true --set observability.serviceMonitor.enabled=true)
if helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y "${SM_VALUES[@]}" >/dev/null 2>&1; then
  echo "Error: a ServiceMonitor without the CRD or forceRender must fail rendering." >&2
  exit 1
fi
SM_RENDER="$(helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y "${SM_VALUES[@]}" --api-versions monitoring.coreos.com/v1)"
assert_contains "${SM_RENDER}" 'kind: ServiceMonitor' 'ServiceMonitor with the CRD present'
assert_contains "${SM_RENDER}" 'port: metrics' 'ServiceMonitor scrapes the metrics port'
assert_contains "${SM_RENDER}" 'containerPort: 9464' 'the API listens on the default scrape port for a ServiceMonitor'
SM_FORCED="$(helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y "${SM_VALUES[@]}" --set observability.serviceMonitor.forceRender=true)"
assert_contains "${SM_FORCED}" 'kind: ServiceMonitor' 'ServiceMonitor with forceRender'

# Invalid telemetry values fail rendering.
for invalid in \
  'api.config.observability.enabled=true,api.config.observability.loki.labels={service_name,tenant_id}' \
  'api.config.observability.enabled=true,api.config.observability.loki.labels={run_id}' \
  'api.config.observability.enabled=true,api.config.observability.traces.samplingRatio=2' \
  'api.config.observability.enabled=true,api.config.observability.otlp.protocol=thrift' \
  'api.config.observability.enabled=true,api.config.observability.logLevel=Loud' \
  'api.config.observability.enabled=true,api.config.observability.loki.url=http://user:pass@loki:3100' \
  'api.config.observability.enabled=true,api.config.observability.otlp.endpoint=http://user:pass@collector:4317' \
  'api.config.observability.enabled=true,api.config.observability.otlp.headersSecretRef.name=only-a-name' \
  'observability.serviceMonitor.enabled=true,observability.serviceMonitor.forceRender=true'; do
  if helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y --set "${invalid}" >/dev/null 2>&1; then
    echo "Error: invalid observability values must fail rendering: ${invalid}" >&2
    exit 1
  fi
done

# Every container (init containers included) has requests and limits in the default render, the examples and the small profile.
assert_all_containers_have_resources() {
  local render="$1" label="$2" problems
  problems="$(printf '%s\n' "${render}" | awk '
    function check() { if (cname != "" && !(req && lim)) { printf "%s %s: container %s\n", kind, name, cname } cname = "" }
    /^---$/ { check(); incont = 0; kind = ""; name = "" ; next }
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
    END { check() }')"
  if [[ -n "${problems}" ]]; then
    echo "Error: containers without resource requests and limits (${label}):" >&2
    printf '%s\n' "${problems}" >&2
    exit 1
  fi
}
assert_all_containers_have_resources "${DEFAULT_OBS_RENDER}" 'defaults'
assert_all_containers_have_resources "${OBS_STACK_RENDER}" 'observability example'
SMALL_RENDER="$(render_example "${EXAMPLES}/small.yaml" --set api.image.tag=x --set web.image.tag=y)"
assert_all_containers_have_resources "${SMALL_RENDER}" 'small example'
assert_contains "${SMALL_RENDER}" 'memory: 512Mi' 'small profile API limit'
SMALL_OBS_RENDER="$(render_example "${EXAMPLES}/small.yaml" --set api.image.tag=x --set web.image.tag=y -f "${EXAMPLES}/observability.yaml")"
assert_all_containers_have_resources "${SMALL_OBS_RENDER}" 'small profile with observability'

# Storage layout and the workspace volume: the workspace has its own volume and path, apart from the storage root.
WORKSPACE_RENDER="$(helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y)"
assert_contains "${WORKSPACE_RENDER}" 'STORAGE_LOCAL_ROOT_PATH: "/var/lib/lari/storage"' 'default storage root'
assert_contains "${WORKSPACE_RENDER}" 'Agent__WorkspaceDirectory: "/var/lib/lari/workspace"' 'default workspace path is not inside the storage root'
assert_contains "${WORKSPACE_RENDER}" 'Modules__storage__TenantPrefix: "auto"' 'default tenant prefix mode'
assert_contains "${WORKSPACE_RENDER}" 'name: lari-api-workspace' 'default workspace claim'
assert_contains "${WORKSPACE_RENDER}" 'mountPath: "/var/lib/lari/workspace"' 'workspace volume mount'
assert_absent "${WORKSPACE_RENDER}" '__BasePath' 'no BasePath is rendered while none is set'
if helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y \
  --set api.config.workspacePath=/var/lib/lari/storage/workspace >/dev/null 2>&1; then
  echo "Error: a workspacePath inside storageRootPath must fail rendering." >&2
  exit 1
fi
if helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y \
  --set api.config.workspacePath=/var/lib/lari >/dev/null 2>&1; then
  echo "Error: a workspacePath that contains storageRootPath must fail rendering." >&2
  exit 1
fi
if helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y \
  --set api.config.workspacePath=relative/workspace >/dev/null 2>&1; then
  echo "Error: a relative workspacePath must fail rendering." >&2
  exit 1
fi
for bad_base_path in '../x' '/x' 'a//b' 'a/./b' 'a b' 'x/'; do
  if helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y \
    --set-string "api.config.storage.basePath.aws-s3=${bad_base_path}" >/dev/null 2>&1; then
    echo "Error: an invalid storage basePath must fail rendering: ${bad_base_path}" >&2
    exit 1
  fi
done
if helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y \
  --set-string api.config.storage.tenantPrefix=sometimes >/dev/null 2>&1; then
  echo "Error: an invalid storage tenantPrefix must fail rendering." >&2
  exit 1
fi
BASE_PATH_RENDER="$(helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y \
  --set-string api.config.storage.basePath.aws-s3=lari/prod --set-string api.config.storage.tenantPrefix=true \
  --set-string api.config.storage.ignoreExistingObjects.aws-s3=true)"
assert_contains "${BASE_PATH_RENDER}" 'Modules__storage__aws-s3__BasePath: "lari/prod"' 'storage basePath'
assert_contains "${BASE_PATH_RENDER}" 'Modules__storage__TenantPrefix: "true"' 'explicit tenant prefix'
assert_contains "${BASE_PATH_RENDER}" 'Modules__storage__aws-s3__IgnoreExistingObjects: "true"' 'ignoreExistingObjects acknowledgement'
EXISTING_CLAIM_RENDER="$(helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y \
  --set api.workspace.persistence.existingClaim=shared-workspace)"
assert_contains "${EXISTING_CLAIM_RENDER}" 'claimName: shared-workspace' 'workspace existingClaim is mounted'
assert_absent "${EXISTING_CLAIM_RENDER}" 'name: lari-api-workspace' 'existingClaim renders no workspace PVC'
EPHEMERAL_WORKSPACE_RENDER="$(helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y \
  --set api.workspace.persistence.enabled=false)"
assert_absent "${EPHEMERAL_WORKSPACE_RENDER}" 'name: lari-api-workspace' 'no workspace PVC without persistence'
workspace_volume="$(awk '/^        - name: workspace$/ { found = 1; next } found { print; exit }' <<<"${EPHEMERAL_WORKSPACE_RENDER}")"
assert_contains "${workspace_volume}" 'emptyDir: {}' 'workspace is an emptyDir without persistence'


# Consumer extension keys: each one is absent from the default render and renders as set (api.strategy, api.tmp and api.workspace size
# limits, tpl on extraEnvFrom, extraVolumes and podAnnotations, api.secrets.injectAllKeys with allowedKeys).
DEFAULT_EXT_RENDER="$(helm template lari "${CHART}" --set api.image.tag=x --set web.image.tag=y)"
default_ext_api="$(read_deployment <(printf '%s\n' "${DEFAULT_EXT_RENDER}") api)"
assert_contains "${default_ext_api}" $'  strategy:\n    type: Recreate\n    rollingUpdate: null' 'a ReadWriteOnce volume replaces the API pod instead of rolling it'
assert_contains "${default_ext_api}" 'sizeLimit: 64Mi' 'default /tmp emptyDir keeps its 64Mi limit'
assert_contains "${default_ext_api}" '- secretRef:' 'default API injects the whole Secret'
assert_absent "${default_ext_api}" '- name: LARI_ENCRYPTION_KEY' 'default API Deployment has no explicit encryption key reference'
EXT_RENDER_FILE="${HELM_TMP}/extension-keys-render.yaml"
cat >"${HELM_TMP}/extension-keys-values.yaml" <<'VALUES'
api:
  image:
    tag: x
  strategy:
    type: Recreate
  tmp:
    sizeLimit: 128Mi
  workspace:
    sizeLimit: 1Gi
    persistence:
      enabled: false
  extraEnvFrom:
    - configMapRef:
        name: '{{ .Release.Name }}-extra-config'
  extraVolumes:
    - name: extra-ca
      configMap:
        name: '{{ .Release.Name }}-extra-ca'
  podAnnotations:
    checksum/extra-config: '{{ "settings" | sha256sum }}'
  secrets:
    injectAllKeys: false
    allowedKeys:
      - Modules__openrouter__ApiKey
      - Modules__google-gemini__ApiKey
web:
  image:
    tag: y
VALUES
helm template my-rel "${CHART}" --values "${HELM_TMP}/extension-keys-values.yaml" >"${EXT_RENDER_FILE}"
ext_api="$(read_deployment "${EXT_RENDER_FILE}" api)"
assert_contains "${ext_api}" $'  strategy:\n    type: Recreate' 'api.strategy renders under spec.strategy'
assert_contains "${ext_api}" $'name: tmp\n          emptyDir:\n            sizeLimit: 128Mi' 'api.tmp.sizeLimit is rendered'
assert_contains "${ext_api}" $'name: workspace\n          emptyDir:\n            sizeLimit: 1Gi' 'api.workspace.sizeLimit is rendered on the emptyDir workspace'
assert_contains "${ext_api}" 'my-rel-extra-config' 'api.extraEnvFrom is rendered through tpl'
assert_contains "${ext_api}" 'my-rel-extra-ca' 'api.extraVolumes is rendered through tpl'
assert_contains "${ext_api}" "$(printf 'settings' | sha256sum | cut -d' ' -f1)" 'api.podAnnotations is rendered through tpl'
assert_absent "${ext_api}" '- secretRef:' 'injectAllKeys=false drops the whole-Secret envFrom'
assert_contains "${ext_api}" $'- name: LARI_ENCRYPTION_KEY\n              valueFrom:\n                secretKeyRef:\n                  name: my-rel-api-secrets\n                  key: LARI_ENCRYPTION_KEY' 'injectAllKeys=false still injects the encryption key'
assert_contains "${ext_api}" $'- name: "Modules__google-gemini__ApiKey"\n              valueFrom:\n                secretKeyRef:\n                  name: my-rel-api-secrets\n                  key: "Modules__google-gemini__ApiKey"\n                  optional: true' 'allowedKeys are injected as optional secretKeyRef'
assert_contains "${ext_api}" 'name: "Modules__openrouter__ApiKey"' 'every allowed key is injected'
for invalid in \
  'api.secrets.injectAllKeys=false,api.secrets.allowedKeys={LARI_ENCRYPTION_KEY}' \
  'api.secrets.injectAllKeys=false,api.secrets.allowedKeys={Same__Name},api.extraEnv[0].name=Same__Name,api.extraEnv[0].value=v'; do
  if helm template lari "${CHART}" --values "${OSS_VALUES}" --set "${invalid}" >/dev/null 2>&1; then
    echo "Error: invalid api.secrets.allowedKeys must fail rendering: ${invalid}" >&2
    exit 1
  fi
done
# helm upgrade --is-upgrade with no cluster: lookup finds no Secret, as after the Secret was deleted or renamed.
assert_contains "$(helm template lari "${CHART}" --is-upgrade --values "${EXAMPLES}/defaults.yaml" 2>&1 || true)" 'refusing to upgrade' 'an upgrade without the stored key must not generate one'
helm template lari "${CHART}" --is-upgrade --values "${EXAMPLES}/defaults.yaml" --set api.secrets.encryptionKey=synthetic-key-for-render-checks-only-000 >/dev/null
helm template lari "${CHART}" --is-upgrade --values "${EXAMPLES}/defaults.yaml" --set api.secrets.allowKeyRegeneration=true >/dev/null

printf 'L4ri app chart validation passed: standalone resources=%s; generic consumer resources=%s; API-only mode, resource counts, ingress validation, Secret boundary, and provider configuration guards passed.\n' \
  "$(grep -c '^kind:' "${OSS_RENDER}" || true)" \
  "$(grep -c '^kind:' "${CONSUMER_RENDER}" || true)"

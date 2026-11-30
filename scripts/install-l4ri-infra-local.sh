#!/usr/bin/env bash
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/.." && pwd)"
CHART_SOURCE="${REPO_ROOT}/helm/l4ri-infra"
KUBECONFIG_PATH=""
KUBE_CONTEXT=""
NAMESPACE="l4ri-local"
PROFILE=""
TEMP_ROOT=""
TEMP_CHART=""
TEMP_PARENT=""

usage() {
  cat <<'USAGE'
Install the generic L4ri OSS infrastructure into an existing Kubernetes context.

Usage:
  bash scripts/install-l4ri-infra-local.sh --kubeconfig FILE --context NAME --profile local

Required:
  --kubeconfig FILE   Explicit kubeconfig file; KUBECONFIG/default config is not used.
  --context NAME      Exact context name present in that file.
  --profile PROFILE   'local' installs the disposable generic services; 'empty' installs no services.

Optional:
  --namespace NAME    Target namespace (default: l4ri-local; system/default namespaces are rejected).
  -h, --help          Show this help.

This command never creates or deletes a Kubernetes cluster and never uninstalls a release.
The 'local' profile uses synthetic credentials and is only for a disposable development cluster.
USAGE
}

fail() {
  echo "Error: $*" >&2
  exit 2
}

while (($# > 0)); do
  case "$1" in
    --kubeconfig)
      (($# >= 2)) || fail "--kubeconfig requires a file path."
      KUBECONFIG_PATH="$2"
      shift 2
      ;;
    --context)
      (($# >= 2)) || fail "--context requires a context name."
      KUBE_CONTEXT="$2"
      shift 2
      ;;
    --profile)
      (($# >= 2)) || fail "--profile requires 'local' or 'empty'."
      PROFILE="$2"
      shift 2
      ;;
    --namespace)
      (($# >= 2)) || fail "--namespace requires a namespace name."
      NAMESPACE="$2"
      shift 2
      ;;
    -h|--help)
      usage
      exit 0
      ;;
    *)
      fail "unknown argument '$1'."
      ;;
  esac
done

[[ -n "${KUBECONFIG_PATH}" ]] || fail "pass --kubeconfig explicitly."
[[ -n "${KUBE_CONTEXT}" ]] || fail "pass --context explicitly."
[[ -f "${KUBECONFIG_PATH}" && -r "${KUBECONFIG_PATH}" ]] || fail "kubeconfig file is missing or unreadable."
[[ "${PROFILE}" == "local" || "${PROFILE}" == "empty" ]] || fail "profile must be 'local' or 'empty'."
[[ "${NAMESPACE}" =~ ^[a-z0-9]([-a-z0-9]*[a-z0-9])?$ && ${#NAMESPACE} -le 63 ]] || fail "namespace must be a valid Kubernetes DNS label."
case "${NAMESPACE}" in
  default|kube-system|kube-public|kube-node-lease)
    fail "refusing to install into the shared '${NAMESPACE}' namespace."
    ;;
esac

for required in helm kubectl; do
  command -v "${required}" >/dev/null 2>&1 || fail "${required} is required."
done

contexts="$(kubectl --kubeconfig "${KUBECONFIG_PATH}" config get-contexts --output name)"
grep -Fxq -- "${KUBE_CONTEXT}" <<<"${contexts}" || fail "context '${KUBE_CONTEXT}' is not present in the supplied kubeconfig."

TEMP_PARENT="$(cd -- "${TMPDIR:-/tmp}" && pwd -P)"
TEMP_ROOT="$(mktemp -d "${TEMP_PARENT}/l4ri-infra-local.XXXXXX")"
TEMP_CHART="${TEMP_ROOT}/chart"
mkdir -p "${TEMP_CHART}"

cleanup() {
  status=$?
  set +e
  if [[ -n "${TEMP_ROOT}" \
    && -d "${TEMP_ROOT}" \
    && "${TEMP_ROOT%/*}" == "${TEMP_PARENT}" \
    && "${TEMP_ROOT##*/}" == l4ri-infra-local.* ]]; then
    rm -rf -- "${TEMP_ROOT}"
  else
    echo "Warning: refusing to remove unexpected temporary path '${TEMP_ROOT}'." >&2
  fi
  exit "${status}"
}
trap cleanup EXIT

# Build the dependency directory in a private temp copy so install/validation never writes
# ignored .tgz files into the shared source checkout.
cp -- "${CHART_SOURCE}/Chart.yaml" "${CHART_SOURCE}/Chart.lock" "${CHART_SOURCE}/values.yaml" "${TEMP_CHART}/"
cp -R -- "${CHART_SOURCE}/templates" "${TEMP_CHART}/templates"
mkdir -p "${TEMP_CHART}/charts"

export HELM_CONFIG_HOME="${TEMP_ROOT}/helm-config"
export HELM_CACHE_HOME="${TEMP_ROOT}/helm-cache"
export HELM_DATA_HOME="${TEMP_ROOT}/helm-data"
mkdir -p "${HELM_CONFIG_HOME}" "${HELM_CACHE_HOME}" "${HELM_DATA_HOME}"

helm repo add qdrant https://qdrant.github.io/qdrant-helm --force-update >/dev/null
helm repo add neo4j https://helm.neo4j.com/neo4j --force-update >/dev/null
helm dependency build "${TEMP_CHART}" --skip-refresh

values_args=(--values "${TEMP_CHART}/values.yaml")
if [[ "${PROFILE}" == "local" ]]; then
  cp -- "${CHART_SOURCE}/values-local.yaml" "${TEMP_CHART}/values-local.yaml"
  cat >"${TEMP_CHART}/namespace-overrides.yaml" <<VALUES
neo4j:
  config:
    server.default_advertised_address: "l4ri-neo4j.${NAMESPACE}.svc.cluster.local"
    server.bolt.advertised_address: "l4ri-neo4j.${NAMESPACE}.svc.cluster.local:7687"
VALUES
  values_args+=(--values "${TEMP_CHART}/values-local.yaml" --values "${TEMP_CHART}/namespace-overrides.yaml")
fi

echo "Installing generic L4ri infrastructure: profile=${PROFILE}, namespace=${NAMESPACE}, context=${KUBE_CONTEXT}."
helm upgrade --install l4ri-infra "${TEMP_CHART}" \
  "${values_args[@]}" \
  --namespace "${NAMESPACE}" \
  --create-namespace \
  --kubeconfig "${KUBECONFIG_PATH}" \
  --kube-context "${KUBE_CONTEXT}" \
  --wait \
  --timeout 15m

echo "L4ri infrastructure release 'l4ri-infra' is ready in namespace '${NAMESPACE}'."
if [[ "${PROFILE}" == "local" ]]; then
  echo "Redis requires a generated password. Read it from the Secret (do not store it in a file):"
  echo "  kubectl --kubeconfig '${KUBECONFIG_PATH}' --context '${KUBE_CONTEXT}' -n '${NAMESPACE}' get secret l4ri-redis-auth -o jsonpath='{.data.password}' | base64 -d"
  echo "A client connects with: l4ri-redis.${NAMESPACE}.svc.cluster.local:6379,password=<value>"
fi

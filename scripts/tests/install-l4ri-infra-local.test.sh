#!/usr/bin/env bash
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/../.." && pwd)"
INSTALLER="${REPO_ROOT}/scripts/install-l4ri-infra-local.sh"
TEST_PARENT="$(cd -- "${TMPDIR:-/tmp}" && pwd -P)"
TEST_ROOT="$(mktemp -d "${TEST_PARENT}/l4ri-installer-tests.XXXXXX")"
FAKE_BIN="${TEST_ROOT}/bin"
SCRIPT_TMP_ROOT="${TEST_ROOT}/script-tmp"
COMMAND_LOG="${TEST_ROOT}/commands.log"
KUBECONFIG_FILE="${TEST_ROOT}/sentinel.kubeconfig"
OUTPUT_FILE="${TEST_ROOT}/installer-output.txt"
SYSTEM_CP="$(command -v cp)"
SYSTEM_MKDIR="$(command -v mkdir)"
SYSTEM_MKTEMP="$(command -v mktemp)"
SYSTEM_RM="$(command -v rm)"

cleanup() {
  local status=$?
  set +e
  if [[ -n "${TEST_ROOT}" \
    && -d "${TEST_ROOT}" \
    && "${TEST_ROOT%/*}" == "${TEST_PARENT}" \
    && "${TEST_ROOT##*/}" == l4ri-installer-tests.* ]]; then
    "${SYSTEM_RM}" -rf -- "${TEST_ROOT}"
  else
    echo "Refusing to remove unexpected installer test directory '${TEST_ROOT}'." >&2
  fi
  exit "${status}"
}
trap cleanup EXIT

fail() {
  echo "FAIL: $*" >&2
  if [[ -f "${OUTPUT_FILE}" ]]; then
    cat "${OUTPUT_FILE}" >&2
  fi
  exit 1
}

assert_log_contains() {
  local expected="$1"
  local description="$2"
  grep -Fq -- "${expected}" "${COMMAND_LOG}" || fail "${description} was not passed to the mocked CLI."
  printf '[ok] %s\n' "${description}"
}

mkdir -p "${FAKE_BIN}" "${SCRIPT_TMP_ROOT}"
: >"${COMMAND_LOG}"
printf 'sentinel kubeconfig; must remain unchanged\n' >"${KUBECONFIG_FILE}"
cp -- "${KUBECONFIG_FILE}" "${TEST_ROOT}/sentinel.before"

cat >"${FAKE_BIN}/kubectl" <<'MOCK'
#!/usr/bin/env bash
set -Eeuo pipefail
printf 'kubectl\t%s\n' "$*" >>"${COMMAND_LOG}"
if [[ "$#" -eq 6 \
  && "$1" == "--kubeconfig" \
  && "$3" == "config" \
  && "$4" == "get-contexts" \
  && "$5" == "--output" \
  && "$6" == "name" ]]; then
  printf '%s\n' "${FAKE_CONTEXTS:-l4ri-test}"
  exit 0
fi
exit 97
MOCK

cat >"${FAKE_BIN}/helm" <<'MOCK'
#!/usr/bin/env bash
set -Eeuo pipefail
printf 'helm' >>"${COMMAND_LOG}"
for argument in "$@"; do
  printf '\t%s' "${argument}" >>"${COMMAND_LOG}"
done
printf '\n' >>"${COMMAND_LOG}"
case "${1:-}:${2:-}" in
  repo:add|dependency:build|upgrade:--install) ;;
  *) exit 97 ;;
esac
MOCK

cat >"${FAKE_BIN}/deny-host-command" <<'MOCK'
#!/usr/bin/env bash
set -Eeuo pipefail
command_name="${0##*/}"
printf '%s\t%s\n' "${command_name}" "$*" >>"${COMMAND_LOG}"
echo "Blocked host command in installer boundary test: ${command_name}" >&2
exit 97
MOCK

for command_name in docker k3d sudo systemctl service curl; do
  ln -s deny-host-command "${FAKE_BIN}/${command_name}"
done

cat >"${FAKE_BIN}/mktemp" <<'MOCK'
#!/usr/bin/env bash
set -Eeuo pipefail
template=''
for argument in "$@"; do template="${argument}"; done
[[ "${template}" == "${SCRIPT_TMP_ROOT}"/l4ri-infra-local.XXXXXX ]] || {
  echo "Blocked unexpected temporary directory template: ${template}" >&2
  exit 97
}
exec "${SYSTEM_MKTEMP}" "$@"
MOCK

cat >"${FAKE_BIN}/mkdir" <<'MOCK'
#!/usr/bin/env bash
set -Eeuo pipefail
for argument in "$@"; do
  case "${argument}" in
    -*) ;;
    "${SCRIPT_TMP_ROOT}"/l4ri-infra-local.*) ;;
    *) echo "Blocked unexpected mkdir path: ${argument}" >&2; exit 97 ;;
  esac
done
exec "${SYSTEM_MKDIR}" "$@"
MOCK

cat >"${FAKE_BIN}/cp" <<'MOCK'
#!/usr/bin/env bash
set -Eeuo pipefail
destination=''
for argument in "$@"; do destination="${argument}"; done
case "${destination}" in
  "${SCRIPT_TMP_ROOT}"/l4ri-infra-local.*/chart/) ;;
  "${SCRIPT_TMP_ROOT}"/l4ri-infra-local.*/chart/templates) ;;
  "${SCRIPT_TMP_ROOT}"/l4ri-infra-local.*/chart/values-local.yaml) ;;
  *) echo "Blocked unexpected copy destination: ${destination}" >&2; exit 97 ;;
esac
exec "${SYSTEM_CP}" "$@"
MOCK

cat >"${FAKE_BIN}/rm" <<'MOCK'
#!/usr/bin/env bash
set -Eeuo pipefail
printf 'rm' >>"${COMMAND_LOG}"
for argument in "$@"; do printf '\t%s' "${argument}" >>"${COMMAND_LOG}"; done
printf '\n' >>"${COMMAND_LOG}"
[[ "$#" -eq 3 \
  && "$1" == "-rf" \
  && "$2" == "--" \
  && "${3%/*}" == "${SCRIPT_TMP_ROOT}" \
  && "${3##*/}" == l4ri-infra-local.* ]] || {
  echo "Blocked unexpected recursive removal in installer boundary test." >&2
  exit 97
}
exec "${SYSTEM_RM}" "$@"
MOCK

for utility in bash cat cmp dirname find grep; do
  ln -s "$(command -v "${utility}")" "${FAKE_BIN}/${utility}"
done
chmod +x "${FAKE_BIN}/kubectl" "${FAKE_BIN}/helm" "${FAKE_BIN}/deny-host-command" \
  "${FAKE_BIN}/mktemp" "${FAKE_BIN}/mkdir" "${FAKE_BIN}/cp" "${FAKE_BIN}/rm"
export COMMAND_LOG FAKE_CONTEXTS="l4ri-test" SCRIPT_TMP_ROOT SYSTEM_CP SYSTEM_MKDIR SYSTEM_MKTEMP SYSTEM_RM
# Keep the platform utility path available across Linux and Git Bash. Dangerous
# host-facing commands still resolve to the explicit deny mocks above.
export PATH="${FAKE_BIN}:/usr/bin"
export TMPDIR="${SCRIPT_TMP_ROOT}"

for namespace in default kube-system kube-public kube-node-lease; do
  : >"${COMMAND_LOG}"
  if bash "${INSTALLER}" \
    --kubeconfig "${KUBECONFIG_FILE}" \
    --context l4ri-test \
    --namespace "${namespace}" \
    --profile empty >"${OUTPUT_FILE}" 2>&1; then
    fail "shared namespace '${namespace}' was accepted."
  fi
  grep -Fq "refusing to install into the shared '${namespace}' namespace" "${OUTPUT_FILE}" \
    || fail "shared namespace '${namespace}' did not produce the expected error."
  [[ ! -s "${COMMAND_LOG}" ]] || fail "a CLI ran before shared namespace '${namespace}' was rejected."
done
printf '[ok] shared namespaces are rejected before contacting Kubernetes or Helm\n'

: >"${COMMAND_LOG}"
export FAKE_CONTEXTS="another-context"
if bash "${INSTALLER}" \
  --kubeconfig "${KUBECONFIG_FILE}" \
  --context l4ri-test \
  --namespace l4ri-mock \
  --profile empty >"${OUTPUT_FILE}" 2>&1; then
  fail 'a context missing from the supplied kubeconfig was accepted.'
fi
grep -Fq "context 'l4ri-test' is not present" "${OUTPUT_FILE}" \
  || fail 'a missing context did not produce the expected error.'
if grep -q '^helm[[:space:]]' "${COMMAND_LOG}"; then
  fail 'Helm ran after context validation failed.'
fi
printf '[ok] a missing explicit context is rejected before Helm runs\n'

: >"${COMMAND_LOG}"
export FAKE_CONTEXTS="l4ri-test"
bash "${INSTALLER}" \
  --kubeconfig "${KUBECONFIG_FILE}" \
  --context l4ri-test \
  --namespace l4ri-mock \
  --profile local >"${OUTPUT_FILE}" 2>&1 \
  || fail 'the installer failed with mocked Helm and kubectl.'

assert_log_contains $'helm\trepo\tadd\tqdrant' 'temporary Helm repository configuration'
assert_log_contains $'helm\trepo\tadd\tneo4j' 'temporary Neo4j Helm repository configuration'
if grep -Fiq bitnami "${COMMAND_LOG}"; then
  fail 'the installer still configures a Bitnami Helm repository.'
fi
assert_log_contains $'helm\tdependency\tbuild' 'dependency build from the temporary chart copy'
assert_log_contains $'helm\tupgrade\t--install\tl4ri-infra' 'the dedicated OSS release name'
assert_log_contains $'\t--namespace\tl4ri-mock' 'the requested namespace'
assert_log_contains $'\t--kubeconfig\t'"${KUBECONFIG_FILE}" 'the explicit kubeconfig'
assert_log_contains $'\t--kube-context\tl4ri-test' 'the requested Kubernetes context'
assert_log_contains 'values-local.yaml' 'the selected local profile values'
# The local profile's Redis password is generated by the chart: the installer points at the Secret and never prints a value.
grep -Fq 'get secret l4ri-redis-auth' "${OUTPUT_FILE}" || fail 'the installer does not say how to read the generated Redis password from its Secret.'
grep -Fq 'l4ri-redis.l4ri-mock.svc.cluster.local:6379,password=<value>' "${OUTPUT_FILE}" || fail 'the installer does not print the Redis client connection form.'
if grep -Eq 'redis.*password=[A-Za-z0-9]{8,}' "${OUTPUT_FILE}"; then
  fail 'the installer printed a Redis password value.'
fi
printf '[ok] the installer points at the Redis Secret and prints no password\n'

if grep -Eiq '^(helm|kubectl)[[:space:]]+(uninstall|delete)|^(docker|k3d)[[:space:]]' "${COMMAND_LOG}"; then
  fail 'the installer attempted a release, cluster, or container removal/operation outside Helm install.'
fi
cmp -s "${KUBECONFIG_FILE}" "${TEST_ROOT}/sentinel.before" \
  || fail 'the supplied kubeconfig sentinel changed.'
[[ -z "$(find "${SCRIPT_TMP_ROOT}" -mindepth 1 -maxdepth 1 -type d -print -quit)" ]] \
  || fail 'the installer left a temporary chart directory behind.'
printf '[ok] kubeconfig sentinel is unchanged; temporary chart dependencies were cleaned up\n'
echo 'L4ri infrastructure installer boundary tests passed.'

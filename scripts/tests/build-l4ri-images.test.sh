#!/usr/bin/env bash
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
REPO_ROOT="$(cd -- "${SCRIPT_DIR}/.." && pwd)"
TEST_PARENT="$(cd -- "${TMPDIR:-/tmp}" && pwd -P)"
TEST_ROOT="$(mktemp -d "${TEST_PARENT}/l4ri-image-builder-test.XXXXXX")"
FAKE_BIN="${TEST_ROOT}/bin"
COMMAND_LOG="${TEST_ROOT}/commands.log"
PROVENANCE_FILE="${TEST_ROOT}/provenance.json"
TEST_IMAGE_TAG=builder-contract
SYSTEM_RM="$(command -v rm)"

cleanup() {
  local status=$?
  set +e
  if [[ -n "${TEST_ROOT}" \
      && -d "${TEST_ROOT}" \
      && "${TEST_ROOT%/*}" == "${TEST_PARENT}" \
      && "${TEST_ROOT##*/}" == l4ri-image-builder-test.* ]]; then
    "${SYSTEM_RM}" -rf -- "${TEST_ROOT}"
  else
    echo "Refusing to remove unexpected OSS image-builder fixture '${TEST_ROOT}'." >&2
  fi
  exit "${status}"
}
trap cleanup EXIT

fail() {
  echo "FAIL: $*" >&2
  if [[ -f "${COMMAND_LOG}" ]]; then
    cat "${COMMAND_LOG}" >&2
  fi
  exit 1
}

mkdir -p "${FAKE_BIN}"
: >"${COMMAND_LOG}"

cat >"${FAKE_BIN}/docker" <<'MOCK'
#!/usr/bin/env bash
set -Eeuo pipefail
printf 'docker\t%s\n' "$*" >>"${COMMAND_LOG}"
case "${1:-}:${2:-}" in
  build:*)
    context="${!#}"
    [[ "${context}" == "${L4RI_REPOSITORY_ROOT}" ]] || {
      echo "Docker build context escaped the OSS checkout: ${context}" >&2
      exit 97
    }
    for argument in "$@"; do
      case "${argument}" in
        /*)
          [[ "${argument}" == "${L4RI_REPOSITORY_ROOT}" || "${argument}" == "${L4RI_REPOSITORY_ROOT}/"* ]] || {
            echo "Absolute path outside the OSS checkout in the builder arguments: ${argument}" >&2
            exit 97
          }
          ;;
      esac
    done
    [[ "$*" == *"--label org.opencontainers.image.revision="* ]] || exit 97
    [[ "$*" == *"--label io.l4ri.oss.image-tag=${L4RI_IMAGE_TAG}"* ]] || exit 97
    case "$*" in
      *"Lari/Lari.AI.Api/Dockerfile"*) printf 'api-build\n' >>"${COMMAND_LOG}" ;;
      *"frontend/apps/oss-web/Dockerfile"*) printf 'web-build\n' >>"${COMMAND_LOG}" ;;
      *) echo "Unexpected Dockerfile in OSS build: $*" >&2; exit 97 ;;
    esac
    ;;
  image:inspect)
    [[ "$#" -eq 5 && "$3" == --format && "$4" == '{{.Id}}' ]] || exit 97
    image="${@: -1}"
    case "${image}" in
      "lari-api:${L4RI_IMAGE_TAG}") printf 'sha256:api-fixture\n' ;;
      "lari-oss-web:${L4RI_IMAGE_TAG}") printf 'sha256:web-fixture\n' ;;
      *) echo "Unexpected image inspected by OSS builder: ${image}" >&2; exit 97 ;;
    esac
    ;;
  *)
    echo "Unexpected Docker operation in OSS builder test: $*" >&2
    exit 97
    ;;
esac
MOCK
chmod +x "${FAKE_BIN}/docker"

L4RI_REPOSITORY_ROOT="${REPO_ROOT}" \
L4RI_IMAGE_TAG="${TEST_IMAGE_TAG}" \
L4RI_PROVENANCE_FILE="${PROVENANCE_FILE}" \
COMMAND_LOG="${COMMAND_LOG}" \
PATH="${FAKE_BIN}:/usr/bin:/bin" \
  bash "${REPO_ROOT}/scripts/build-l4ri-images.sh" >"${TEST_ROOT}/output.txt" 2>&1 || {
    cat "${TEST_ROOT}/output.txt" >&2
    fail 'the OSS image builder did not complete with mocked Docker.'
  }

[[ "$(grep -c '^api-build$' "${COMMAND_LOG}")" -eq 1 ]] || fail 'the OSS API image was not built exactly once.'
[[ "$(grep -c '^web-build$' "${COMMAND_LOG}")" -eq 1 ]] || fail 'the OSS web image was not built exactly once.'
[[ -f "${PROVENANCE_FILE}" ]] || fail 'the OSS build provenance file was not created.'
python3 - "${PROVENANCE_FILE}" "${TEST_IMAGE_TAG}" "${REPO_ROOT}" <<'PY'
import json
import sys
from pathlib import Path

record = json.loads(Path(sys.argv[1]).read_text(encoding="utf-8"))
if record.get("repository") != "Decolinow/l4ri-oss" or record.get("imageTag") != sys.argv[2]:
    raise SystemExit("OSS provenance does not identify the expected repository and tag")
if record.get("sourceCommit") != __import__("subprocess").check_output(
    ["git", "-C", sys.argv[3], "rev-parse", "HEAD"], text=True
).strip():
    raise SystemExit("OSS provenance source commit does not match this checkout")
if "sourceWorkingTreeDigest" not in record:
    raise SystemExit("OSS provenance omits its built working-tree identity")
images = record.get("images", [])
if {(item.get("component"), item.get("reference"), item.get("imageId")) for item in images} != {
    ("api", f"lari-api:{sys.argv[2]}", "sha256:api-fixture"),
    ("web", f"lari-oss-web:{sys.argv[2]}", "sha256:web-fixture"),
}:
    raise SystemExit("OSS provenance does not contain the two OSS image IDs")
PY

echo '[ok] the independent OSS image builder uses only the l4ri checkout and records both image IDs'

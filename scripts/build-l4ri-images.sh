#!/usr/bin/env bash

set -Eeuo pipefail

REPO_ROOT="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
source "${REPO_ROOT}/scripts/resolve-commit-image-tag.sh"

for required in docker git sha256sum python3 awk cut; do
  command -v "${required}" >/dev/null 2>&1 || {
    echo "Error: ${required} is required to build the OSS API and web images." >&2
    exit 1
  }
done

REQUESTED_TAG="${L4RI_IMAGE_TAG:-}"
IMAGE_TAG="$(resolve_commit_image_tag "${REPO_ROOT}" "${REQUESTED_TAG}")"
if [[ ! "${IMAGE_TAG}" =~ ^[A-Za-z0-9_][A-Za-z0-9_.-]{0,127}$ ]]; then
  echo "Error: the resolved image tag is not a valid Docker tag: '${IMAGE_TAG}'." >&2
  exit 2
fi

API_IMAGE="${L4RI_API_IMAGE_REPOSITORY:-lari-api}:${IMAGE_TAG}"
WEB_IMAGE="${L4RI_WEB_IMAGE_REPOSITORY:-lari-oss-web}:${IMAGE_TAG}"
SOURCE_COMMIT="$(git -C "${REPO_ROOT}" rev-parse HEAD)"
SOURCE_TREE_DIGEST="$(resolve_working_tree_digest "${REPO_ROOT}")"
WEB_PACKAGE_LOCK_SHA="$(sha256sum "${REPO_ROOT}/frontend/packages/web/package-lock.json" | cut -d ' ' -f1)"
WEB_HOST_LOCK_SHA="$(sha256sum "${REPO_ROOT}/frontend/apps/oss-web/package-lock.json" | cut -d ' ' -f1)"
API_LOCK_SHA="$(sha256sum "${REPO_ROOT}/Directory.Packages.props" | cut -d ' ' -f1)"
APP_CHART_VERSION="$(awk -F: '$1 == "version" { gsub(/[[:space:]\"]/, "", $2); print $2; exit }' "${REPO_ROOT}/helm/l4ri-app/Chart.yaml")"

echo "Building OSS API image ${API_IMAGE} from ${REPO_ROOT}..."
docker build \
  --label "org.opencontainers.image.source=https://github.com/Decolinow/l4ri-oss" \
  --label "org.opencontainers.image.revision=${SOURCE_COMMIT}" \
  --label "io.l4ri.oss.image-tag=${IMAGE_TAG}" \
  --label "io.l4ri.oss.directory-packages-sha256=${API_LOCK_SHA}" \
  --file "${REPO_ROOT}/Lari/Lari.AI.Api/Dockerfile" \
  --tag "${API_IMAGE}" \
  "${REPO_ROOT}"

echo "Building OSS web image ${WEB_IMAGE} from ${REPO_ROOT}..."
docker build \
  --label "org.opencontainers.image.source=https://github.com/Decolinow/l4ri-oss" \
  --label "org.opencontainers.image.revision=${SOURCE_COMMIT}" \
  --label "io.l4ri.oss.image-tag=${IMAGE_TAG}" \
  --label "io.l4ri.oss.web-package-lock-sha256=${WEB_PACKAGE_LOCK_SHA}" \
  --label "io.l4ri.oss.web-host-lock-sha256=${WEB_HOST_LOCK_SHA}" \
  --file "${REPO_ROOT}/frontend/apps/oss-web/Dockerfile" \
  --tag "${WEB_IMAGE}" \
  "${REPO_ROOT}"

API_IMAGE_ID="$(docker image inspect --format '{{.Id}}' "${API_IMAGE}")"
WEB_IMAGE_ID="$(docker image inspect --format '{{.Id}}' "${WEB_IMAGE}")"
PROVENANCE_DIR="${L4RI_PROVENANCE_DIR:-${XDG_CACHE_HOME:-${HOME}/.cache}/l4ri/provenance}"
PROVENANCE_FILE="${L4RI_PROVENANCE_FILE:-${PROVENANCE_DIR}/oss-${IMAGE_TAG}.json}"
mkdir -p "$(dirname -- "${PROVENANCE_FILE}")"
temporary="${PROVENANCE_FILE}.tmp.$$"
python3 - "${temporary}" "${SOURCE_COMMIT}" "${SOURCE_TREE_DIGEST}" "${IMAGE_TAG}" "${APP_CHART_VERSION}" \
  "${API_LOCK_SHA}" "${WEB_PACKAGE_LOCK_SHA}" "${WEB_HOST_LOCK_SHA}" \
  "${API_IMAGE}" "${API_IMAGE_ID}" "${WEB_IMAGE}" "${WEB_IMAGE_ID}" <<'PY'
import json
import sys
from pathlib import Path

(output, commit, tree_digest, tag, chart, api_lock, web_package_lock, web_host_lock,
 api_image, api_id, web_image, web_id) = sys.argv[1:]
record = {
    "schemaVersion": 1,
    "repository": "Decolinow/l4ri-oss",
    "sourceCommit": commit,
    "sourceWorkingTreeDigest": tree_digest or None,
    "imageTag": tag,
    "applicationChartVersion": chart,
    "lockfiles": {
        "Directory.Packages.props": api_lock,
        "frontend/packages/web/package-lock.json": web_package_lock,
        "frontend/apps/oss-web/package-lock.json": web_host_lock,
    },
    "images": [
        {"edition": "oss", "component": "api", "reference": api_image, "imageId": api_id},
        {"edition": "oss", "component": "web", "reference": web_image, "imageId": web_id},
    ],
}
Path(output).write_text(json.dumps(record, indent=2, sort_keys=True) + "\n", encoding="utf-8")
PY
if [[ -f "${PROVENANCE_FILE}" ]]; then
  if ! cmp -s "${temporary}" "${PROVENANCE_FILE}"; then
    rm -f -- "${temporary}"
    echo "Error: provenance already exists with different inputs or image IDs: ${PROVENANCE_FILE}" >&2
    exit 1
  fi
  rm -f -- "${temporary}"
else
  mv -- "${temporary}" "${PROVENANCE_FILE}"
fi

echo "OSS images built successfully with tag ${IMAGE_TAG}."
echo "API: ${API_IMAGE} (${API_IMAGE_ID})"
echo "Web: ${WEB_IMAGE} (${WEB_IMAGE_ID})"
echo "Build provenance: ${PROVENANCE_FILE}"

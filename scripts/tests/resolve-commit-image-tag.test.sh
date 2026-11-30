#!/usr/bin/env bash
set -Eeuo pipefail

SCRIPT_DIR="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)"
source "${SCRIPT_DIR}/../resolve-commit-image-tag.sh"

TMP_PARENT="${TMPDIR:-/tmp}"
TMP_ROOT="$(mktemp -d "${TMP_PARENT%/}/lari-image-tag-tests.XXXXXX")"
cleanup() {
    local status=$?
    set +e
    case "${TMP_ROOT}" in
        "${TMP_PARENT%/}"/lari-image-tag-tests.*) rm -rf -- "${TMP_ROOT}" ;;
        *) echo "Refusing to remove unexpected test directory '${TMP_ROOT}'." >&2 ;;
    esac
    exit "${status}"
}
trap cleanup EXIT

fail() {
    echo "FAIL: $*" >&2
    exit 1
}

assert_equal() {
    local expected="$1"
    local actual="$2"
    local label="$3"
    [[ "${actual}" == "${expected}" ]] || fail "${label}: expected '${expected}', got '${actual}'"
    printf '[ok] %s\n' "${label}"
}

assert_different() {
    local first="$1"
    local second="$2"
    local label="$3"
    [[ "${first}" != "${second}" ]] || fail "${label}: digest did not change"
    printf '[ok] %s\n' "${label}"
}

assert_dirty_tag() {
    local commit="$1"
    local tag="$2"
    local label="$3"
    [[ "${tag}" =~ ^${commit}-dirty-[0-9a-f]{12}$ ]] || fail "${label}: invalid tag '${tag}'"
    printf '[ok] %s\n' "${label}"
}

REPO="${TMP_ROOT}/repo"
mkdir -p "${REPO}"
git -C "${REPO}" init --quiet
git -C "${REPO}" config user.name "Lari Tag Test"
git -C "${REPO}" config user.email "lari-tag-test@example.test"
printf 'baseline\n' >"${REPO}/tracked.txt"
git -C "${REPO}" add tracked.txt
git -C "${REPO}" commit --quiet -m baseline
HEAD_SHA="$(git -C "${REPO}" rev-parse HEAD)"

assert_equal "explicit-build-tag" \
    "$(resolve_commit_image_tag "${TMP_ROOT}/does-not-exist" explicit-build-tag)" \
    "explicit tag bypasses repository lookup"
assert_equal "${HEAD_SHA}" "$(resolve_commit_image_tag "${REPO}")" "clean tree uses commit SHA"

printf 'baseline\r\n' >"${REPO}/tracked.txt"
assert_equal "${HEAD_SHA}" "$(resolve_commit_image_tag "${REPO}")" "CRLF-only checkout keeps clean tag"

printf 'tracked change one\n' >"${REPO}/tracked.txt"
TRACKED_TAG="$(resolve_commit_image_tag "${REPO}" 2>/dev/null)"
assert_dirty_tag "${HEAD_SHA}" "${TRACKED_TAG}" "unstaged tracked change receives dirty digest"
assert_equal "${TRACKED_TAG}" "$(resolve_commit_image_tag "${REPO}" 2>/dev/null)" "tracked digest is deterministic"

printf 'tracked change two\n' >"${REPO}/tracked.txt"
TRACKED_TAG_TWO="$(resolve_commit_image_tag "${REPO}" 2>/dev/null)"
assert_different "${TRACKED_TAG}" "${TRACKED_TAG_TWO}" "different tracked content changes tag"

git -C "${REPO}" checkout -- tracked.txt
printf 'untracked one\n' >"${REPO}/build-input.txt"
UNTRACKED_TAG="$(resolve_commit_image_tag "${REPO}" 2>/dev/null)"
assert_dirty_tag "${HEAD_SHA}" "${UNTRACKED_TAG}" "untracked build input receives dirty digest"
printf 'untracked two\n' >"${REPO}/build-input.txt"
UNTRACKED_TAG_TWO="$(resolve_commit_image_tag "${REPO}" 2>/dev/null)"
assert_different "${UNTRACKED_TAG}" "${UNTRACKED_TAG_TWO}" "different untracked content changes tag"

rm -- "${REPO}/build-input.txt"
printf 'staged change\n' >"${REPO}/tracked.txt"
git -C "${REPO}" add tracked.txt
STAGED_TAG="$(resolve_commit_image_tag "${REPO}" 2>/dev/null)"
assert_dirty_tag "${HEAD_SHA}" "${STAGED_TAG}" "staged tracked change receives dirty digest"

echo "Image tag resolver tests passed."

#!/usr/bin/env bash

# Shared by image build scripts. A clean tree uses its commit SHA; a dirty tree receives a
# deterministic suffix based on tracked changes and untracked, non-ignored files.
#
# Dirty is judged on content rather than bytes. This repository is checked out by Git for Windows
# with core.autocrlf=true and built from WSL, where that setting is not in effect; a plain Git status
# can report every CRLF file as modified. Carriage returns at end of line are ignored so a checkout
# that differs only by line endings keeps its clean commit tag.

resolve_commit_image_tag() {
    local repo_root="$1"
    local requested_tag="${2:-}"
    local commit_sha
    local dirty_digest

    if [ -n "${requested_tag}" ]; then
        printf '%s\n' "${requested_tag}"
        return 0
    fi

    commit_sha="$(git -C "${repo_root}" rev-parse HEAD 2>/dev/null)" || {
        echo "Error: could not resolve the Git commit for ${repo_root}." >&2
        exit 1
    }

    if ! [[ "${commit_sha}" =~ ^[0-9a-f]{40}$ ]]; then
        echo "Error: Git returned an invalid commit SHA: ${commit_sha}" >&2
        exit 1
    fi

    dirty_digest="$(resolve_working_tree_digest "${repo_root}")"
    if [ -n "${dirty_digest}" ]; then
        echo "Warning: building from a dirty working tree; tagging ${commit_sha}-dirty-${dirty_digest}." >&2
        echo "         Commit before building a release image — this tag is reproducible but is not a commit build." >&2
        printf '%s-dirty-%s\n' "${commit_sha}" "${dirty_digest}"
        return 0
    fi

    printf '%s\n' "${commit_sha}"
}

# Returns a short digest of the working tree content not represented by HEAD, or an empty string
# when clean. Staged and unstaged changes plus untracked non-ignored files are included.
resolve_working_tree_digest() {
    local repo_root="$1"
    local tracked_diff
    local untracked_files
    local digest

    tracked_diff="$(git -C "${repo_root}" diff HEAD --ignore-cr-at-eol 2>/dev/null)" || return 0
    untracked_files="$(git -C "${repo_root}" ls-files --others --exclude-standard 2>/dev/null)" || return 0

    if [ -z "${tracked_diff}" ] && [ -z "${untracked_files}" ]; then
        return 0
    fi

    digest="$(
        {
            printf '%s' "${tracked_diff}"
            git -C "${repo_root}" ls-files --others --exclude-standard -z 2>/dev/null \
                | xargs -0 -r git -C "${repo_root}" hash-object 2>/dev/null
        } | sha256sum | cut -c1-12
    )"

    printf '%s\n' "${digest}"
}

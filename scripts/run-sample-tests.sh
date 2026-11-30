#!/usr/bin/env bash
# Runs only the sample test projects (Lari/Lari.Samples.*.Tests), one project at a time, and prints how long each
# took. A project that takes longer than the budget fails the run, so a slow example is visible on its own.
#
# Usage (from the repository root, after the solution is built):
#   bash scripts/run-sample-tests.sh
#
# Environment:
#   LARI_SAMPLE_TEST_CONFIGURATION   build configuration to test (default: Release)
#   LARI_SAMPLE_TEST_BUDGET_SECONDS  per-project budget in seconds (default: 30)
#   LARI_SAMPLE_TEST_NO_BUILD        set to 0 to let dotnet build first (default: 1, use the existing build)
set -euo pipefail

root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
configuration="${LARI_SAMPLE_TEST_CONFIGURATION:-Release}"
budget="${LARI_SAMPLE_TEST_BUDGET_SECONDS:-30}"
no_build="${LARI_SAMPLE_TEST_NO_BUILD:-1}"

shopt -s nullglob
projects=("$root"/Lari/Lari.Samples.*.Tests/Lari.Samples.*.Tests.csproj)
if [ "${#projects[@]}" -eq 0 ]; then
  echo "No sample test projects found under Lari/Lari.Samples.*.Tests." >&2
  exit 2
fi

extra=()
if [ "$no_build" = "1" ]; then
  extra+=(--no-build --no-restore)
fi

failed=0
summary=()
for project in "${projects[@]}"; do
  name="$(basename "$project" .csproj)"
  echo "::group::$name"
  start=$(date +%s)
  if dotnet test --project "$project" --configuration "$configuration" "${extra[@]}"; then
    status="passed"
  else
    status="FAILED"
    failed=1
  fi
  elapsed=$(( $(date +%s) - start ))
  echo "::endgroup::"
  if [ "$elapsed" -gt "$budget" ]; then
    status="$status, over budget"
    failed=1
  fi
  summary+=("$(printf '%-55s %4ss  %s' "$name" "$elapsed" "$status")")
done

echo
echo "Sample test projects (budget ${budget}s each):"
printf '  %s\n' "${summary[@]}"
exit "$failed"

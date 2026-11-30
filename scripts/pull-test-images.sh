#!/usr/bin/env bash
# Pulls the container images that the integration test suites start through Testcontainers, one after the other.
#
# Optional first step on a machine whose Docker image cache is empty. Without it the first `dotnet test --solution Lari.slnx`
# downloads about 5 GB while 75 test assemblies run; see "Deterministic tests" in scripts/README.md. Images that are already
# present are skipped, so the script is safe to repeat. It pulls nothing else and starts no container.
#
#   bash scripts/pull-test-images.sh           pull the missing images
#   bash scripts/pull-test-images.sh --list    print the image names only
#
# Keep the list in step with the image constants of the test projects (grep -rn "mongo:8\|ryuk" Lari --include=*.cs).
set -euo pipefail

images=(
    "mongo:8.0.32"
    "redis:8.10.1"
    "postgres:17.11-alpine3.23"
    "qdrant/qdrant:v1.18.1"
    "neo4j:5.10"
    "adobe/s3mock:5.2.3"
    "fsouza/fake-gcs-server:1.54.0"
    "mcr.microsoft.com/azure-storage/azurite:3.37.0"
    "confluentinc/cp-kafka:7.5.12"
    "testcontainers/ryuk:0.14.0"
)

if [[ "${1:-}" == "--list" ]]; then
    printf '%s\n' "${images[@]}"
    exit 0
fi

if [[ $# -gt 0 ]]; then
    echo "usage: pull-test-images.sh [--list]" >&2
    exit 2
fi

command -v docker >/dev/null 2>&1 || { echo "docker CLI is required" >&2; exit 1; }
docker info >/dev/null 2>&1 || { echo "the Docker daemon is not reachable" >&2; exit 1; }

for image in "${images[@]}"; do
    if docker image inspect "$image" >/dev/null 2>&1; then
        echo "present: $image"
    else
        echo "pulling: $image"
        docker pull --quiet "$image" >/dev/null
    fi
done

echo "test images ready"

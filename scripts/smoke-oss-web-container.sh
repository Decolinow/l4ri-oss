#!/usr/bin/env bash
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
frontend_root="$repo_root/frontend"
dockerfile="$frontend_root/apps/oss-web/Dockerfile"

command -v docker >/dev/null 2>&1 || { echo "docker CLI is required" >&2; exit 1; }
command -v curl >/dev/null 2>&1 || { echo "curl is required" >&2; exit 1; }
command -v openssl >/dev/null 2>&1 || { echo "openssl is required" >&2; exit 1; }
command -v python3 >/dev/null 2>&1 || { echo "python3 is required" >&2; exit 1; }

suffix="$(date +%s)-$$-$(openssl rand -hex 4)"
image="l4ri-oss-web:smoke-$suffix"
container_default="l4ri-oss-web-smoke-default-$suffix"
container_override="l4ri-oss-web-smoke-override-$suffix"
container_configmap="l4ri-oss-web-smoke-configmap-$suffix"
override_api_url="https://api-smoke.example.test/v1"
# The image must run unprivileged: read-only root filesystem, tmpfs /tmp, no capabilities.
hardening=(--read-only --tmpfs /tmp:rw,noexec,nosuid,size=16m --cap-drop ALL --security-opt no-new-privileges:true)
port="$(python3 -c 'import socket; s=socket.socket(); s.bind(("127.0.0.1", 0)); print(s.getsockname()[1]); s.close()')"
html_file="$(mktemp)"
config_file="$(mktemp)"
mounted_config_file="$(mktemp)"
printf 'window.__LARI_CONFIG__ = { apiUrl: "%s" };\n' "$override_api_url" >"$mounted_config_file"
# Match a Kubernetes ConfigMap's default file mode so the unprivileged Nginx worker can read it.
chmod 644 "$mounted_config_file"

cleanup() {
    result=$?
    trap - EXIT
    for container in "$container_default" "$container_override" "$container_configmap"; do
        if [[ $result -ne 0 ]] && docker container inspect "$container" >/dev/null 2>&1; then
            docker logs --tail 80 "$container" >&2 || true
        fi
        docker rm --force "$container" >/dev/null 2>&1 || true
    done
    docker image rm "$image" >/dev/null 2>&1 || true
    rm -f "$html_file"
    rm -f "$config_file"
    rm -f "$mounted_config_file"
    exit "$result"
}
trap cleanup EXIT

for container in "$container_default" "$container_override" "$container_configmap"; do
    if docker container inspect "$container" >/dev/null 2>&1; then
        echo "Refusing to use existing container $container" >&2
        exit 1
    fi
done

docker build --file "$dockerfile" --tag "$image" "$repo_root"
docker run --detach "${hardening[@]}" --name "$container_default" --publish "127.0.0.1:$port:8080" "$image" >/dev/null

base_url="http://127.0.0.1:$port"
ready=false
for attempt in $(seq 1 60); do
    if curl --fail --silent "$base_url/" -o "$html_file" 2>/dev/null; then
        ready=true
        break
    fi
    sleep 1
done

if [[ "$ready" != true ]]; then
    echo "OSS web container did not serve / at $base_url" >&2
    exit 1
fi

curl --fail --silent --show-error "$base_url/config.js" -o "$config_file"
grep -Fq "http://localhost:8080" "$config_file"
if [[ "$(curl --silent --show-error --head "$base_url/config.js" | tr -d '\r' | grep -i '^cache-control:')" != *no-store* ]]; then
    echo "config.js must be served with Cache-Control: no-store" >&2
    exit 1
fi
curl --fail --silent --show-error "$base_url/admin/storage" -o "$html_file"
grep -Fq 'id="root"' "$html_file"

python3 - "$html_file" <<'PY'
import pathlib
import sys

html = pathlib.Path(sys.argv[1]).read_text()
config_position = html.find('config.js')
bundle_position = html.find('/assets/index-')
if config_position < 0 or bundle_position < 0 or config_position > bundle_position:
    raise SystemExit('Runtime config must load before the frontend bundle.')
PY

# Hardening assertions on the running default container.
if [[ "$(docker exec "$container_default" id -u)" != "101" ]]; then
    echo "OSS web container must run as user 101" >&2
    exit 1
fi
if docker exec "$container_default" sh -c 'touch /usr/share/nginx/html/x' >/dev/null 2>&1; then
    echo "OSS web container root filesystem must be read-only" >&2
    exit 1
fi
if [[ "$(docker inspect --format '{{.HostConfig.ReadonlyRootfs}} {{.HostConfig.CapDrop}}' "$container_default")" != "true [ALL]" ]]; then
    echo "OSS web container must run with a read-only root filesystem and all capabilities dropped" >&2
    exit 1
fi
if ! docker exec "$container_default" sh -c 'grep -q "^CapEff:[[:space:]]*0000000000000000$" /proc/1/status'; then
    echo "OSS web container must have no effective capabilities" >&2
    exit 1
fi
if docker logs "$container_default" 2>&1 | grep -Eq 'Permission denied|emerg'; then
    echo "OSS web container logged a permission or emergency error" >&2
    exit 1
fi
configured_user="$(docker image inspect --format '{{.Config.User}}' "$image")"
if [[ "$configured_user" != "101" && "$configured_user" != "101:101" ]]; then
    echo "OSS web image must set a numeric non-root user, found '$configured_user'" >&2
    exit 1
fi
exposed_ports="$(docker image inspect --format '{{json .Config.ExposedPorts}}' "$image")"
if [[ "$exposed_ports" != '{"8080/tcp":{}}' ]]; then
    echo "OSS web image must expose only 8080/tcp, found $exposed_ports" >&2
    exit 1
fi

docker rm --force "$container_default" >/dev/null
docker run --detach "${hardening[@]}" --name "$container_override" --publish "127.0.0.1:$port:8080" --env "LARI_API_URL=$override_api_url" "$image" >/dev/null

ready=false
for attempt in $(seq 1 60); do
    if curl --fail --silent "$base_url/config.js" -o "$config_file" 2>/dev/null; then
        ready=true
        break
    fi
    sleep 1
done

if [[ "$ready" != true ]]; then
    echo "OSS web container did not serve runtime config with LARI_API_URL override at $base_url" >&2
    exit 1
fi

grep -Fq "$override_api_url" "$config_file"

docker rm --force "$container_override" >/dev/null
docker run --detach "${hardening[@]}" --name "$container_configmap" --publish "127.0.0.1:$port:8080" \
    --mount "type=bind,source=$mounted_config_file,target=/tmp/lari-runtime/config.js,readonly" \
    --env "LARI_API_URL=javascript:must-not-overwrite-configmap" \
    --env LARI_RUNTIME_CONFIG_MODE=configMap "$image" >/dev/null

ready=false
for attempt in $(seq 1 60); do
    if curl --fail --silent "$base_url/config.js" -o "$config_file" 2>/dev/null; then
        ready=true
        break
    fi
    sleep 1
done

if [[ "$ready" != true ]]; then
    echo "OSS web container did not start in ConfigMap runtime-config mode at $base_url" >&2
    exit 1
fi
grep -Fq "$override_api_url" "$config_file"
if grep -Fq "javascript:must-not-overwrite-configmap" "$config_file"; then
    echo "ConfigMap runtime-config mode unexpectedly rendered the environment URL." >&2
    exit 1
fi

if docker run --rm "${hardening[@]}" --env "LARI_API_URL=javascript:alert(1)" "$image" >/dev/null 2>&1; then
    echo "OSS web container accepted a non-HTTP API URL" >&2
    exit 1
fi
if docker run --rm "${hardening[@]}" --env "LARI_API_URL=http:///missing-host" "$image" >/dev/null 2>&1; then
    echo "OSS web container accepted an API URL with an empty authority" >&2
    exit 1
fi

image_id="$(docker image inspect --format '{{.Id}}' "$image")"
echo "OSS web container smoke passed: unprivileged user 101 on 8080 with a read-only root filesystem and no capabilities, root/config/deep-link returned 200, config loads before the bundle, environment defaults/override and ConfigMap mode work, and invalid URLs were rejected."
echo "Local image ID: $image_id"

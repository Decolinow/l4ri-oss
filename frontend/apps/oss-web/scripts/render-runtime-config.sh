#!/bin/sh
set -eu

# The directory is a writable volume (/tmp) because the document root is read-only.
# nginx.conf serves config.js from the default path below; keep them in sync.
runtime_config_dir="${LARI_RUNTIME_CONFIG_DIR:-/tmp/lari-runtime}"
output_file="${runtime_config_dir}/config.js"
runtime_config_mode="${LARI_RUNTIME_CONFIG_MODE:-environment}"

case "$runtime_config_mode" in
    configMap)
        if [ ! -r "$output_file" ]; then
            echo "LARI_RUNTIME_CONFIG_MODE=configMap requires a readable mounted config.js at ${output_file}." >&2
            exit 1
        fi
        # Kubernetes mounts ConfigMap files read-only. Keep the mounted value and
        # let the chart's checksum annotation roll the web pod when it changes.
        exit 0
        ;;
    environment)
        ;;
    *)
        echo "LARI_RUNTIME_CONFIG_MODE must be either environment or configMap." >&2
        exit 1
        ;;
esac

api_url="${LARI_API_URL:-http://localhost:8080}"
if printf '%s' "$api_url" | LC_ALL=C grep -q '[[:space:][:cntrl:]]'; then
    echo "LARI_API_URL must not contain whitespace or control characters." >&2
    exit 1
fi
if ! printf '%s' "$api_url" | LC_ALL=C grep -Eq '^https?://[^/?#[:space:][:cntrl:]]+([/?#].*)?$'; then
    echo "LARI_API_URL must be an absolute HTTP(S) URL with a non-empty authority." >&2
    exit 1
fi

escaped_api_url="$(printf '%s' "$api_url" | sed -e 's/\\/\\\\/g' -e 's/"/\\"/g')"
mkdir -p "$runtime_config_dir"
temporary_file="${output_file}.tmp"
trap 'rm -f "$temporary_file"' EXIT HUP INT TERM

{
    printf '%s\n' 'window.__LARI_CONFIG__ = window.__LARI_CONFIG__ || {};'
    printf 'window.__LARI_CONFIG__.apiUrl = "%s";\n' "$escaped_api_url"
} > "$temporary_file"

chmod 0644 "$temporary_file"
mv "$temporary_file" "$output_file"

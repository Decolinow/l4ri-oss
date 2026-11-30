#!/usr/bin/env bash
# Generates (or renews) the TLS material for the bundled MongoDB of the Compose install: a local CA and a server
# certificate signed by it. Idempotent: nothing happens while both certificates are valid for more than 30 days.
#
#   scripts/mongo-tls.sh --out DIR [--ca-dir DIR] [--san DNS:name|IP:addr]... [--server-days N] [--ca-days N] [--force]
#
#   --out DIR      the directory mounted into mongo, the API and the backup containers: ca.pem (public CA certificate) and
#                  server.pem (server certificate + private key, what mongod reads). Mode 755/644 on purpose: the containers
#                  run as other users (mongod is uid 999) and read these through a bind mount; keep DIR inside a private
#                  parent (scripts/local-stack.sh keeps it under its 700 state directory).
#   --ca-dir DIR   where the CA private key lives (default: DIR-ca, mode 700, key 600). It is never mounted anywhere.
#   --san          extra subject alternative names; DNS:mongo, DNS:localhost and IP:127.0.0.1 are always included.
#   --server-days  validity of the server certificate (default 730, about 2 years); --ca-days of the CA (default 1825).
#   --force        regenerate both certificates.
#
# Prints one last line on stdout: `generated` (new CA and server certificate), `renewed` (new server certificate under the
# existing CA, or a new CA because it was expiring) or `unchanged`. Everything else goes to stderr. A caller that sees
# generated or renewed must restart mongod (it reads the certificate at start) and the API.
set -euo pipefail

out="" ca_dir="" server_days=730 ca_days=1825 force=false
sans=("DNS:mongo" "DNS:localhost" "IP:127.0.0.1")
while [[ $# -gt 0 ]]; do
    case "$1" in
        --out) shift; out="${1:-}" ;;
        --ca-dir) shift; ca_dir="${1:-}" ;;
        --san) shift; sans+=("${1:-}") ;;
        --server-days) shift; server_days="${1:-}" ;;
        --ca-days) shift; ca_days="${1:-}" ;;
        --force) force=true ;;
        -h|--help) sed -n '2,19p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "Unknown argument: $1" >&2; exit 2 ;;
    esac
    shift
done
[[ -n "$out" ]] || { echo "--out DIR is required" >&2; exit 2; }
[[ -n "$ca_dir" ]] || ca_dir="${out%/}-ca"
command -v openssl >/dev/null 2>&1 || { echo "openssl is required" >&2; exit 1; }

renew_window=$((30 * 86400))
still_valid() { [[ -s "$1" ]] && openssl x509 -in "$1" -noout -checkend "$renew_window" >/dev/null 2>&1; }

mkdir -p "$out" "$ca_dir"
chmod 755 "$out"
chmod 700 "$ca_dir"
umask 077
status=unchanged

first_time=false
[[ -s "$out/server.pem" ]] || first_time=true
new_ca=false
if $force || ! still_valid "$out/ca.pem" || [[ ! -s "$ca_dir/ca.key" ]]; then
    new_ca=true
    [[ -s "$out/ca.pem" ]] && echo "The CA certificate is missing its key, expiring or forced: generating a new CA (the server certificate is replaced too)." >&2
    openssl req -x509 -newkey rsa:4096 -nodes -keyout "$ca_dir/ca.key" -out "$out/ca.pem" -days "$ca_days" -sha256 \
        -subj "/CN=Lari local MongoDB CA" \
        -addext "basicConstraints=critical,CA:TRUE" -addext "keyUsage=critical,keyCertSign,cRLSign" 2>/dev/null
    chmod 600 "$ca_dir/ca.key"
    chmod 644 "$out/ca.pem"
fi

if $new_ca || ! still_valid "$out/server.pem"; then
    if [[ -s "$out/server.pem" ]] && ! $new_ca; then
        echo "The MongoDB server certificate is missing, expiring within 30 days or invalid: issuing a new one from the existing CA." >&2
    fi
    work="$(mktemp -d)"
    trap 'rm -rf "$work"' EXIT
    san_list="$(IFS=,; echo "${sans[*]}")"
    printf 'subjectAltName=%s\nbasicConstraints=CA:FALSE\nkeyUsage=critical,digitalSignature,keyEncipherment\nextendedKeyUsage=serverAuth\n' "$san_list" > "$work/ext"
    openssl req -new -newkey rsa:2048 -nodes -keyout "$work/server.key" -out "$work/server.csr" -subj "/CN=mongo" 2>/dev/null
    openssl x509 -req -in "$work/server.csr" -CA "$out/ca.pem" -CAkey "$ca_dir/ca.key" -CAcreateserial -CAserial "$work/ca.srl" \
        -out "$work/server.crt" -days "$server_days" -sha256 -extfile "$work/ext" 2>/dev/null
    cat "$work/server.crt" "$work/server.key" > "$out/server.pem"
    chmod 644 "$out/server.pem"
    if $first_time; then status=generated; else status=renewed; fi
    echo "MongoDB TLS: server certificate valid until $(openssl x509 -in "$out/server.pem" -noout -enddate | cut -d= -f2) (SANs: $san_list)." >&2
fi
echo "$status"

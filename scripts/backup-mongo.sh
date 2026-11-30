#!/usr/bin/env bash
# Backs up the MongoDB database of a running community Compose stack with mongodump (--archive --gzip) over TLS, as the
# lari_backup user, from a throwaway container on the stack's internal network. The dump goes to a host directory,
# timestamped, mode 600.
#
#   scripts/backup-mongo.sh [--out DIR] [--keep N] [--list]
#
#   --out DIR   backup directory (default $LARI_BACKUP_DIR, else $LARI_STATE_DIR/backups, i.e. ~/.local/state/lari-local/backups)
#   --keep N    after a successful dump keep the newest N lari-*.archive.gz files (default 10; 0 keeps all)
#   --list      list the backups and exit
#
# It reads MONGO_BACKUP_PASSWORD from the state file ($LARI_STATE_DIR/env) and the CA from $LARI_STATE_DIR/mongo-tls. The
# stack is the compose project COMPOSE_PROJECT_NAME (default: the same name scripts/local-stack.sh uses). The dump holds
# the secrets the API stored, encrypted with LARI_ENCRYPTION_KEY: keep that key (state file) with the backups, a restore
# into a stack with another key cannot decrypt them. Equivalent: scripts/local-stack.sh backup.
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
compose_dir="$repo_root/Lari/Lari.AI.Api"
state_dir="${LARI_STATE_DIR:-${XDG_STATE_HOME:-$HOME/.local/state}/lari-local}"
state_file="$state_dir/env"
project="${COMPOSE_PROJECT_NAME:-$(basename "$compose_dir" | tr -d "._-" | tr "[:upper:]" "[:lower:]")}"
out="${LARI_BACKUP_DIR:-$state_dir/backups}"
keep="${LARI_BACKUP_KEEP:-10}"
list_only=false
image="${LARI_MONGO_IMAGE:-mongo:8.0.32}"
database="${LARI_MONGO_DATABASE:-lari}"

while [[ $# -gt 0 ]]; do
    case "$1" in
        --out) shift; out="${1:-}" ;;
        --keep) shift; keep="${1:-}" ;;
        --list) list_only=true ;;
        -h|--help) sed -n '2,16p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
        *) echo "Unknown argument: $1" >&2; exit 2 ;;
    esac
    shift
done
[[ "$keep" =~ ^[0-9]+$ ]] || { echo "--keep must be a number" >&2; exit 2; }

if $list_only; then
    ls -l "$out"/lari-*.archive.gz 2>/dev/null || echo "No backups in $out."
    exit 0
fi

command -v docker >/dev/null 2>&1 || { echo "docker is required" >&2; exit 1; }
[[ -f "$state_file" ]] || { echo "No state file $state_file: nothing to back up (is LARI_STATE_DIR right?)." >&2; exit 1; }
password="$(grep '^MONGO_BACKUP_PASSWORD=' "$state_file" | tail -n1 | cut -d= -f2-)"
[[ -n "$password" ]] || { echo "$state_file has no MONGO_BACKUP_PASSWORD: run scripts/local-stack.sh update first." >&2; exit 1; }
[[ -s "$state_dir/mongo-tls/ca.pem" ]] || { echo "No CA certificate in $state_dir/mongo-tls: run scripts/local-stack.sh update first." >&2; exit 1; }
network="${project}_stores"
docker network inspect "$network" >/dev/null 2>&1 || { echo "Network $network not found: is the stack '$project' up (scripts/local-stack.sh update)?" >&2; exit 1; }

umask 077
mkdir -p "$out"
chmod 700 "$out" 2>/dev/null || true
stamp="$(date -u +%Y%m%dT%H%M%SZ)"
file="$out/lari-$stamp.archive.gz"
trap 'rm -f "$file.part"' EXIT

# The password reaches the container through its environment and a config file in a tmpfs, never a command line.
dump_script='umask 077
printf "password: %s\n" "$MONGO_BACKUP_PASSWORD" > /tmp/mongodump.yml
exec mongodump --config /tmp/mongodump.yml --host mongo --ssl --sslCAFile /run/mongo-tls/ca.pem \
    --username lari_backup --authenticationDatabase admin --db "$DUMP_DATABASE" --archive --gzip --quiet'
if ! MONGO_BACKUP_PASSWORD="$password" docker run --rm --network "$network" --read-only --tmpfs /tmp:rw,noexec,nosuid,size=16m \
        --cap-drop ALL --security-opt no-new-privileges:true --user 999:999 \
        -e MONGO_BACKUP_PASSWORD -e HOME=/tmp -e "DUMP_DATABASE=$database" \
        -v "$state_dir/mongo-tls:/run/mongo-tls:ro" --entrypoint /bin/sh "$image" -c "$dump_script" > "$file.part"; then
    echo "mongodump failed (is the stack up and the MongoDB container healthy?)." >&2
    exit 1
fi
if ! { [[ -s "$file.part" ]] && gzip -t "$file.part"; }; then
    echo "The dump is empty or not a valid gzip stream." >&2
    exit 1
fi
mv "$file.part" "$file"
chmod 600 "$file"
echo "Backup written: $file ($(wc -c < "$file") bytes)."
echo "Keep the LARI_ENCRYPTION_KEY of $state_file with it: the stored secrets in the dump are encrypted with that key."

if [[ "$keep" -gt 0 ]]; then
    # The newest N stay; older files of this naming pattern in this directory are removed one file at a time.
    ls -1t "$out"/lari-*.archive.gz 2>/dev/null | tail -n +"$((keep + 1))" | while read -r old; do
        rm -f -- "$old"
        echo "Removed old backup $(basename "$old") (keeping the newest $keep)."
    done
fi

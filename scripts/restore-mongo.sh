#!/usr/bin/env bash
# Restores a dump made by scripts/backup-mongo.sh (mongorestore --archive --gzip over TLS, as the lari_backup user, from a
# throwaway container on the stack's internal network).
#
#   scripts/restore-mongo.sh FILE --yes                  replace the collections of the application database with the dump
#   scripts/restore-mongo.sh FILE --into-new-db NAME     restore into the new database NAME (nothing is overwritten)
#   scripts/restore-mongo.sh --list [DIR]                list the backups
#
# Replacing needs --yes (mongorestore --drop: every collection in the dump is dropped and recreated). Stop the API first
# (scripts/local-stack.sh restore does it and starts it again): it must not write while the data is replaced.
# --into-new-db refuses a database that already has collections unless --yes is also given.
# The dump holds secrets encrypted with the LARI_ENCRYPTION_KEY of the stack it came from: the receiving stack must use the
# same key (the state file) or those secrets cannot be decrypted. The dump's source database is LARI_MONGO_DATABASE (default lari).
set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
compose_dir="$repo_root/Lari/Lari.AI.Api"
state_dir="${LARI_STATE_DIR:-${XDG_STATE_HOME:-$HOME/.local/state}/lari-local}"
state_file="$state_dir/env"
project="${COMPOSE_PROJECT_NAME:-$(basename "$compose_dir" | tr -d "._-" | tr "[:upper:]" "[:lower:]")}"
image="${LARI_MONGO_IMAGE:-mongo:8.0.32}"
database="${LARI_MONGO_DATABASE:-lari}"
file="" new_db="" yes=false

while [[ $# -gt 0 ]]; do
    case "$1" in
        --yes|-y) yes=true ;;
        --into-new-db) shift; new_db="${1:-}" ;;
        --list) shift || true; exec bash "$repo_root/scripts/backup-mongo.sh" --list ${1:+--out "$1"} ;;
        -h|--help) sed -n '2,12p' "${BASH_SOURCE[0]}" | sed 's/^# \{0,1\}//'; exit 0 ;;
        -*) echo "Unknown argument: $1" >&2; exit 2 ;;
        *) file="$1" ;;
    esac
    shift
done
[[ -n "$file" ]] || { echo "Give the backup file (see --list)." >&2; exit 2; }
[[ -f "$file" ]] || { echo "No such file: $file" >&2; exit 1; }
gzip -t "$file" 2>/dev/null || { echo "$file is not a valid gzip archive." >&2; exit 1; }
if [[ -n "$new_db" ]]; then
    [[ "$new_db" =~ ^[A-Za-z0-9_-]+$ ]] || { echo "--into-new-db takes letters, digits, - and _ only." >&2; exit 2; }
    [[ "$new_db" != "$database" && "$new_db" != admin && "$new_db" != local && "$new_db" != config ]] || { echo "--into-new-db must name a new database, not $new_db." >&2; exit 2; }
elif ! $yes; then
    echo "Refusing to replace the database '$database' without --yes (or restore beside it with --into-new-db NAME)." >&2
    exit 3
fi

command -v docker >/dev/null 2>&1 || { echo "docker is required" >&2; exit 1; }
[[ -f "$state_file" ]] || { echo "No state file $state_file." >&2; exit 1; }
password="$(grep '^MONGO_BACKUP_PASSWORD=' "$state_file" | tail -n1 | cut -d= -f2-)"
[[ -n "$password" ]] || { echo "$state_file has no MONGO_BACKUP_PASSWORD." >&2; exit 1; }
network="${project}_stores"
docker network inspect "$network" >/dev/null 2>&1 || { echo "Network $network not found: is the stack '$project' up?" >&2; exit 1; }

# run_mongo <sh script>: a throwaway container; stdin is passed through. Parameters reach the script as environment variables.
run_mongo() {
    MONGO_BACKUP_PASSWORD="$password" docker run --rm -i --network "$network" --read-only --tmpfs /tmp:rw,noexec,nosuid,size=16m \
        --cap-drop ALL --security-opt no-new-privileges:true --user 999:999 \
        -e MONGO_BACKUP_PASSWORD -e HOME=/tmp -e "SRC_DB=$database" -e "NEW_DB=$new_db" \
        -v "$state_dir/mongo-tls:/run/mongo-tls:ro" --entrypoint /bin/sh "$image" -c "$1"
}
prelude='umask 077
printf "password: %s\n" "$MONGO_BACKUP_PASSWORD" > /tmp/m.yml
'
common='--config /tmp/m.yml --host mongo --ssl --sslCAFile /run/mongo-tls/ca.pem --username lari_backup --authenticationDatabase admin'

if [[ -n "$new_db" ]] && ! $yes; then
    existing="$(run_mongo "${prelude}"'exec mongosh --quiet --tls --tlsCAFile /run/mongo-tls/ca.pem --host mongo -u lari_backup -p "$MONGO_BACKUP_PASSWORD" --authenticationDatabase admin --eval "db.getSiblingDB(process.env.NEW_DB).getCollectionNames().length"' </dev/null)"
    [[ "${existing//[^0-9]/}" == 0 ]] || { echo "Database '$new_db' already has collections; choose another name or add --yes to merge into it." >&2; exit 1; }
fi

log="$(mktemp)"
trap 'rm -f "$log"' EXIT
if [[ -n "$new_db" ]]; then
    run_mongo "${prelude}"'exec mongorestore '"$common"' --archive --gzip --nsInclude "$SRC_DB.*" --nsFrom "$SRC_DB.*" --nsTo "$NEW_DB.*"' < "$file" >"$log" 2>&1 || { cat "$log" >&2; exit 1; }
    tail -n 1 "$log"
    echo "Restored $(basename "$file") into the new database '$new_db' (the application database was not touched)."
else
    run_mongo "${prelude}"'exec mongorestore '"$common"' --archive --gzip --drop --nsInclude "$SRC_DB.*"' < "$file" >"$log" 2>&1 || { cat "$log" >&2; exit 1; }
    tail -n 1 "$log"
    echo "Restored $(basename "$file") into '$database'. Restart the API so it starts from the restored state (scripts/local-stack.sh restore does)."
fi

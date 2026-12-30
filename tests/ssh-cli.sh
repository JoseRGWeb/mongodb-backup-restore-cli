#!/usr/bin/env bash
# Prueba el binario real con dobles de OpenSSH y MongoDB, sin acceder a la red.
set -euo pipefail
cd "$(dirname "$0")/.."
cli="src/MongoBackupRestore.Cli/bin/${CONFIGURATION:-Debug}/net8.0/MongoBackupRestore.Cli.dll"
[[ -f "$cli" ]] || { echo "Compila primero el proyecto CLI"; exit 1; }
sandbox=$(mktemp -d)
trap 'rm -rf "$sandbox"' EXIT
export sandbox PATH="$sandbox:$PATH"
unset MONGO_URI MONGO_USER MONGO_PORT MONGO_HOST MONGO_PASSWORD MONGO_LOG_FILE MONGO_ENCRYPTION_KEY MONGO_RETENTION_DAYS MONGO_COMPRESSION
mkdir -p "$sandbox/dump/Test"
touch "$sandbox/identity file"

cat >"$sandbox/ssh" <<'STUB'
#!/bin/sh
echo "$$" > "$sandbox/pid"
printf '%s\n' "$@" > "$sandbox/args"
[ -z "${MONGO_PASSWORD:-}" ] || exit 1
[ "${FAIL:-}" != ssh ] || exit 255
echo MONGO_BR_SSH_READY
exec sleep 30
STUB
cat >"$sandbox/tool" <<'STUB'
#!/bin/sh
if [ "$1" = --version ]; then echo "version: 100.14.1"; exit 0; fi
tool=$(basename "$0")
echo "$tool $*" >> "$sandbox/trace"
if [ -f "$sandbox/pid" ]; then kill -0 "$(cat "$sandbox/pid")" || exit 2; fi
if [ "${FAIL:-}" = "$tool" ]; then exit 3; fi
if [ "${FAIL:-}" = disconnect ] && [ "$tool" = mongorestore ]; then
    echo "$$" > "$sandbox/mongo-pid"
    kill "$(cat "$sandbox/pid")"
    exec sleep 15
fi
echo 1
STUB
chmod +x "$sandbox/ssh" "$sandbox/tool"
for tool in mongosh mongo mongodump mongorestore docker; do ln -s tool "$sandbox/$tool"; done

run() {
    local expected=$1 status=0
    shift
    rm -f "$sandbox/pid" "$sandbox/trace" "$sandbox/args"
    dotnet "$cli" "$@" >"$sandbox/log" 2>&1 || status=$?
    if [[ -f "$sandbox/pid" ]] && kill -0 "$(cat "$sandbox/pid")" 2>/dev/null; then
        echo "Quedó abierto el túnel SSH"; exit 1
    fi
    if [[ $expected = ok && $status != 0 || $expected = fail && $status = 0 ]]; then
        cat "$sandbox/log"; exit 1
    fi
}
backup=(backup --db Test --out "$sandbox/dump")
restore=(restore --db Test --from "$sandbox/dump")
ssh=(--ssh-host bastion --ssh-user demo)
MONGO_PASSWORD=fixture@db run ok "${backup[@]}" "${ssh[@]}" --user dbuser --ssh-identity "$sandbox/identity file" --verbose
grep -Fxq '127.0.0.1:27018:localhost:27017' "$sandbox/args"
grep -Fxq "$sandbox/identity file" "$sandbox/args"
grep -Fxq 'ExitOnForwardFailure=yes' "$sandbox/args"
grep -q 'mongosh .*fixture%40db@127.0.0.1:27018' "$sandbox/trace"
grep -q 'mongodump .*--host 127.0.0.1 --port 27018' "$sandbox/trace"
if grep -q fixture "$sandbox/log" "$sandbox/args"; then exit 1; fi

run ok "${restore[@]}" "${ssh[@]}" --host db.internal --port 27020 --ssh-port 2222 --ssh-local-port 38000
grep -Fxq '2222' "$sandbox/args"
grep -Fxq '127.0.0.1:38000:db.internal:27020' "$sandbox/args"
grep -q 'mongorestore .*--host 127.0.0.1 --port 38000' "$sandbox/trace"
FAIL=ssh run fail "${restore[@]}" "${ssh[@]}"
[[ ! -e "$sandbox/trace" ]]
FAIL=mongodump run fail "${backup[@]}" "${ssh[@]}"
FAIL=mongorestore run fail "${restore[@]}" "${ssh[@]}"
FAIL=disconnect run fail "${restore[@]}" "${ssh[@]}"
[[ -s "$sandbox/mongo-pid" ]]
if kill -0 "$(cat "$sandbox/mongo-pid")" 2>/dev/null; then exit 1; fi

run fail "${backup[@]}" --ssh-user demo
run fail "${backup[@]}" "${ssh[@]}" --in-docker
run fail "${restore[@]}" "${ssh[@]}" --ssh-local-port 65536
MONGO_URI=mongodb://other run fail "${restore[@]}" "${ssh[@]}"
[[ ! -e "$sandbox/pid" && ! -e "$sandbox/trace" ]]
run ok "${restore[@]}" --host direct --port 27019
[[ ! -e "$sandbox/pid" ]]
grep -q 'mongorestore .*--host direct --port 27019' "$sandbox/trace"
echo "Pruebas SSH correctas"

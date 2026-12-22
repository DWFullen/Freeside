#!/usr/bin/env bash
# Smoke test for the three images (#40): no cloud, no secrets, regtest only.
#   tools/images/smoke-test.sh <web image> <worker image> <tor image>
# 1. Every image runs as a non-root user.
# 2. A throwaway Postgres; the worker's `migrate` command creates the roles
#    and applies every migration.
# 3. The web image starts against it on regtest and /healthz returns 200.
# 4. The Tor image opens its SOCKS listener on 127.0.0.1:9050 and nothing else.
#    It is not required to bootstrap against the Tor network.
set -euo pipefail

web=$1 worker=$2 tor=$3
net="freeside-smoke-$$"
postgres_image="postgres:18.6@sha256:5a5a84b19854a9ffaa54082c166ff4ec27473a361e496e5ea167f298f2da9722"
password="smoke-$(od -An -N8 -tx1 /dev/urandom | tr -d ' \n')" # throwaway, this run only

cleanup() {
  docker rm -f "$net-pg" "$net-web" "$net-tor" > /dev/null 2>&1 || true
  docker network rm "$net" > /dev/null 2>&1 || true
}
trap cleanup EXIT

fail() { echo "FAIL: $*" >&2; exit 1; }

for image in "$web" "$worker" "$tor"; do
  user=$(docker image inspect --format '{{.Config.User}}' "$image")
  case "$user" in
    "" | 0 | root | 0:* | root:*) fail "$image runs as root (User='$user')" ;;
  esac
  echo "ok   $image runs as user '$user'"
done

docker network create "$net" > /dev/null
docker run -d --name "$net-pg" --network "$net" \
  -e POSTGRES_PASSWORD="$password" -e POSTGRES_DB=freeside "$postgres_image" > /dev/null
for _ in $(seq 1 30); do
  docker exec "$net-pg" pg_isready -U postgres -d freeside > /dev/null 2>&1 && break
  sleep 1
done
docker exec "$net-pg" pg_isready -U postgres -d freeside > /dev/null || fail "postgres did not start"

connection="Host=$net-pg;Database=freeside;Username=postgres;Password=$password;GSS Encryption Mode=Disable"
db_env=(-e Bitcoin__Network=regtest -e Database__Authentication=Password -e "Database__ConnectionString=$connection")

migrate_output=$(docker run --rm --network "$net" "${db_env[@]}" "$worker" migrate) || fail "migrate exited non-zero: $migrate_output"
echo "$migrate_output" | grep -q "^ok    applied [0-9]* migration" || fail "migrate applied nothing: $migrate_output"
echo "ok   worker migrate: $(echo "$migrate_output" | grep -o 'applied [0-9]* migration(s)')"
again=$(docker run --rm --network "$net" "${db_env[@]}" "$worker" migrate) || fail "second migrate exited non-zero"
echo "$again" | grep -q "no pending migrations" || fail "second migrate was not a no-op: $again"
echo "ok   worker migrate is idempotent"

docker run -d --name "$net-web" --network "$net" -p 127.0.0.1::8080 "${db_env[@]}" "$web" > /dev/null
port=$(docker port "$net-web" 8080/tcp | head -1 | cut -d: -f2)
status=000
for _ in $(seq 1 30); do
  status=$(curl -s -o /dev/null -w '%{http_code}' "http://127.0.0.1:$port/healthz" || true)
  [ "$status" = 200 ] && break
  sleep 1
done
[ "$status" = 200 ] || { docker logs "$net-web" 2>&1 | tail -40; fail "/healthz returned $status"; }
echo "ok   web /healthz 200"

docker run -d --name "$net-tor" --network "$net" "$tor" > /dev/null
# A cold runner can take well over 30 s to get tor to its listener; 120 s still fails fast enough.
# Read the logs into a variable first: with pipefail, "docker logs | grep -q" fails when grep
# exits on the first match and docker logs then dies of SIGPIPE.
ready="Opened Socks listener connection (ready) on 127.0.0.1:9050"
tor_logs=""
for _ in $(seq 1 120); do
  tor_logs=$(docker logs "$net-tor" 2>&1 || true)
  grep -qF "$ready" <<< "$tor_logs" && break
  sleep 1
done
grep -qF "$ready" <<< "$tor_logs" || { tail -20 <<< "$tor_logs"; fail "tor did not open its SOCKS listener"; }
listeners=$(grep -c "Opened .* listener" <<< "$tor_logs" || true)
[ "$listeners" = 1 ] || fail "tor opened $listeners listeners; expected only SOCKS on 127.0.0.1:9050"
docker exec "$net-tor" bash -c 'exec 3<>/dev/tcp/127.0.0.1/9050' || fail "nothing accepts on 127.0.0.1:9050"
echo "ok   tor SOCKS listener on 127.0.0.1:9050 only"

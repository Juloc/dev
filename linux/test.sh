#!/bin/sh
# Smoke test for a started Dev Linux container. Run on the Docker host:  sh linux/test.sh <container>
# Stops at the first missing tool; prints one line per check.
C=${1:?usage: test.sh <container>}
U=$(docker exec "$C" printenv DEV_USER) || exit 1
fail() { echo "FAIL: $*"; exit 1; }
chk() { # name, command
  out=$(docker exec -u "$U" -e HOME="/home/$U" -e XDG_RUNTIME_DIR=/run/user/1000 -e DOCKER_HOST=unix:///run/user/1000/docker.sock "$C" sh -c "$2" 2>&1 | head -1) || fail "$1: $out"
  [ -n "$out" ] || fail "$1: no output"
  echo "ok   $1: $out"
}
chk dotnet   'dotnet --version'
chk node     'node --version'
chk npm      'npm --version'
chk gh       'gh --version'
chk git      'git --version'
chk chromium 'chromium --version'
chk claude   'claude --version'
chk codex    'codex --version'
chk docker   'docker --version'
# the rootless daemon needs a few seconds after the start
i=0; while [ $i -lt 20 ]; do docker exec -u "$U" -e XDG_RUNTIME_DIR=/run/user/1000 -e DOCKER_HOST=unix:///run/user/1000/docker.sock "$C" docker info >/dev/null 2>&1 && break; i=$((i+1)); sleep 3; done
chk 'docker daemon' 'docker info --format "rootless={{.ClientInfo.Context}} server {{.ServerVersion}}"'
docker exec "$C" pgrep -x sshd >/dev/null || fail "sshd is not running"
echo "ok   sshd: running"
echo "ALL OK"

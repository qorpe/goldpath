#!/usr/bin/env bash
# A bounded wait for a host started in the background, which can tell its three outcomes apart.
# SOURCED by the scripts that start a test host (console-smoke.sh, console-screenshots.sh);
# run directly only for its self-test:
#
#   source scripts/wait-host-ready.sh
#   wait_host_ready <what> <log> <pid> <seconds> [marker]   # marker defaults to CONSOLEHOST-READY
#   bash scripts/wait-host-ready.sh --selftest
#
# Exit 0 and "<what> ready after N s" when the marker appears in the log; exit 1 and
# "<what> exited (code C) after N s before it was ready" the moment the process is gone — a
# crash is reported at once rather than after the whole budget; exit 1 and "<what> timed out
# after N s, still running and not ready" when the budget runs out on a live process. Both
# failures print the log's tail, so the reason is in the same place the verdict is.
#
# The clock it measures is the HOST'S start only: the callers build the project first and
# start it with `dotnet run --no-build`, because a budget that also covers the compile is a
# budget a slow runner spends before the host has started (the 2026-12-04 nightly, #621).

wait_host_ready() {
  local what=$1 log=$2 pid=$3 seconds=$4 marker=${5:-CONSOLEHOST-READY}
  local start=$SECONDS code
  while :; do
    if grep -q "$marker" "$log" 2>/dev/null; then
      echo "   $what ready after $((SECONDS - start)) s"
      return 0
    fi
    if ! kill -0 "$pid" 2>/dev/null; then
      # One more look: the marker may have been written in the instant before it exited.
      if grep -q "$marker" "$log" 2>/dev/null; then
        echo "   $what ready after $((SECONDS - start)) s"
        return 0
      fi
      wait "$pid" 2>/dev/null; code=$?
      echo "$what exited (code $code) after $((SECONDS - start)) s before it was ready:"
      tail -40 "$log" 2>/dev/null || echo "(no log at $log)"
      return 1
    fi
    if [ $((SECONDS - start)) -ge "$seconds" ]; then
      echo "$what timed out after $seconds s, still running and not ready:"
      tail -40 "$log" 2>/dev/null || echo "(no log at $log)"
      return 1
    fi
    sleep 1
  done
}

if [ "${BASH_SOURCE[0]}" = "$0" ]; then
  if [ "${1:-}" != "--selftest" ]; then
    echo "usage: source scripts/wait-host-ready.sh, or: bash scripts/wait-host-ready.sh --selftest" >&2
    exit 2
  fi
  set -u
  dir=$(mktemp -d)
  trap 'rm -rf "$dir"' EXIT
  fail=0
  # expect <name> <want-status> <want-text> <budget> <host command…>
  expect() {
    local name=$1 want=$2 text=$3 budget=$4; shift 4
    local out status
    ( "$@" ) > "$dir/$name.log" 2>&1 &
    local pid=$!
    # Called directly, not in $( ): the host must be this shell's child, as it is in the callers.
    wait_host_ready "$name" "$dir/$name.log" "$pid" "$budget" > "$dir/$name.out"; status=$?
    out=$(cat "$dir/$name.out")
    kill "$pid" 2>/dev/null; wait "$pid" 2>/dev/null
    if [ "$status" = "$want" ] && printf '%s' "$out" | grep -Eq -- "$text"; then
      echo "wait-host-ready selftest: $name → status $status, \"$text\""
    else
      echo "wait-host-ready selftest FAILED: $name → status $status, expected $want with \"$text\"; output:"
      printf '%s\n' "$out" | sed 's/^/    /'
      fail=1
    fi
  }
  # 1. Ready inside the budget: green, and it says how long it waited.
  expect ready 0 "ready after [0-9]+ s" 5 sh -c 'sleep 1; echo CONSOLEHOST-READY; sleep 30'
  # 2. A crash is told apart from a timeout, reported long before the budget, with the tail.
  start=$SECONDS
  expect crash 1 "exited \\(code 3\\) after [0-9]+ s before it was ready" 30 sh -c 'echo "Unhandled exception. System.Boom: planted"; exit 3'
  [ $((SECONDS - start)) -lt 10 ] || { echo "wait-host-ready selftest FAILED: a crash waited out the budget"; fail=1; }
  expect crash-tail 1 "System.Boom: planted" 30 sh -c 'echo "Unhandled exception. System.Boom: planted"; exit 3'
  # 3. A live host that never says ready: a timeout, named as one, with its budget.
  expect slow 1 "timed out after 2 s, still running and not ready" 2 sh -c 'echo starting; sleep 30'
  # 4. Ready then exited at once (a one-shot host): still ready — the marker wins.
  expect ready-then-exit 0 "ready after" 5 sh -c 'echo CONSOLEHOST-READY'
  # 5. Another marker, for a caller whose host prints something else.
  ( sh -c 'echo SERVICE-UP; sleep 30' ) > "$dir/marker.log" 2>&1 &
  pid=$!
  wait_host_ready marker "$dir/marker.log" "$pid" 5 SERVICE-UP > "$dir/marker.out"; s=$?
  kill "$pid" 2>/dev/null; wait "$pid" 2>/dev/null; out=$(cat "$dir/marker.out")
  if [ "$s" = 0 ]; then echo "wait-host-ready selftest: marker → status 0"; else echo "wait-host-ready selftest FAILED: marker → $s: $out"; fail=1; fi
  # 6. The class, not the instance: a host started IN THE BACKGROUND by any script here is
  #    waited on by a clock, so it must start with --no-build after an explicit build. Fail-closed:
  #    every backgrounded `dotnet run` (continuation lines joined) is refused unless it says
  #    --no-build — a new script is held to it without anybody remembering to add it here.
  #    GOLDPATH_WAIT_SWEEP_DIR points the sweep at another directory (the selftest's planted copy).
  sweep() { # <dir> → prints each offending command, status 1 if any
    awk '
      FNR == 1 { buf = "" }
      { line = $0 }
      /\\$/ { sub(/\\$/, "", line); buf = buf line " "; next }
      { cmd = buf line; buf = ""
        if (cmd ~ /(^|[^#]*[[:space:];(])dotnet run[[:space:]]/ && cmd ~ /(^|[^&])&[[:space:]]*$/ && cmd !~ /--no-build/ && cmd !~ /^[[:space:]]*#/) {
          print FILENAME ": " cmd; bad = 1 } }
      END { exit bad }' "$1"/*.sh
  }
  here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
  if offenders=$(sweep "${GOLDPATH_WAIT_SWEEP_DIR:-$here}"); then
    echo "wait-host-ready selftest: no backgrounded \`dotnet run\` in scripts/ builds inside its readiness clock"
  else
    echo "wait-host-ready selftest FAILED: a backgrounded \`dotnet run\` without --no-build (build first, then start):"
    printf '%s\n' "$offenders" | sed 's/^/    /'
    fail=1
  fi
  # …and the sweep itself is red on each planted spelling, green on the ones that are fine.
  mkdir -p "$dir/planted"
  plant() { # <name> <want 0|1> <script text>
    printf '%s\n' "$3" > "$dir/planted/x.sh"
    if sweep "$dir/planted" >/dev/null; then got=0; else got=1; fi
    if [ "$got" = "$2" ]; then echo "wait-host-ready selftest: sweep $1 → $got"; else echo "wait-host-ready selftest FAILED: sweep $1 → $got, expected $2"; fail=1; fi
  }
  plant one-line 1 'dotnet run --project src/App > /tmp/a.log 2>&1 &'
  plant continued 1 "$(printf 'FOO=1 \\\n  dotnet run --project src/App -- x \\\n  --y > /tmp/a.log 2>&1 &')"
  plant env-prefixed 1 'ASPNETCORE_URLS=http://x dotnet run --project src/App >/dev/null 2>&1 &'
  plant no-build 0 'dotnet run --no-build --project src/App > /tmp/a.log 2>&1 &'
  plant no-build-continued 0 "$(printf 'dotnet run --project src/App \\\n  --no-build > /tmp/a.log 2>&1 &')"
  plant foreground 0 'dotnet run --project tools/Cli -- db init --path . | tail -2'
  plant comment 0 '# dotnet run --project src/App &'
  plant subshell 1 '(cd src/App && dotnet run --project . > /tmp/a.log 2>&1) &'
  plant nohup 1 'nohup dotnet run --project src/App > /tmp/a.log 2>&1 &'
  plant and-chain 0 'dotnet run --project tools/Cli -- db init --path . &&'
  [ "$fail" = 0 ] && echo "wait-host-ready selftest: ready, crash, crash-with-tail, timeout, ready-then-exit and a custom marker each land where they belong; the no-build sweep is green here and red on every planted spelling."
  exit "$fail"
fi

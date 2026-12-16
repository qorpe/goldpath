#!/usr/bin/env bash
# A bounded wait for a host started in the background, which can tell its three outcomes apart.
# SOURCED by the scripts that start a test host (console-smoke.sh, console-screenshots.sh);
# run directly only for its self-test:
#
#   source scripts/wait-host-ready.sh
#   wait_host_ready <what> <log> <pid> <seconds> [marker]   # marker defaults to CONSOLEHOST-READY
#   bash scripts/wait-host-ready.sh --selftest
#
# Exit 0 and "<what> ready after N s" when the marker (a literal string, not a pattern) appears in
# the log; exit 1 and
# "<what> exited (code C) after N s before it was ready" the moment the process is gone — a
# crash is reported at once rather than after the whole budget; exit 1 and "<what> timed out
# after N s, still running and not ready" when the budget runs out on a live process. Both
# failures print the log's tail, so the reason is in the same place the verdict is.
#
# The clock it measures is the HOST'S start only: the callers build the project first and
# start it with `dotnet run --no-build`, because a budget that also covers the compile is a
# budget a slow runner spends before the host has started (the 2026-12-04 nightly, #621). They
# also empty the log BEFORE starting the host: the host's own `>` truncates it only once the
# background child runs, so a marker left by an earlier run could otherwise read as ready at 0 s.

wait_host_ready() {
  local what=$1 log=$2 pid=$3 seconds=$4 marker=${5:-CONSOLEHOST-READY}
  local start=$SECONDS code
  while :; do
    if grep -qF -- "$marker" "$log" 2>/dev/null; then
      echo "   $what ready after $((SECONDS - start)) s"
      return 0
    fi
    if ! kill -0 "$pid" 2>/dev/null; then
      # One more look: the marker may have been written in the instant before it exited.
      if grep -qF -- "$marker" "$log" 2>/dev/null; then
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
  # 5b. The marker is a literal: brackets match themselves, and a dot is not "any character".
  for c in 'READY[1]:READY[1]:0' 'READY.:READYX:1'; do
    m=${c%%:*}; rest=${c#*:}; printed=${rest%%:*}; want=${rest##*:}
    ( printf '%s\n' "$printed"; sleep 30 ) > "$dir/literal.log" 2>&1 &
    pid=$!
    wait_host_ready literal "$dir/literal.log" "$pid" 2 "$m" > /dev/null; s=$?
    kill "$pid" 2>/dev/null; wait "$pid" 2>/dev/null
    if [ "$s" = "$want" ]; then echo "wait-host-ready selftest: literal marker $m on \"$printed\" → status $s"
    else echo "wait-host-ready selftest FAILED: literal marker $m on \"$printed\" → status $s, expected $want"; fail=1; fi
  done
  # 6. The class, not the instance: a host started IN THE BACKGROUND by any script here is
  #    waited on by a clock, so it must start with --no-build after an explicit build. The rule is
  #    fail-closed on `dotnet run` (any whitespace between the words, continuation lines joined),
  #    because what puts a job in the background has more spellings than any list of them — a
  #    trailing `&`, `& PID=$!`, a multi-line `( … ) &`, a command held in a variable. Every
  #    `dotnet run` without `--no-build` between `run` and the first standalone `--` is refused when
  #    (a) its own line puts anything in the background, or (b) its script backgrounds anything at
  #    all and the line does not carry a `# foreground: <why>` marker. A script that never
  #    backgrounds a job can run the CLI in the foreground unmarked; a marker never excuses a line
  #    that itself backgrounds. The `&` read as backgrounding is whatever is left once comments,
  #    quoted text, `&&`, `>&`, `&>`, `<&` and `|&` are removed, so an `&` the reader cannot place
  #    counts as one — the safe direction. GOLDPATH_WAIT_SWEEP_DIR points the sweep at another
  #    directory (the selftest's planted copy).
  SWEEP_AWK='
      # strip a trailing comment (a `#` at the start or after whitespace), then quoted text, then
      # every `&` that is not a background operator; whatever `&` is left puts a job in the background.
      function code(s) { sub(/(^|[[:space:]])#.*$/, "", s); return s }
      function backgrounds(s) {
        s = code(s)
        gsub(/\047[^\047]*\047/, "", s); gsub(/"([^"\\]|\\.)*"/, "", s)
        gsub(/&&/, "", s); gsub(/[0-9]*>&[0-9-]*/, "", s); gsub(/&>>?/, "", s); gsub(/<&/, "", s); gsub(/\|&/, "", s)
        return s ~ /&/
      }
      # --no-build counts only between `dotnet run` and the first standalone `--` (after it, the APP gets it).
      function builds(s,   rest, ok) {
        while (match(s, /dotnet[[:space:]]+run([[:space:]]|$)/)) {
          rest = substr(s, RSTART + RLENGTH)
          s = rest
          if (match(rest, /(^|[[:space:]])--([[:space:]]|$)/)) rest = substr(rest, 1, RSTART)
          if (rest !~ /(^|[[:space:]])--no-build([[:space:]]|$)/) return 1
        }
        return 0
      }
            { line = $0 }
      /\\$/ { sub(/\\$/, "", line); buf = buf line " "; next }
      { cmd = buf line; buf = ""
        if (cmd ~ /^[[:space:]]*#/) next
        if (backgrounds(cmd)) bg = 1
        c = code(cmd)
        if (c !~ /dotnet[[:space:]]+run([[:space:]]|$)/ || !builds(c)) next
        own = backgrounds(cmd)
        marked = cmd ~ /#[[:space:]]*foreground:/
        n++; text[n] = cmd; ownbg[n] = own; mark[n] = marked }
      END {
        for (i = 1; i <= n; i++)
          if (ownbg[i] || (bg && !mark[i])) { print FILENAME ": " text[i]; bad = 1 }
        exit bad }
'
  sweep() { # <dir> → prints each offending command, status 1 if any
    local f bad=0
    for f in "$1"/*.sh; do awk "$SWEEP_AWK" "$f" || bad=1; done
    return "$bad"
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
  plant() { # <name> <want 0|1> <script text, with @RUN@ for the two words>
    local text=${3//@RUN@/dotnet run}
    printf '%s\n' "$text" > "$dir/planted/x.sh"
    if sweep "$dir/planted" >/dev/null; then got=0; else got=1; fi
    if [ "$got" = "$2" ]; then echo "wait-host-ready selftest: sweep $1 → $got"; else echo "wait-host-ready selftest FAILED: sweep $1 → $got, expected $2"; fail=1; fi
  }
  # Red: every spelling of a backgrounded host that builds inside the clock.
  plant one-line 1 '@RUN@ --project src/App > /tmp/a.log 2>&1 &'
  plant continued 1 "$(printf 'FOO=1 \\\n  @RUN@ --project src/App -- x \\\n  --y > /tmp/a.log 2>&1 &')"
  plant env-prefixed 1 'ASPNETCORE_URLS=http://x @RUN@ --project src/App >/dev/null 2>&1 &'
  plant subshell 1 '(cd src/App && @RUN@ --project . > /tmp/a.log 2>&1) &'
  plant nohup 1 'nohup @RUN@ --project src/App > /tmp/a.log 2>&1 &'
  plant trailing-comment 1 '@RUN@ --project src/App > /tmp/a.log 2>&1 &  # background it'
  plant same-line-pid 1 '@RUN@ --project src/App > /tmp/a.log 2>&1 & PID=$!'
  plant multi-line-subshell 1 "$(printf '(\n  cd src/App\n  @RUN@ --project . > /tmp/a.log 2>&1\n) &')"
  plant brace-group 1 "$(printf '{\n  @RUN@ --project src/App > /tmp/a.log 2>&1\n} &')"
  plant no-build-after-dashdash 1 '@RUN@ --project src/App -- --no-build > /tmp/a.log 2>&1 &'
  plant two-spaces 1 "$(printf 'dotnet%2srun --project src/App &' '')"
  plant tab 1 "$(printf 'dotnet\trun --project src/App &')"
  plant indirection 1 "$(printf 'CLI="@RUN@ --project src/App --"\n$CLI serve > /tmp/a.log 2>&1 &')"
  plant array-indirection 1 "$(printf 'CLI=(@RUN@ --project src/App --)\n"${CLI[@]}" serve > /tmp/a.log 2>&1 &')"
  plant foreground-beside-a-job 1 "$(printf '@RUN@ --project tools/Cli -- db init | tail -2\nsleep 5 &')"
  plant marker-on-a-job 1 '@RUN@ --project src/App & # foreground: it is not'
  plant second-run-on-the-line 1 '@RUN@ --no-build --project a -- x; @RUN@ --project b > /tmp/b.log 2>&1 &'
  # Green: what is fine.
  plant no-build 0 '@RUN@ --no-build --project src/App > /tmp/a.log 2>&1 &'
  plant no-build-continued 0 "$(printf '@RUN@ --project src/App \\\n  --no-build > /tmp/a.log 2>&1 &')"
  plant foreground 0 '@RUN@ --project tools/Cli -- db init --path . | tail -2'
  plant and-chain 0 '@RUN@ --project tools/Cli -- db init --path . &&'
  plant comment 0 '# @RUN@ --project src/App &'
  plant foreground-indirection 0 "$(printf 'CLI="@RUN@ --project tools/Cli --"\n(cd a && $CLI new >/dev/null 2>&1)')"
  plant marked-beside-a-job 0 "$(printf '@RUN@ --project tools/Cli -- db init | tail -2  # foreground: the CLI, piped\nsleep 5 &')"
  [ "$fail" = 0 ] && echo "wait-host-ready selftest: ready, crash, crash-with-tail, timeout, ready-then-exit and a custom (literal) marker each land where they belong; the no-build sweep is green here and red on every planted spelling."
  exit "$fail"
fi

#!/usr/bin/env bash
# FileExchange's first benchmark table (GA gate G13 Part 2/4, #632): a clean file's rows applied per second, its replay
# (zero applied, every row skipped as a duplicate), a file with 1% of its rows quarantined, and that file's reprocess
# after the fix (only the quarantined rows retried, the quarantine depth back to 0). Real PostgreSQL via Testcontainers;
# record the numbers in packages/Goldpath.FileExchange/ops/fileexchange-benchmarks.md.
#
#   scripts/bench-fileexchange.sh
#
# Knob (environment): GOLDPATH_BENCH_FILEEXCHANGE_N (10000) — data rows per file.
# Override the class only to prove the refusal: GOLDPATH_BENCH_FILEEXCHANGE_CLASS (FileExchangeBenchTests).
#
# The run is refused unless it printed every proof's BENCH-FILEEXCHANGE line, so a filter that matched nothing (a renamed
# class, a skipped fact) can never pass as a measurement.
set -euo pipefail
ROOT=$(cd "$(dirname "$0")/.." && pwd)
if [ -d "$HOME/.dotnet/sdk" ]; then
  export DOTNET_ROOT="$HOME/.dotnet"
  export PATH="$HOME/.dotnet:$PATH"
fi
cd "$ROOT"
CLASS="${GOLDPATH_BENCH_FILEEXCHANGE_CLASS:-FileExchangeBenchTests}"
OUT=$(mktemp)
trap 'rm -f "$OUT"' EXIT
set +e
dotnet test tests/Goldpath.IntegrationTests --nologo --filter "FullyQualifiedName~Integration.$CLASS." \
  --logger "console;verbosity=detailed" > "$OUT" 2>&1
STATUS=$?
set -e
grep -aE "BENCH-FILEEXCHANGE|Passed!|Failed|No test matches" "$OUT" || true
if [ "$STATUS" -ne 0 ]; then
  exit "$STATUS"
fi
missing=""
for proof in clean replay quarantine reprocess; do
  if ! grep -aqE "BENCH-FILEEXCHANGE $proof " "$OUT"; then
    missing="$missing $proof"
  fi
done
if [ -n "$missing" ]; then
  echo "bench-fileexchange: no BENCH-FILEEXCHANGE line for:$missing; nothing was measured for it" >&2
  exit 1
fi

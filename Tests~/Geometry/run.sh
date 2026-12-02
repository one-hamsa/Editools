#!/usr/bin/env bash
# Runs the offline geometry tests and compares their output with Expected/ (timings removed).
# The expected files state what the geometry core gives today; a change that is meant to keep
# its results must leave them identical.
#   ./run.sh            build, run, compare
#   ./run.sh --accept   build, run, and store the output as the new Expected/
# Environment: see build.sh.
set -e
T="$(cd "$(dirname "$0")" && pwd)"
BUILD_LOG="$(bash "$T/build.sh")" || { echo "$BUILD_LOG"; exit 1; }
OUT="$(echo "$BUILD_LOG" | sed -n 's/^built into //p')"
F="$T/Fixtures"
ACTUAL="$OUT/actual"
mkdir -p "$ACTUAL" "$T/Expected"

run() { # name, project, args...
  local name="$1" project="$2"; shift 2
  dotnet "$OUT/$project/bin/$project/release/$project.dll" "$@" 2>&1 \
    | tr -d '\r' | sed -E 's/[0-9]+([.,][0-9]+)? *(ms|s)\b/<time>/g; s/ +<time>/ <time>/g' > "$ACTUAL/$name.txt" || true
}

run outline-dumps   OutlineTests "$F/face-dumps"
run csg-cases       CsgTests "$F/csg-cases/block_middle_cut.json" "$F/csg-cases/block_top_cut.json"
run csg-chain       CsgTests --chain "$F/csg-chains/block_chain.json"
run csg-fuzz        CsgTests --fuzz 1 200
# The open-edge count of a chained CsgSolid.Subtract result takes minutes; it runs on the new cut only.
run cell-3-pipes    CellTest 3 30 8 2
run cell-3-open     CellTest 3 30 8 2 --noold --open
run cell-5-pipes    CellTest 5 100 12 5 --noold
run cell-fuzz       CellTest --fuzz 1 300
CELLTEST_TIGHT=1 run cell-folded CellTest 3 30 8 3

if [ "$1" = "--accept" ]; then
  cp "$ACTUAL"/*.txt "$T/Expected/"
  echo "stored $(ls "$ACTUAL" | wc -l) expected outputs"
  exit 0
fi

FAILED=0
for A in "$ACTUAL"/*.txt; do
  N="$(basename "$A")"
  if diff -q --strip-trailing-cr "$T/Expected/$N" "$A" > /dev/null 2>&1; then echo "same     $N"
  else echo "DIFFERS  $N"; diff --strip-trailing-cr "$T/Expected/$N" "$A" | head -20; FAILED=1; fi
done
exit $FAILED

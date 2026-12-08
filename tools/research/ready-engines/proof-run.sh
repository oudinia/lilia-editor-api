#!/usr/bin/env bash
# #318 proof (8 Dec 2026, Omar): the same real files through LaTeXRenderService with engines started ahead off, off
# again (the baseline: two on-demand runs), and on; then two or more compiles at once, and XeLaTeX tried.
# Dev machine only. Needs a build of tests/Lilia.Api.Tests. Usage: proof-run.sh <out-dir> [exports-dir]
set -u
OUT=${1:?out dir}; EXPORTS=${2:-/home/oussama/workspace/lilia/research-corpus/exports}
REPO=$(git rev-parse --show-toplevel); FIX=$REPO/tests/Lilia.Api.Tests/Fixtures
mkdir -p "$OUT"; OUT=$(cd "$OUT" && pwd)
LIST=$OUT/files.txt; : > "$LIST"
for c in C-003 E-033 F-038 F-040; do
  [ -f "$EXPORTS/$c/main.tex" ] || continue
  echo "$EXPORTS/$c/main.tex" >> "$LIST"            # the engine EngineDetector picks
  echo "$EXPORTS/$c/main.tex|lualatex" >> "$LIST"   # and LuaLaTeX, as a document set to it
done
find "$FIX/latex-corpus" "$FIX/tester-files" "$FIX/tikz-corpus" -name '*.tex' | sort >> "$LIST"
printf '%s\n' "$EXPORTS/C-003/main.tex" "$EXPORTS/F-040/main.tex" > "$OUT/xelatex.txt"
grep -l 'xeCJK\|ctex' "$FIX"/tester-files/*.tex >> "$OUT/xelatex.txt" 2>/dev/null
export LILIA_TEX_SANDBOX=bwrap LILIA_TEX_SANDBOX_RO=${LILIA_TEX_SANDBOX_RO:-/home/oussama/texlive/current}
export DOTNET_ROOT=$HOME/.dotnet PATH="$HOME/.dotnet:$PATH"
run() {  # <label> <ready engines on|off> <filter>
  : > "$OUT/$1.jsonl"
  LILIA_READY_ENGINES=$2 LILIA_READY_PROOF_OUT="$OUT/$1.jsonl" LILIA_READY_PROOF_FILES="$LIST" \
  LILIA_READY_PROOF_CONCURRENT="$EXPORTS/C-003/main.tex" LILIA_READY_PROOF_XELATEX="$OUT/xelatex.txt" \
    dotnet test "$REPO/tests/Lilia.Api.Tests" --no-build --filter "FullyQualifiedName~ReadyEnginesProofTests.$3" \
    > "$OUT/$1.log" 2>&1
  echo "$1: $(grep -cE . "$OUT/$1.jsonl" 2>/dev/null) rows, $(grep -E 'Passed!|Failed!' "$OUT/$1.log" | tail -1)"
}
run off-a off Corpus_through_the_render_service
run off-b off Corpus_through_the_render_service
run on on Corpus_through_the_render_service
run at-once-on on Compiles_arriving_at_once
run at-once-off off Compiles_arriving_at_once
run xelatex off XeLaTeX_tried
python3 "$(dirname "$0")/proof-compare.py" "$OUT"

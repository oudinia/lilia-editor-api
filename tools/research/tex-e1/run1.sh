#!/bin/bash
# One LuaLaTeX build in a clean folder at a fixed path ($1), two passes, optionally with the recorder.
# Usage: run1.sh <workdir> <source.tex> <srcdir> <rec|plain> <outprefix>
set -u
W=$1; SRC=$2; SRCDIR=$3; MODE=$4; OUT=$5
rm -rf "$W"; mkdir -p "$W"; cp -r "$SRCDIR"/. "$W"/ 2>/dev/null; cp "$SRC" "$W/doc.tex"; cp "$(dirname "$0")/recorder.lua" "$W/"
cd "$W"
export SOURCE_DATE_EPOCH=0 FORCE_SOURCE_DATE=1
if [ "$MODE" = rec ]; then ARG='\directlua{dofile("recorder.lua")}\input{doc.tex}'; else ARG='\input{doc.tex}'; fi
s=$(date +%s.%N)
timeout 180 lualatex -interaction=nonstopmode -jobname=doc "$ARG" >/dev/null 2>&1
s2=$(date +%s.%N)
timeout 180 lualatex -interaction=nonstopmode -jobname=doc "$ARG" >/dev/null 2>&1; rc=$?
e=$(date +%s.%N)
[ -s doc.pdf ] && cp doc.pdf "$OUT.pdf"
[ -s doc.e1trace.json ] && cp doc.e1trace.json "$OUT.json"
echo "$rc $(echo "$s2 - $s" | bc) $(echo "$e - $s2" | bc)" > "$OUT.rc"

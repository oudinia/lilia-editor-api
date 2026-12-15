#!/bin/bash
# The E2 checkpoint table (8 Dec): every case and engine, pinned, one after another.
cd "$(dirname "$0")"
export PATH=$HOME/texlive/current/bin/x86_64-linux:$PATH E2_CPUS=6,7
X=${E2_CASES:-../exports}    # folders <case>/<case>.tex
run() { # case engine [mode]
  out=ck-$1-$2${3:+-$3}.jsonl
  E2C_LAY=${3:-background} timeout 3600 python3 e2c.py $X/$1/$1.tex 15 $2 > $out 2>&1
  echo "$(date +%T) $1 $2 ${3:-background}: $(grep SUMMARY $out | cut -c1-400 || tail -2 $out)"
}
for e in pdflatex lualatex; do run E-033 $e; run thesisd $e; done
run C-003 pdflatex; run C-003 lualatex
for c in F-040 F-038; do for e in lualatex pdflatex; do run $c $e; done; done
run C-003 pdflatex inline

#!/bin/bash
# Fewer checkpoints (Zayd, 13:05): C-003 and thesisd, both engines, 8 and 16 checkpoints over the body.
cd "$(dirname "$0")"
export PATH=$HOME/texlive/current/bin/x86_64-linux:$PATH E2_CPUS=6,7
X=${E2_CASES:-../exports}
for n in 8 16; do for c in C-003 thesisd; do for e in pdflatex lualatex; do
  out=ck-$c-$e-n$n.jsonl
  E2C_CKPTS=$n timeout 3600 python3 e2c.py $X/$c/$c.tex 15 $e > $out 2>&1
  echo "$(date +%T) $c $e n=$n: $(grep SUMMARY $out | cut -c1-300 || tail -2 $out)"
done; done; done

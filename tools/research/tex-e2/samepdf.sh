#!/bin/bash
# samepdf.sh <case.tex> <engine>: compile twice in the same path with the installed and with the side-tree engine; compare.
src=$1; eng=$2; wd=${E2_WORK:-/tmp/e2w}/samepdf-$eng; B=${E2C_BIN:?set E2C_BIN to the side tree bin folder}
export SOURCE_DATE_EPOCH=0 FORCE_SOURCE_DATE=1
for which in installed side; do
  rm -rf $wd; mkdir -p $wd; cp $src $wd/document.tex
  if [ $which = side ]; then P=$B:$PATH; else P=$HOME/texlive/current/bin/x86_64-linux:$PATH; fi
  for i in 1 2; do (cd $wd; PATH=$P $eng -interaction=nonstopmode -no-shell-escape document.tex >/dev/null 2>&1); done
  cp $wd/document.pdf $wd-$eng-$which.pdf
  s=$(date +%s.%N); (cd $wd; PATH=$P $eng -interaction=nonstopmode -no-shell-escape document.tex >/dev/null 2>&1); e=$(date +%s.%N)
  echo "$which $(echo "$e - $s" | bc) $(PATH=$P which $eng)"
done
cmp $wd-$eng-installed.pdf $wd-$eng-side.pdf && echo IDENTICAL

#!/bin/bash
# Rebuild only pdftex after a change to lilia-ckpt.c (or pdftex-fontres.patch), in the build that ../../tex-e2/engine/make-engines.sh made,
# and install it UNSTRIPPED: mode 2 (LILIA_CKPT_E2B=2) reads the binary's own symbol table to check the C stack.
#   rebuild-pdftex.sh <build-dir> <tree-dir>
set -eo pipefail
HERE=$(cd "$(dirname "$0")" && pwd)
B=$(realpath "$1"); T=$(realpath "$2")
cp "$HERE/lilia-ckpt.c" "$B/src/texk/web2c/lib/lilia-ckpt.c"
# pdftex-fontres.patch: font resource names by object (LILIA_PDF_FONTRES=obj); applied once
if (cd "$B/src" && patch -p1 -N --dry-run -s < "$HERE/pdftex-fontres.patch" > /dev/null 2>&1); then
  (cd "$B/src" && patch -p1 -N -s < "$HERE/pdftex-fontres.patch")
fi
touch "$B/src/texk/web2c/lib/texmfmp.c"
docker run --rm -u "$(id -u):$(id -g)" -v "$B:/b" -w /b/work/texk/web2c lilia-tl-build \
  sh -c 'make pdftex > web2c-pdftex.log 2>&1 || { grep -n "error" web2c-pdftex.log | head -40; exit 1; }'
cp "$B/work/texk/web2c/pdftex" "$T/bin/x86_64-linux/pdftex"
cp "$B/work/texk/web2c/pdftex" "$T/bin/x86_64-linux/pdftex.debug"
echo "pdftex rebuilt in $T/bin/x86_64-linux (unstripped)"

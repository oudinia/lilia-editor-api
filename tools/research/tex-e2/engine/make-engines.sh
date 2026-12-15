#!/bin/bash
# Rebuild the research engines from scratch: TeX Live 2026.1's release source, the checkpoint patch, a side tree.
#   make-engines.sh <build-dir> <tree-dir>
# <build-dir> gets the source (TeX-Live/texlive-source at the tag texlive-2026.1, svn r78399) and the build;
# <tree-dir> becomes a TeX tree that links to the installed TeX Live 2026 (texmf-dist, texmf-local, texmf-config,
# texmf.cnf) with its own texmf-var and formats and the patched binaries in bin/x86_64-linux. The installed TeX Live
# is only read. Needs docker, and ~3 GB in <build-dir>.
set -euo pipefail
HERE=$(cd "$(dirname "$0")" && pwd)
B=$(realpath -m "$1"); T=$(realpath -m "$2")
TL=${TEXLIVE:-$HOME/texlive/2026}
REV=6a300188053b8f2ded89dbd52293732a706b9c0e      # tags/texlive-2026.1 = svn r78399 (17 Mar 2026)
mkdir -p "$B" && cd "$B"
if [ ! -d src ]; then
  curl -sSL -o src.tar.gz "https://codeload.github.com/TeX-Live/texlive-source/tar.gz/$REV"
  tar xzf src.tar.gz && mv "texlive-source-$REV" src
  (cd src && patch -p1 < "$HERE/lilia-ckpt.patch")
fi
cp "$HERE"/{Dockerfile,build.sh,build-in-docker.sh} .
docker build -q -t lilia-tl-build . > /dev/null
./build-in-docker.sh
mkdir -p "$T/bin/x86_64-linux"
for x in texmf-dist texmf-config texmf-local texmf.cnf texmfcnf.lua release-texlive.txt tlpkg; do ln -sfn "$TL/$x" "$T/$x"; done
[ -d "$T/texmf-var" ] || cp -a "$TL/texmf-var" "$T/texmf-var"
cp work/texk/web2c/{pdftex,luahbtex} "$T/bin/x86_64-linux/" && strip "$T"/bin/x86_64-linux/{pdftex,luahbtex}
cp "$TL/bin/x86_64-linux/kpsewhich" "$T/bin/x86_64-linux/"
(cd "$T/bin/x86_64-linux" && ln -sfn pdftex pdflatex && ln -sfn luahbtex lualatex)
export PATH="$T/bin/x86_64-linux:$PATH"
(cd "$T/texmf-var/web2c/pdftex" && pdftex -ini -jobname=pdflatex -progname=pdflatex -etex -interaction=batchmode pdflatex.ini > /dev/null)
(cd "$T/texmf-var/web2c/luahbtex" && luahbtex -ini -jobname=lualatex -progname=lualatex -interaction=batchmode lualatex.ini > /dev/null)
echo "engines in $T/bin/x86_64-linux (E2C_BIN)"

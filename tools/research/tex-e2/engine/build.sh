#!/bin/sh
# Builds pdftex and luahbtex from TeX Live's source in ./src, out of tree in ./work. Nothing is installed.
# Runs inside the container (build-in-docker.sh).
set -e
cd /b
mkdir -p work && cd work
if [ ! -f config.status ]; then
  ../src/configure -C --disable-all-pkgs --enable-pdftex --enable-luahbtex \
    --disable-xetex --without-x --disable-shared > configure.log 2>&1
fi
make -j6 > make.log 2>&1
# The libraries the two engines link (a parallel web2c make can start before their headers exist).
for l in zlib libpng xpdf zziplib lua53 harfbuzz graphite2 pplib; do
  [ -d libs/$l ] && make -C libs/$l -j6 >> make.log 2>&1
done
cd texk/web2c
make -j6 pdftex luahbtex > web2c.log 2>&1 || make pdftex luahbtex >> web2c.log 2>&1
ls -la pdftex luahbtex

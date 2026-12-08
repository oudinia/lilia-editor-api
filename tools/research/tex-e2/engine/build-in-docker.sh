#!/bin/sh
# Run build.sh in an Ubuntu 24.04 container as the calling user, with this folder at /b.
cd "$(dirname "$0")"
exec docker run --rm -u "$(id -u):$(id -g)" -v "$PWD:/b" -w /b lilia-tl-build sh /b/build.sh

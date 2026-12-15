FROM ubuntu:24.04
RUN apt-get update && DEBIAN_FRONTEND=noninteractive apt-get install -y --no-install-recommends \
    build-essential bison flex pkg-config perl python3 ca-certificates file && rm -rf /var/lib/apt/lists/*

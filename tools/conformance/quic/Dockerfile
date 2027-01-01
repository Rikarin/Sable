# Sable.Net.Quic's endpoint for the QUIC interop runner
# (github.com/quic-interop/quic-interop-runner), built from this checkout's
# lib/ and runtime/ by the pinned released sable (tools/bootstrap/release.txt),
# in the runner's endpoint image. Built from the repository's root:
#
#     docker build -f tools/conformance/quic/Dockerfile -t sable-quic-interop .
#
# README.md beside it says how the runner is pointed at the image.
FROM ubuntu:24.04 AS build

RUN apt-get update \
    && apt-get install -y --no-install-recommends clang lld libc6-dev ca-certificates python3 \
    && rm -rf /var/lib/apt/lists/*

# The released compiler release.txt pins, checked against the checksum there
# and the release's own.
COPY tools/bootstrap/bootstrap.py tools/bootstrap/release.txt /tools/bootstrap/
RUN ln -s "$(python3 -I /tools/bootstrap/bootstrap.py fetch --into /opt/sable)" /usr/local/bin/sable \
    && sable --version

WORKDIR /src
COPY lib/ lib/
COPY runtime/ runtime/
COPY tools/conformance/quic/endpoint.sb endpoint.sb
# The checkout's lib/ and runtime/, not the copies the release embeds.
# A file is built optimized (-O2) by default; --release is a package's.
RUN SABLE_LIBRARY_SOURCE=/src sable build endpoint.sb -o /endpoint

FROM martenseemann/quic-network-simulator-endpoint:latest

COPY --from=build /endpoint /endpoint
COPY tools/conformance/quic/run_endpoint.sh /run_endpoint.sh
RUN chmod +x /run_endpoint.sh /endpoint

ENTRYPOINT [ "/run_endpoint.sh" ]

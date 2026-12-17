# Sable.Net.Quic's endpoint for the QUIC interop runner
# (github.com/quic-interop/quic-interop-runner), built from this checkout's
# lib/ and runtime/ by the pinned released sable (tools/bootstrap/release.txt),
# in the runner's endpoint image. Built from the repository's root:
#
#     docker build -f tools/conformance/quic/Dockerfile -t sable-quic-interop .
#
# README.md beside it says how the runner is pointed at the image.
FROM ubuntu:24.04 AS build

# The pin's version; .github/workflows/quic-interop.yml passes it from
# tools/bootstrap/release.txt.
ARG VERSION=0.18.0

RUN apt-get update \
    && apt-get install -y --no-install-recommends clang lld libc6-dev ca-certificates curl \
    && rm -rf /var/lib/apt/lists/*

# The released compiler, by its install script, which checks the archive
# against the release's SHA256SUMS.
RUN curl -fsSL "https://github.com/Rikarin/Sable/releases/download/v$VERSION/install.sh" -o /tmp/install.sh \
    && SABLE_HOME=/opt/sable sh /tmp/install.sh --version "$VERSION" \
    && ln -s /opt/sable/bin/sable /usr/local/bin/sable \
    && sable --version

WORKDIR /src
COPY lib/ lib/
COPY runtime/ runtime/
COPY tools/conformance/quic/endpoint.sb endpoint.sb
# The checkout's lib/ and runtime/, not the copies the release embeds.
# A file is built optimised (-O2) by default; --release is a package's.
RUN SABLE_LIBRARY_SOURCE=/src sable build endpoint.sb -o /endpoint

FROM martenseemann/quic-network-simulator-endpoint:latest

COPY --from=build /endpoint /endpoint
COPY tools/conformance/quic/run_endpoint.sh /run_endpoint.sh
RUN chmod +x /run_endpoint.sh /endpoint

ENTRYPOINT [ "/run_endpoint.sh" ]

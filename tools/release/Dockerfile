# The toolchain in a container: sable, which compiles and links in its own
# process; the C library's development files a program links with; and a clang
# for packages with C sources, `sable bindgen`, `sable fuzz` and targets whose
# runtime the release has not compiled, with the lld it links with where a link
# is left to clang. Built by release.yml from the release's own Linux archives,
# which it expects in dist/ beside this file:
#
#     docker buildx build --platform linux/amd64,linux/arm64 \
#         --build-arg VERSION=0.29.0 tools/release
#
# Ubuntu 24.04 is what the archives were packaged on, so its clang is the one
# that warmed their build cache, and a first build compiles only the program.
FROM ubuntu:24.04

ARG VERSION
ARG TARGETARCH

RUN apt-get update \
    && apt-get install -y --no-install-recommends clang lld libc6-dev ca-certificates \
    && rm -rf /var/lib/apt/lists/*

COPY dist/ /tmp/dist/
COPY install.sh /tmp/install.sh

# One sable for every user of the image, under /opt/sable; each user's own
# build cache stays in their ~/.sable.
RUN case "$TARGETARCH" in \
        amd64) rid=linux-x64 ;; \
        arm64) rid=linux-arm64 ;; \
        *) echo "no sable for $TARGETARCH" >&2; exit 1 ;; \
    esac \
    && SABLE_HOME=/opt/sable sh /tmp/install.sh --archive "/tmp/dist/sable-$VERSION-$rid.tar.gz" \
    && ln -s /opt/sable/bin/sable /usr/local/bin/sable \
    && rm -rf /tmp/dist /tmp/install.sh \
    && sable --version

WORKDIR /work
ENTRYPOINT ["sable"]
CMD ["--help"]

#!/bin/sh
# Runs the compiler's tests and the library's on Linux x64, in a container:
# docs/04 §2.5's "hello world links and runs on Linux x64", and everything
# else with it. The compiler is built in the container by the release
# tools/bootstrap/release.txt pins (bootstrap.py fetch, then stage 1: a dev
# build of compiler/, with the LLVM library tools/llvm/release.txt pins
# beside it, which stages fetches), and runs tools/compiler-tests.py and
# tools/library-tests.py.
#
#     tools/linux/test.sh [extra tools/compiler-tests.py arguments]
#
# The repository is copied into the container rather than built in place, so
# that the host's target/ directories are left alone. On an arm64 host the
# x64 container runs under emulation, which is slow but faithful.
set -eu

root=$(cd "$(dirname "$0")/../.." && pwd)
image=${SABLE_LINUX_IMAGE:-ubuntu:24.04}

docker run --rm --platform linux/amd64 \
    -v "$root":/source:ro \
    "$image" \
    sh -c '
        set -eu
        export DEBIAN_FRONTEND=noninteractive
        apt-get update -qq >/dev/null
        apt-get install -y -qq clang lldb python3 ca-certificates >/dev/null 2>&1
        # The repository without its history or local tool state (worktrees
        # under .claude can be many times the size of the tree itself).
        # (tar cannot extract under emulation, so each entry is copied.)
        mkdir /work
        for entry in /source/* /source/.[!.]*; do
            case "${entry##*/}" in
                .git | .claude | ".[!.]*") ;;
                *) cp -r "$entry" /work/ ;;
            esac
        done
        find /work -type d -name target -prune -exec rm -rf {} +
        cd /work
        uname -m
        clang --version | head -1
        python3 -I tools/bootstrap/bootstrap.py fetch
        python3 -I tools/bootstrap/bootstrap.py stages --stages 1
        sable=/work/target/stages/stage1/sable
        status=0
        python3 -I tools/compiler-tests.py --sable "$sable" '"$*"' || status=1
        python3 -I tools/library-tests.py --sable "$sable" || status=1
        exit $status
    '

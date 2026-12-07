#!/usr/bin/env bash
# Packages a release of the toolchain for this machine (#182):
#
#     tools/release/package.sh <output-directory> [--rid <rid>] [--archive <file.tar.gz>]
#                                                  [--modules] [--targets "<triple> ..."]
#                                                  [--sable <built sable>]
#
# Publishes `sable` (Release, self-contained, ReadyToRun) into
# <output-directory>, then prebuilds the host's build-cache entries into
# <output-directory>/cache — the C runtime's archive and the standard
# library's, for the dev and release profiles — with `sable cache warm
# --into`. The compiler reads that directory as prebuilt, never writing it,
# so a first build on a fresh machine compiles only the program. The cache
# is keyed by the C compiler too, so it is used where the installed clang is
# the one that warmed it, and a program is built as without it elsewhere.
#
# The library is warmed alone (Sable.Core: what a program that imports
# nothing more links), not with each module: an entry is the whole library
# for one set of imports, 5-25 MB, so every module for both profiles is more
# than a gigabyte, and a program importing two modules uses none of it.
# --modules warms each module as well, for a machine's own cache.
#
# The entries are keyed by this very build of the compiler, so they must be
# warmed by the `sable` they ship with: never copy a cache/ from another
# build, and package each platform on that platform.
#
# Self-contained: the machine it is installed on needs no .NET, only clang
# (sable compiles through it). ReadyToRun: compiled ahead of time where .NET
# can, which halves a small `sable check` against JIT compiling it each run.
#
# On Windows it runs under Git Bash (as release.yml runs it), and the
# toolchain's program is sable.exe.
#
# --rid is the .NET runtime identifier to publish for (linux-x64,
# linux-arm64, osx-arm64, win-x64, …); the host's by default. It must be one this
# machine can run, since the result warms its own cache.
#
# --archive also writes <file.tar.gz> holding the directory as
# sable-<version>-<rid>/, which is what a GitHub release carries and what
# tools/release/install.sh and `sable toolchain install` install.
#
# --targets warms other targets too (each needs its sysroot; see
# `sable build --help`).
#
# --sable packages a sable already built instead of publishing the C#: the
# compiler in Sable (compiler/, #496), as release.yml builds it with the
# released compiler tools/bootstrap/release.txt pins. It carries the library
# and the runtime in itself, so the package is sable (sable.exe) alone, where
# the C#'s is. No cache is warmed: the port neither writes nor reads
# prebuilt entries yet (TODO(#496) in compiler/src/Driver/CacheCommand.sb),
# so a first build on a fresh machine compiles the runtime and the library
# too. --rid then only names the archive, and --modules and --targets do
# nothing.
set -euo pipefail

usage() {
    echo "usage: $0 <output-directory> [--rid <rid>] [--archive <file.tar.gz>] [--modules] [--targets \"<triple> ...\"] [--sable <built sable>]" >&2
    exit 2
}

[[ $# -ge 1 ]] || usage
root=$(cd "$(dirname "$0")/../.." && pwd)
output=$1
shift
rid=""
archive=""
targets=""
built=""
imports=(--import Sable.Core)
while [[ $# -gt 0 ]]; do
    case $1 in
        --rid) rid=${2:?}; shift 2 ;;
        --archive) archive=${2:?}; shift 2 ;;
        --targets) targets=${2:?}; shift 2 ;;
        --modules) imports=(); shift ;;
        --sable) built=${2:?}; shift 2 ;;
        *) usage ;;
    esac
done

if [[ -z $rid ]]; then
    case "$(uname -s)-$(uname -m)" in
        Linux-x86_64) rid=linux-x64 ;;
        Linux-aarch64 | Linux-arm64) rid=linux-arm64 ;;
        Darwin-arm64) rid=osx-arm64 ;;
        Darwin-x86_64) rid=osx-x64 ;;
        MINGW*-x86_64 | MSYS*-x86_64 | CYGWIN*-x86_64) rid=win-x64 ;;
        *) echo "$0: no .NET runtime identifier for $(uname -s) $(uname -m); pass --rid" >&2; exit 2 ;;
    esac
fi

# Git Bash's own tools (cp, tar) take its paths, not D:\... ones: tar reads
# 'D:' as a remote host. Windows programs are given them converted back.
if command -v cygpath >/dev/null 2>&1; then
    output=$(cygpath -u "$output")
fi

case $rid in
    win-*) sable="$output/sable.exe" ;;
    *) sable="$output/sable" ;;
esac

rm -rf "$output"
if [[ -n $built ]]; then
    if command -v cygpath >/dev/null 2>&1; then
        built=$(cygpath -u "$built")
    fi
    [[ -f $built ]] || { echo "$0: no sable at '$built'" >&2; exit 2; }
    mkdir -p "$output"
    cp "$built" "$sable"
else
    dotnet publish "$root/src/Sable.Driver" -c Release -r "$rid" --self-contained \
        -p:PublishReadyToRun=true -m:2 -o "$output" --nologo -v quiet

    for profile in dev release; do
        "$sable" cache warm --profile "$profile" ${imports[@]+"${imports[@]}"} --into "$output/cache"
        for target in $targets; do
            "$sable" cache warm --target "$target" --profile "$profile" ${imports[@]+"${imports[@]}"} --into "$output/cache"
        done
    done
fi

# sable.exe ends its lines with \r\n.
version=$("$sable" --version | tr -d '\r' | awk '{ print $2 }')
echo "packaged $("$sable" --version) for $rid in $output"

if [[ -n $archive ]]; then
    staging=$(mktemp -d)
    trap 'rm -rf "$staging"' EXIT
    name="sable-$version-$rid"
    cp -R "$output" "$staging/$name"
    mkdir -p "$(dirname "$archive")"
    archive=$(cd "$(dirname "$archive")" && pwd)/$(basename "$archive")
    tar -C "$staging" -czf "$archive" "$name"
    echo "archived $name in $archive"
fi

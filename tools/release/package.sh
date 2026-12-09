#!/usr/bin/env bash
# Packages a release of the toolchain for this machine (#182):
#
#     tools/release/package.sh <output-directory> --sable <built sable>
#                              [--rid <rid>] [--archive <file.tar.gz>]
#                              [--modules] [--targets "<triple> ..."]
#
# Copies the compiler (compiler/ built with --release, as release.yml builds
# it from the released compiler tools/bootstrap/release.txt pins) into
# <output-directory>: it carries the library and the runtime in itself, so
# the package is sable (sable.exe) and its cache. Then prebuilds the host's
# build-cache entries into <output-directory>/cache — the C runtime's
# archive and the standard library's, for the dev profile — with `sable
# cache warm --into`. The compiler reads cache/ beside itself as prebuilt,
# never writing it, so a first build on a fresh machine compiles only the
# program. The cache is keyed by the C compiler too, so it is used where the
# installed clang is the one that warmed it, and a program is built as
# without it elsewhere. The release profile compiles each program whole,
# with nothing kept to warm.
#
# The library is warmed alone (Sable.Core: what a program that imports
# nothing more links), not with each module: an entry is the whole library
# for one set of imports, 5-25 MB, so every module is hundreds of megabytes,
# and a program importing two modules uses none of it. --modules warms each
# module as well, for a machine's own cache.
#
# The entries are keyed by this very build of the compiler, so they must be
# warmed by the `sable` they ship with: never copy a cache/ from another
# build, and package each platform on that platform.
#
# The machine it is installed on needs only clang (sable compiles through
# it). On Windows it runs under Git Bash (as release.yml runs it), and the
# toolchain's program is sable.exe.
#
# --rid names the platform in the archive's name (linux-x64, linux-arm64,
# osx-arm64, win-x64, …); the host's by default. It must be this machine's,
# since the result warms its own cache.
#
# --archive also writes <file.tar.gz> holding the directory as
# sable-<version>-<rid>/, which is what a GitHub release carries and what
# tools/release/install.sh and `sable toolchain install` install.
#
# --targets warms other targets too (each needs its sysroot; see
# `sable build --help`).
set -euo pipefail

usage() {
    echo "usage: $0 <output-directory> --sable <built sable> [--rid <rid>] [--archive <file.tar.gz>] [--modules] [--targets \"<triple> ...\"]" >&2
    exit 2
}

[[ $# -ge 1 ]] || usage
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
[[ -n $built ]] || usage

if [[ -z $rid ]]; then
    case "$(uname -s)-$(uname -m)" in
        Linux-x86_64) rid=linux-x64 ;;
        Linux-aarch64 | Linux-arm64) rid=linux-arm64 ;;
        Darwin-arm64) rid=osx-arm64 ;;
        Darwin-x86_64) rid=osx-x64 ;;
        MINGW*-x86_64 | MSYS*-x86_64 | CYGWIN*-x86_64) rid=win-x64 ;;
        *) echo "$0: no platform name for $(uname -s) $(uname -m); pass --rid" >&2; exit 2 ;;
    esac
fi

# Git Bash's own tools (cp, tar) take its paths, not D:\... ones: tar reads
# 'D:' as a remote host. Windows programs are given them converted back.
if command -v cygpath >/dev/null 2>&1; then
    output=$(cygpath -u "$output")
    built=$(cygpath -u "$built")
fi
[[ -f $built ]] || { echo "$0: no sable at '$built'" >&2; exit 2; }

case $rid in
    win-*) sable="$output/sable.exe" ;;
    *) sable="$output/sable" ;;
esac

rm -rf "$output"
mkdir -p "$output"
cp "$built" "$sable"

"$sable" cache warm --profile dev ${imports[@]+"${imports[@]}"} --into "$output/cache"
for target in $targets; do
    "$sable" cache warm --target "$target" --profile dev ${imports[@]+"${imports[@]}"} --into "$output/cache"
done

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

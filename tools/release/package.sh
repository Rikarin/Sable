#!/usr/bin/env bash
# Packages a release of the toolchain for this machine (#182):
#
#     tools/release/package.sh <output-directory> --sable <built sable>
#                              [--rid <rid>] [--archive <file.tar.gz>]
#                              [--llvm <directory>] [--modules]
#                              [--targets "<triple> ..."]
#
# Copies the compiler (compiler/ built with --release, as release.yml builds
# it from the released compiler tools/bootstrap/release.txt pins) into
# <output-directory>: it carries the library and the runtime in itself, so
# the package is sable (sable.exe), the library it emits code through
# (sable-llvm.so, .dylib or .dll, #926) beside it with its licenses in
# licenses/llvm/, those of the data the library's tables are made from in
# licenses/, and its cache. Then prebuilds the host's
# build-cache entries into <output-directory>/cache with `sable cache warm
# --output`: the runtime's bitcode in each profile (minimal, standard, full),
# which clang on this machine makes and every build compiles its runtime
# from in process (docs/05 §5.8), the runtime of the dev and
# release profiles and of a file built by itself, the standard library's
# archive for each of the two profiles (#4294), and that the library checks,
# with its symbols (#703). The compiler reads cache/ beside itself as prebuilt, never
# writing it, so a first build on a fresh machine compiles only the
# program, and no build of a program without C of its own runs a C
# compiler. The release profile's archive is the one a package's release
# build takes that sets none of its own options: -O3, ThinLTO.
#
# On Windows, compiler-rt's builtins (clang_rt.builtins-<arch>.lib, what a
# program may call that Microsoft's C runtime has not: 128-bit division,
# F16) are copied from this machine's clang into lib/, where the compiler
# links them from.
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
# --llvm names a directory bootstrap.py fetch-llvm filled (the library and
# licenses/); without it, fetch-llvm downloads the library
# tools/llvm/release.txt pins into a temporary directory. It is in the
# package before the cache is warmed, which emits code through it.
#
# The machine it runs on needs clang, which makes the runtime's bitcode; the
# machine the package is installed on needs none, but for a package's own C
# sources. Bitcode is read by a newer LLVM, not an older: the clang here
# must be of LLVM tools/llvm/release.txt's major version or older. On
# Windows it runs under Git Bash (as release.yml runs it), and the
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
    echo "usage: $0 <output-directory> --sable <built sable> [--rid <rid>] [--archive <file.tar.gz>] [--llvm <directory>] [--modules] [--targets \"<triple> ...\"]" >&2
    exit 2
}

[[ $# -ge 1 ]] || usage
output=$1
shift
rid=""
archive=""
targets=""
built=""
llvm=""
imports=(--import Sable.Core)
while [[ $# -gt 0 ]]; do
    case $1 in
        --rid) rid=${2:?}; shift 2 ;;
        --archive) archive=${2:?}; shift 2 ;;
        --targets) targets=${2:?}; shift 2 ;;
        --modules) imports=(); shift ;;
        --sable) built=${2:?}; shift 2 ;;
        --llvm) llvm=${2:?}; shift 2 ;;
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
    [[ -z $llvm ]] || llvm=$(cygpath -u "$llvm")
fi
[[ -f $built ]] || { echo "$0: no sable at '$built'" >&2; exit 2; }

case $rid in
    win-*) sable="$output/sable.exe"; library=sable-llvm.dll ;;
    osx-*) sable="$output/sable"; library=sable-llvm.dylib ;;
    *) sable="$output/sable"; library=sable-llvm.so ;;
esac

# The temporary directories, removed on the way out.
temporaries=()
trap 'rm -rf ${temporaries[@]+"${temporaries[@]}"}' EXIT

if [[ -z $llvm ]]; then
    root=$(cd "$(dirname "$0")/../.." && pwd)
    python=""
    for candidate in python3 python; do
        if "$candidate" -c "import sys" >/dev/null 2>&1; then python=$candidate; break; fi
    done
    [[ -n $python ]] || { echo "$0: no Python to fetch sable-llvm with: pass --llvm" >&2; exit 2; }
    llvm=$(mktemp -d)
    temporaries+=("$llvm")
    "$python" -I "$root/tools/bootstrap/bootstrap.py" fetch-llvm --into "$llvm" >/dev/null
fi
[[ -f $llvm/$library && -d $llvm/licenses ]] || { echo "$0: no $library and licenses/ in '$llvm'" >&2; exit 2; }

rm -rf "$output"
mkdir -p "$output/licenses/llvm"
cp "$built" "$sable"
cp "$llvm/$library" "$output/$library"
cp "$llvm"/licenses/* "$output/licenses/llvm/"
# Of the data and the sources the library's tables are made from.
cp "$(cd "$(dirname "$0")/../.." && pwd)"/licenses/*.txt "$output/licenses/"

case $rid in
    win-*)
        builtins=$("${CC:-clang}" --rtlib=compiler-rt -print-libgcc-file-name | tr -d '\r')
        command -v cygpath >/dev/null 2>&1 && builtins=$(cygpath -u "$builtins")
        [[ -f $builtins ]] || { echo "$0: clang has no compiler-rt builtins at '$builtins'" >&2; exit 2; }
        mkdir -p "$output/lib"
        cp "$builtins" "$output/lib/"
        ;;
esac

for profile in dev release; do
    "$sable" cache warm --profile "$profile" ${imports[@]+"${imports[@]}"} --output "$output/cache"
    for target in $targets; do
        "$sable" cache warm --target "$target" --profile "$profile" ${imports[@]+"${imports[@]}"} --output "$output/cache"
    done
done

# sable.exe ends its lines with \r\n.
version=$("$sable" --version | tr -d '\r' | awk '{ print $2 }')
echo "packaged $("$sable" --version) for $rid in $output"

if [[ -n $archive ]]; then
    staging=$(mktemp -d)
    temporaries+=("$staging")
    name="sable-$version-$rid"
    cp -R "$output" "$staging/$name"
    mkdir -p "$(dirname "$archive")"
    archive=$(cd "$(dirname "$archive")" && pwd)/$(basename "$archive")
    tar -C "$staging" -czf "$archive" "$name"
    echo "archived $name in $archive"
fi

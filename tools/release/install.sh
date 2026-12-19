#!/bin/sh
# Installs or updates the Sable toolchain from a GitHub release:
#
#     curl -fsSL https://github.com/Rikarin/Sable/releases/latest/download/install.sh | sh
#
# Run again to update; pass a version to install that one instead:
#
#     curl -fsSL https://github.com/Rikarin/Sable/releases/latest/download/install.sh | sh -s -- --version 0.5.0
#
# The toolchain goes into $SABLE_HOME/toolchains/<version> (SABLE_HOME is
# ~/.sable by default), beside any installed before it, which is where `sable
# toolchain` keeps them; $SABLE_HOME/bin/sable is pointed at it, which makes
# it the default (a link to ../toolchains/<version>/sable, written beside the
# old one and moved over it: `sable toolchain default` reads and writes the
# same link, and switches between installed versions without this script). A
# workspace that pins another installed version (`sable toolchain pin`) is
# still built with that one. The download is checked against the release's
# SHA256SUMS.
#
# Options:
#     --version <version>    install that version, not the latest
#     --archive <file>       install a release archive already on disk, as
#                            release.yml checks one (no download, no checksum)
#     --no-link              install, but leave $SABLE_HOME/bin/sable (the
#                            default) as it is
#
# sable ships its runtime compiled and links in its own process: a C compiler
# is needed only for C a package brings and for 'sable fuzz'. A link needs the
# system's C library (glibc's development files on Linux, the SDK on macOS):
# the script says how to install what is missing.
set -eu

repository=${SABLE_REPOSITORY:-Rikarin/Sable}
home=${SABLE_HOME:-$HOME/.sable}
version=${SABLE_VERSION:-}
archive=""
link=1

say() { printf '%s\n' "$*" >&2; }
fail() { say "error: $*"; exit 1; }

while [ $# -gt 0 ]; do
    case $1 in
        --version) [ $# -ge 2 ] || fail "--version needs a version"; version=${2#v}; shift 2 ;;
        --archive) [ $# -ge 2 ] || fail "--archive needs a file"; archive=$2; shift 2 ;;
        --no-link) link=0; shift ;;
        -h | --help) sed -n '2,/^set -eu/p' "$0" 2>/dev/null | sed -e '$d' -e 's/^# \{0,1\}//'; exit 0 ;;
        *) fail "unknown option '$1' (--help lists them)" ;;
    esac
done

case "$(uname -s)" in
    Linux) os=linux ;;
    Darwin) os=osx ;;
    MINGW* | MSYS* | CYGWIN*) fail "on Windows, install with install.ps1 from PowerShell: irm https://github.com/$repository/releases/latest/download/install.ps1 | iex" ;;
    *) fail "there is no release of sable for $(uname -s) yet: build it from source (CONTRIBUTING.md)" ;;
esac
case "$(uname -m)" in
    x86_64 | amd64) arch=x64 ;;
    aarch64 | arm64) arch=arm64 ;;
    *) fail "there is no release of sable for $(uname -m) yet: build it from source (CONTRIBUTING.md)" ;;
esac
rid=$os-$arch
if [ "$rid" = osx-x64 ]; then
    fail "there is no release of sable for Intel Macs yet: build it from source (CONTRIBUTING.md)"
fi

temporary=$(mktemp -d)
trap 'rm -rf "$temporary"' EXIT INT TERM

download() { # <url> <file>
    if command -v curl >/dev/null 2>&1; then
        curl -fsSL --proto '=https' --tlsv1.2 -o "$2" "$1"
    elif command -v wget >/dev/null 2>&1; then
        wget -q --https-only -O "$2" "$1"
    else
        fail "neither curl nor wget is installed, so the release cannot be downloaded"
    fi
}

sha256() {
    if command -v sha256sum >/dev/null 2>&1; then
        sha256sum "$1" | cut -d ' ' -f 1
    elif command -v shasum >/dev/null 2>&1; then
        shasum -a 256 "$1" | cut -d ' ' -f 1
    else
        fail "neither sha256sum nor shasum is installed, so the download cannot be checked"
    fi
}

if [ -n "$archive" ]; then
    [ -f "$archive" ] || fail "no archive at '$archive'"
    name=$(basename "$archive" .tar.gz)
    version=${name#sable-}
    version=${version%-"$rid"}
    [ "$version" != "$name" ] && [ -n "$version" ] || fail "'$archive' is not named sable-<version>-$rid.tar.gz"
else
    if [ -z "$version" ]; then
        # The latest release's tag, from where github.com/…/releases/latest
        # redirects to: no API call, so no rate limit.
        if command -v curl >/dev/null 2>&1; then
            latest=$(curl -fsSLI --proto '=https' -o /dev/null -w '%{url_effective}' "https://github.com/$repository/releases/latest")
        else
            latest=$(wget -q --https-only --max-redirect=5 -S --spider "https://github.com/$repository/releases/latest" 2>&1 | sed -n 's/^ *Location: //p' | tail -n 1)
        fi
        version=${latest##*/v}
        [ -n "$version" ] && [ "$version" != "$latest" ] || fail "cannot find the latest release of $repository"
    fi

    name=sable-$version-$rid
    base=https://github.com/$repository/releases/download/v$version
    say "Downloading sable $version for $rid"
    download "$base/$name.tar.gz" "$temporary/$name.tar.gz" || fail "no $name.tar.gz in release v$version of $repository"
    download "$base/SHA256SUMS" "$temporary/SHA256SUMS" || fail "no SHA256SUMS in release v$version of $repository"
    expected=$(awk -v file="$name.tar.gz" '$2 == file || $2 == "*" file { print $1 }' "$temporary/SHA256SUMS")
    [ -n "$expected" ] || fail "SHA256SUMS of v$version does not list $name.tar.gz"
    [ "$(sha256 "$temporary/$name.tar.gz")" = "$expected" ] || fail "$name.tar.gz does not match its checksum in SHA256SUMS: not installed"
    archive=$temporary/$name.tar.gz
fi

toolchains=$home/toolchains
target=$toolchains/$version
if [ -x "$target/sable" ]; then
    say "sable $version is already installed in $target"
else
    mkdir -p "$toolchains"
    tar -xzf "$archive" -C "$temporary"
    [ -x "$temporary/$name/sable" ] || fail "$(basename "$archive") has no $name/sable in it"
    # Moved in whole, so an interrupted install leaves nothing half there.
    rm -rf "$target.tmp"
    mv "$temporary/$name" "$target.tmp"
    mv "$target.tmp" "$target"
    say "Installed sable $version in $target"
fi

if [ "$link" = 1 ]; then
    mkdir -p "$home/bin"
    ln -sf "../toolchains/$version/sable" "$home/bin/sable.tmp"
    mv -f "$home/bin/sable.tmp" "$home/bin/sable"
    say "$home/bin/sable is now $("$home/bin/sable" --version)"
fi

case "$link:$PATH:" in
    0:* | *":$home/bin:"*) ;;
    *)
        say ""
        say "$home/bin is not on your PATH: add it in your shell's profile,"
        say "    export PATH=\"$home/bin:\$PATH\""
        ;;
esac

if [ "$os" = osx ]; then
    if ! xcrun --show-sdk-path >/dev/null 2>&1; then
        say ""
        say "warning: a program links with macOS's SDK, and there is none here:"
        say "    xcode-select --install"
    fi
elif [ ! -e /usr/lib/x86_64-linux-gnu/crt1.o ] && [ ! -e /usr/lib/aarch64-linux-gnu/crt1.o ] && [ ! -e /usr/lib64/crt1.o ] && [ ! -e /usr/lib/crt1.o ]; then
    say ""
    say "warning: a program links with the C library's start files, and there are none here:"
    say "    install them with your package manager, such as 'sudo apt-get install libc6-dev libgcc-13-dev'"
fi

if ! command -v "${CC:-clang}" >/dev/null 2>&1; then
    say ""
    say "note: there is no '${CC:-clang}' here: a package's own C sources and 'sable fuzz' need one"
fi

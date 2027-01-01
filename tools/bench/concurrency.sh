#!/usr/bin/env bash
# The concurrency benchmarks (benchmarks/concurrency): the harness's, as jobs
# with no pool (SABLE_WORKERS=0, stage 2's single executor on the main
# thread), with one worker and with one per core, each compared with the
# first; then the program 'sleepers' with each; then the same in .NET, Go and
# Swift (benchmarks/concurrency/compare), each where its compiler is on the
# PATH. docs/04 ("Async, as implemented") records them, and the Benchmarks
# workflow's 'concurrency' job runs them.
#
#   tools/bench/concurrency.sh                       # every benchmark, and the ports
#   tools/bench/concurrency.sh PingPong --samples 5  # some, and 'sable bench' options
#   REQUIRE=dotnet,go tools/bench/concurrency.sh     # fails if either is not there
#
# A program's peak memory is GNU time's, where there is one (Linux); the
# ports' sleepers say their own besides.
#
# REQUIRE names dotnet, go or swift, apart by commas or spaces, and not with
# arguments, which leave the ports out.
set -euo pipefail

required=" "
for name in $(printf '%s' "${REQUIRE:-}" | tr ',' ' '); do
    case "$name" in
        dotnet | go | swift) required="$required$name " ;;
        *) echo "concurrency.sh: REQUIRE names '$name', which is none of dotnet, go and swift" >&2; exit 2 ;;
    esac
done
if [[ "$required" != " " && $# -ne 0 ]]; then
    echo "concurrency.sh: REQUIRE is for the ports, which a run with arguments leaves out" >&2
    exit 2
fi

root="$(cd "$(dirname "$0")/../.." && pwd)"
. "$root/tools/sable-executable.sh"
sable="$(sable_executable Release)"

cores="$(getconf _NPROCESSORS_ONLN)"
"$sable" bench "$root/benchmarks/concurrency" --launches 1 \
    --job "0 workers=SABLE_WORKERS=0" --job "1 worker=SABLE_WORKERS=1" --job "$cores workers=SABLE_WORKERS=$cores" "$@"

if [[ $# -ne 0 ]]; then
    exit 0
fi

out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT

# The command, with its peak memory after, where GNU time can say it.
peak() {
    if /usr/bin/time --version >/dev/null 2>&1; then
        /usr/bin/time -f "  peak rss %M KiB" "$@" 2>&1
    else
        "$@"
    fi
}

"$sable" build "$root/benchmarks/concurrency/sleepers/sleepers.sb" -o "$out/sleepers" >/dev/null
for workers in 0 1 "$cores"; do
    SABLE_WORKERS="$workers" peak "$out/sleepers" | sed "s/^/sleepers, $workers workers: /"
done

# Each port's parts in a process of its own, so that what the sleepers hold
# is theirs alone: spawn+await, ping-pong, a million sleepers, and the
# fan-out over loopback (Swift's has no fan-out). A port whose compiler is
# missing, or that does not build or run, is said so and passed over, unless
# REQUIRE names it.
compare="$root/benchmarks/concurrency/compare"
failed=()
port() {
    local name="$1"
    shift
    for part in spawn ping sleep fanout; do
        if [[ "$part" == sleep ]]; then
            peak "$@" "$part" | sed "s/^/$name: /" || return 1
        else
            "$@" "$part" | sed "s/^/$name: /" || return 1
        fi
    done
}

# The port of the language 'key' (named 'name'), with the compiler 'tool':
# built by the rest of the arguments' command, then run.
compared() {
    local key="$1" name="$2" tool="$3" binary="$4"
    shift 4
    if ! command -v "$tool" >/dev/null; then
        echo "$name: not compared, $tool is not on the PATH"
    elif ! "$@" >"$out/$key.log" 2>&1; then
        cat "$out/$key.log"
        echo "$name: did not build"
    elif ! port "$name" "$binary"; then
        echo "$name: failed"
    else
        return 0
    fi

    if [[ "$required" == *" $key "* ]]; then
        failed+=("$key")
    fi

    return 0
}

# The launcher the build makes, not 'dotnet compare.dll' in a function:
# GNU time runs a program, and its peak is the program's.
compared dotnet ".NET" dotnet "$out/dotnet/compare" dotnet build "$compare" -c Release -o "$out/dotnet" -nologo
compared go "Go" go "$out/go-bench" go build -C "$compare" -o "$out/go-bench" bench.go
compared swift "Swift" swiftc "$out/swift-bench" swiftc -O "$compare/bench.swift" -o "$out/swift-bench"

if [[ ${#failed[@]} -gt 0 ]]; then
    echo "required, and not compared: ${failed[*]}" >&2
    exit 1
fi

#!/usr/bin/env bash
# Sable programs under ThreadSanitizer: the runtime compiled with
# -fsanitize=thread, and the program's own functions instrumented too, by
# the compiler in its own process ('sable build --emit obj --sanitize
# thread': each marked sanitize_thread and ThreadSanitizer's passes run, as
# clang's -fsanitize=thread does to C), linked by clang, which reads no IR
# (#1234), and run with SABLE_CHECK_LEAKS set. Prints each program's reports' summaries; nothing
# but the program's own output means no race was seen. Fails when a program
# does, or reports a race or a leak (CI's tsan job).
#
#   tools/tsan/run.sh benchmarks/concurrency/*/*.sb examples/04-async-service.sb
set -euo pipefail

root="$(cd "$(dirname "$0")/../.." && pwd)"
. "$root/tools/sable-executable.sh"
sable="$(sable_executable Debug)"

cc="${CC:-clang}"
out="$(mktemp -d)"
trap 'rm -rf "$out"' EXIT

"$cc" -O1 -g -fsanitize=thread -c "$root/runtime/sable_runtime.c" -o "$out/runtime.o"
status=0
for program in "$@"; do
    name="$(basename "$program" .sb)"
    "$sable" build "$program" -O1 --emit obj --sanitize thread -o "$out/$name.o"
    "$cc" -fsanitize=thread "$out/$name.o" "$out/runtime.o" -lm -ldl -pthread -o "$out/$name"
    echo "== $program"
    if ! SABLE_CHECK_LEAKS=1 "$out/$name" > "$out/$name.out" 2> "$out/$name.err"; then
        echo "$program failed:"
        tail -n 20 "$out/$name.err"
        status=1
    fi

    grep -E "SUMMARY|leaked" "$out/$name.err" | sort | uniq -c || true
    if grep -qE "SUMMARY|leaked" "$out/$name.err"; then
        status=1
    fi
done

exit $status

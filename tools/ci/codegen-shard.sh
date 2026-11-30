#!/usr/bin/env bash
# Splits Sable.CodeGen.Tests into shards by test class, for CI to run in
# parallel jobs, and prints what `dotnet test --filter` takes for one of them.
#
#   tools/ci/codegen-shard.sh <shard>             the filter for shard 1..N
#   tools/ci/codegen-shard.sh --classes <shard>   its classes, one a line
#   tools/ci/codegen-shard.sh --count             N
#   tools/ci/codegen-shard.sh --plan              each class's shard and weight, and each shard's total
#
# The classes are those the project's files declare at their top level;
# ShardTests checks that every class with tests in the built assembly is
# among them, so a test class this cannot see fails the build rather than
# going unrun. Each class has a weight: the seconds its tests took on macOS
# in CI, from tools/ci/codegen-weights.txt (tools/ci/codegen-weights.py
# writes it from a run's test results), or the median of those for a class
# it does not list. The heaviest class goes first, each to the shard with
# the least weight so far (the first of those that tie): the same
# assignment on every OS, every class in exactly one shard, and shards
# about as long as each other. N is also the matrix of the codegen job in
# .github/workflows/ci.yml, which ShardTests holds to it.
set -euo pipefail

count=5
root="$(cd "$(dirname "${BASH_SOURCE[0]}")/../.." && pwd)"
weights="$root/tools/ci/codegen-weights.txt"
export LC_ALL=C

classes() {
    # 'public sealed class XTests', 'public sealed partial class DocTests', ...
    sed -n -E 's/^public ((sealed|static|abstract|partial) )*class ([A-Za-z_][A-Za-z0-9_]*).*/\3/p' "$root"/tests/Sable.CodeGen.Tests/*.cs | sort -u
}

# 'Class weight' for every class, the heaviest first, then by name.
weighed() {
    awk -v listed="$weights" '
        BEGIN {
            n = 0
            while ((getline line < listed) > 0) {
                if (line ~ /^[A-Za-z_]/) {
                    split(line, f, /[ \t]+/)
                    weight[f[1]] = f[2] + 0
                    sorted[++n] = f[2] + 0
                }
            }
            # The median of the listed weights, for a class not listed.
            for (i = 2; i <= n; i++) {
                v = sorted[i]
                for (j = i - 1; j >= 1 && sorted[j] > v; j--) sorted[j + 1] = sorted[j]
                sorted[j + 1] = v
            }
            otherwise = n > 0 ? sorted[int((n + 1) / 2)] : 1
        }
        { print $1, ($1 in weight ? weight[$1] : otherwise) }
    ' < <(classes) | sort -k2,2nr -k1,1
}

# 'Class shard weight', in the order classes are placed.
plan() {
    weighed | awk -v count="$count" '
        {
            best = 1
            for (s = 2; s <= count; s++) if (total[s] < total[best]) best = s
            total[best] += $2
            print $1, best, $2
        }
    '
}

in_shard() {
    plan | awk -v shard="$1" '$2 == shard { print $1 }' | sort
}

case "${1:-}" in
    --count)
        echo "$count"
        ;;
    --classes)
        in_shard "${2:?usage: $0 --classes <shard>}"
        ;;
    --plan)
        plan | awk '{ total[$2] += $3; print } END { for (s in total) print "shard", s, total[s] }'
        ;;
    [0-9]*)
        if [ "$1" -lt 1 ] || [ "$1" -gt "$count" ]; then
            echo "there are $count shards: 1 to $count" >&2
            exit 2
        fi

        # 'Name.' so that one class's name is never taken for the start of another's.
        in_shard "$1" | sed 's/.*/FullyQualifiedName~Sable.CodeGen.Tests.&./' | paste -sd '|' -
        ;;
    *)
        echo "usage: $0 <shard> | --classes <shard> | --count | --plan" >&2
        exit 2
        ;;
esac

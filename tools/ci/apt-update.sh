#!/usr/bin/env bash
# apt-get update for a CI job on a GitHub-hosted Ubuntu runner.
#
# The runner image lists Microsoft's package feed (packages.microsoft.com)
# among its apt sources. Nothing here installs from it but libmsquic, and
# it has refused runners with 403, which fails the whole update and with it
# the job. So it is dropped, unless --microsoft is given by a job that
# installs from it. The update is tried three times either way.
set -euo pipefail

keep_microsoft=0
if [ "${1:-}" = "--microsoft" ]; then
    keep_microsoft=1
fi

if [ "$keep_microsoft" -eq 0 ]; then
    sudo rm -f /etc/apt/sources.list.d/microsoft-prod.list /etc/apt/sources.list.d/microsoft-prod.sources
fi

for attempt in 1 2 3; do
    if sudo apt-get update -qq; then
        exit 0
    fi

    echo "apt-get update failed (attempt $attempt of 3)" >&2
    sleep $((attempt * 15))
done

exit 1

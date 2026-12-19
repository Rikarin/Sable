#!/bin/bash
# The interop runner's entry to the endpoint: the network simulator's
# routes set up, the client waiting for the simulator; then endpoint, which
# reads ROLE, TESTCASE, REQUESTS, QLOGDIR and SSLKEYLOGFILE itself and ends with 127 for a
# case it does not know.
set -e

/setup.sh

if [ "$ROLE" == "client" ]; then
    /wait-for-it.sh sim:57832 -s -t 30
fi

exec /endpoint

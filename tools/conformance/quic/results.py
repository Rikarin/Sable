"""The QUIC interop runner's results for Sable, as a Markdown table.

    python3 -I tools/conformance/quic/results.py --cases handshake,transfer \\
        --peers quiche,quinn sable-server.json sable-client.json

Reads the files the runner writes with -j (quic-interop-runner's
interop.py, _export_results: "clients" and "servers", and "results" and
"measurements", each a list of a pair's for each client, then each server, in
that order: goodput and crosstraffic are measurements), and prints a table of
each pair Sable is one side of with each peer, a column a case: passed (and
the rate a measurement came to), failed, unsupported, or not run (no result:
the pair was not run, or the runner skipped it when an endpoint did not end an
unknown case with 127). Every case asked for must have passed for each pair,
both ways, but for those of EXPLAINED, whose reason is printed under the
table; anything else, unsupported included, fails it. Exits with 1 if any did not."""

import argparse
import json
import pathlib
import sys

SABLE = "sable"

MOVES = "does not move to the server's preferred address, so the runner sees one path"

# What a peer cannot pass, whatever Sable does, with how it ends and why, as
# read in the peer's source: (server, client, case): (result, reason). One
# that passes after all is said to, to be taken out.
EXPLAINED = {
    ("sable", "quiche", "chacha20"): ("unsupported", "quiche's client ends the case with 127 (its run_endpoint.sh)"),
    ("sable", "quiche", "connectionmigration"): ("failed", f"quiche's client {MOVES}: it passes over the parameter"),
    ("sable", "quinn", "connectionmigration"): ("failed", f"quinn's client {MOVES}: it keeps the parameter's connection id alone"),
    ("quiche", "sable", "connectionmigration"): ("unsupported", "quiche's server ends the case with 127"),
    ("quinn", "sable", "connectionmigration"): ("unsupported", "quinn's server ends the case with 127"),
}

MARKS = {"succeeded": "passed", "failed": "**failed**", "unsupported": "**unsupported**", None: "**not run**"}


def read(paths):
    """Each pair's results, {(server, client): {case: (result, details)}}, of
    every file: a measurement's details are its rate, a test has none."""
    results = {}
    for path in paths:
        if not pathlib.Path(path).exists():
            print(f"{path}: no results (the runner did not get to write them)", file=sys.stderr)
            continue
        with open(path, encoding="utf-8") as f:
            data = json.load(f)
        names = {abbreviation: test["name"] for abbreviation, test in data["tests"].items()}
        pairs = [(server, client) for client in data["clients"] for server in data["servers"]]
        for rows in (data["results"], data.get("measurements") or [[]] * len(pairs)):
            for pair, row in zip(pairs, rows, strict=True):
                results.setdefault(pair, {}).update({names.get(each["abbr"], each["name"]): (each["result"], each.get("details")) for each in row})
    return results


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--cases", required=True, help="the cases that must pass, comma-separated")
    parser.add_argument("--peers", required=True, help="the implementations Sable is run against, comma-separated")
    parser.add_argument("results", nargs="+", help="the runner's -j files")
    arguments = parser.parse_args()
    cases = [case for case in arguments.cases.split(",") if case]
    peers = [peer for peer in arguments.peers.split(",") if peer]

    if not cases or not peers:
        parser.error("no case or no peer is named, so nothing would be held to anything")

    results = read(arguments.results)
    pairs = [(SABLE, peer) for peer in peers] + [(peer, SABLE) for peer in peers]
    failed = 0
    notes = []
    print("| Server | Client | " + " | ".join(cases) + " |")
    print("|---|---|" + "---|" * len(cases))
    for server, client in pairs:
        row = results.get((server, client), {})
        cells = []
        for case in cases:
            result, details = row.get(case, (None, None))
            expected, reason = EXPLAINED.get((server, client, case), (None, None))
            mark = MARKS.get(result, result)
            if result == "succeeded" and details:
                mark += f", {details}"
            if reason and result == expected:
                notes.append(f"{server} and {client}, {case}: {reason}.")
                mark = f"{result} ({len(notes)})"
            elif result != "succeeded":
                failed += 1
            elif reason:
                notes.append(f"{server} and {client}, {case}: passes now; take it out of results.py's EXPLAINED.")
                mark += f" ({len(notes)})"
            cells.append(mark)
        print(f"| {server} | {client} | " + " | ".join(cells) + " |")
    print()
    for index, note in enumerate(notes):
        print(f"{index + 1}. {note}")
    if notes:
        print()
    total = len(pairs) * len(cases)
    print(f"{failed} of {total} did not pass and are not explained." if failed else f"All {total} passed or are explained.")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())

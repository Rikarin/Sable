"""The QUIC interop runner's results for Sable, as a Markdown table.

    python3 -I tools/conformance/quic/results.py --cases handshake,transfer \\
        --peers quiche,quinn sable-server.json sable-client.json

Reads the files the runner writes with -j (quic-interop-runner's
interop.py, _export_results: "clients" and "servers", and "results", a list
of a pair's results for each client, then each server, in that order), and
prints a table of each pair Sable is one side of with each peer, a column a
case: passed, failed, unsupported, or not run (no result: the pair was not
run, or the runner skipped it when an endpoint did not end an unknown case
with 127). Every case asked for must have passed for each pair, both ways;
anything else, unsupported included, fails it. Exits with 1 if any did not."""

import argparse
import json
import pathlib
import sys

SABLE = "sable"

MARKS = {"succeeded": "passed", "failed": "**failed**", "unsupported": "**unsupported**", None: "**not run**"}


def read(paths):
    """Each pair's results, {(server, client): {case: result}}, of every file."""
    results = {}
    for path in paths:
        if not pathlib.Path(path).exists():
            print(f"{path}: no results (the runner did not get to write them)", file=sys.stderr)
            continue
        with open(path, encoding="utf-8") as f:
            data = json.load(f)
        names = {abbreviation: test["name"] for abbreviation, test in data["tests"].items()}
        rows = iter(data["results"])
        for client in data["clients"]:
            for server in data["servers"]:
                row = next(rows)
                results[(server, client)] = {names.get(each["abbr"], each["name"]): each["result"] for each in row}
    return results


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--cases", required=True, help="the cases that must pass, comma-separated")
    parser.add_argument("--peers", required=True, help="the implementations Sable is run against, comma-separated")
    parser.add_argument("results", nargs="+", help="the runner's -j files")
    arguments = parser.parse_args()
    cases = [case for case in arguments.cases.split(",") if case]
    peers = [peer for peer in arguments.peers.split(",") if peer]

    results = read(arguments.results)
    pairs = [(SABLE, peer) for peer in peers] + [(peer, SABLE) for peer in peers]
    failed = 0
    print("| Server | Client | " + " | ".join(cases) + " |")
    print("|---|---|" + "---|" * len(cases))
    for server, client in pairs:
        row = results.get((server, client), {})
        cells = []
        for case in cases:
            result = row.get(case)
            if result != "succeeded":
                failed += 1
            cells.append(MARKS.get(result, result))
        print(f"| {server} | {client} | " + " | ".join(cells) + " |")
    print()
    total = len(pairs) * len(cases)
    print(f"{total - failed} of {total} passed.")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())

"""Seq and clef-tool given the CLEF that Sable.Logging writes.

    python3 -I tools/conformance/clef/run.py clef path/to/clef
    python3 -I tools/conformance/clef/run.py seq http://127.0.0.1:5341

events.sb writes events of every kind of template hole, destructured
values, levels, an error and a trace as CLEF, and prints what each should
read as. 'clef' gives the file to Datalust's clef-tool
(https://github.com/datalust/clef-tool), which reads it as Serilog does
(Serilog.Formatting.Compact.Reader, rendering each message from '@mt' and
the properties, not from '@m') and writes each event by its output
template; each line must be the event's level and message. 'seq' sends the
events to a Seq server's /ingest/clef (Sable.Logging.Http's SeqSink), then reads
them back from its /api/events, a bounded number of times while Seq
indexes them; each must be there, of its level, its message rendered by
Seq the same, and no other. They have a property Run of this run's own, so
that what an earlier run left in the same Seq is not taken for them.

clef-tool and Seq are given by whoever runs this; nothing else is run. A
message may come back with text quoted (Serilog's default) or not ({:l}):
either is the same message. It prints a line an event and exits with 1 if
any differs.
"""

import json
import pathlib
import subprocess
import sys
import tempfile
import time
import urllib.parse
import urllib.request
import uuid

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
import common  # noqa: E402

HERE = pathlib.Path(__file__).resolve().parent
# Each event ended by a record separator, not a newline: clef-tool drops a
# template's trailing newline on Windows, and a message may hold one.
SEPARATOR = "\x1e"
TEMPLATE = "{@l}|{@m}" + SEPARATOR


def expected(lines):
    """events.sb's lines: [level, message, message with text unquoted, that
    with structures as JSON]."""
    return [json.loads(line) for line in lines if line.startswith("[")]


def written(*command):
    """What events.sb, given the arguments, says each event should read as.
    Where it fails, its reason ends the script."""
    done = subprocess.run([str(argument) for argument in command], stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    if done.returncode != 0:
        said = done.stderr.decode("utf-8", errors="replace").strip().splitlines() or ["it said nothing"]
        sys.exit(f"events.sb ended with {done.returncode}: {said[0]}")
    return expected(done.stdout.decode("utf-8").splitlines())


def same(want, level, message):
    return level == want[0] and message in want[1:]


def tally(results):
    failed = [r for r in results if not r[0]]
    for ok, line in results:
        print(("ok     " if ok else "FAILED ") + line)
    print(f"clef: {len(results) - len(failed)} passed, {len(failed)} failed")
    return 1 if failed or not results else 0


def run_clef(tool, events):
    with tempfile.TemporaryDirectory(prefix="sable-clef-") as directory:
        path = pathlib.Path(directory) / "events.clef"
        wants = written(events, "write", path)
        # Written to a file, which is UTF-8: on Windows its standard output
        # is in the console's code page.
        out = pathlib.Path(directory) / "read.txt"
        read = subprocess.run([tool, "-i", str(path), "-o", str(out), "--format-template", TEMPLATE], stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
        if read.returncode != 0:
            print(read.stdout.decode("utf-8", errors="replace"))
            return tally([(False, f"clef-tool ended with {read.returncode}")])
        said = out.read_text(encoding="utf-8-sig")
        got = [line.split("|", 1) for line in said.split(SEPARATOR) if "|" in line]
        results = []
        for i, want in enumerate(wants):
            if i >= len(got):
                results.append((False, f"{want[0]} {want[1]!r}: clef-tool wrote no line for it"))
                continue
            level, message = got[i][0], got[i][1]
            results.append((same(want, level, message), f"{want[0]} {want[1]!r}" + ("" if same(want, level, message) else f": clef-tool read {level} {message!r}")))
        if len(got) > len(wants):
            results.append((False, f"clef-tool wrote {len(got)} events of {len(wants)}"))
        return tally(results)


def run_seq(url, events):
    url, mark = url.rstrip("/"), uuid.uuid4().hex
    wants = written(events, "seq", url, mark)
    found = []
    query = urllib.parse.urlencode({"count": 100, "render": "true", "filter": f'Application = "clef-conformance" and Run = "{mark}"'})
    for _ in range(60):
        with urllib.request.urlopen(f"{url}/api/events?{query}", timeout=60) as response:
            found = json.loads(response.read().decode("utf-8"))
        if len(found) >= len(wants):
            break
        time.sleep(1)
    left = []
    for event in found:
        rendered = event.get("RenderedMessage")
        if rendered is None:
            rendered = "".join(t.get("Text", t.get("FormattedValue", "")) for t in event.get("MessageTemplateTokens", []))
        left.append((event.get("Level", "Information"), rendered))
    results, missed = [], []
    for want in wants:
        at = next((i for i, (level, message) in enumerate(left) if same(want, level, message)), None)
        if at is None:
            missed.append(want)
        else:
            del left[at]
            results.append((True, f"{want[0]} {want[1]!r}"))
    # What is left is no event that was sent, or one that came twice.
    results += [(False, f"{want[0]} {want[1]!r}: not among the {len(found)} events Seq has of this run") for want in missed]
    results += [(False, f"{level} {message!r}: Seq has it, and it was not sent, or not so often") for level, message in left]
    return tally(results)


def main():
    parser = common.parser(__doc__)
    parser.add_argument("reader", choices=["clef", "seq"])
    parser.add_argument("where", help="the path of clef, or the address of Seq")
    options = parser.parse_args()
    events = common.build(HERE / "events.sb")
    if options.reader == "clef":
        return run_clef(options.where, events)
    return run_seq(options.where, events)


if __name__ == "__main__":
    sys.exit(main())

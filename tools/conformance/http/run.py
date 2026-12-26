"""Sable.Web.Server against h2spec, and its answers against REDbot.

    python3 -I tools/conformance/http/run.py h2spec path/to/h2spec
    python3 -I tools/conformance/http/run.py redbot [--host NAME] command ...

`h2spec` runs h2spec (RFC 9113 and RFC 7541) against server.sb's three
ports: HTTP/1.1 and HTTP/2 by prior knowledge, HTTP/2 alone, and both over
TLS. On the first, a preface that is not HTTP/2's is an HTTP/1.1 request,
answered so (400), not the connection error h2spec waits for: that one
case, http2/3.5's "Sends invalid connection preface", is expected to fail
there and is counted apart.

`redbot` runs REDbot's command line (the rest of the arguments: `redbot`,
or `docker run --rm <image>` where it does not run) against some answers of
the cleartext port: static files, compressed, conditional and ranged, and a
fingerprinted asset cached for a year. A note REDbot calls BAD fails, and
so does one it calls WARN unless ALLOWED_WARNINGS says why it is the
server's choice. `--host` is the name the command reaches this machine by
(`host.docker.internal` from a container); the server then listens on
0.0.0.0, not only loopback.

It prints what failed and how many passed, and exits with 1 if any failed."""

import json
import pathlib
import socket
import subprocess
import sys
import tempfile
import time
import xml.etree.ElementTree as ElementTree

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
import common  # noqa: E402

HERE = pathlib.Path(__file__).resolve().parent

# What REDbot is asked about, under the cleartext port; the fingerprinted
# asset's path is the server's first line.
PATHS = ["/static/index.html", "/static/site.css", "/static/notes.txt", "/compressed", "/assets/site.css"]

# REDbot's warnings that are the server's choice, not a fault, each with why.
ALLOWED_WARNINGS = {
    # No Cache-Control on a file that is not fingerprinted, nor on a
    # handler's answer, unless the program sets one: ASP.NET Core's default.
    "FRESHNESS_HEURISTIC",
}

# The case h2spec fails on a port that also speaks HTTP/1.1.
HTTP1_PREFACE = ("http2/3.5", "Sends invalid connection preface")


def free_ports(count):
    sockets = [socket.socket() for _ in range(count)]
    try:
        for s in sockets:
            s.bind(("127.0.0.1", 0))
        return [s.getsockname()[1] for s in sockets]
    finally:
        for s in sockets:
            s.close()


def wait_until_listening(port, process, seconds=60):
    """Waits, a bounded number of times, for the server to listen."""
    for _ in range(seconds * 10):
        if process.poll() is not None:
            sys.exit(f"the server ended with {process.returncode} before it listened")
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=0.5):
                return
        except OSError:
            time.sleep(0.1)
    sys.exit(f"nothing listened on {port}")


def start(ports, everywhere=False):
    """server.sb, built and listening on the ports; and its first line."""
    command = [str(common.build(HERE / "server.sb"))] + [str(port) for port in ports]
    if everywhere:
        command.append("0.0.0.0")
    process = subprocess.Popen(command, stdout=subprocess.PIPE, stderr=subprocess.DEVNULL)
    first = process.stdout.readline().decode().strip()
    for port in ports:
        wait_until_listening(port, process)
    return process, first


def stop(process):
    process.terminate()
    try:
        process.wait(timeout=30)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait()


def h2spec(program, ports):
    names = ["HTTP/1.1 and HTTP/2", "HTTP/2", "TLS"]
    flags = [[], [], ["-t", "-k"]]
    failed = 0
    with tempfile.TemporaryDirectory(prefix="sable-h2spec-") as directory:
        for name, port, extra in zip(names, ports, flags):
            report = pathlib.Path(directory) / f"{port}.xml"
            status = subprocess.run([program, "-h", "127.0.0.1", "-p", str(port), "-o", "5", "-j", str(report)] + extra,
                                    stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL, timeout=600).returncode
            passed, expected, skipped, bad = 0, 0, 0, []
            if not report.exists():
                print(f"h2spec, {name}: it ended with {status} and wrote no report")
                failed += 1
                continue
            cases = list(ElementTree.parse(report).getroot().iter("testcase"))
            if not cases:
                print(f"h2spec, {name}: it ended with {status} and its report has no case")
                failed += 1
                continue
            for case in cases:
                what = (case.get("package"), case.get("classname"))
                error = case.find("error")
                if error is None:
                    error = case.find("failure")
                if case.find("skipped") is not None:
                    skipped += 1
                    print(f"  {name}: skipped {what[0]} {what[1]}")
                    continue
                if error is None:
                    passed += 1
                elif what == HTTP1_PREFACE and port == ports[0]:
                    expected += 1
                else:
                    bad.append((what, (error.text or "").strip().replace("\n", " / ")))
            for (package, title), said in bad:
                print(f"  {name}: {package} {title}: {said[:300]}")
            print(f"h2spec, {name}: {passed} passed, {len(bad)} failed, {skipped} skipped"
                  + (f", {expected} answered as HTTP/1.1" if expected else ""))
            failed += len(bad)
    return 1 if failed else 0


def redbot(command, host, port, asset):
    failed, passed = 0, 0
    for path in PATHS[:-1] + [asset]:
        url = f"http://{host}:{port}{path}"
        done = subprocess.run(command + ["-o", "har", url], stdout=subprocess.PIPE, stderr=subprocess.PIPE, timeout=300)
        try:
            entries = json.loads(done.stdout)["log"]["entries"]
        except (ValueError, KeyError):
            print(f"  {path}: REDbot said nothing to read: {done.stderr.decode(errors='replace').strip()[-300:]}")
            failed += 1
            continue
        # An answer looked at has notes, if only good ones.
        notes = [note for entry in entries for note in entry.get("_red_messages") or []]
        if done.returncode != 0 or not notes:
            print(f"  {path}: REDbot ended with {done.returncode} and has {len(notes)} notes of {len(entries)} answers: {done.stderr.decode(errors='replace').strip()[-300:]}")
            failed += 1
            continue
        bad = [note for note in notes if note.get("level") == "BAD"
               or (note.get("level") == "WARN" and note.get("note_id") not in ALLOWED_WARNINGS)]
        for note in bad:
            print(f"  {path}: {note['level']} {note.get('note_id')}: {note.get('summary', '')}")
        if bad:
            failed += 1
        else:
            passed += 1
    print(f"REDbot: {passed} answers passed, {failed} failed")
    return 1 if failed else 0


def main():
    if len(sys.argv) < 3 or sys.argv[1] not in ("h2spec", "redbot"):
        sys.exit(__doc__)
    ports = free_ports(3)
    if sys.argv[1] == "h2spec":
        server, _ = start(ports)
        try:
            return h2spec(sys.argv[2], ports)
        finally:
            stop(server)

    rest = sys.argv[2:]
    host = "127.0.0.1"
    if rest[0] == "--host":
        host, rest = rest[1], rest[2:]
    server, asset = start(ports, everywhere=host != "127.0.0.1")
    try:
        return redbot(rest, host, ports[0], asset)
    finally:
        stop(server)


if __name__ == "__main__":
    sys.exit(main())

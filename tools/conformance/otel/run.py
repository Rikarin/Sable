"""OpenTelemetry's Collector given what Sable's OTLP exporter sends.

    python3 -I tools/conformance/otel/run.py path/to/otelcol-contrib

sample.sb, a sample service, exports fixed spans, metrics and log records
(those of tests/lib/Sable.Diagnostics.OpenTelemetry/CollectorGoldenTests.sb)
to a collector on loopback, once over each protocol: http/protobuf,
http/json and grpc. The collector (the contrib distribution: its 'file'
exporter is not in the core one) receives them with its OTLP receiver and
writes them twice: as OTLP/JSON by the file exporter, which is compared
with that test's snapshots (tests/lib/Sable.Diagnostics.OpenTelemetry/
__snapshots__/), and by the debug exporter, its detailed text, which is
compared with debug/<signal>.txt beside this script, the golden data of the
collector's own reading. A time the sample cannot choose (a metric's start,
a record's observed time) is "0" in both.

The collector is a release of
https://github.com/open-telemetry/opentelemetry-collector-releases, given by
whoever runs this; nothing else is run. '--bless' writes debug/*.txt from
what the collector wrote. It prints what differs, a line a protocol and
signal, and exits with 1 if anything did.
"""

import difflib
import json
import pathlib
import re
import socket
import subprocess
import sys
import tempfile
import time

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
import common  # noqa: E402

HERE = pathlib.Path(__file__).resolve().parent
SNAPSHOTS = common.ROOT / "tests/lib/Sable.Diagnostics.OpenTelemetry/__snapshots__"
SIGNALS = ["traces", "metrics", "logs"]
PROTOCOLS = ["http/protobuf", "http/json", "grpc"]
# The times a sample cannot choose, by signal.
UNCHOSEN = {"traces": [], "metrics": ["startTimeUnixNano"], "logs": ["observedTimeUnixNano"]}

CONFIG = """receivers:
  otlp:
    protocols:
      grpc:
        endpoint: 127.0.0.1:{grpc}
      http:
        endpoint: 127.0.0.1:{http}
exporters:
  debug:
    verbosity: detailed
    sampling_initial: 1000000
    sampling_thereafter: 1
  file/traces:
    path: {out}/traces.json
  file/metrics:
    path: {out}/metrics.json
  file/logs:
    path: {out}/logs.json
service:
  telemetry:
    metrics:
      level: none
  pipelines:
    traces:
      receivers: [otlp]
      exporters: [file/traces, debug]
    metrics:
      receivers: [otlp]
      exporters: [file/metrics, debug]
    logs:
      receivers: [otlp]
      exporters: [file/logs, debug]
"""


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def wait_until_listening(port, process, seconds=60):
    """Waits, a bounded number of times, for the collector to listen."""
    for _ in range(seconds * 10):
        if process.poll() is not None:
            sys.exit(f"the collector ended with {process.returncode} before it listened")
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=0.5):
                return
        except OSError:
            time.sleep(0.1)
    sys.exit(f"nothing listened on {port}")


def wait_until_written(out, seconds=30):
    """Waits, a bounded number of times, for the file exporter to have
    written a whole line of each signal: it writes on an interval, and on
    Windows the collector is ended with no chance to flush."""
    for _ in range(seconds * 10):
        paths = [pathlib.Path(out) / f"{signal}.json" for signal in SIGNALS]
        if all(p.exists() and p.read_bytes().endswith(b"\n") for p in paths):
            return
        time.sleep(0.1)


def zeroed(value, keys):
    """The JSON value with the keys' values, wherever they are, "0"."""
    if isinstance(value, dict):
        return {k: ("0" if k in keys else zeroed(v, keys)) for k, v in value.items()}
    if isinstance(value, list):
        return [zeroed(v, keys) for v in value]
    return value


def defaulted(value):
    """The JSON value without the fields that hold their default, empty: OTLP/JSON
    may write them or not (the collector writes an empty "traceId" and
    "negative": {}), and either is the same message."""
    if isinstance(value, dict):
        kept = {k: defaulted(v) for k, v in value.items()}
        return {k: v for k, v in kept.items() if v != "" and v != {}}
    if isinstance(value, list):
        return [defaulted(v) for v in value]
    return value


def merged(lines, signal):
    """The export requests the file exporter wrote, a line each, as one."""
    key = {"traces": "resourceSpans", "metrics": "resourceMetrics", "logs": "resourceLogs"}[signal]
    whole = {key: []}
    for line in lines:
        if line.strip():
            whole[key].extend(json.loads(line).get(key, []))
    return whole


# The debug exporter's detailed text, a signal's. The collector logs a line
# a request ("<timestamp> info Traces {...\"resource spans\": 1...}"), and
# the detailed text follows it: in the releases of 0.115, as an entry of its
# own ("<timestamp> info ResourceSpans #0", its other lines not timestamped,
# the last ending in the exporter's fields); in older ones, lines not
# timestamped after the first. The signals are sent at the same time, so in 0.115
# another's lines may be between a signal's head and its text: the text is known
# by how it begins. The times the sample cannot choose are made 0.
DEBUG_HEADS = {"traces": "Traces", "metrics": "Metrics", "logs": "Logs"}
DEBUG_TEXTS = {"traces": "ResourceSpans #", "metrics": "ResourceMetrics #", "logs": "ResourceLog #"}
TIMESTAMPED = re.compile(r"^\d{4}-\d\d-\d\dT")
FIELDS = re.compile(r"\t\{\"kind\": .*\}$")


def debug_text(log, signal):
    kept = []
    taking = False
    for line in log.splitlines():
        if TIMESTAMPED.match(line):
            fields = line.split("\t")
            said = fields[2] if len(fields) > 2 else ""
            taking = said == DEBUG_HEADS[signal] or said.startswith(DEBUG_TEXTS[signal])
            if not said.startswith(DEBUG_TEXTS[signal]):
                continue
            line = "\t".join(fields[2:])
        if taking:
            line = FIELDS.sub("", line)
            line = re.sub(r"^(\s*(StartTimestamp|ObservedTimestamp): ).*$", r"\g<1>0", line)
            kept.append(line.rstrip())
    return "\n".join(kept).strip() + "\n"


def compare(name, want, got):
    if want == got:
        print(f"ok     {name}")
        return True
    print(f"FAILED {name}")
    sys.stdout.writelines(difflib.unified_diff(want.splitlines(True), got.splitlines(True), "expected", "collector", n=2))
    return False


def main():
    args = [a for a in sys.argv[1:] if a != "--bless"]
    bless = "--bless" in sys.argv
    if len(args) != 1:
        sys.exit(__doc__)
    collector = args[0]
    sample = common.build(HERE / "sample.sb")
    failed = 0
    debug_dir = HERE / "debug"
    for protocol in PROTOCOLS:
        with tempfile.TemporaryDirectory(prefix="sable-otel-") as out:
            grpc, http = free_port(), free_port()
            config = pathlib.Path(out) / "config.yaml"
            config.write_text(CONFIG.format(grpc=grpc, http=http, out=pathlib.Path(out).as_posix()), encoding="utf-8")
            log_path = pathlib.Path(out) / "collector.log"
            with open(log_path, "wb") as log:
                process = subprocess.Popen([collector, f"--config={config}"], stdout=log, stderr=subprocess.STDOUT)
                try:
                    wait_until_listening(grpc, process)
                    wait_until_listening(http, process)
                    endpoint = f"http://127.0.0.1:{grpc if protocol == 'grpc' else http}"
                    subprocess.run([str(sample), endpoint, protocol], check=True, timeout=120)
                    wait_until_written(out)
                finally:
                    process.terminate()
                    try:
                        process.wait(timeout=60)
                    except subprocess.TimeoutExpired:
                        process.kill()
                        process.wait()
            said = log_path.read_text(encoding="utf-8", errors="replace")
            for signal in SIGNALS:
                path = pathlib.Path(out) / f"{signal}.json"
                lines = path.read_text(encoding="utf-8").splitlines() if path.exists() else []
                got = json.dumps(defaulted(zeroed(merged(lines, signal), UNCHOSEN[signal])), indent=2, sort_keys=True) + "\n"
                snapshot = (SNAPSHOTS / f"CollectorGoldenTests.theCollectorIsSentWhatTheSnapshotsSay.{signal}.snap").read_text(encoding="utf-8")
                want = json.dumps(defaulted(json.loads(snapshot)), indent=2, sort_keys=True) + "\n"
                if not compare(f"{protocol} {signal} (file exporter, OTLP/JSON)", want, got):
                    failed += 1
                text = debug_text(said, signal)
                if text.strip() == "":
                    print(f"FAILED {protocol} {signal} (debug exporter): the collector's log has no detailed text of it")
                    failed += 1
                    continue
                golden = debug_dir / f"{signal}.txt"
                if bless and protocol == PROTOCOLS[0]:
                    debug_dir.mkdir(exist_ok=True)
                    golden.write_bytes(text.encode("utf-8"))
                if not golden.exists():
                    print(f"FAILED {protocol} {signal} (debug exporter): no {golden.relative_to(common.ROOT)}; --bless writes it")
                    failed += 1
                elif not compare(f"{protocol} {signal} (debug exporter)", golden.read_text(encoding="utf-8"), text):
                    failed += 1
            if failed:
                print(said)
    print(f"collector: {len(PROTOCOLS) * len(SIGNALS) * 2 - failed} passed, {failed} failed")
    return 1 if failed else 0


if __name__ == "__main__":
    sys.exit(main())

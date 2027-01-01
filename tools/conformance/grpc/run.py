"""gRPC's interoperability tests (grpc/doc/interop-test-descriptions.md),
with Sable at one end or both.

    python3 -I tools/conformance/grpc/run.py self [--tls DIR]
    python3 -I tools/conformance/grpc/run.py server path/to/interop_client [--tls DIR] [--compression]
    python3 -I tools/conformance/grpc/run.py client path/to/interop_server [--tls DIR] [--compression]

`self` runs interop.sb's client against its own server, every case.
`server` runs another implementation's interop_client against interop.sb's
server, a test case at a time; `client` runs interop.sb's client against
another's interop_server. The other end is a program of gRPC's own (C++'s
bins/opt/interop_client, Go's interop/client, grpc-java's
run-test-client.sh...), built by whoever runs this from their own copy.

`--tls DIR` runs over TLS with the certificates of gRPC's testdata in DIR
(server1.pem, server1.key, ca.pem; the server's name foo.test.google.fr),
the other end given '--use_tls=true' and its own copy of them; without it,
'--use_tls=false'. `--compression` adds the four compression cases, which
only some implementations' programs have (C++'s, Java's; not Go's). Loopback
only. It prints a line a case that failed, how many passed and failed, and
exits with 1 if any failed. Each case is a run of the client's program, and
one that takes more than two minutes has failed."""

import pathlib
import subprocess
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
import common  # noqa: E402
import process_tree  # noqa: E402 (common has put tools/ on the path)

HERE = pathlib.Path(__file__).resolve().parent

# The cases interop.sb's client runs; the server takes part in these too.
CASES = [
    "empty_unary", "large_unary", "client_streaming", "server_streaming", "ping_pong", "empty_stream",
    "status_code_and_message", "special_status_message", "custom_metadata", "unimplemented_method",
    "unimplemented_service", "cancel_after_begin", "cancel_after_first_response", "timeout_on_sleeping_server",
]

# The cases of per-message compression, which not every implementation's
# programs have.
COMPRESSION = ["client_compressed_unary", "server_compressed_unary", "client_compressed_streaming", "server_compressed_streaming"]

# The name server1.pem is of.
TLS_NAME = "foo.test.google.fr"


# How long a case may take, in seconds.
LIMIT = 120


def run_case(case, command, says_ok=False):
    """The case run by the client's command, as a line: "ok <case>", or
    "failed <case>: <why>". interop.sb's client says a line of the case itself
    (`says_ok`); another's says what it will, and ends with 0 if it passed."""
    try:
        done = process_tree.run(command, LIMIT)
    except subprocess.TimeoutExpired:
        return f"failed {case}: it took more than {LIMIT} s"
    said = done.stdout.decode(errors="replace").strip().splitlines()
    told = next((line for line in said if line.startswith(f"failed {case}:")), None)
    if says_ok and told:
        return told
    if done.returncode == 0 and (not says_ok or f"ok {case}" in said):
        return f"ok {case}"
    last = (said + done.stderr.decode(errors="replace").strip().splitlines())[-1:]
    return f"failed {case}: the client ended with {done.returncode}" + (f": {last[0]}" if last else " and said nothing of it")


def tally(lines):
    """What to exit with, for a line of each case (run_case)."""
    failed = [line for line in lines if not line.startswith("ok ")]
    for line in failed:
        print(line)
    print(f"interop: {len(lines) - len(failed)} passed, {len(failed)} failed")
    return 1 if failed else 0


def run_client(port, tls, cases):
    """interop.sb's client against the server on the port, a case at a time:
    what to exit with."""
    secured = ["--tls", str(tls / "ca.pem"), TLS_NAME] if tls else []
    return tally([run_case(case, [str(INTEROP), "client", "127.0.0.1", str(port), *secured, case], says_ok=True) for case in cases])


def option(name):
    """Whether the flag is among the arguments, taken out of them."""
    if name in sys.argv:
        sys.argv.remove(name)
        return True
    return False


def option_value(name):
    """The value after the option, both taken out of the arguments; none if
    it is not there."""
    if name not in sys.argv:
        return None
    at = sys.argv.index(name)
    if at + 1 >= len(sys.argv):
        sys.exit(__doc__)
    value = sys.argv[at + 1]
    del sys.argv[at:at + 2]
    return value


def main():
    global INTEROP
    tls_dir = option_value("--tls")
    tls = pathlib.Path(tls_dir).resolve() if tls_dir else None
    compression = option("--compression")
    if len(sys.argv) < 2 or sys.argv[1] not in ("self", "server", "client") or (sys.argv[1] != "self" and len(sys.argv) < 3):
        sys.exit(__doc__)

    INTEROP = common.build(HERE / "interop.sb")
    [port] = common.free_ports(1)
    mode = sys.argv[1]
    cases = CASES + COMPRESSION if mode == "self" or compression else CASES
    other_tls = ["--use_tls=true"] if tls else ["--use_tls=false"]
    if mode == "client":
        with common.serving([sys.argv[2], f"--port={port}"] + other_tls, [port]):
            return run_client(port, tls, cases)

    secured = ["--tls", str(tls / "server1.pem"), str(tls / "server1.key")] if tls else []
    with common.serving([str(INTEROP), "server", str(port)] + secured, [port]):
        if mode == "self":
            return run_client(port, tls, cases)

        if tls:
            other_tls += ["--use_test_ca=true", f"--server_host_override={TLS_NAME}"]
        return tally([
            run_case(case, [sys.argv[2], "--server_host=127.0.0.1", f"--server_port={port}", f"--test_case={case}"] + other_tls) for case in cases])


INTEROP = None

if __name__ == "__main__":
    sys.exit(main())

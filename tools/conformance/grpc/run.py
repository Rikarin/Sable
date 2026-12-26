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
exits with 1 if any failed: one that interop.sb's client ended before it
came to has failed too."""

import pathlib
import socket
import subprocess
import sys
import time

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
import common  # noqa: E402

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


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def wait_until_listening(port, process, seconds=60):
    """Waits, a bounded number of times, for a server to listen."""
    for _ in range(seconds * 10):
        if process.poll() is not None:
            sys.exit(f"the server ended with {process.returncode} before it listened")
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=0.5):
                return
        except OSError:
            time.sleep(0.1)
    sys.exit(f"nothing listened on {port}")


def start(command, port):
    process = subprocess.Popen(command)
    wait_until_listening(port, process)
    return process


def stop(process):
    """Ends the server and waits for it, so that its program can be removed."""
    process.terminate()
    try:
        process.wait(timeout=30)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait()


def tally(cases, lines, status=0):
    """What to exit with, for the cases asked for, the lines said of them
    ("ok <case>", "failed <case>: <why>") and what the program that said
    them ended with. A case nothing is said of has failed, and so has a
    program that ends with something else than 0 for no case."""
    passed = [case for case in cases if f"ok {case}" in lines]
    failed = [line for line in lines if not line.startswith("ok ")]
    said = {line.split(" ", 1)[1].split(":", 1)[0] for line in failed if line.startswith("failed ")}
    failed += [f"failed {case}: the client ended with {status} and said nothing of it" for case in cases if case not in passed and case not in said]
    if status != 0 and not failed:
        failed.append(f"the client ended with {status} after its last case")
    for line in failed:
        print(line)
    print(f"interop: {len(passed)} passed, {len(failed)} failed")
    return 1 if failed else 0


def run_client(port, tls, cases):
    """interop.sb's client against the server on the port: what to exit
    with."""
    secured = ["--tls", str(tls / "ca.pem"), TLS_NAME] if tls else []
    done = subprocess.run([str(INTEROP), "client", "127.0.0.1", str(port)] + secured + cases, stdout=subprocess.PIPE)
    return tally(cases, done.stdout.decode().splitlines(), done.returncode)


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
    port = free_port()
    mode = sys.argv[1]
    cases = CASES + COMPRESSION if mode == "self" or compression else CASES
    other_tls = ["--use_tls=true"] if tls else ["--use_tls=false"]
    if mode == "client":
        server = start([sys.argv[2], f"--port={port}"] + other_tls, port)
        try:
            return run_client(port, tls, cases)
        finally:
            stop(server)

    secured = ["--tls", str(tls / "server1.pem"), str(tls / "server1.key")] if tls else []
    server = start([str(INTEROP), "server", str(port)] + secured, port)
    try:
        if mode == "self":
            return run_client(port, tls, cases)

        if tls:
            other_tls += ["--use_test_ca=true", f"--server_host_override={TLS_NAME}"]
        lines = []
        for case in cases:
            done = subprocess.run(
                [sys.argv[2], "--server_host=127.0.0.1", f"--server_port={port}", f"--test_case={case}"] + other_tls,
                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
            if done.returncode == 0:
                lines.append(f"ok {case}")
            else:
                said = done.stdout.decode(errors="replace").strip().splitlines()
                lines.append(f"failed {case}: {said[-1] if said else done.returncode}")
        return tally(cases, lines)
    finally:
        stop(server)


INTEROP = None

if __name__ == "__main__":
    sys.exit(main())

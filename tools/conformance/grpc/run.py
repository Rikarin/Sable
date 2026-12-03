"""gRPC's interoperability tests (grpc/doc/interop-test-descriptions.md),
with Sable at one end or both.

    python3 -I tools/conformance/grpc/run.py self
    python3 -I tools/conformance/grpc/run.py server path/to/interop_client
    python3 -I tools/conformance/grpc/run.py client path/to/interop_server

`self` runs interop.sb's client against its own server. `server` runs
another implementation's interop_client against interop.sb's server, a test
case at a time; `client` runs interop.sb's client against another's
interop_server. The other end is a program of gRPC's own (C++'s
bins/opt/interop_client, Go's interop/client, grpc-java's
run-test-client.sh...): built by whoever runs this, from their own copy,
and given without TLS ('--use_tls=false'). Loopback only. It prints a line
a case, how many passed and failed, and exits with 1 if any failed."""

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


def tally(lines):
    passed = sum(1 for line in lines if line.startswith("ok "))
    failed = [line for line in lines if not line.startswith("ok ")]
    for line in failed:
        print(line)
    print(f"interop: {passed} passed, {len(failed)} failed")
    return 1 if failed else 0


def run_client(port):
    """interop.sb's client against the server on the port: its lines."""
    done = subprocess.run([str(INTEROP), "client", "127.0.0.1", str(port)] + CASES, stdout=subprocess.PIPE)
    return done.stdout.decode().splitlines()


def main():
    global INTEROP
    if len(sys.argv) < 2 or sys.argv[1] not in ("self", "server", "client") or (sys.argv[1] != "self" and len(sys.argv) < 3):
        sys.exit(__doc__)

    INTEROP = common.build(HERE / "interop.sb")
    port = free_port()
    mode = sys.argv[1]
    if mode == "client":
        server = start([sys.argv[2], f"--port={port}", "--use_tls=false"], port)
        try:
            return tally(run_client(port))
        finally:
            stop(server)

    server = start([str(INTEROP), "server", str(port)], port)
    try:
        if mode == "self":
            return tally(run_client(port))

        lines = []
        for case in CASES:
            done = subprocess.run(
                [sys.argv[2], "--server_host=127.0.0.1", f"--server_port={port}", f"--test_case={case}", "--use_tls=false"],
                stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=120)
            if done.returncode == 0:
                lines.append(f"ok {case}")
            else:
                said = done.stdout.decode(errors="replace").strip().splitlines()
                lines.append(f"failed {case}: {said[-1] if said else done.returncode}")
        return tally(lines)
    finally:
        stop(server)


INTEROP = None

if __name__ == "__main__":
    sys.exit(main())

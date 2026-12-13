"""The QUIC interop runner's test cases, endpoint.sb against itself over
loopback.

    python3 -I tools/conformance/quic/run.py self [case ...]

Builds endpoint.sb, makes a self-signed certificate with it, and for each
case starts its server (ROLE=server) on a free port of 127.0.0.1, with files
of the sizes the runner uses in a directory of its own, and runs its client
(ROLE=client) with REQUESTS for them, as run_endpoint.sh would; then
checks that every file came whole, and what the client says of the case:
that the second connection resumed (resumption), that its early data was
taken (zerortt), the version (v2), the suite (chacha20), that it moved to
the preferred address (connectionmigration). A case it does not know must
end the endpoint with 127. No network but loopback, and nothing else is
run: the runner itself, with Docker and the other implementations, is
README.md's. It prints a line a case, how many passed and failed, and
exits with 1 if any failed."""

import os
import pathlib
import socket
import subprocess
import sys
import tempfile
import threading

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
import common  # noqa: E402

HERE = pathlib.Path(__file__).resolve().parent

KB = 1024
MB = 1024 * 1024

# Each case: the sizes of the files fetched, and what the client must say.
CASES = {
    "handshake": ([1 * KB], []),
    "transfer": ([2 * MB, 3 * MB, 5 * MB], []),
    "chacha20": ([3 * MB], ["ChaCha20Poly1305Sha256"]),
    "multiplexing": ([32] * 1000, []),
    "retry": ([10 * KB], []),
    "resumption": ([5 * KB, 10 * KB, 20 * KB], ["resumed: true"]),
    "zerortt": ([5 * KB, 1 * KB, 1 * KB, 1 * KB], ["resumed: true", "early data accepted: true"]),
    "keyupdate": ([3 * MB], []),
    "v2": ([1 * KB], ["QUICv2"]),
    "connectionmigration": ([2 * MB], ["moved to the preferred address: true"]),
    "multiconnect": ([1 * KB] * 5, []),
    "ecn": ([1 * MB], []),
}


def free_udp_port():
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def environment(**values):
    env = dict(os.environ)
    env.update({key: str(value) for key, value in values.items()})
    return env


def start_server(endpoint, case, www, certs, port, preferred):
    """The server of the case, once it says it listens."""
    process = subprocess.Popen(
        [str(endpoint)],
        env=environment(ROLE="server", TESTCASE=case, WWW=www, CERTS=certs, PORT=port, HOSTS="127.0.0.1", PREFERRED=f"127.0.0.1:{preferred}"),
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    line = process.stdout.readline().decode(errors="replace")
    if "listening on" not in line:
        process.kill()
        return None, line.strip()
    # The rest of what it says is read, so that its pipe never fills.
    threading.Thread(target=process.stdout.read, daemon=True).start()
    return process, line.strip()


def stop(process):
    process.terminate()
    try:
        process.wait(timeout=30)
    except subprocess.TimeoutExpired:
        process.kill()
        process.wait()


def run_case(endpoint, certs, case):
    """The case run: none if it passed, else why not."""
    sizes, said = CASES[case]
    with tempfile.TemporaryDirectory(prefix="sable-quic-") as scratch:
        www = pathlib.Path(scratch) / "www"
        downloads = pathlib.Path(scratch) / "downloads"
        www.mkdir()
        downloads.mkdir()
        names = []
        for index, size in enumerate(sizes):
            name = f"f{index}-{size}"
            (www / name).write_bytes(os.urandom(size))
            names.append(name)

        port = free_udp_port()
        preferred = free_udp_port()
        server, line = start_server(endpoint, case, str(www), str(certs), port, preferred)
        if server is None:
            return f"the server did not start: {line}"
        try:
            requests = " ".join(f"https://127.0.0.1:{port}/{name}" for name in names)
            try:
                done = subprocess.run(
                    [str(endpoint)], env=environment(ROLE="client", TESTCASE=case, REQUESTS=requests, DOWNLOADS=downloads),
                    stdout=subprocess.PIPE, stderr=subprocess.STDOUT, timeout=180)
            except subprocess.TimeoutExpired:
                return "the client took more than 180 s"
            output = done.stdout.decode(errors="replace")
            if done.returncode != 0:
                last = output.strip().splitlines()
                return f"the client ended with {done.returncode}: {last[-1] if last else ''}"
            for name in names:
                got = downloads / name
                if not got.exists() or got.read_bytes() != (www / name).read_bytes():
                    return f"{name} did not come whole"
            for text in said:
                if text not in output:
                    return f"the client did not say '{text}': {output.strip()}"
            return None
        finally:
            stop(server)


def unsupported(endpoint):
    """Whether a case it does not know ends it with 127."""
    done = subprocess.run([str(endpoint)], env=environment(ROLE="client", TESTCASE="no-such-case"), stdout=subprocess.PIPE, timeout=60)
    return done.returncode == 127


def main():
    if len(sys.argv) < 2 or sys.argv[1] != "self":
        sys.exit(__doc__)
    cases = sys.argv[2:] or list(CASES)
    for case in cases:
        if case not in CASES:
            sys.exit(f"no case {case}; the cases are {', '.join(CASES)}")

    endpoint = common.build(HERE / "endpoint.sb")
    certs = pathlib.Path(build_dir(endpoint)) / "certs"
    subprocess.run([str(endpoint), "certs", str(certs)], check=True)
    passed = 0
    failed = 0
    for case in cases:
        why = run_case(endpoint, certs, case)
        if why is None:
            print(f"ok {case}")
            passed += 1
        else:
            print(f"failed {case}: {why}")
            failed += 1
    if unsupported(endpoint):
        print("ok an unknown case ends the endpoint with 127")
        passed += 1
    else:
        print("failed: an unknown case does not end the endpoint with 127")
        failed += 1
    print(f"quic: {passed} passed, {failed} failed")
    return 1 if failed else 0


def build_dir(endpoint):
    return pathlib.Path(endpoint).parent


if __name__ == "__main__":
    sys.exit(main())

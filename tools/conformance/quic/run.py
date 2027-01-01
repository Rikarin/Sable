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
the preferred address (connectionmigration), that its ECN marks came and were
counted (ecn); and, of the client's qlog traces, what the runner reads from
its pcaps: how many connections were made, that a Retry was answered with the
packet numbers going on, how much went in 0-RTT and in 1-RTT packets (of the
latter at most 5000 bytes, as the runner allows), that both ends sent 1-RTT
packets of the next key phase (keyupdate), that the server challenged the new
path and the client changed its connection id there.

In zerortt a relay between the two holds back the server's answer to the
second connection until the requests have gone by, as the runner's network
does by its round trip: over loopback the handshake may be over before the
first is made. Where the system gives no datagram an ECN mark, ecn says so and
judges the files alone.

A case it does not know must end the endpoint with 127. No network but
loopback, and nothing else is run: the runner itself, with Docker and the
other implementations, is README.md's. It prints a line a case, how many
passed and failed, and exits with 1 if any failed."""

import json
import os
import pathlib
import selectors
import socket
import subprocess
import sys
import tempfile
import threading
import types

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
import common  # noqa: E402
import process_tree  # noqa: E402 (common has put tools/ on the path)

HERE = pathlib.Path(__file__).resolve().parent

KB = 1024
MB = 1024 * 1024

# A variable of Windows' environment holds 32767 characters, and REQUESTS is
# one; and a path 260.
WINDOWS = os.name == "nt"

# Each case: the sizes of the files fetched, and what the client must say.
CASES = {
    "handshake": ([1 * KB], []),
    "transfer": ([2 * MB, 3 * MB, 5 * MB], []),
    "chacha20": ([3 * MB], ["ChaCha20Poly1305Sha256"]),
    "multiplexing": ([32] * (1000 if WINDOWS else 1999), []),
    "retry": ([10 * KB], []),
    "resumption": ([5 * KB, 10 * KB, 20 * KB], ["resumed: true"]),
    "zerortt": ([32] * 40, ["resumed: true", "early data accepted: true"]),
    "keyupdate": ([3 * MB], []),
    "v2": ([1 * KB], ["QUICv2"]),
    "connectionmigration": ([2 * MB], ["moved to the preferred address: true"]),
    "multiconnect": ([1 * KB] * 5, []),
    "ecn": ([1 * MB], ["ECN validated: true"]),
}

# How long the files' names are: in zerortt, so that the requests are what
# is sent early, and all fit the congestion window a connection begins with.
NAMES = {"zerortt": 100 if WINDOWS else 200}

# The most bytes of 1-RTT packets the runner allows a client in zerortt.
LATE = 5000

# The key phase, in a short header's first byte (RFC 9000 §17.3.1).
KEY_PHASE = 0x04


def traces(directory):
    """The qlog events of each connection a client left a trace of, in no
    order of time: the files of two made within a tick of the clock say none."""
    found = []
    for path in sorted(pathlib.Path(directory).glob("*.sqlog")):
        records = path.read_text(encoding="utf-8").split("\x1e")
        found.append([json.loads(record) for record in records if record.strip()])
    return found


def packets(trace, kind, way="sent"):
    """The packets of the type a connection sent, or received."""
    name = f"transport:packet_{way}"
    return [event["data"] for event in trace if event.get("name") == name and event["data"]["header"]["packet_type"] == kind]


def has(packet, frame):
    return any(each["frame_type"] == frame for each in packet["frames"])


def checked(case, connections):
    """What the runner reads of a case from its pcap, of the client's traces:
    none if it is as it should be, else what is not."""
    wanted = {"multiconnect": len(CASES["multiconnect"][0]), "resumption": 2, "zerortt": 2}.get(case, 1)
    if len(connections) != wanted:
        return f"{len(connections)} connections, not {wanted}"
    last = connections[-1]
    if case == "retry":
        initial = packets(last, "initial")
        numbers = [packet["header"]["packet_number"] for packet in initial]
        if numbers != list(range(len(numbers))):
            return f"the Initial packets' numbers do not go on: {numbers}"
        first = [packet for packet in initial for frame in packet["frames"] if frame["frame_type"] == "crypto" and frame["offset"] == 0]
        if len(first) < 2:
            return "the ClientHello was sent once: there was no Retry"
    if case == "zerortt":
        # Of both connections, as the runner counts them.
        early, late = (sum(packet["raw"]["length"] for each in connections for packet in packets(each, kind)) for kind in ("0RTT", "1RTT"))
        print(f"   {early} bytes in 0-RTT packets, {late} in 1-RTT packets")
        if early == 0:
            return "nothing went in 0-RTT packets"
        if late > LATE:
            return f"more than {LATE} bytes went in 1-RTT packets"
    if case == "keyupdate":
        for way in ("sent", "received"):
            if not any(packet["header"]["flags"] & KEY_PHASE for packet in packets(last, "1RTT", way)):
                return f"no packet {way} is of the next key phase"
    if case == "connectionmigration":
        if not any(has(packet, "path_challenge") for packet in packets(last, "1RTT", "received")):
            return "the server did not challenge the new path"
        if not any(has(packet, "retire_connection_id") for packet in packets(last, "1RTT")):
            return "the client went on with the same connection id"
    return None


def early_bytes(datagram):
    """How many bytes of a client's datagram are in 0-RTT packets, of version
    1: the type and the length of a packet are not protected."""
    at, early = 0, 0

    def varint():
        nonlocal at
        count = 1 << (datagram[at] >> 6)
        value = int.from_bytes(datagram[at:at + count], "big") & ((1 << (8 * count - 2)) - 1)
        at += count
        return value

    while at < len(datagram) and datagram[at] & 0x80:
        start, kind = at, datagram[at] >> 4 & 3
        at += 5
        for _ in range(2):
            at += 1 + datagram[at]
        if kind == 3:
            break  # a Retry, which has no length
        if kind == 0:
            token = varint()
            at += token
        length = varint()
        at += length
        if kind == 1:
            early += at - start
    return early


class Relay:
    """Datagrams carried between a case's clients and its server. What the
    server answers the second client, and any after it, is held until that
    client has sent `wanted` bytes in 0-RTT packets: a client that sends none
    has no answer, and fails."""

    def __init__(self, server, wanted):
        self.server, self.wanted = server, wanted
        self.front = self.socket()
        self.front.bind(("127.0.0.1", 0))
        self.port = self.front.getsockname()[1]
        self.selector = selectors.DefaultSelector()
        self.selector.register(self.front, selectors.EVENT_READ)
        self.clients = {}
        self.ends = threading.Event()
        self.thread = threading.Thread(target=self.carry, daemon=True)
        self.thread.start()

    @staticmethod
    def socket():
        made = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
        made.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 1 << 20)
        return made

    def carry(self):
        while not self.ends.is_set():
            for key, _ in self.selector.select(0.1):
                try:
                    datagram, source = key.fileobj.recvfrom(1 << 16)
                    if key.data is None:
                        self.sent(datagram, source)
                    else:
                        self.answered(datagram, key.data)
                except OSError:
                    pass  # an end that is gone, as Windows tells of it

    def sent(self, datagram, source):
        client = self.clients.get(source)
        if client is None:
            client = types.SimpleNamespace(address=source, back=self.socket(), held=[], early=0, holds=len(self.clients) > 0)
            client.back.connect(("127.0.0.1", self.server))
            self.clients[source] = client
            self.selector.register(client.back, selectors.EVENT_READ, client)
        client.back.send(datagram)
        if client.holds:
            client.early += early_bytes(datagram)
            if client.early >= self.wanted:
                client.holds = False
                for each in client.held:
                    self.front.sendto(each, source)

    def answered(self, datagram, client):
        if client.holds:
            client.held.append(datagram)
        else:
            self.front.sendto(datagram, client.address)

    def close(self):
        self.ends.set()
        self.thread.join()
        for each in (self.front, *(client.back for client in self.clients.values())):
            each.close()
        self.selector.close()


def environment(**values):
    env = dict(os.environ)
    env.update({key: str(value) for key, value in values.items()})
    return env


def start_server(endpoint, case, www, certs, port, preferred):
    """The server of the case, once it says it listens."""
    process = process_tree.Program(
        [str(endpoint)],
        env=environment(ROLE="server", TESTCASE=case, WWW=www, CERTS=certs, PORT=port, HOSTS="127.0.0.1", PREFERRED=f"127.0.0.1:{preferred}"),
        stdout=subprocess.PIPE, stderr=subprocess.STDOUT)
    line = common.first_line(process, 60)
    # "not listening on ..." is what it says of an address it cannot have.
    if line is None or not line.startswith("listening on"):
        common.stop(process)
        return None, "it said nothing in 60 s" if line is None else line
    return process, line


def gives_marks(endpoint):
    """Whether the system gives a datagram the ECN mark it is asked for."""
    return process_tree.run([str(endpoint), "marks"], 60).stdout.decode().strip() == "marks: true"


def run_case(endpoint, certs, case):
    """The case run: none if it passed, else why not."""
    sizes, said = CASES[case]
    if case == "ecn" and not gives_marks(endpoint):
        print("   this system gives no datagram an ECN mark: the files alone are judged")
        said = []
    with tempfile.TemporaryDirectory(prefix="sable-quic-") as scratch:
        www = pathlib.Path(scratch) / "www"
        downloads = pathlib.Path(scratch) / "downloads"
        qlog = pathlib.Path(scratch) / "qlog"
        www.mkdir()
        downloads.mkdir()
        names = []
        for index, size in enumerate(sizes):
            name = f"{index:x}".rjust(NAMES.get(case, 1), "f")
            (www / name).write_bytes(os.urandom(size))
            names.append(name)

        port, preferred = common.free_ports(2, socket.SOCK_DGRAM)
        server, line = start_server(endpoint, case, str(www), str(certs), port, preferred)
        if server is None:
            return f"the server did not start: {line}"
        relay = None
        try:
            if case == "zerortt":
                # The first file is the first connection's.
                relay = Relay(port, sum(len(f"GET /{name}\r\n") for name in names[1:]))
                port = relay.port
            requests = " ".join(f"https://127.0.0.1:{port}/{name}" for name in names)
            try:
                done = subprocess.run(
                    [str(endpoint)], env=environment(ROLE="client", TESTCASE=case, REQUESTS=requests, DOWNLOADS=downloads, QLOGDIR=qlog),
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
            return checked(case, traces(qlog))
        finally:
            if relay:
                relay.close()
            common.stop(server)


def unsupported(endpoint):
    """Whether a case it does not know ends it with 127."""
    done = subprocess.run([str(endpoint)], env=environment(ROLE="client", TESTCASE="no-such-case"), stdout=subprocess.PIPE, timeout=60)
    return done.returncode == 127


def main():
    parser = common.parser(__doc__)
    parser.add_argument("mode", choices=["self"])
    parser.add_argument("cases", nargs="*", metavar="case")
    cases = parser.parse_args().cases or list(CASES)
    for case in cases:
        if case not in CASES:
            parser.error(f"no case {case}; the cases are {', '.join(CASES)}")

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

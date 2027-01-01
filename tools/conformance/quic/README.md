# QUIC interop

Sable.Net.Quic as an endpoint of the QUIC interop runner
(<https://github.com/quic-interop/quic-interop-runner>), which runs each
pair of implementations through its test cases in a simulated network,
in Docker.

- `endpoint.sb`: the client and the server of hq-interop, as `ROLE`,
  `TESTCASE`, `REQUESTS` and `QLOGDIR` say; a case it does not take part
  in ends it with 127 (the runner's "unsupported").
- `run_endpoint.sh`, `Dockerfile`: the endpoint's image, on the runner's
  `martenseemann/quic-network-simulator-endpoint`, built by the pinned
  released `sable` from this checkout's `lib/` and `runtime/`.
- `results.py`: the runner's results (its `-j` files) as a Markdown
  table of each pair Sable is one side of, with the rate of a measurement
  (goodput, crosstraffic), failing unless every case asked
  for passed both ways with each peer, but for those it explains (below).
- `run.py self`: the endpoint against itself over loopback, without
  Docker, for each case below: the files fetched whole, and what the case
  checks of the client (resumed, early data taken, the version, the suite,
  the preferred address moved to, its ECN marks counted), and of its qlog
  traces what the runner reads from its pcaps (the connections made, the
  Retry answered, the bytes in 0-RTT and in 1-RTT packets, the key phase, the
  new path challenged). In zerortt a relay holds the server's answer back
  until the requests are out, as the runner's network does by its round trip.

```bash
python3 -I tools/conformance/quic/run.py self [case ...]
```

## Running the runner

[quic-interop.yml](../../../.github/workflows/quic-interop.yml) runs it on
request, never on a push or a pull request (it runs the other
implementations' latest images from Docker Hub):

```bash
gh workflow run quic-interop.yml --ref <branch>
gh workflow run quic-interop.yml --ref <branch> -f cases=handshake,retry -f peers=quinn
```

It builds the image below from the branch, sets up the runner at the commit
it pins (`RUNNER_COMMIT`, moved by hand) with tshark on Ubuntu 26.04 (the
runner needs Docker Engine 28.1 and Wireshark 4.4 or later), adds `sable`
to its implementations, and runs both ways, Sable's server with each peer's
client and each peer's server with Sable's client: by default the cases
#225 must pass (handshake, transfer, retry, resumption, zerortt, chacha20,
multiplexing, connectionmigration) against quiche and quinn. The logs,
qlog traces, pcaps and results are the run's artifact, its summary the
table `results.py` prints, and a case asked for that did not pass with a
peer either way, unsupported included, fails it, but for those below. Each
case of each pair is a run of the runner's own: a case that runs out of its
time leaves the simulator's container behind, which would fail those after it.

## What a peer cannot pass

Where the other end does not do what the case asks, no change of Sable's can
pass it. `results.py` has the list (`EXPLAINED`), with how each ends, and a
case that ends otherwise fails the run; one that passes is said to, to be
taken out. As the peers' sources were in December 2026:

| Server | Client | Case | Why |
|---|---|---|---|
| sable | quiche | chacha20 | quiche's client ends it with 127, "unsupported" |
| sable | quiche, quinn | connectionmigration | neither client moves to a server's preferred address: the runner "saw only a single path in use" |
| quiche, quinn | sable | connectionmigration | neither server takes part: 127 |

Sable's own client and server do both cases, against each other (`run.py
self`, and `tests/lib/Sable.Net.Quic/QuicPreferredAddressTests.sb`).

By hand, against quiche and quinn:

```bash
docker build -f tools/conformance/quic/Dockerfile -t sable-quic-interop .
git clone https://github.com/quic-interop/quic-interop-runner
cd quic-interop-runner
pip3 install -r requirements.txt     # and wireshark's tshark, as its README says
```

Add the image to the runner's `implementations_quic.json` (a local
image's name is taken as it is):

```json
"sable": { "image": "sable-quic-interop", "url": "https://github.com/Rikarin/Sable", "role": "both" }
```

then run each side against each of them:

```bash
python3 run.py -s sable -c quiche,quinn -d -l logs
python3 run.py -s quiche,quinn -c sable -d -l logs
python3 run.py -s sable -c sable -t handshake,transfer,v2 -l logs
```

`-t` picks test cases; `logs/` keeps each run's output, qlog traces and
pcaps. The runner decrypts its pcaps with the keys the endpoints write to
the file `SSLKEYLOGFILE` names, in the NSS key log's lines: this one opens
it with `TlsKeyLog.fromEnvironment()` for both its client and its server
(Sable.Net.Tls's `TlsKeyLogFile`), so the cases checked by reading
packets can be judged with Sable on both sides.

## The test cases

| Case | Taken | How |
|---|---|---|
| handshake, transfer, longrtt, goodput, crosstraffic | yes | one connection, a stream a file |
| multiplexing | yes | a stream each of many small files, side by side, 100 at a time |
| chacha20 | yes | the client offers TLS_CHACHA20_POLY1305_SHA256 alone |
| retry | yes | the server validates addresses with Retry, its tokens good for the client's address and 10 seconds |
| resumption | yes | the first file on a connection, the rest on one that resumes its ticket |
| zerortt | yes | as resumption, the rest sent as 0-RTT; no search for the path's MTU, whose bytes the runner would count as 1-RTT |
| keyupdate | yes | the client updates its keys once confirmed, before its requests |
| v2 | yes | the client begins in version 1 offering 2; the server prefers 2 (RFC 9368, 9369) |
| connectionmigration | yes | the server gives a preferred address (port 4433); the client moves there once it answers, and the server sends from there once the client has |
| rebind-port, rebind-addr | yes | the server follows the client's new address after validating it |
| ecn | yes | ECN-marked datagrams, counts acknowledged (where the system gives marks) |
| ipv6 | yes | the server listens on `::` too |
| multiconnect, handshakeloss, handshakecorruption | yes | a connection a file |
| blackhole, amplificationlimit, transferloss, transfercorruption | yes | recovery and the 3x limit, nothing case-specific |
| http3 | no (127) | the runner's h3 client and server are not this endpoint's |

`run.py self` runs handshake, transfer, chacha20, multiplexing, retry,
resumption, zerortt, keyupdate, v2, connectionmigration, multiconnect and
ecn; the others need the simulator's network.

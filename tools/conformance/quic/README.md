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
- `run.py self`: the endpoint against itself over loopback, without
  Docker, for each case below: the files fetched whole, and what the case
  checks of the client (resumed, early data taken, the version, the suite,
  the preferred address moved to).

```bash
python3 -I tools/conformance/quic/run.py self [case ...]
```

## Running the runner (not done by the repository's tools)

The runner, Docker and the other implementations are not run by anything
here; this is how to run them by hand, against quiche and quinn:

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
pcaps. The runner decrypts its pcaps with the keys of an endpoint that
writes `SSLKEYLOGFILE`, which this one does not (Sable.Net.Tls has no key
log): a case it checks by reading packets needs the other endpoint's keys,
which quiche and quinn write.

## The test cases

| Case | Taken | How |
|---|---|---|
| handshake, transfer, longrtt, goodput, crosstraffic | yes | one connection, a stream a file |
| multiplexing | yes | a stream each of many small files, side by side |
| chacha20 | yes | the client offers TLS_CHACHA20_POLY1305_SHA256 alone |
| retry | yes | the server validates addresses with Retry |
| resumption | yes | the first file on a connection, the rest on one that resumes its ticket |
| zerortt | yes | as resumption, the rest sent as 0-RTT |
| keyupdate | yes | the client updates its keys once confirmed, before its requests |
| v2 | yes | the client begins in version 1 offering 2; the server prefers 2 (RFC 9368, 9369) |
| connectionmigration | yes | the server gives a preferred address (port 4433); the client moves there |
| rebind-port, rebind-addr | yes | the server follows the client's new address after validating it |
| ecn | yes | ECN-marked datagrams, counts acknowledged (where the system gives marks) |
| ipv6 | yes | the server listens on `::` too |
| multiconnect, handshakeloss, handshakecorruption | yes | a connection a file |
| blackhole, amplificationlimit, transferloss, transfercorruption | yes | recovery and the 3x limit, nothing case-specific |
| http3 | no (127) | the runner's h3 client and server are not this endpoint's |

`run.py self` runs handshake, transfer, chacha20, multiplexing, retry,
resumption, zerortt, keyupdate, v2, connectionmigration, multiconnect and
ecn; the others need the simulator's network.

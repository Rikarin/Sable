# Conformance suites

The official test data for what the library implements, run against it. The
data is not in the repository: download it, unpack each suite in a directory of
its own, and give that directory to the suite's script, from a tree with the
compiler built (`sable build --release` in `compiler/`, with a released `sable`
or `python -I tools/bootstrap/bootstrap.py fetch`'s; `SABLE` may name another
compiler's command).

```bash
python3 -I tools/conformance/crypto/run.py data/
python3 -I tools/conformance/ciphers/run.py data/
python3 -I tools/conformance/publickey/run.py data/wycheproof
python3 -I tools/conformance/pqc/fetch.py data/pqc
python3 -I tools/conformance/pqc/run.py data/pqc
sable build tools/conformance/pqc/timing.sb -o timing && ./timing
python3 -I tools/conformance/x509/run.py data/limbo.json
python3 -I tools/conformance/jose/run.py fetch data/jose
python3 -I tools/conformance/jose/run.py write data/jose [--check]
python3 -I tools/conformance/jose/run.py wycheproof data/wycheproof
python3 -I tools/conformance/pkcs12/make.py path/to/openssl data/pkcs12
python3 -I tools/conformance/toml/run.py data/toml-test
python3 -I tools/conformance/csv/run.py data/csv-spectrum
python3 -I tools/conformance/protobuf/run.py data/protobuf
python3 -I tools/conformance/yaml/run.py data/yaml-test-suite
python3 -I tools/conformance/xml/run.py data/xmlconf
python3 -I tools/conformance/xml/xslt-fetch.py data/xslt
python3 -I tools/conformance/xml/xslt-run.py data/xslt [--only id-prefix] [--show N]
python3 -I tools/conformance/json/fetch.py data/JSONTestSuite
python3 -I tools/conformance/json/run.py data/JSONTestSuite
python3 -I tools/conformance/jsonpath/run.py data/jsonpath-compliance-test-suite
python3 -I tools/conformance/jsonschema/run.py data/JSON-Schema-Test-Suite [--optional] [--meta data/openapi]
python3 -I tools/conformance/compression/run.py data/compression [corpus file ...]
python3 -I tools/conformance/compression/throughput.py [--rounds N] [--codec lz4:1,9] corpus file ...
python3 -I tools/conformance/drawing/run.py data/pngsuite data/apng --gif data/gif --jpeg data/libjpeg-turbo --webp data/libwebp-test-data --tiff data/libtiff/test/images
python3 -I tools/conformance/drawing/canvas.py [--resvg] [--check]
python3 -I tools/conformance/drawing/font.py check data/fonts/*.ttf data/fonts/*.otf
python3 -I tools/conformance/drawing/svg.py data/resvg-0.50.0/crates/resvg/tests [--only shapes/rect] [--save renders]
python3 -I tools/conformance/drawing/shape.py data/harfbuzz/test/shape/data
python3 -I tools/conformance/hashing/run.py data/xxhash
python3 -I tools/conformance/net/run.py data/iana
python3 -I tools/conformance/time/fetch.py data/cldr
python3 -I tools/conformance/time/run.py data/cldr [--table path/to/zoneinfo/tzdata.zi]
python3 -I tools/conformance/openapi/fetch.py data/openapi
python3 -I tools/conformance/openapi/run.py data/openapi
python3 -I tools/conformance/tensors/numpy_cases.py > tests/lib/Sable.Math.Tensors/NumpyTests.sb
python3 -I tools/conformance/tensors/numpy_linalg_cases.py > tests/lib/Sable.Math.Tensors/NumpyLinearAlgebraTests.sb
python3 -I tools/conformance/http/run.py h2spec path/to/h2spec | redbot path/to/redbot
python3 -I tools/conformance/random/run.py data/practrand/RNG_test --size 8GB
python3 -I tools/conformance/text/run.py data/bidi
python3 -I tools/conformance/text/scripts.py data/ucd
python3 -I tools/conformance/text/vertical.py data/ucd
python3 -I tools/conformance/text/width.py [locale]
python3 -I tools/conformance/text/codepages.py fetch data/whatwg-encoding
python3 -I tools/conformance/text/codepages.py run data/whatwg-encoding
python3 -I tools/conformance/text/html.py fetch data/whatwg-html
python3 -I tools/conformance/text/html.py run data/whatwg-html
python3 -I tools/conformance/semver/run.py fetch data/node-semver
python3 -I tools/conformance/semver/run.py run data/node-semver
python3 -I tools/conformance/audio/run.py data/flac-test-files/subset --opus data/opus_newvectors --mp3 data/mp3-reference --vorbis data/vorbis-ogg data/vorbis-ref
python3 -I tools/conformance/audio/opus_excerpts.py data/opus_newvectors
python3 -I tools/conformance/audio/opus_tone.py path/to/libopus.so.0
python3 -I tools/conformance/audio/opus_recovery.py path/to/libopus.so.0
python3 -I tools/conformance/audio/mp3_tables.py data/dist10 data/minimp3/minimp3.h
python3 -I tools/conformance/websocket/report.py reports/server
python3 -I tools/conformance/grpc/run.py self | server <interop_client> | client <interop_server> [--tls <grpc testdata>] [--compression]
python3 -I tools/conformance/quic/run.py self [case ...]
python3 -I tools/conformance/otel/run.py path/to/otelcol-contrib [--bless]
python3 -I tools/conformance/clef/run.py clef path/to/clef | seq http://127.0.0.1:5341
python3 -I tools/conformance/sparse/fetch.py data/suitesparse
python3 -I tools/conformance/sparse/run.py data/suitesparse
python3 -I tools/conformance/webauthn/vectors.py data/webauthn-3.html
dotnet run tools/conformance/geometry/reference.cs > tests/lib/Sable.Math.Geometry/DotNetReference.sb
dotnet run tools/conformance/xpath/reference.cs > tests/lib/Sable.Serialize.Xml/XPathReference.sb
dotnet run tools/conformance/xmlserializer/reference.cs > tests/lib/Sable.Serialize.Xml/XmlSerializerReference.sb
```

A script builds the Sable program beside it (`answer.sb`, `stream.sb`), which
only answers, and compares the answers with the data. It prints what failed and
how many cases of each part passed, failed and were skipped, and why; it exits
with 1 if any failed, and if none was found, as where the data is at another
path. A suite of several that is not there is a skip that says so. Each suite's directory has only what this says of it, and
nothing in it is run but PractRand.

## sparse: the SuiteSparse Matrix Collection

`sparse/fetch.py` downloads the matrices `sparse/matrices.py` lists from
https://sparse.tamu.edu (each archive checked against its SHA-256, only its
`.mtx` taken out) and `sparse/run.py` solves each with the solvers listed for
it — direct, Krylov, least squares, LOBPCG — and with dense Gaussian
elimination, and compares (its head says how closely). The `sparse.yml`
workflow runs both every night, and keeps the matrices between runs. A
download that is refused or not reached exits with 75 and is an error of its
own in the run ("The matrices could not be downloaded"), not a failed check.

## geometry: System.Numerics

No data to download: `geometry/reference.cs` prints what .NET's System.Numerics
makes of some inputs, as the table that `tests/lib/Sable.Math.Geometry/DotNetTests.sb`
compares with, which is in the repository. Its head says how to make it again.

## webauthn: Web Authentication's test vectors

`data/webauthn-3.html`: W3C's Web Authentication Level 3,
https://www.w3.org/TR/webauthn-3/, whose §16 has a registration and an
authentication of each example (none, packed of each algorithm, self, cross
origin, a long credential id, TPM, Android Key, Apple and FIDO U2F).
`webauthn/vectors.py` writes them to `tests/lib/Sable.Security/WebAuthnVectors.sb`,
which is in the repository, and which `WebAuthnTests` checks: no program here
answers. `webauthn/server.sb` is the server the FIDO Alliance's FIDO2
conformance tool tests, which is run by hand, not here:
[webauthn/README.md](webauthn/README.md) says how; `sable test
tools/conformance/webauthn` plays the tool's part over loopback.

## crypto: NIST's CAVP and ACVP, and Wycheproof

`data/cavp/`, unzipped: the byte-oriented vectors of
https://csrc.nist.gov/projects/cryptographic-algorithm-validation-program —
`shs/shabytetestvectors.zip` (SHA-256 of the file `929ef80b…f4c9b8`),
`sha3/sha-3bytetestvectors.zip` (`cd07701a…8d8fc8c`),
`sha3/shakebytetestvectors.zip` (`debfebc3…6de4c7`) and
`mac/hmactestvectors.zip` (`418c3837…ae4bd`).

`data/acvp/<name>.json`, each `gen-val/json-files/<name>/internalProjection.json`
of https://github.com/usnistgov/ACVP-Server at `975de31eb83d87039ec88934fdc47d8c312b892d`:
HMAC-{SHA-1,SHA2-256,SHA2-384,SHA2-512,SHA3-256,SHA3-384,SHA3-512}-{1.0,2.0},
SHA2-{256,384,512}-1.0, SHA3-{256,384,512}-2.0, SHAKE-{128,256}-{1.0,FIPS202},
KMAC-{128,256}-1.0, KDA-HKDF-Sp800-56C{r1,r2}, PBKDF-1.0.

NIST's are works of the United States government, in the public domain there.

`data/wycheproof/`, https://github.com/C2SP/wycheproof at
`65ca494727a52944c204441c860b039e6786b99b`: Apache-2.0.

Messages, keys and outputs that are not of whole bytes are skipped: the library
takes bytes. So are SHA-224, SHA3-224 and SHA-512/t, which it has not.
ChaCha20-Poly1305's vectors test the ChaCha generator's keystream. Neither
source has vectors for BLAKE2b, BLAKE3, Argon2id, scrypt or MD5.

## ciphers: NIST's CAVP and ACVP, and Wycheproof

As for crypto, and in the same directories or others: each script takes the
files that are its own by their names, and says which are neither's. Of CAVP, unzipped each
in a directory of its own: `mac/gcmtestvectors.zip` (SHA-256 `f9fc479e…26a023`),
`mac/ccmtestvectors.zip` (`0e3c9676…aa673aa`), `mac/kwtestvectors.zip`
(`04a4a82e…80dfdf3`), `aes/KAT_AES.zip` (`a203b16c…098eb60`),
`aes/aesmmt.zip` (`12d1616f…cbaf0`) and `aes/aesmct.zip` (`6a2a72c0…571426b`).
Of ACVP, at the same commit, ACVP-AES-{GCM,CCM,CBC,CTR,ECB,CFB8,CFB128,KW,KWP}-1.0.
Of Wycheproof, AES-GCM, GMAC, CCM, CBC, key wrap with padding and without,
ChaCha20-Poly1305 and XChaCha20-Poly1305.

Skipped are what the library has not: GCM's tags of fewer than 12 bytes, key
wrap by the inverse cipher, CFB1 and OFB, counters that are not a sequence, and
what is not of whole bytes. Every vector is sealed and opened into another
array and in place, and what does not open must leave nothing but zeros. With
`SABLE_PORTABLE=1` the same is asked of the portable code.

## publickey: Wycheproof

The same `data/wycheproof/`: ECDSA and ECDH on P-256, P-384, P-521, secp256k1
and brainpool P-256, P-384 and P-512 (r1), Ed25519, X25519, RSA signatures (PSS
and PKCS #1 v1.5), RSA's encryption (OAEP and PKCS #1 v1.5: each ciphertext
decrypted, and each valid message encrypted and decrypted back) and the keys of
each in PEM, DER and JWK. What is valid must be taken and what is invalid
refused; what is "acceptable" may be either, but for Ed25519 keys of small
order, which are refused. What the library has nothing for,
or another suite asks (JOSE's), is counted as skipped, with what it is: of OAEP, those of SHA-224 and
SHA-512/t.

## pqc: NIST's ACVP and Wycheproof, post-quantum

`fetch.py` downloads what `run.py` reads, each file checked against its
SHA-256: `data/pqc/acvp/<name>.json`, the `internalProjection.json` of
ML-KEM-keyGen-FIPS203, ML-KEM-encapDecap-FIPS203, ML-DSA-keyGen-FIPS204,
ML-DSA-sigGen-FIPS204, ML-DSA-sigVer-FIPS204, SLH-DSA-keyGen-FIPS205,
SLH-DSA-sigGen-FIPS205 and SLH-DSA-sigVer-FIPS205 of
https://github.com/usnistgov/ACVP-Server at
`c719d09ba78c58c8a2083f0967c23fafb2e088bc` (public domain in the United
States), and `data/pqc/wycheproof/mlkem_*.json` and `mldsa_*.json`, the
ML-KEM and ML-DSA files of https://github.com/C2SP/wycheproof's
`testvectors_v1` at `c0cfeee0654850a5f407628a00381e6e685227cd` (Apache-2.0).

ML-KEM's keys are made of their seeds and of their expanded form, secrets
encapsulated with the randomness given and decapsulated, and keys that fail
FIPS 203's checks (§7.2, §7.3) refused. ML-DSA's keys are made of their seeds,
and signatures made and checked of messages in a context, of digests
(HashML-DSA), of μ given, and of M′ given (the internal interface, μ made by
the script's program); deterministically or with the randomness given.
SLH-DSA's keys of every parameter set are made of their seeds, and
signatures made and checked of messages in a context and of digests
(HashSLH-DSA), deterministically or with the randomness given. Skipped are
the digests of hashes the library has not: SHA-224, SHA-512/224,
SHA-512/256, SHA3-224 and SHAKE; and SLH-DSA's internal interface, M′ given,
which the library does not offer. `--only mlkem,mldsa,slhdsa` runs some of
the three; SLH-DSA's "s" sets are slow to sign, minutes of the run.

`timing.sb` is a dudect-style check of their timing (Reparaz, Balasch and
Verbauwhede, 2017), downloading nothing: Welch's t of two classes of inputs
that differ in a secret alone, timed interleaved in a random order, of all
the times and of those under the 90th and 50th percentiles. ML-KEM-768's
decapsulation of ciphertexts as made and of the same with a byte changed
(implicit rejection), and ML-DSA-65's and SLH-DSA-SHAKE-128f's signing with
two keys of random messages. |t| over 10 is a leak; a check over 10 is
measured again, up to three times, so that a burst of a loaded machine's
noise is not one, and a leak is a check over 10 every time. Its last line
is the result, "no leak" with status 0, "leak:" and the checks with
status 1, or "not measured:" and the checks of which a class had too few
times with status 2; it takes 1000 samples at least (`./timing 1000`). A decapsulation that hashed 200 bytes more when it rejected, 2% of
its time, came to |t| of 30 in 4000 samples. Of 20000 samples (1000 of
SLH-DSA's), on Windows 11 x64 in December 2026, the greatest |t| was 1.98
(ML-KEM-768), 2.58 (ML-DSA-65) and 1.51 (SLH-DSA-SHAKE-128f): no leak.

## x509: x509-limbo

`data/limbo.json`, https://github.com/C2SP/x509-limbo's `limbo.json`
(SHA-256 `56799cef…9654fca`, 9807 cases): Apache-2.0. Each part is run by the
profile it is of: `rfc5280`, `crl`, `pathlen` and `pathological` by
`CertificateProfile.Rfc5280`, `webpki` by `.WebPki`, and `bettertls`, `cve` and
`online`, whose certificates are made by neither's rules, by `.Compatible`;
`--profile` runs all by one. The cases another profile's say the opposite of
(`CASES`) are run, and are to fail by their own.

## jose: RFC 7520's cookbook, the COSE Working Group's examples and Wycheproof

`jose/run.py fetch` downloads the JSON files of https://github.com/ietf-jose/cookbook
(RFC 7520's examples and RFC 8037's) and https://github.com/cose-wg/Examples at
the commits it names; `write` makes of every case the library can run
`tests/lib/Sable.Crypto.Jose/Cookbook.sb` and `CoseExamples.sb`, which are in the
repository and which `sable test tests/lib/Sable.Crypto.Jose` checks, and prints
what it left out and why (Ed448, ES512 of a P-256 key, COSE recipients that
agree on a key or have recipients of their own, a critical header label).
`--check` writes nothing and fails if
either file is not what it would write.

`wycheproof` asks the library of the JWS, JWE and JWK vectors of the same
`data/wycheproof/` as crypto's (`json_web_*_test.json`, 649 of them), each with
the private key of its group and, a JWS, with the public one too: a valid token
gives what it says, an invalid one nothing, every algorithm but "none" allowed.
Of 1050 questions 1034 are asked, and all pass. Skipped, each counted with its
reason, are those that want what the RFCs or the other vectors do not: sets of
keys that RFC 7517 allows (3); tokens marked invalid that are byte for byte the
one marked valid (2), and marked valid with a character that is not Base64url's
(2); RFC 7520's PS384 and ES512 with keys whose `alg` is "PS256" and "ES521"
(8); and a private key whose `key_ops` is "sign" alone (1).

## pkcs12: OpenSSL's PKCS #12, encrypted PKCS #8, CMS, timestamp and OCSP files

Not a suite but the maker of the small files of `tests/lib/Sable.Crypto/pkcs8/`,
`tests/lib/Sable.Crypto.X509/pkcs12/`, `tests/lib/Sable.Crypto.X509/cms/`,
`tests/lib/Sable.Crypto.X509/timestamp/` and
`tests/lib/Sable.Crypto.X509/ocsp/`: OpenSSL 3.4 or later (for PBMAC1,
and `-legacy`'s provider for RC2) makes new keys, certificates and files of
each kind into the directory, which are copied over those. The tests know only
the password the script uses; `pkcs12/ec-bundle.pem`, `timestamp/` and `ocsp/`
carry their own certificates, so each may be copied alone.

## compression: brotli's, zstd's, xz's, bzip2's and snappy's own, zlib, 7-Zip and snzip

`data/compression/zstd/`, the archive of https://github.com/facebook/zstd v1.5.7
unpacked (`v1.5.7.tar.gz`, SHA-256 `37d72845…012ee3`): its golden frames, files
and dictionaries; BSD. `data/compression/brotli/tests/testdata/`, that directory
of https://github.com/google/brotli v1.0.9, file by file, as its archives leave
it out: MIT. `data/compression/xz/tests/files/`, that directory of
https://github.com/tukaani-project/xz/releases/download/v5.8.1/xz-5.8.1.tar.gz
(SHA-256 `507825b5…795543`): its good, bad and unsupported xz, .lzma and lzip
files; 0BSD. Neither zstd's frames nor xz's files have what they hold beside
them: the `zstd`, `xz` and `lzip` commands say it, and a good file that is
read where its command is not there, or that the command refuses, is counted as
skipped, its bytes not compared. `data/compression/bzip2/`, `sample1.bz2` to `sample3.ref` of
https://sourceware.org/pub/bzip2/bzip2-1.0.8.tar.gz (SHA-256
`ab5a0317…4a2269`); bzip2's license. `data/compression/snappy/`,
`Isaac.Newton-Opticks.txt` and its `.rawsnappy` from
https://github.com/golang/snappy/tree/master/testdata: BSD. Python's zlib is
another. Corpus files (Silesia's, say) are compressed at every level and read by
the `gzip`, `zstd`, `brotli`, `lz4`, `xz`, `bzip2` and `lzip` commands that are
there, and theirs here; and 7-Zip's `7z` archives them by each method and
filter, which are opened and extracted here. 7-Zip also zips the script's data
and the corpus files with a password, by WinZip's AES of each strength and by
ZipCrypto, stored and deflated, from a file and from its standard input (the
sizes after the bytes): each is read here with the password, and refused with
another and with a byte of what is encrypted changed; and 7z archives
encrypted, their names too, are refused as not supported. WinZip, which writes
AE-1 where 7-Zip writes AE-2, is not at hand: the script writes zips of its own
as WinZip's description of its AES says, with Python's hashlib and hmac and the
`openssl` command for AES alone, of either version, each strength, stored and
deflated, which are read and refused the same. And 7-Zip's zips by each method
(deflate, Deflate64, bzip2, LZMA) are read here, and those written here, by
those but Deflate64, and by xz and Zstandard, by 7-Zip.

Snappy is checked against snzip (https://github.com/kubo/snzip, 1.0.5 built
from source), in both of the formats Sable has, framing2 (the stream format,
snzip's default) and raw: what Sable writes is read by `snzip -d`, and what
snzip writes, in blocks of 1000, 4096 and 65536 bytes too, is read here. The
data is made by the script: nothing, one byte, text and noise of sizes either
side of 32 KiB, 64 KiB and 128 KiB, and 20 MB of both, and the corpus files.
The command is `snzip` where it is on the path, or `$SNZIP` (its words, split
at spaces); on Windows, where snzip builds only in WSL, `snzip` on WSL's path
or in its `~/.local/bin`, run through `wsl.exe` on standard input and output.
snzip's other formats (the first draft of framing, hadoop-snappy, snappy-java,
snappy-in-java, comment-43, iwa and its own) are not Sable's, and are counted
as skipped.

`throughput.py` times the same codecs against those commands, which are the C
libraries (liblz4, zlib, libzstd, brotli, liblzma, libbzip2): each corpus file
compressed and decompressed on one thread, at the levels it is given, the
fewest nanoseconds of some rounds of each, a command's less what it takes on an
empty file; with the sizes each makes. Nothing is checked: it says how far the
library is from the reference, on the machine it runs on.

## drawing: PngSuite, the APNG tests, the GIF test suite, libjpeg-turbo's, libwebp's and libtiff's images

`data/pngsuite/`, http://www.schaik.com/pngsuite/PngSuite-2017jul19.tgz
unpacked (SHA-256 `0294b244…37bfdc8`): Willem van Schaik's images of every
color type, bit depth, interlacing, filter, chunk order and size, and 14
corrupt ones; free to use. Each good image is decoded and compared with what a
small PNG reader in `png.py`, on Python's zlib, makes of it, and encoded again
as PNG, QOI and BMP; each corrupt one must be refused. Each good one's
`ImageInfo` must give its color type, interlacing and color chunks (gAMA,
cHRM, sRGB and iCCP, each the first well formed before PLTE and IDAT, as
libpng keeps them, the profile decompressed), and `Png.imageData` its IDAT
chunks' data joined (162 of them).

`data/apng/` (the script's second argument), `000.png` to `060.png` of
Philip Taylor's APNG tests, https://philip.html5.org/tests/apng/tests.html,
each fetched beside the page (the 61 files, concatenated in order, SHA-256
`d0d19839…207c341`); no license is stated, so they are not copied here. The
frames of each valid image are compared with what the reader in `run.py`
makes of them, put together by the frame controls, with their delays, and
encoded again as APNG; the last frame must show what the page says it does.
Each invalid one's frames must be refused, and its default image still read.

`data/libjpeg-turbo/` (after `--jpeg`), five files of libjpeg-turbo's
`testimages/` at commit `5b2e0e9269f1fff760d867be97b7ba5f79188227`, each from
`https://raw.githubusercontent.com/libjpeg-turbo/libjpeg-turbo/<commit>/testimages/<file>`
(LICENSE.txt there says whose each is):

| file | SHA-256 |
|---|---|
| `testorig.jpg` | `acc6ec555d41d15b368320edaa3b20958ee6fa97cb6e4a18d1213d5ae8bec73b` |
| `testimgint.jpg` | `491679b8057739b3c8e5bacd1e918efb1691d271cbbd69820ff8d480dcb90963` |
| `testimgari.jpg` | `4672c7f08864cd0a8c73a4fa4b66ca32b635d38464551c1ecf06564ae8c89b38` |
| `monkey12.jpg` | `a3cb218412cecfa877a4adee520aa3d58ac0d6d0f36a7a2541e598324ce481e3` |
| `testorig.ppm` | `4afe49cb62ba87be1a958d7fd29b822a2ba1a0e966d1136f616ee5353691a002` |

Python has no JPEG decoder of its own, so what libjpeg-turbo makes of the two
baseline images is kept here: `drawing/jpeg/<name>.residual.xz` is, byte by
byte modulo 256, what `djpeg -dct int -ppm` of libjpeg-turbo 3.2.1 (Homebrew,
macOS) wrote less `testorig.ppm`'s pixels, compressed by Python's lzma.
Sable's decode must be within 1 of it in every channel (it is the same). The
arithmetic-coded and the 12-bit image must be refused as unsupported. Where
`cjpeg` and `djpeg` are on PATH, `testorig.ppm` is also encoded by cjpeg with
each sampling (4:4:4, 4:2:2, 4:4:0, 4:2:0, 4:1:1, 4:1:0), as gray and as RGB,
with restart intervals, optimized tables, qualities of 5 and 100 and a scan a
component, and each decode compared with djpeg's; and `testorig.ppm` and a
PGM of its luma are encoded by `Jpeg.encode` at qualities of 1 to 100, 4:4:4
and 4:2:0, with T.81's Huffman tables and with optimized ones, with and
without restart markers, each of which must be byte for byte what
`cjpeg -dct int -baseline` writes with the same options (96 of them). The
small JPEGs of `tests/lib/Sable.Drawing/images/` are made the same way, by
`drawing/jpeg-fixtures.py`, and the encoder's tests compare with them.
Each JPEG of `data/libjpeg-turbo/` and of those small ones must have the
`ImageInfo` its markers give (`JpegInfo`: components, color as libjpeg's
`jdapimin.c` guesses it, Adobe transform, process, arithmetic coding,
whether it is decoded, and the precision), 25 of them. `testorig.ppm` is
also written by `WebP.encode` (lossy) at QuestPDF's qualities, 100, 90, 75,
50, 25 and 10: each must be smaller than the one before, decode by libwebp
(`dwebp`, or else Pillow's libwebp; 1.6.0 when it was run) to exactly what
`WebP.decode` makes of it, and be within 1 dB of the PSNR, and a quarter of
the size, of libwebp's own encoding at the quality (`cwebp -q`, or Pillow's
of method 4). When it was run, its sizes were within 6% of libwebp's and its
PSNR from 0.1 to 0.8 dB above.

`data/gif/` (after `--gif`), the `test-suite/` directory of Robert Ancell's
pygif,
https://github.com/robert-ancell/pygif/archive/741b282047e0dde112e5ac2df0c7f8f923cb5df6.tar.gz
(SHA-256 `4c356fa6…e353be6a8c2329c`), unpacked with
`tar -xzf <file> --strip-components=2 pygif-741b282047e0dde112e5ac2df0c7f8f923cb5df6/test-suite`:
CC BY-SA 4.0, so not copied here; its Python is not run. Each of the 84 tests
in its `TESTS` is decoded as an animation and compared with what a small GIF
reader in `run.py`, written from the GIF89a specification, makes of it (every
frame, delay and loop count), with the suite's own frames (`.rgba`; its last
always, every one where the counts agree), size and loop count, and encoded
again as GIF where its frames can be kept exactly. Those the suite shows no
frame of must be refused or have no pixels; two tests whose expectations the
suite's own runner does not hold to are compared with the reader alone.

`data/libwebp-test-data/` (after `--webp`), Google's libwebp test data,
https://chromium.googlesource.com/webm/libwebp-test-data, its `main` as it
was on 2026-11-29, whose archive was unpacked. The commit first named here,
`06ddd96e276c2c638a72d39d3c0f340afd61978c`, is not what was checked: its
archive would not download, and googlesource makes its archives as they are
asked for, so `main`'s on that day is what counts. Its scripts are not
run. It needs libwebp's `dwebp` on PATH (1.6.0, Homebrew, macOS, when it
was run), or else a Pillow that has libwebp (the whole of the data has not
been run with that), and is skipped without either: each of its 43 lossless
WebPs
(`lossless_vec_*`, `grid`, `peak`, the color cache's, the transforms' and
the small ones) and its 88 lossy ones (VP8, with ALPH or without) must
decode to exactly what libwebp makes of it (`dwebp -pam`), and come back the
same from `WebP.encode`; any libwebp refuses must be refused. The small WebPs of
`tests/lib/Sable.Drawing/images/` are made by `drawing/webp-fixtures.py`,
with cwebp, img2webp and webpmux, and decoded by dwebp; an animation's
frames are put together there from `webpmux -info` and dwebp's decoding of
each, as `WebPAnimDecoder` does.

`data/libtiff/` (after `--tiff`, its `test/images/`), libtiff's test images,
out of its release 4.7.2, https://download.osgeo.org/libtiff/tiff-4.7.2.tar.gz
unpacked with `tar -xzf <file> --strip-components=1` (SHA-256
`672bd7d10aee4606171afb864f3570b83340f6a33e2c186dc0512f7145ffdf6a`):
libtiff's license; not copied here, and nothing in it run.
Each of its 31 TIFFs is decoded, page by page, and compared with what a
small TIFF reader in `run.py`, written from TIFF 6.0 on Python's zlib, makes
of it, and encoded again by `Tiff.encodeAnimation`, in each compression it
writes; BigTIFF, CCITT fax, JPEG, YCbCr and the floating-point predictor are compared
with what libtiff makes of them through Pillow, where it is installed, and what
the reader refuses as unsupported (old-style JPEG, SGILog, WebP, old-style LZW)
must be refused as unsupported, and an IFD chain that loops refused. Where libtiff's `tiffcp` is on PATH
(4.7.2, Homebrew, macOS, when it was run), each of the images of 40000
pixels or fewer that the reader reads is copied by it in 48 ways (none,
PackBits, LZW and Deflate, with the predictor and without; strips of 7 rows
and tiles of 16; chunky and planar; little- and big-endian), and each copy
compared the same way (tiffcp refuses some, the predictor at fewer than 8
bits); where `tiff2rgba` is, each of one page without extra samples is
compared with what libtiff's TIFFRGBAImage makes of it, within 1/255. The
three of more than 2^20 pixels are compared with tiff2rgba alone, or else with
Pillow, and fail where Sable refuses one it reads. All 31 pass, with Pillow
12.3.0 (libtiff 4.7.1) and neither of libtiff's programs. The TIFFs
of `tests/lib/Sable.Drawing/images/` are made by `drawing/tiff-fixtures.py`
with tiffcp, or by Pillow (`--pillow`), and its icons by `drawing/ico-fixtures.py` with macOS's sips.

## drawing: the canvas's golden images

`canvas.py` needs no data: it makes `tests/lib/Sable.Drawing/golden/*.png`
from `golden/scenes.txt` and `golden/text.txt` (whose glyphs `font.py` lays
out as path data), which `CanvasTests` and `FontTests` draw and compare with
them. Without an option it renders each scene with a reference renderer of
its own, written apart from Sable's: path data read and curves flattened to
1/100 of a pixel, SVG's arcs on the ellipse itself, coverage from 256
scanlines a pixel row cut exactly at their crossings. The canvas must be
within 4 of these in each premultiplied channel.

`--resvg` renders each scene as SVG with the `resvg` on `PATH` (or `$RESVG`)
to `golden/resvg/<name>.png`, the reference #250 names: gradients as
`linearGradient`/`radialGradient` with their spread and transform, image
patterns as an `<image>` of their texels, clips as `clipPath`s, layers as
isolated groups with their opacity, blend modes as `mix-blend-mode`, and text
as the path data of its glyphs, so that resvg's fonts play no part. 51 of the
55 scenes are rendered; SVG has no form for the other four (a conic
gradient, Porter-Duff operators other than source-over, and a stroke resvg
draws otherwise than SVG defines), and the script's docstring says why of
each. The canvas must be within 3 of resvg's in each channel, or within 64 on
an edge (a pixel that differs from a neighbor by more than 3, in either
render): resvg's edge coverage comes from 4 supersampled scanlines a row at
quarter pixels, and is up to 54 from the exact reference's, while its other
pixels are within 3 of it. The tests read only the committed PNGs, so CI
needs no resvg.

`--check` writes nothing: it renders again, prints each scene's worst pixel
against the committed PNG and fails where one is more than 2 off; with
`--resvg` it prints how far resvg's render is from the reference's too.
`canvas.py --resvg --check` with resvg 0.50.0 (Homebrew, macOS) reproduces
every committed resvg PNG exactly; another version of resvg may differ at
edges, and its renders are made again with `canvas.py --resvg`.

## drawing: resvg's SVG tests

`data/resvg-0.50.0/`, the source of resvg's tag v0.50.0
(https://github.com/linebender/resvg/archive/refs/tags/v0.50.0.tar.gz,
SHA-256 `ea6629ec…195beb1`, MIT or Apache 2.0; its test fonts are OFL or
Apache 2.0, each with its license beside it), unpacked. Its
`crates/resvg/tests/tests/<area>/<feature>/<name>.svg` cases each have
resvg's render beside them, 300 pixels wide. `svg.py` builds `svganswer.sb`,
which renders each case with `SvgDocument` as resvg's harness does (300
pixels wide, a root font size of 12, the suite's fonts by family) and
compares it with resvg's, premultiplied, with DrawingSupport's tolerance (3
in a channel, 64 on an edge). A case passes where no more than a 400th of
its pixels are further off. Skipped are the five cases resvg's own harness does not run (an invalid size or
encoding, and a radial gradient whose rounding differs by machine); the two
where resvg reads a CSS 4 color of mixed numbers and percentages as no
color; and the cases whose title marks them undefined, "(UB)". The script
lists each with its reason.

With resvg 0.50.0's suite, all 1707 of the cases run passed (73 were
skipped, those of `text/color-font` and the Malayalam one of
`text/font-family` among them, which are run since and have no result here):

| area | passed | failed | skipped |
|---|---|---|---|
| shapes | 133 | 0 | 0 |
| structure | 255 | 0 | 12 |
| painting | 307 | 0 | 7 |
| paint-servers | 154 | 0 | 9 |
| masking | 98 | 0 | 2 |
| filters | 399 | 0 | 17 |
| text | 361 | 0 | 26 |

`--save` writes each render and resvg's side by side to compare them.

`--pick tests/lib/Sable.Drawing/svg <part/name>...` copied the cases
SvgTests draws: 201, up to two of each feature directory (three of each
filter's, and of markers, context paints, blend modes, masks and style
sheets) with neither text nor an image file (text needs the suite's Noto
fonts, which are not committed), the smallest that pass, with resvg's
license beside them.

## drawing: fonts

`data/fonts/`, any TrueType fonts; those checked are Liberation 2.1.5's twelve
(https://github.com/liberationfonts/liberation-fonts/files/7261482/liberation-fonts-ttf-2.1.5.tar.gz,
SHA-256 `7191c669…68f25d0`, SIL OFL 1.1), unpacked. `font.py check
data/fonts/*.ttf` reads each with a TrueType reader of its own, written apart
from Sable's from Apple's and Microsoft's specifications, and asks
`fontanswer.sb` for what Sable reads: the metrics, names and `post` values,
every code point's glyph, every glyph's advance, bearing and outline (each
element, within 1/1000 of a unit) and every `kern` pair. All 66,761 checks
of the twelve and the committed subset agree. `font.py subset` made
`tests/lib/Sable.Drawing/fonts/SableTestSans.ttf` from Liberation Sans,
`font.py expect` its `.expected`, which `FontTests` reads; `canvas.py`
makes the text goldens of `golden/text.txt` from `font.py`'s layout of them.

CFF outlines are read by `cff.py`, written apart from Sable's from Adobe's
Technical Notes #5176 (CFF) and #5177 (Type 2 charstrings): the INDEXes and
DICTs, the Private DICTs, FDArray and FDSelect, and an interpreter of every
charstring operator. The OpenType fonts checked are Source Sans 3 Regular
(https://github.com/adobe-fonts/source-sans, `OTF/SourceSans3-Regular.otf`
of its release branch, SHA-256 `08df2664…29f13ab6`) and the CID-keyed
Source Han Sans JP Regular (https://github.com/adobe-fonts/source-han-sans,
`SubsetOTF/JP/SourceHanSansJP-Regular.otf`, SHA-256 `40d1b760…7c190c074`),
both SIL OFL 1.1: all 40,178 checks of the two and `SableTestSans.ttf` agree,
every one of their 20,422 glyphs' outlines among them. `font.py subset`
made `SableTestCff.otf` and `SableTestCid.otf` from them (their subroutines
kept in place, those no kept glyph calls emptied, and names of their own),
and `font.py ops` makes `SableTestOps.otf`, a font of every charstring
operator and of a dozen malformed charstrings, which `CffTests` reads with
their `.expected`. `font.py variable-cff` makes `SableTestVarCff.otf`, a
variable font of CFF2 outlines, and its `.expected`: the charstrings with each
number that varies as it is at a design, run by the same interpreter, which
knows no blend. FreeType 2.14.3 (in Pillow 12.3.0) draws its glyphs as Sable
does at the eight designs, within 28 of 255 at 200 pixels to the em but for
the 46 pixels of an edge it puts on the baseline.

## drawing: color fonts

`color.py` reads COLR (versions 0 and 1), CPAL, CBDT/CBLC and sbix, written
apart from Sable's reader from OpenType 1.9's chapters on them, with the PNG
decoder of `png.py`, and makes `golden/color.txt`'s lines scenes of
`canvas.py`'s reference renderer: `canvas.py` writes them as
`golden/color-<name>.png` (`--check` compares, as for the other scenes;
`--resvg` leaves them out, as SVG cannot say a sweep or a paint graph's
composites). `ColorFontTests` draws the same glyphs with
`Canvas.drawGlyphs`. The fonts, in `tests/lib/Sable.Drawing/fonts/` with
their licenses beside them: ChromaCheck's four (MIT, one glyph in each
format), two subsets of Noto Color Emoji from HarfBuzz's test fonts (OFL
1.1), and four of https://github.com/googlefonts/color-fonts (Apache 2.0):
`test_glyphs-glyf_colr_1.ttf`, of every paint of COLR version 1, and Noto
Emoji's writing hand in COLR version 1, sbix and gzipped SVG. Every pixel of
the 24 scenes agrees within 8 of the reference, but for a seam: that font's
circles are four quarters wound in turn one way and the other, whose areas
the canvas sums in a pixel, as FreeType does, and `color.txt` counts those
pixels. Where a sweep's two angles are one, both draw the color line of no
length as Firefox does: padded, the first color before the angle and the
last from it; repeated or reflected, nothing.

## drawing: HarfBuzz's shaping tests

`data/harfbuzz/`, HarfBuzz 10.1.0
(https://github.com/harfbuzz/harfbuzz/archive/refs/tags/10.1.0.tar.gz,
SHA-256 `c758fdce…f7b49b88`), of which `test/shape/data` alone is read: its
in-house tests (Old MIT), Adobe's AOTS tests (Apache 2.0) and Unicode's
text-rendering-tests (Apache 2.0), each a `tests/` of `.tests` files and the
`fonts/` they name. Nothing of HarfBuzz is run: `shape.py` reads each line
(font, hb-shape's options, code points, glyphs) as data, splits the options
without a shell, asks `shapeanswer.sb` to shape the case with
`OpenTypeShaper`, in the direction given or the one hb-shape would guess
from the script, and writes its glyphs as hb-shape does (names from `post`,
clusters as code point indices, offsets and advances at the font size) to
compare. What the shaper does not do is skipped with its reason: scripts of
no tier (Ethiopic...), variations, AAT,
cluster levels 1 to 3, context before or after the text, ranges of
features, CFF glyph names, and the tests HarfBuzz's `DISABLED` files list. A CFF font's case is shaped from a TrueType-flavored copy, its
outlines left out (shaping reads none), but down the page (`--direction`
`ttb` or `btt`, `OpenTypeShaper.vertical`), where a glyph hangs from glyf's
outline or a CFF font's `VORG`, from the font itself. Where hb-shape is given
`--remove-default-ignorables`, the default ignorables the shaper draws as the
space without an advance are deleted from its answer as HarfBuzz deletes
them (CMAP-1's unmapped variation selector, #649).

Of 5,923 cases, 1,314 pass, none fails and 4,609 are skipped; the 23 cases
down the page are among those that pass (all but macos.tests', whose font is
the Mac's own): `vert` found under any script, the vertical forms of a font
without it, advances and origins from `vmtx` and `VORG` or HarfBuzz's
fallbacks, spaces the font lacks. A case
of hb-shape's `--font-size` is shaped at that size (`OpenTypeShaper.size`),
each of the font's values scaled by itself as HarfBuzz scales it, and
`--disabled` runs the tests HarfBuzz's `DISABLED` files list too: Unicode's
SHARAN-1, SHBALI-1 and -2 and SHKNDA-2 and -3, which HarfBuzz lists for
rounding differences, then differ by a unit. `Font` keeps a glyph a cmap
names past the glyph count, as HarfBuzz does (FreeType drops it), reads a
Mac cmap as Mac Roman or, where its language is Turkish, Mac Turkish, and
reads `kern` tables of Apple's version and format 2. `shape.py --pick`
wrote `tests/lib/Sable.Drawing/shaping/cases.txt`, 213 of the AOTS and
text-rendering-tests cases that pass and 561 of the in-house cases that
pass (Arabic, Hebrew, Mongolian, Phags-pa, cursive and fractions; vertical
text, its rotations and spaces; Thai and
Lao, Indic, Khmer, Myanmar and the Universal Shaping Engine's, but for those
of fonts over 90 KB), with their fonts
(`LICENSE-aots`, `LICENSE-text-rendering-tests`, `LICENSE-harfbuzz`), which
`ShapingTests` reads.

## hashing: xxHash's sanity vectors, and the CRC catalog

`data/xxhash/sanity_test_vectors.h`, `tests/sanity_test_vectors.h` of
https://github.com/Cyan4973/xxHash at `2ec67caeb18ec15ae60c0853174331089acddfc0`
(SHA-256 `e81b5f30…589af7`): BSD 2-clause. Its XXH32, XXH64, XXH3 and XXH128
vectors, every length to 4160 of its sanity buffer with a seed of zero and
another, are asked at once and in pieces of three patterns of sizes; those
with a secret of their own are skipped, as the library, as .NET's, takes a
seed alone. CRC-32 (ISO-HDLC), CRC-32C (ISCSI), CRC-64 (ECMA-182, as .NET's
`Crc64`) and CRC-64 (NVME) are held at each length to 4160 and some longer
to one the script computes a bit at a time from Greg Cook's catalog of
parametrized CRC algorithms, each first held to its check value; CRC-32 and
Adler-32 also to Python's zlib. Run it again with `SABLE_PORTABLE=1` for the
CRCs' portable code.

`tools/conformance/hashing/constants.py` works out the folding constants of
`lib/Sable.IO.Hashing/CrcFolding.sb` and checks the folding, for each polynomial, against a CRC
computed a bit at a time; it needs no data.

## csv: csv-spectrum

https://github.com/max-mapper/csv-spectrum at
`d30e80f8b99d2eecb3778f1d7b9ed1cb425502ec`, BSD-2-Clause. Each file is read
whole, read again from 1 to 7 bytes at a time by a streaming reader, and
written and read back. `location_coordinates` is skipped: its `.json` is not
what its `.csv` holds (another phone number, and an object, not an array).

## protobuf: protobuf's golden messages

`objectivec/Tests/golden_message` and `golden_packed_fields_message` of
https://github.com/protocolbuffers/protobuf at `v29.3`
(`b407e8416e3893036aee5af9a12bd9b6a0e2b2e6`), BSD-3-Clause: a
`protobuf_unittest.TestAllTypes` with every field set, whose descriptor
`answer.sb` builds as unittest.proto declares it. Each must be read and
written back byte for byte, by the descriptor and as unknown fields, and
through JSON. protobuf's own conformance suite is not run: its cases are in
its C++ runner, which would have to be built and run, and downloaded code is
not.

## openapi: the OpenAPI Initiative's schemas

`openapi/fetch.py` downloads the schemas of OpenAPI 3.1 documents (with and
without the dialect their Schema Objects are held to) from
https://spec.openapis.org/oas/3.1/ and the JSON Schema 2020-12 meta-schemas
they refer to, each checked against its SHA-256. `openapi/run.py` has each
document `answer.sb` makes with Sable.Web (of minimal APIs, controllers, every
option) validated against them by Sable.Serialize.Json's `JsonSchema`; a
control, a document whose path parameter is not required, must be refused.

## tensors: NumPy

No data to download: the scripts need `numpy` (CI's job names the version).
`tensors/numpy_cases.py` prints the test file of broadcasting, basic indexing,
reductions, matrix products and shape operations, with what NumPy gives for
each case, and `tensors/numpy_linalg_cases.py` that of the linear algebra. Both
files are in the repository, `NumpyTests.sb` and `NumpyLinearAlgebraTests.sb`
of `tests/lib/Sable.Math.Tensors/`: `ci.yml`'s NumPy job makes them again and
fails if they differ. Run them after a change to the scripts, and commit what
they write.

## quic: the QUIC interop runner

`quic/run.py self` runs `quic/endpoint.sb` against itself over loopback, with
no data and no Docker. Against quiche and quinn it runs in the QUIC interop
runner, which `.github/workflows/quic-interop.yml` does when dispatched.
[quic/README.md](quic/README.md) lists the cases and what each checks.

## websocket: the Autobahn testsuite

https://github.com/crossbario/autobahn-testsuite (Apache-2.0) is a program,
not data: its fuzzingclient connects to a server and drives each case, so it
is not run here. Whoever runs it starts the server, an echo of every message
with permessage-deflate agreed when offered —

```bash
sable run tools/conformance/websocket/server.sb -- 9001
```

— runs the fuzzingclient of their own copy of the suite against it with
`tools/conformance/websocket/fuzzingclient.json` (its Docker image:
`docker run -it --rm --network host -v "$PWD/tools/conformance/websocket:/config"
-v "$PWD/reports:/reports" crossbario/autobahn-testsuite wstest -m
fuzzingclient -s /config/fuzzingclient.json`, which writes to `reports/server`),
and gives `report.py` the directory of its report, which reads `index.json`
alone and tallies each case by its section. Where Docker has no host
network (Docker Desktop with it turned off), the configuration's url is
`ws://host.docker.internal:9001` instead, and the run goes without
`--network host`: Docker Desktop brings the connections to the host's
loopback.

At this writing (Windows x64, Docker Desktop 29.8, the image
`crossbario/autobahn-testsuite:latest`, Autobahn Testsuite 25.10.1), all 517
cases pass, sections 1 to 7, 9, 10, 12 and 13.

## grpc: gRPC's interoperability tests

https://github.com/grpc/grpc/blob/master/doc/interop-test-descriptions.md
(Apache-2.0) describes them; its test service is `grpc.testing.TestService`,
which `grpc/interop.sb` declares in its own `@protobuf` source and serves.
There is no data to download. `run.py self` runs interop.sb's client against
its own server, which needs nothing more. `run.py server <interop_client>`
runs another implementation's interop client against interop.sb's server, a
case at a time, and `run.py client <interop_server>` interop.sb's client
against another's server: those programs are built by whoever runs this from
their own copy of gRPC (C++'s `bins/opt/interop_client`, grpc-go's
`interop/client`...), and are not run here. Loopback only.

`--tls <dir>` runs every case over TLS, with the certificates of gRPC's own
test data in the directory (`server1.pem`, `server1.key`, `ca.pem`, the
server named `foo.test.google.fr`): grpc-go's are in its module,
`google.golang.org/grpc@<version>/testdata`. The other end is given
`--use_tls=true`, and a client `--use_test_ca` and the name.

The cases: the fourteen every implementation's programs have, and with
`self` or `--compression` the four of compression (`client_compressed_unary`,
`server_compressed_unary`, `client_compressed_streaming`,
`server_compressed_streaming`), which C++'s and Java's programs have and Go's
do not (grpc-go's interop client has no such cases, and its server no gzip
codec: it answers a compressed call `UNIMPLEMENTED`). Not run, as they do not
apply: the cases of Google's credentials and ALTS (`compute_engine_creds`,
`jwt_token_creds`, `oauth2_auth_token`, `per_rpc_creds`,
`google_default_credentials`, `service_account_creds`, ALTS), which need
Google Cloud; `cacheable_unary`, which needs a caching proxy;
`pick_first_unary`, `orca_per_rpc`, `orca_oob`, `rpc_soak`, `channel_soak` and
the xDS cases, which test a client's load balancing and metrics against
servers of their own, not the protocol.

At this writing (Windows x64; grpc-go v1.85.0's `interop/client` and
`interop/server`, built with Go 1.27.4): `self` passes all 18 cases, with and
without TLS; `server` (Go's client against interop.sb) and `client`
(interop.sb against Go's server) each pass all 14, with and without TLS.
`self` was run fifteen times each way in a row without a failure (before the
HTTP/2 server dropped what came on a stream it had answered early, a run in
two failed).

## http: h2spec and REDbot

Programs, not data: https://github.com/summerwind/h2spec (MIT; `go install
github.com/summerwind/h2spec/cmd/h2spec@latest`) and https://redbot.org
(https://github.com/mnot/redbot, MIT; `pip install redbot`, or an image of
its own where it does not run, as on Windows). Whoever runs them installs
them; they are not run here. `http/server.sb` serves HTTP/1.1 and HTTP/2 by
prior knowledge, HTTP/2 alone, and both over TLS with a certificate it makes,
on three ports; `run.py h2spec <h2spec>` runs h2spec's every case against
each, and `run.py redbot <command>` REDbot against static files (validators,
304, 412, 206, 416), compressed answers and a fingerprinted asset. A REDbot
note of BAD fails, and one of WARN unless the script's `ALLOWED_WARNINGS` says
why it is the server's choice.

```bash
python3 -I tools/conformance/http/run.py h2spec ~/go/bin/h2spec
python3 -I tools/conformance/http/run.py redbot redbot
python3 -I tools/conformance/http/run.py redbot --host host.docker.internal docker run --rm <redbot-image>
```

On a port of both HTTP/1.1 and HTTP/2, h2spec's http2/3.5 "Sends invalid
connection preface" is an HTTP/1.1 request, answered with 400: the script
counts it apart. With `--host`, the server listens on 0.0.0.0 for the
container to reach it. TLS is h2spec's alone: REDbot would refuse the
certificate the server makes.

## toml: toml-test

https://github.com/toml-lang/toml-test v2.2.0
(`ce08da1ddb075d1c7596d663c7fcba9a2ae02c5c`), MIT. The library reads TOML
1.1.0, the script's default: all 681 pass. Of `--version 1.0.0` the nine
invalid documents that 1.1.0 allows are read, by design. The bytes are checked
to be UTF-8 (`String.fromUtf8`) before they are given to `Toml.parse`, which
takes text: `File.read` would make U+FFFD of what is not.

## yaml: yaml-test-suite

https://github.com/yaml/yaml-test-suite, the `data` branch at
`6ad3d2c62885d82fc349026c136ef560838fdf3d`, MIT. `run.py` lists the files that
are not as the suite has them, by design, under `KNOWN`: the same key twice in
a mapping is read as events and makes no nodes. They are run, and one that
passes fails the script: it is to be taken out of the list.

## xml: the W3C XML Conformance Test Suite

https://www.w3.org/XML/Test/xmlts20130923.tar.gz (SHA-256
`9b61db9f…6cf6fc1f`), W3C Software Notice and License; its directory
`xmlconf`. Every case of XML 1.0 (fifth edition) and Namespaces 1.0 that
reads no external entity: a `valid` or `invalid` document must be
well-formed (the reader does not validate) and read the same once it is
written again, and a `not-wf` one must be an error. XML 1.1, editions before
the fifth, the optional `error` cases and cases that need an external
entity or subset read are skipped, by their reason. At this writing 1727
pass, none fail and 858 are skipped.

## xml: the OASIS XSLT 1.0 conformance suite

https://www.oasis-open.org/committees/download.php/12171/XSLT-testsuite-04.ZIP
(SHA-256 `66750e63…c7d736bd7bd5`), the OASIS XSLT/XPath Conformance TC's
suite of 2004, which `xslt-fetch.py` downloads, checks and unpacks (its
`TESTS`: the catalog and the Lotus/Xalan and Microsoft cases). `xslt-run.py`
runs each case of the catalog with `XslTransform`: a `standard` one must give
the reference output and an `execution-error` one must be an error. Outputs
are compared as XML where the reference is XML (more than one element or
text at the top let): names, attributes in any order, text with white space
at its ends and between elements left out (an indenting processor adds it),
comments and processing instructions, namespace declarations not compared;
otherwise as text with white space runs made one. Cases compared by hand
are skipped. Those `KNOWN` lists are run and are to fail, one that passes
being a failure of the script until it is taken out of the list; `--only`
says the answer to a case, listed or not. A reference is read as UTF-16 by
its byte order mark, or as UTF-8, or as Windows-1252 where it is none. Each
known case has why it is not claimed: errors XSLT 1.0 lets a processor
recover from that the Microsoft cases want raised (106), serialization
details (HTML entities, white space in attributes, encodings, indentation,
63), a stylesheet refused (29, nine of them for a `zero-digit` of `a`),
numbering and sorting by a language's rules (46), white space MSXML strips
as it reads (18), URIs outside the suite (15), encodings the reader does not
read (14), external DTDs and entities (10), files of the suite that do not
fit each other (9), `format-number()` (7) and characters a reference has lost
(5). 2846 pass, none fails, 322 are known to fail and 5 are skipped (Lotus
1636 of 1669, Microsoft 887 standard of 1073 and 323 execution-error of 431).

## xpath: System.Xml.XPath

No data to download: `xpath/reference.cs` evaluates 281 XPath 1.0
expressions at four documents with .NET's `XPathDocument` and writes what
each gives as the table `tests/lib/Sable.Serialize.Xml/XPathReference.sb`,
which `XPathConformanceTests.sb` compares `XPath` with (every axis, node
test and core function, the operators and their conversions, numbers
written as `string()` writes them). Its head says how to make it again.
What XPath 1.0 leaves to the implementation is asked only as both must
agree on it: the namespace axis by count or by name, not by order, and
`id()`, which with no DTD finds nothing in .NET, not at all (Sable's
finds elements by `xml:id` and by the attributes a DTD declares of type
ID). There is no official XPath 1.0 test suite
apart from XSLT's.

## xmlserializer: System.Xml.Serialization

No data to download: `xmlserializer/reference.cs` writes 14 values with
.NET's `XmlSerializer`, as one line and indented, as the table
`tests/lib/Sable.Serialize.Xml/XmlSerializerReference.sb`, which
`XmlSerializerConformanceTests.sb` compares `Xml.encode` and `Xml.decode`
with: Sable reads both texts as the value and writes the value as the same
document. Each C# class is the twin of a Sable type, with the attributes
that ask for `Xml`'s mapping (`[XmlAttribute]` for `@name`, `[XmlText]`
for `#text`, `item` and `entry` elements, a choice element for a union's
case): every integer width at its limits, floats with `INF` and exponents,
escaped and non-ASCII text, empty elements, nested sequences, a
map, a date and a UUID; Sable writes a float as .NET's `XmlConvert` does
(`3`, `1E-07`). Its head says how to make it again. Not compared, as the
two map them differently: a union with a tag (`xsi:type` in .NET), and
`byte[]`, base64 in .NET, where Sable's `U8[]` is a sequence of numbers
(`List<byte>` stands in for it).

## json: JSONTestSuite

https://github.com/nst/JSONTestSuite at
`1ef36fa01286573e846ac449e8683f8833c5b26a`, MIT; `test_parsing` of it, which
`json/fetch.py` takes out of the commit's archive (SHA-256 `32ab2fb3…7680dcdcc`).
Each document is read whole, in pieces of some sizes, as a tree and as a
decoder, which must agree, and what is accepted is written, printed and read
again; every number of the tree must be the number written, exactly. `run.py`
lists under `DECISIONS` what is made of the `i_` documents, which RFC 8259
leaves open: any number of its grammar is taken, and kept exactly by the tree
(a `BigNumber` where an F64 does not hold it), though an F64 is not made of
one past them all; a UTF-8 byte order mark at the start is passed over; a lone
surrogate's escape, ill-formed UTF-8 and UTF-16, with a byte order mark or
without, are refused; arrays and objects nest 512 deep. All 318
pass.

## jsonpath: the JSONPath Compliance Test Suite

https://github.com/jsonpath-standard/jsonpath-compliance-test-suite at
`e066b042b4ac29fc2677179781b5c07d9aa13da9`, BSD-2-Clause; `cts.json` of it.
Each selector must be refused where the suite says it is invalid, and
otherwise select the suite's values (one of its orders, where RFC 9535 leaves
an object's members unordered) with their normalized paths. All 738 pass.

## jsonschema: the JSON Schema Test Suite

https://github.com/json-schema-org/JSON-Schema-Test-Suite at
`8f7e745eaa5ff454a220ecfadcbb8630692ff240` (`main` of 2027-01-02), MIT; of its one set of tests for
every draft, `validation/tests`, the cases for draft 2020-12, each with the
documents of its own. Before that the suite had a directory for each draft:
the release `23.1.0` (`archive/refs/tags/23.1.0.zip`, SHA-256
`71b397a1…e3adf61ba`) is read too, its `tests/draft2020-12`, with its
`remotes` as the documents of `http://localhost:1234/`. 21 of its tests refer
to the draft's own meta-schema, which the suite does not have: they are skipped
unless `--meta` names the directory that `openapi/fetch.py` downloads it and its
vocabularies into (see openapi).

All 1,403 of the required tests pass, and with `--meta` all 1,210 of 23.1.0. With
`--optional` the optional tests run too, those of formats with
`checksFormats`: 2,086 of 2,438 pass, and 1,653 of 1,822 of 23.1.0, whose
skipped and known cases are of the same kinds. 269 are skipped, of formats the
library leaves an annotation (`idn-email`, `idn-hostname`, `iri`,
`iri-reference`, `relative-json-pointer` and `uri-template`). Of the tests
of the 13 formats it checks, 623 pass and 23 do not. What `run.py` lists as known to fail, 83:
those 23, punycode host names that IDNA refuses; 38 whose schema is another
draft's (`dependencies`), which is refused; 17 for which a pattern's `\d`, `\w`,
`\s` or `.` is ECMA-262's, where the library's are Unicode's; and 5 patterns
that `Regex` takes and ECMA-262 does not.

## net: IANA's registries

As CSV, from https://www.iana.org/assignments/, which puts no restriction on
their use: `iana-ipv4-special-registry/iana-ipv4-special-registry-1.csv` and
`iana-ipv6-special-registry/iana-ipv6-special-registry-1.csv` (both as of
2025-10-09), and `service-names-port-numbers/service-names-port-numbers.csv`.
`lib/Sable.Net/IpAddress+Classification.sb` says which it was last compared
with.

## time: CLDR's table of Windows time zone ids

`data/cldr/`, `windowsZones.xml` and `timezone.xml` of CLDR 49 (tag
`release-49` of https://github.com/unicode-org/cldr, SHA-256 `5f902f94…d378e3913b`
and `1f63924a…9ad25efcae`), under Unicode's terms of use, which `time/fetch.py`
downloads and checks. Every `mapZone`'s Windows id is asked for its
territory's first zone (and for the world's with no territory where that is
`001`), and every zone it lists, and each alias `timezone.xml` gives that
zone, for its Windows id: all 1,472 agree. `run.py --table` writes
`lib/Sable.Time/WindowsZoneTable.sb`, the table the library compiles in,
from the same two files.

## semver: node-semver's test fixtures

`data/node-semver/`, which `semver/run.py fetch` downloads: nine files of
`test/fixtures/` of https://github.com/npm/node-semver at the tag `v7.8.6`
(`b37b033b585ad5e575afeccadb426ea41bc6cea4`), ISC. They are JavaScript: the
script reads their arrays of literal tuples with a parser of that subset
(strings, `'a'.repeat(n)` and `+` of them, numbers, booleans, null, arrays,
objects, regular expressions as objects) and never runs them; a tuple
written otherwise (`${MAX_SAFE_INTEGER}`, `new Array(…)`) is skipped. It
asks `answer.sb` about `Version.parse` (valid-versions, invalid-versions),
`Version`'s order (comparisons, equality), `VersionRequirement.parse(npm:)`'s
`matches` (range-include, range-exclude), its reading of each range of
range-parse.js against node-semver's canonical form of it (both must match
alike each of the versions about those they name, 22 on average, each, its
neighbors and their first pre-releases; a canonical `null` must be refused), and `intersection(_:).isEmpty` (range-intersection,
comparator-intersection). Sable has no `loose` nor `includePrerelease`: a
case with either is skipped, but a loose one whose versions are all strict,
where loose changes nothing, is asked. The 6 ranges `run.py` lists under
`DIFFERS` are read otherwise on purpose: build metadata standing apart from
its version (`~ +build 1`) and `vvv1`, which node-semver's regular
expressions let through and its README's grammar has not. All 657 asked pass,
103 skipped.

## text: the Unicode Bidirectional Algorithm's tests

`data/bidi/`, `BidiTest.txt` and `BidiCharacterTest.txt` of Unicode 16.0.0,
https://www.unicode.org/Public/16.0.0/ucd/ (SHA-256 `93e5eb9d…cb82b9520` and
`d04a51a9…3c8f2804`), under Unicode's terms of use. Every case of both is
asked of `BidiParagraph`: BidiCharacterTest's 91,707 as they are (the
paragraph's level, each scalar's after L1, the order they are shown in),
BidiTest's 490,845 lines of Bidi_Class values as text of a scalar of each
class, none of them a bracket, at each paragraph level a line's bitset names
(770,241 cases; levels and order). All 861,948 pass. `run.py --subset`
writes the committed subset, `tests/lib/Sable.Text/ucd/BidiTest.txt` and
`BidiCharacterTest.txt` (its docstring says which cases), which
`tests/lib/Sable.Text/BidiTests.sb` reads.

## text: the Script and Script_Extensions properties

`data/ucd/`, `Scripts.txt`, `ScriptExtensions.txt` and
`PropertyValueAliases.txt` of Unicode 16.0.0, from the same place (SHA-256
`9e88f0a6…5508e0039`, `049117ce…715980700` and `440fd3e5…e8e2620bf9`). The UCD
has no test file of scripts, so `scripts.py` asks `scripts.sb` for every code
point's `Char.script` and `Char.scriptExtensions` and compares them with what
it reads in the files itself (not as `tools/unicode-tables.py` reads them):
all 1,112,064 scalars agree on both. Script runs have no such data: ICU's
TestUScriptRunAPI case and others of the kinds Chromium's ScriptRunIterator
tests are in `tests/lib/Sable.Text/ScriptTests.sb`.

## text: the Vertical_Orientation property

`data/ucd/VerticalOrientation.txt` of Unicode 16.0.0, from the same place
(SHA-256 `24ac1474…214339bbe`, which `vertical.py` checks). `vertical.py`
asks `vertical.sb` for every code point's `Char.verticalOrientation` and
compares it with what it reads in the file itself (R where it lists none):
all 1,112,064 scalars agree.

## text: the columns a scalar takes in a terminal

No data: the C library's `wcwidth()`, of its own Unicode tables, in a UTF-8
locale (en_US.UTF-8, or C.UTF-8). `width.py` asks `width.sb` for every
scalar's `Char.columnWidth()` and compares it with `wcwidth()`'s; where they
differ, the difference must be one its docstring lists with its reason (a
control 0 for -1; a prepended concatenation mark 1; a format character 0; a
spacing mark 1, or 0 where it extends a cluster; Hangul's V and T 0; a code
point the C library's older Unicode has not; the symbols Unicode 16 made
wide). On macOS 27: 285,977 scalars agree, none differs without a reason. On
glibc 2.35 (Unicode 14, in C.UTF-8): 281,977 agree, and none differs without
one.

## text: HTML's named character references

`data/whatwg-html/entities.json`, https://html.spec.whatwg.org/entities.json
(fetched 2026-12-10, SHA-256 `d741d877…bb9f362e6`), the table
`tools/web-encoding-tables.py` generates `lib/Sable.Text/HtmlEntities.sb`
from. `html.py run` asks `html.sb` to read each of its 2,231 names with
`Html.unescape`, alone and followed by 'x' (and the 106 legacy names, those
without their ';', by '=' too), in text and in an attribute's value, where a
legacy name before '=' or a letter is no reference: all 9,136 cases pass.

## random: PractRand

https://pracrand.sourceforge.net, PractRand 0.96 (the zip's SHA-256
`e4caf7fda98b2c597bbda3b576753cf5a0f6047aab837c82be370ab798a672e1`), CC0. Only
its source, compiled as its `doc/installation.txt` says:

```bash
clang++ -O2 -std=c++14 -w -Iinclude -Itools src/*.cpp src/RNGs/*.cpp src/RNGs/other/*.cpp tools/RNG_test.cpp -o RNG_test -pthread
```

On ARM it includes an x86 header for `__rdtsc`, which only names a seed here:
give it an `x86intrin.h` with a function of that name in a directory of its own,
first among the `-I`s.

## audio: the IETF CELLAR FLAC decoder testbench

`data/flac-test-files/`, https://github.com/ietf-wg-cellar/flac-test-files: the
FLAC decoder testbench of the working group that wrote RFC 9639 (CC0). Its
`subset/` directory has a file for each block size, predictor, residual
coding, channel layout, sample size, rate and metadata block the format's
subset allows. Each is decoded, every frame's CRCs and the samples' MD5
checked against STREAMINFO's by the decoder; the answer gives the samples'
MD5 again, worked out apart from it, the rate, channels, bits a sample and
frames, and whether the samples come back the same through a WAV file, all
held to the STREAMINFO the script reads itself. The files of the subset over
5 MB were not tried when the suite was written, nor the `uncommon/` and
`faulty/` directories.

`data/opus_newvectors/`, https://opus-codec.org/docs/opus_testvectors-rfc8251.tar.gz:
the twelve test vectors of RFC 6716 with RFC 8251's outputs (BSD). Each
`.bit` is a packet stream, each packet with the encoder's final range; the
`.dec` and `m.dec` files are what the reference decoder made of it in stereo
at 48 kHz, before and after RFC 8251's changes. Each vector is decoded in
stereo and in mono: every packet's final range must match, and the output
must score 0 or more in `opus_compare`, ported into the answer, against one of
the two outputs. They cover CELT, SILK at 8, 12 and 16 kHz, hybrid, the
transitions between them, redundancy and every packet framing.

`--mp3 <dir>`: MP3 streams with reference decoders' outputs beside them,
such as ISO/IEC 11172-4's compliance streams. Every stream of Layer III in
it is decoded and held to the reference output of its name beside it, none
more than one 16-bit step apart; a stream with no output beside it is
skipped, saying so. Never run: at the user's choice the decoder was not
checked against ISO's compliance streams (#517), and no other streams with
published reference output were used.

`data/vorbis-ogg/` and `data/vorbis-ref/`: Xiph's Vorbis test files and
oggdec's 16-bit WAV decodings of them, `<name>.wav`; a chained file's WAV
is all its streams. Each file is decoded and held to its WAV within one
16-bit step. Not yet run: at the user's choice the decoder was not yet
checked against them (#528).

`opus_excerpts.py` writes `tests/lib/Sable.Audio/opus/*.bit`, the runs of
packets of those vectors that the module's own tests decode, which are in the
repository, and prints the MD5 of the reference's output for those the tests
hold to it. `opus_tone.py` writes `tone.bit` there, a steady tone coded by
libopus, for the tests of concealment, and `opus_recovery.py` the
`recovery-*.bit`, a voice coded with forward error correction, printing the
MD5 of what libopus recovers of it.

`mp3_tables.py` writes `lib/Sable.Audio/Mp3Tables.sb` from ISO's reference
software, dist10 (http://www.mp3-tech.org/programmer/sources/dist10.tgz,
unpacked), and checks every table against minimp3's (CC0,
https://github.com/lieff/minimp3), failing on any difference it does not
list as dist10's error, each printed. Both are read as text; nothing in them
is built or run.

## otel: OpenTelemetry's Collector

No data to download: the collector is the data. `otel/sample.sb` exports
the spans, metrics and log records of
`tests/lib/Sable.Diagnostics.OpenTelemetry/CollectorGoldenTests.sb` to an
`otelcol-contrib` of
https://github.com/open-telemetry/opentelemetry-collector-releases (Apache-2.0;
the contrib distribution, for its file exporter) on loopback, over
http/protobuf, http/json and gRPC. What its file exporter writes must be
that test's snapshots; what its debug exporter writes must be
`otel/debug/<signal>.txt`, which `--bless` writes from a run (the collector's
own reading of what it was sent: look it over before it is committed).
`.github/workflows/telemetry.yml` runs it nightly with the release it names.
The three files, `logs.txt`, `metrics.txt` and `traces.txt`, are in the
repository. After a change to what is sent, or to the collector's release, run
the script with `--bless` and commit what it writes; or delete one of them on a
branch and dispatch the workflow there, which then blesses them and uploads
them as the artifact `otel-debug-goldens`.

## clef: Seq and clef-tool

No data to download. `clef/events.sb` writes CLEF (Sable.Logging's
`ClefFormatter`) of every kind of template hole, destructured values, the
levels, an error and a trace. Datalust's clef-tool
(https://github.com/datalust/clef-tool, Apache-2.0; `dotnet tool install
Datalust.ClefTool`) reads the file and writes each event's level and message
as Serilog renders it from `@mt`; Seq (https://datalust.co/seq, its Docker
image `datalust/seq`, whose terms are accepted to run it) is sent the events
by `SeqSink` and asked for them back, each with a property `Run` of that run's
own, so that a Seq used before may be used again. Each must be of its level and
message, and there must be no other.
`.github/workflows/telemetry.yml` runs both nightly.

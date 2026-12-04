# The vectorised library against .NET

Each of the library's vectorised functions (#229), the benchmark it is
measured by, and Sable's time against .NET 11's on one machine. Made with

```bash
PYTHONUTF8=1 tools/bench/compare.py --sample-ms 300 --samples 9 \
  array-search array-aggregates array-contains byte-search bit-set base64 hex \
  utf8-validate utf16 string-case text-search json-read json-write csv-read \
  csv-write tensor-primitives hashing
```

and read off its first table: processor time an operation, the median of nine
samples of 300 ms (Windows counts processor time in ticks of 15.6 ms, which
samples of 20 ms make most of a short operation's time). Under 1, Sable is
faster; #229 asks for 1.25 or under. The Benchmarks workflow's nightly table
is the same on Linux x64, on whatever processor the runner has.

**Machine:** Intel Core i7-13700K (Raptor Lake: AVX2, no AVX-512), Windows 11,
.NET SDK 11.0.100, clang 23.1.6; 3 December 2026, on the commit that added
this file. The builds for AVX-512 were not run here.

| Vectorised | Benchmark | Sable | .NET | vs .NET |
|:--|:--|--:|--:|--:|
| `firstIndex(of:)`, `lastIndex(of:)`, `count(of:)`, `firstIndex(ofAny:)`, `contains`, `==` (`Array+VectorSearch.sb`; the runtime's `sable_array_mismatch`) | array-search | 29.7 ms | 53.6 ms | 0.55× |
| `contains` of `Int` | array-contains | 12 ms | 20 ms | 0.60× |
| `sum`, `min`, `max` (`Array+Aggregates.sb`) | array-aggregates | 49.5 ms | 74.2 ms | 0.67× |
| a byte's search and count (the runtime's) | byte-search | 46.9 ms | 46.9 ms | 1.00× |
| `BitSet.count` (`population`) | bit-set | 40.2 ms | 37.9 ms | 1.06× |
| Base64 (`Base64.sb`, `runtime/codecs.c`) | base64 | 52.1 ms | 42.4 ms | 1.23× |
| Hex (`Hex.sb`, `runtime/codecs.c`) | hex | 23.4 ms | 32.2 ms | 0.73× |
| UTF-8 validation | utf8-validate | 41.7 ms | 120 ms | 0.35× |
| UTF-8 to and from UTF-16 (`TranscodingKernels.sb`) | utf16 | 49.5 ms | 57.3 ms | 0.86× |
| ASCII case mapping (`Array+Ascii.sb`) | string-case | 18.6 ms | 43 ms | 0.43× |
| substring search (the runtime's) | text-search | 195 ms | 266 ms | 0.74× |
| JSON's scans of strings and white space (`JsonScan.sb`) | json-read | 93.8 ms | 125 ms | 0.75× |
| | json-write | 120 ms | 219 ms | 0.55× |
| CSV's scans of fields (`CsvReader.sb`, `CsvWriter.sb`) | csv-read | 93.8 ms | 75 ms | 1.25× |
| | csv-write | 161 ms | 156 ms | 1.03× |
| `TensorPrimitives` (`VectorKernels.sb`, `runtime/vectors.c`) | tensor-primitives | 29.9 ms | 32.7 ms | 0.92× |
| CRC-32 (folding, Barrett's reduction: `runtime/checksums.c`) | hashing(crc32, 1 MiB) | 5.82 ms | 6.18 ms | 0.94× |
| | hashing(crc32, 256 B) | 1.47 ms | 1.27 ms | 1.16× |
| | hashing(crc32, 16 B) | 919 µs | 986 µs | 0.93× |
| CRC-32C | hashing(crc32c, 1 MiB) | 5.82 ms | 6.75 ms | 0.86× |
| CRC-64 (ECMA-182) | hashing(crc64, 1 MiB) | 5.79 ms | 6.18 ms | 0.94× |
| | hashing(crc64, 256 B) | 1.33 ms | 1.1 ms | 1.20× |
| | hashing(crc64, 16 B) | 953 µs | 781 µs | 1.22× |
| CRC-64 (NVMe) | hashing(crc64nvme, 1 MiB) | 5.6 ms | 6.38 ms | 0.88× |
| Adler-32 (`adlerUpdate`) | hashing(adler32, 1 MiB) | 4.58 ms | 4.98 ms | 0.92× |
| | hashing(adler32, 256 B) | 1.73 ms | 1.34 ms | **1.29×** |
| | hashing(adler32, 16 B) | 698 µs | 717 µs | 0.97× |
| XXH3 (`xxh3Long64`) | hashing(xxh3, 1 MiB) | 3.09 ms | 5.13 ms | 0.60× |
| | hashing(xxh3, 256 B) | 1.16 ms | 1.52 ms | 0.76× |
| | hashing(xxh3, 16 B) | 675 µs | 740 µs | 0.91× |
| XXH128 (`xxh3Long128`) | hashing(xxh128, 1 MiB) | 3.59 ms | 4.53 ms | 0.79× |
| | hashing(xxh128, 256 B) | 1.21 ms | 1.64 ms | 0.74× |
| | hashing(xxh128, 16 B) | 811 µs | 839 µs | 0.97× |

Over 1.25 here: Adler-32 of 256 bytes. .NET's sums a step's bytes and their
weights with `MultiplyAddAdjacent` and `SumAbsoluteDifferences` (PMADDUBSW,
PSADBW), which `SIMD` has no operation for; Sable's widens the bytes to 16
bits and adds.

Without a benchmark of their own: `reverse` (`Array+VectorReorder.sb`),
`commonPrefixLength`, `starts(with:)` and `<` of arrays, and
`equalsIgnoringAsciiCase`, each measured only as part of others.

On a processor with AVX-512, the Benchmarks run 46996275822 (Xeon 6975P-C,
1 December 2026, before the builds for AVX-512 and the changes after it) had
array-search at 1.59, array-aggregates 1.48, array-contains 1.47, Adler-32 at
1.78, 1.42 and 1.46, XXH3 and XXH128 of 1 MiB at 1.46 and 1.44, CRC-32 of 256
bytes 1.40 and CRC-64 of 256 and 16 bytes 1.65 and 1.26. That table is the
one to read for those once a run has the changes.

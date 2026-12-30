# The vectorized library against .NET

Each of the library's vectorized functions (#229), the benchmark it is
measured by, and Sable's time against .NET 11's on one machine. Made with

```bash
tools/bench/compare.py --sample-ms 300 --samples 9 \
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
.NET SDK 11.0.100, clang 23.1.6; 3 December 2026, and the hashing rows on 4
December, after Adler-32 took `multiplyAddAdjacent` and
`sumsOfAbsoluteDifferences`. The builds for AVX-512 were not run here.

| Vectorized | Benchmark | Sable | .NET | vs .NET |
|:--|:--|--:|--:|--:|
| `firstIndex(of:)`, `lastIndex(of:)`, `count(of:)`, `firstIndex(ofAny:)`, `contains`, `==` (`Array+VectorSearch.sb`; `Array.sb`'s `mismatch`, `RawMemory+Runs.sb`) | array-search | 29.7 ms | 53.6 ms | 0.55× |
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
| `TensorPrimitives` (`VectorKernels.sb`, `@vectorized`) | tensor-primitives | 29.9 ms | 32.7 ms | 0.92× |
| CRC-32 (folding, Barrett's reduction: `lib/Sable.IO.Hashing/CrcFolding.sb`) | hashing(crc32, 1 MiB) | 5.6 ms | 5.71 ms | 0.98× |
| | hashing(crc32, 256 B) | 1.32 ms | 1.24 ms | 1.06× |
| | hashing(crc32, 16 B) | 945 µs | 878 µs | 1.08× |
| CRC-32C | hashing(crc32c, 1 MiB) | 5.48 ms | 5.41 ms | 1.01× |
| CRC-64 (ECMA-182) | hashing(crc64, 1 MiB) | 5.41 ms | 5.79 ms | 0.93× |
| | hashing(crc64, 256 B) | 1.34 ms | 1.08 ms | 1.23× |
| | hashing(crc64, 16 B) | 956 µs | 786 µs | 1.22× |
| CRC-64 (NVMe) | hashing(crc64nvme, 1 MiB) | 5.71 ms | 5.62 ms | 1.01× |
| Adler-32 (`adlerUpdate`: `SIMD`'s `sumsOfAbsoluteDifferences`, `multiplyAddAdjacent`) | hashing(adler32, 1 MiB) | 3.08 ms | 4.12 ms | 0.75× |
| | hashing(adler32, 256 B) | 1.3 ms | 1.27 ms | 1.02× |
| | hashing(adler32, 16 B) | 689 µs | 690 µs | 1.00× |
| XXH3 (`xxh3Long64`) | hashing(xxh3, 1 MiB) | 3.12 ms | 3.74 ms | 0.84× |
| | hashing(xxh3, 256 B) | 1.16 ms | 1.43 ms | 0.81× |
| | hashing(xxh3, 16 B) | 669 µs | 683 µs | 0.98× |
| XXH128 (`xxh3Long128`) | hashing(xxh128, 1 MiB) | 2.96 ms | 3.81 ms | 0.78× |
| | hashing(xxh128, 256 B) | 1.22 ms | 1.57 ms | 0.77× |
| | hashing(xxh128, 16 B) | 825 µs | 816 µs | 1.01× |

Every row is within 1.25 here. Adler-32 of 256 bytes was 1.29 until it summed
a step's bytes and weighed them as .NET does, with x86's psadbw, pmaddubsw
and pmaddwd (`SIMD`'s `sumsOfAbsoluteDifferences` and `multiplyAddAdjacent`),
and chose the build for AVX2 from 256 bytes rather than 512.

Without a benchmark of their own: `reverse` (`Array+VectorReorder.sb`),
`commonPrefixLength`, `starts(with:)` and `<` of arrays, and
`equalsIgnoringAsciiCase`, each measured only as part of others.

On a processor with AVX-512, the Benchmarks run 46996275822 (Xeon 6975P-C,
1 December 2026, before the builds for AVX-512 and the changes after it) had
array-search at 1.59, array-aggregates 1.48, array-contains 1.47, Adler-32 at
1.78, 1.42 and 1.46, XXH3 and XXH128 of 1 MiB at 1.46 and 1.44, CRC-32 of 256
bytes 1.40 and CRC-64 of 256 and 16 bytes 1.65 and 1.26. That table is the
one to read for those once a run has the changes.

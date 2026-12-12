// Port of byte-lookup.sb: Vector128.Shuffle, which gives zero for an index
// of 16 or more, as SIMD.lookup does.
using System.Runtime.Intrinsics;

[Benchmark("library/byte-lookup")]
static class LibraryByteLookup {
    public static Func<string> Setup() {
        checked {
            var bytes = new byte[1048576];
            var state = 1;
            for (var i = 0; i < bytes.Length; i++) {
                state = (state * 75 + 74) % 65537;
                bytes[i] = (byte)(state & 0x1F);
            }

            return () => Run(bytes);
        }
    }

    static string Run(byte[] bytes) {
        checked {
            var output = new byte[bytes.Length];
            var entries = new byte[16];
            long check = 0;
            for (var round = 0; round < 10; round++) {
                for (var j = 0; j < 16; j++) {
                    entries[j] = unchecked((byte)(round + 7 * j));
                }

                var table = Vector128.Create(entries);
                for (var i = 0; i + 16 <= bytes.Length; i += 16) {
                    Vector128.Shuffle(table, Vector128.Create(bytes, i)).CopyTo(output, i);
                }

                check += output[round * 7919 % output.Length] + output[output.Length - 1 - round];
            }

            return check.ToString();
        }
    }
}

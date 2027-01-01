using System.Text;

// Port of string-pieces.sb. .NET's strings are UTF-16, and a place in one is a
// number: the steps to one are a subtraction there.
[Benchmark("library/string-pieces", "whole")]
[Benchmark("library/string-pieces", "slice")]
[Benchmark("library/string-pieces", "steps")]
[Benchmark("library/string-pieces", "indexed")]
static class LibraryStringPieces {
    public static Func<string> Setup(string what) {
        var plain = string.Concat(Enumerable.Repeat("Some words, 123 of them. ", 4000));
        var accented = string.Concat(Enumerable.Repeat("Dès Noël, où 123 mots. ", 4000));
        long plainBytes = Encoding.UTF8.GetByteCount(plain), accentedBytes = Encoding.UTF8.GetByteCount(accented);
        return what switch {
            "whole" => () => {
                long bytes = 0;
                for (var i = 0; i < 1000; i++) {
                    var text = i % 2 == 0 ? plain : accented;
                    var size = i % 2 == 0 ? plainBytes : accentedBytes;
                    foreach (var same in (ReadOnlySpan<string>)[string.Concat(text, ""), string.Concat("", text), text.Substring(0, text.Length)]) {
                        bytes += same.Length == text.Length ? size : 0;
                    }
                }

                return $"{bytes}";
            },
            "slice" => () => {
                var scalars = 0;
                for (var i = 1; i <= 100; i++) {
                    scalars += accented.Substring(i, accented.Length - 2 * i).Length;
                }

                return $"{scalars}";
            },
            "steps" => () => {
                long sum = 0;
                for (var i = 0; i < 100; i++) {
                    sum += plain.Length - i + plain.AsSpan(1000, plain.Length - 2000).Length;
                }

                return $"{sum}";
            },
            _ => () => {
                long sum = 0, at = 0;
                foreach (var rune in accented.EnumerateRunes()) {
                    if (rune.Value == '.') {
                        sum += at;
                    }

                    at += rune.Utf8SequenceLength;
                }

                return $"{sum}";
            },
        };
    }
}

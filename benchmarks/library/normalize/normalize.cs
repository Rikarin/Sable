// Port of normalize.sb.
[Benchmark("library/normalize", "latin")]
[Benchmark("library/normalize", "korean")]
[Benchmark("library/normalize", "vietnamese")]
[Benchmark("library/normalize", "asked")]
static class LibraryNormalize {
    public static Func<string> Setup(string what) {
        checked {
            var line = what == "korean" ? "한국어 문장은 이렇게 쓴다 " : what == "vietnamese" ? "tiếng Việt có nhiều dấu " : "Ça été où à la fête, señor Größe: Ärger über Öl. ";
            var accented = string.Concat(Enumerable.Repeat(line, 20000));
            if (what == "asked") {
                return () => Asked(accented);
            }

            var ascii = string.Concat(Enumerable.Repeat("The quick brown fox jumps over the lazy dog, again. ", 20000));
            return () => Run(accented, ascii);
        }
    }

    static string Asked(string text) {
        long total = 0;
        for (var i = 0; i < 1000; i++) {
            total += text.IsNormalized(System.Text.NormalizationForm.FormD) ? 1 : 0;
        }

        return total.ToString();
    }

    static string Run(string accented, string ascii) {
        checked {
            long total = 0;
            for (var round = 0; round < 3; round++) {
                var apart = accented.Normalize(System.Text.NormalizationForm.FormD);
                total += apart.Length;
                if (apart.Normalize(System.Text.NormalizationForm.FormC) == accented) { total++; }
                total += ascii.Normalize(System.Text.NormalizationForm.FormC).Length;
            }

            return total.ToString();
        }
    }
}

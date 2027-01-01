// A million small appends to a StringBuilder, built once; then edits in the
// middle, a removal at the front and a replacement throughout.
[Benchmark("library/text-builder", "appends")]
[Benchmark("library/text-builder", "reserved")]
static class LibraryTextBuilder {
    public static Func<string> Setup(string what) {
        var line = new string('x', 300);
        return what == "reserved" ? () => Lines(line) : Run;
    }

    static string Lines(string line) {
        var builder = new System.Text.StringBuilder(400000);
        for (var i = 0; i < 1000; i++) {
            builder.Append(line);
            builder.Append('\n');
        }

        return builder.ToString().Length.ToString();
    }

    static string Run() {
        checked {
            var builder = new System.Text.StringBuilder();
            for (var i = 0; i < 1000000; i++) {
                builder.Append("item ");
                builder.Append(i);
                builder.Append(';');
                if (i % 10 == 0) {
                    builder.Append('\n');
                }
            }

            var built = builder.ToString();
            for (var j = 0; j < 20; j++) {
                builder.Insert(builder.Length / 2, "<>");
            }

            builder.Remove(0, 5);
            builder.Replace("item", "it");
            var edited = builder.ToString();
            return $"{built.Length} {edited.Length}";
        }
    }
}

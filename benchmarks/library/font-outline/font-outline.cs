// A font of 600 glyphs read, and every glyph's outline made, ten times: the
// font FontSample makes, as the Sable side makes it, of glyf's outlines or
// the CFF table's. .NET has no cross-platform font reader of its own
// (System.Drawing is Windows-only), so this is Sable.Drawing's reader written
// in C# (support/dotnet/FontSample.cs and CffSample.cs).
[Benchmark("library/font-outline", "glyf")]
[Benchmark("library/font-outline", "cff")]
static class LibraryFontOutline {
    public static Func<string> Setup(string outlines) {
        var bytes = FontSample.Make(outlines == "cff");
        return () => Run(bytes);
    }

    static string Run(byte[] bytes) {
        double check = 0;
        var drawn = 0;
        for (var i = 0; i < 10; i++) {
            var font = new FontSample.Font(bytes);
            for (var g = 0; g < font.GlyphCount; g++) {
                var path = font.Outline(g);
                if (path.Current is { } p) {
                    check += (double)p.X + p.Y;
                    drawn++;
                }
            }
        }
        return $"{drawn} {(long)check}";
    }
}

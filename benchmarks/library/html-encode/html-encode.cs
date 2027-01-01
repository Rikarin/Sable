using System.Net;
using System.Text.Encodings.Web;

// Port of html-encode.sb.
[Benchmark("library/html-encode", "escape")]
[Benchmark("library/html-encode", "urls")]
static class LibraryHtmlEncode {
    public static Func<string> Setup(string what) {
        var text = string.Concat(Enumerable.Repeat("https://example.com/search?query=abc&session=def&language=en&page=3&sorting=asc ", 12000));
        return what == "urls" ? () => WebUtility.HtmlDecode(text).Length.ToString() : Run;
    }

    static string Run() {
        checked {
            var encoder = HtmlEncoder.Default;
            long total = 0;
            for (var i = 0; i < 100000; i++) {
                var plain = $"item {i} of the list, nothing to escape";
                var text = $"<b>Tom & \"Jerry\" {i}</b> + café";
                total += encoder.Encode(plain).Length;
                var encoded = encoder.Encode(text);
                total += encoded.Length;
                if (WebUtility.HtmlDecode(encoded) == text) { total++; }
            }

            return total.ToString();
        }
    }
}

using System.Linq;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Unicode;

// Port of html-encode-wide.sb.
[Benchmark("library/html-encode-wide", "czech")]
[Benchmark("library/html-encode-wide", "cjk")]
static class LibraryHtmlEncodeWide {
    public static Func<string> Setup(string kind) {
        var text = kind == "czech"
            ? string.Concat(Enumerable.Repeat("Příliš žluťoučký kůň úpěl ďábelské ódy. ", 20000))
            : string.Concat(Enumerable.Repeat("日本語のテキスト、漢字とかな。中文文本与标点。", 15000));
        return () => Run(text);
    }

    static string Run(string text) {
        checked {
            var html = HtmlEncoder.Create(UnicodeRanges.All);
            var json = JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
            var marked = "<" + text + "\"";
            long total = 0;
            for (var i = 0; i < 4; i++) {
                total += Encoding.UTF8.GetByteCount(html.Encode(text));
                total += Encoding.UTF8.GetByteCount(html.Encode(marked));
                total += Encoding.UTF8.GetByteCount(json.Encode(text));
                total += Encoding.UTF8.GetByteCount(json.Encode(marked));
            }

            return total.ToString();
        }
    }
}

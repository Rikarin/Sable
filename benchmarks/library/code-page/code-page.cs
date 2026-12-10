// Port of code-page.sb: Shift_JIS (932) and gb18030 (54936) by
// CodePagesEncodingProvider, each text to bytes and back, ten times.
[Benchmark("library/code-page")]
static class LibraryCodePage {
    public static Func<string> Setup() {
        checked {
            System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
            var japanese = string.Concat(Enumerable.Repeat("日本語のテキストを符号化して、また読みます。カタカナとひらがな、ASCII words too. ", 3000));
            var chinese = string.Concat(Enumerable.Repeat("中文的文本编码与解码，速度测试。北京和上海，plain words too. ", 4000));
            return () => Run(japanese, chinese);
        }
    }

    static string Run(string japanese, string chinese) {
        checked {
            var shiftJisEncoding = System.Text.Encoding.GetEncoding(932);
            var gb18030Encoding = System.Text.Encoding.GetEncoding(54936);
            long total = 0;
            for (var round = 0; round < 10; round++) {
                var shiftJis = shiftJisEncoding.GetBytes(japanese);
                var gb18030 = gb18030Encoding.GetBytes(chinese);
                var backJapanese = shiftJisEncoding.GetString(shiftJis);
                var backChinese = gb18030Encoding.GetString(gb18030);
                total += shiftJis.Length + gb18030.Length + (backJapanese == japanese ? 1 : 0) + (backChinese == chinese ? 1 : 0);
            }

            return total.ToString();
        }
    }
}

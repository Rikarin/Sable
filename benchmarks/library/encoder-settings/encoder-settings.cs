using System.Text.Encodings.Web;

// Port of encoder-settings.sb.
[Benchmark("library/encoder-settings")]
static class LibraryEncoderSettings {
    public static Func<string> Setup() {
        var characters = new char[20000];
        for (var i = 0; i < characters.Length; i++) {
            characters[i] = (char)(0x3400 + i * 7919L % 20000 * 2);
        }

        return () => Run(characters);
    }

    static string Run(char[] characters) {
        var settings = new TextEncoderSettings();
        settings.AllowCharacters(characters);
        var count = 0;
        foreach (var code in settings.GetAllowedCodePoints()) {
            count++;
        }

        return count.ToString();
    }
}

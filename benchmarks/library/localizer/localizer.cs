using System.Globalization;

// Port of localizer.sb. .NET has no Fluent, and its ResourceManager reads
// compiled resources, so this is what one does: a table of messages for each
// culture, the culture's parents tried in turn, then the default's, and
// string.Format.
[Benchmark("library/localizer", "own", "sk", "m")]
[Benchmark("library/localizer", "parent", "sk-SK", "m")]
[Benchmark("library/localizer", "default", "es-MX", "d")]
static class LibraryLocalizer {
    public static Func<string> Setup(string name, string tag, string key) {
        var english = new Dictionary<string, string>();
        var slovak = new Dictionary<string, string>();
        for (var i = 0; i < 100; i++) {
            english[$"m{i}"] = "Hello, {0}!";
            english[$"d{i}"] = "Goodbye, {0}!";
            slovak[$"m{i}"] = "Ahoj, {0}!";
        }

        var tables = new Dictionary<string, Dictionary<string, string>> {
            ["en"] = english,
            ["sk"] = slovak,
            ["es"] = new() { ["other"] = "Otro" },
        };
        var keys = Enumerable.Range(0, 100).Select(i => $"{key}{i}").ToArray();
        var culture = CultureInfo.GetCultureInfo(tag);
        return () => {
            long characters = 0;
            foreach (var k in keys) {
                characters += string.Format(culture, Find(tables, k, culture), "Jana").Length;
            }

            return characters.ToString();
        };
    }

    static string Find(Dictionary<string, Dictionary<string, string>> tables, string key, CultureInfo culture) {
        for (var at = culture; at.Name.Length > 0; at = at.Parent) {
            if (tables.TryGetValue(at.Name, out var table) && table.TryGetValue(key, out var text)) {
                return text;
            }
        }

        return tables["en"][key];
    }
}

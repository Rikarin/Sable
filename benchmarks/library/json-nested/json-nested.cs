using System.Text.Json;

// Port of json-nested.sb, with JsonDocument.
[Benchmark("library/json-nested")]
static class LibraryJsonNested {
    public static Func<string> Setup() {
        var parts = new List<string>();
        for (var i = 0; i < 100000; i++) {
            parts.Add($"{i % 1000}");
        }

        var text = new string('[', 400) + string.Join(",", parts) + string.Concat(Enumerable.Repeat("],1", 399)) + "]";
        return () => Run(text);
    }

    static string Run(string text) {
        using var document = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 512 });
        var value = document.RootElement;
        var depth = 0;
        while (value[0].ValueKind == JsonValueKind.Array) {
            depth++;
            value = value[0];
        }

        long sum = 0;
        foreach (var item in value.EnumerateArray()) {
            sum = checked(sum + item.GetInt64());
        }

        return $"{depth} {sum}";
    }
}

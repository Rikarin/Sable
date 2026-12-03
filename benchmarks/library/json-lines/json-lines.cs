using System.Text;
using System.Text.Json;

// Port of json-lines.sb, with System.Text.Json's JsonSerializer a line at
// a time, and a StreamReader's lines over a stream for the streamed read.
[Benchmark("library/json-lines")]
static class LibraryJsonLines {
    public sealed class Item {
        public long id { get; set; }
        public string name { get; set; } = "";
        public double price { get; set; }
        public List<string> tags { get; set; } = [];
        public bool active { get; set; }
    }

    static List<Item> Items() {
        var all = new List<Item>();
        for (var i = 0; i < 20000; i++) {
            all.Add(new Item { id = i, name = $"item number {i}", price = i % 1000 + 0.25, tags = ["a", "b\n"], active = i % 3 == 0 });
        }

        return all;
    }

    static long Weight(Item item) =>
        checked(item.id + Encoding.UTF8.GetByteCount(item.name) + (long)item.price + item.tags.Count + (item.active ? 1 : 0));

    public static Func<string> Setup() {
        var all = Items();
        return () => Run(all).GetAwaiter().GetResult();
    }

    static async Task<string> Run(List<Item> all) {
        var text = new StringBuilder();
        foreach (var item in all) {
            text.Append(JsonSerializer.Serialize(item)).Append('\n');
        }

        var written = text.ToString();
        long read = 0;
        foreach (var line in written.Split('\n')) {
            if (line.Length > 0) {
                read = checked(read + Weight(JsonSerializer.Deserialize<Item>(line)!));
            }
        }

        var bytes = Encoding.UTF8.GetBytes(written);
        long streamed = 0;
        using var reader = new StreamReader(new MemoryStream(bytes), Encoding.UTF8, false, 65536);
        while (await reader.ReadLineAsync() is { } line) {
            if (line.Length > 0) {
                streamed = checked(streamed + Weight(JsonSerializer.Deserialize<Item>(line)!));
            }
        }

        return $"{bytes.Length} {read} {streamed}";
    }
}

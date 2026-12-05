using System.Text;
using System.Text.Json;

// Port of json-stream-array.sb, with JsonSerializer.DeserializeAsyncEnumerable
// over a stream read 64 KiB at a time.
[Benchmark("library/json-stream-array")]
static class LibraryJsonStreamArray {
    public sealed class Item {
        public long id { get; set; }
        public string name { get; set; } = "";
        public double price { get; set; }
        public List<string> tags { get; set; } = [];
        public bool active { get; set; }
    }

    static byte[] Document() {
        var parts = new List<string>();
        for (var i = 0; i < 20000; i++) {
            parts.Add($"  {{\n    \"id\": {i},\n    \"name\": \"item number {i}\",\n    \"price\": {i % 1000}.25,\n" +
                      $"    \"tags\": [\"a\", \"b\\n\"],\n    \"active\": {(i % 3 == 0 ? "true" : "false")}\n  }}");
        }

        return Encoding.UTF8.GetBytes("[\n" + string.Join(",\n", parts) + "\n]\n");
    }

    public static Func<string> Setup() {
        var bytes = Document();
        return () => Run(bytes).GetAwaiter().GetResult();
    }

    static async Task<string> Run(byte[] bytes) {
        long count = 0;
        long sum = 0;
        var options = new JsonSerializerOptions { DefaultBufferSize = 65536 };
        await foreach (var item in JsonSerializer.DeserializeAsyncEnumerable<Item>(new MemoryStream(bytes), options)) {
            count++;
            sum = checked(sum + item!.id + Encoding.UTF8.GetByteCount(item.name) + (long)item.price + item.tags.Count + (item.active ? 1 : 0));
        }

        return $"{count} {sum}";
    }
}

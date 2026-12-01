using System.Buffers;
using System.Text;

// Port of csv-write.sb. .NET has no CSV writer of its own, so this is one as
// a careful program writes it: each field's UTF-8 put in a growing buffer,
// looked at with SearchValues for what must be quoted, and written again
// between quotes, each quote twice, when it must be.
[Benchmark("library/csv-write")]
static class LibraryCsvWrite {
    static readonly SearchValues<byte> Specials = SearchValues.Create(",\"\n\r"u8);

    sealed class Writer {
        byte[] _buffer = new byte[4096];
        int _count;
        int _fields;

        public int Count => _count;

        void Ensure(int more) {
            if (_count + more > _buffer.Length) {
                Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _count + more));
            }
        }

        public void Field(string text) {
            Ensure(1 + Encoding.UTF8.GetMaxByteCount(text.Length));
            if (_fields > 0) {
                _buffer[_count++] = (byte)',';
            }

            _fields++;
            var start = _count;
            _count += Encoding.UTF8.GetBytes(text, _buffer.AsSpan(_count));
            var written = _buffer.AsSpan(start, _count - start);
            if (written.IndexOfAny(Specials) < 0) {
                return;
            }

            var field = written.ToArray();
            _count = start;
            Ensure(field.Length * 2 + 2);
            _buffer[_count++] = (byte)'"';
            foreach (var b in field) {
                if (b == '"') {
                    _buffer[_count++] = (byte)'"';
                }

                _buffer[_count++] = b;
            }

            _buffer[_count++] = (byte)'"';
        }

        public void EndRecord() {
            Ensure(1);
            _buffer[_count++] = (byte)'\n';
            _fields = 0;
        }
    }

    static int Write(int count) {
        var writer = new Writer();
        foreach (var name in new[] { "id", "name", "price", "qty", "note" }) {
            writer.Field(name);
        }

        writer.EndRecord();
        for (var i = 0; i < count; i++) {
            writer.Field($"{i}");
            writer.Field(i % 3 == 0 ? $"item, number {i}" : $"item{i}");
            writer.Field($"{i % 1000}.25");
            writer.Field($"{i % 7}");
            writer.Field(i % 5 == 0 ? "say \"hi\"" : "plain note");
            writer.EndRecord();
        }

        return writer.Count;
    }

    public static Func<string> Setup() => Run;

    static string Run() {
        var sizes = new List<string>();
        for (var round = 0; round < 4; round++) {
            sizes.Add($"{Write(200000)}");
        }

        return string.Join(" ", sizes);
    }
}

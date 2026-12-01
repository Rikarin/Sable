using System.Buffers;
using System.Buffers.Text;
using System.Globalization;
using System.Text;

// Port of csv-read.sb. .NET has no CSV reader of its own (Sep and CsvHelper
// are packages), so this is one as Sep reads: the delimiters, quotes and
// line breaks found with SearchValues, vectorised, and the fields sliced
// where they lie; a quoted field is unescaped, numbers parsed from bytes.
[Benchmark("library/csv-read")]
static class LibraryCsvRead {
    static readonly SearchValues<byte> Stops = SearchValues.Create(",\n\r\""u8);
    static readonly SearchValues<byte> Quote = SearchValues.Create("\""u8);

    // The fields of the record from 'at', each a range of 'bytes' or of
    // 'scratch' (for a quoted field with quotes written twice).
    sealed class Reader(byte[] bytes) {
        public int At;
        public readonly List<(int Start, int End, bool Unescaped)> Fields = [];
        public byte[] Scratch = new byte[256];
        public int ScratchUsed;
        public string[]? Header;

        public bool Next() {
            while (true) {
                if (!Record()) {
                    return false;
                }

                if (Header is null) {
                    Header = new string[Fields.Count];
                    for (var i = 0; i < Fields.Count; i++) {
                        Header[i] = Encoding.UTF8.GetString(Field(i));
                    }

                    continue;
                }

                return true;
            }
        }

        public ReadOnlySpan<byte> Field(int i) {
            var (start, end, unescaped) = Fields[i];
            return unescaped ? Scratch.AsSpan(start, end - start) : bytes.AsSpan(start, end - start);
        }

        bool Record() {
            Fields.Clear();
            ScratchUsed = 0;
            var span = bytes.AsSpan();
            var p = At;
            while (p < span.Length && (span[p] == '\n' || span[p] == '\r')) {
                p++;
            }

            if (p >= span.Length) {
                At = p;
                return false;
            }

            while (true) {
                byte stopByte;
                if (p < span.Length && span[p] == '"') {
                    var q = p + 1;
                    var escaped = false;
                    while (true) {
                        var found = span[q..].IndexOfAny(Quote);
                        if (found < 0) {
                            throw new FormatException("a quoted field is not closed");
                        }

                        q += found;
                        if (q + 1 < span.Length && span[q + 1] == '"') {
                            escaped = true;
                            q += 2;
                            continue;
                        }

                        break;
                    }

                    if (escaped) {
                        var start = ScratchUsed;
                        for (var i = p + 1; i < q; i++) {
                            if (ScratchUsed == Scratch.Length) {
                                Array.Resize(ref Scratch, Scratch.Length * 2);
                            }

                            Scratch[ScratchUsed++] = span[i];
                            if (span[i] == '"') {
                                i++;
                            }
                        }

                        Fields.Add((start, ScratchUsed, true));
                    } else {
                        Fields.Add((p + 1, q, false));
                    }

                    p = q + 1;
                } else {
                    var found = span[p..].IndexOfAny(Stops);
                    var stop = found < 0 ? span.Length : p + found;
                    Fields.Add((p, stop, false));
                    p = stop;
                }

                if (p >= span.Length) {
                    break;
                }

                stopByte = span[p];
                p++;
                if (stopByte == ',') {
                    continue;
                }

                if (stopByte == '\r' && p < span.Length && span[p] == '\n') {
                    p++;
                }

                break;
            }

            At = p;
            return true;
        }
    }

    static long Int(ReadOnlySpan<byte> field) {
        if (!Utf8Parser.TryParse(field, out long value, out var used) || used != field.Length) {
            throw new FormatException("the field is not an integer");
        }

        return value;
    }

    static (long, long, double) Read(byte[] bytes) {
        checked {
            var reader = new Reader(bytes);
            long sum = 0;
            long length = 0;
            var price = 0.0;
            while (reader.Next()) {
                sum += Int(reader.Field(0)) + Int(reader.Field(3));
                price += double.Parse(reader.Field(2), CultureInfo.InvariantCulture);
                length += Encoding.UTF8.GetByteCount(Encoding.UTF8.GetString(reader.Field(1))) + reader.Fields.Count;
            }

            return (sum, length, price);
        }
    }

    static byte[] Document() {
        var text = new StringBuilder("id,name,price,qty,note\n");
        for (var i = 0; i < 200000; i++) {
            var name = i % 3 == 0 ? $"\"item, number {i}\"" : $"item{i}";
            var note = i % 5 == 0 ? "\"say \"\"hi\"\"\"" : "plain note";
            text.Append(CultureInfo.InvariantCulture, $"{i},{name},{i % 1000}.25,{i % 7},{note}\n");
        }

        return Encoding.UTF8.GetBytes(text.ToString());
    }

    public static Func<string> Setup() {
        var bytes = Document();
        return () => Run(bytes);
    }

    static string Run(byte[] bytes) {
        var lines = new List<string>();
        for (var round = 0; round < 4; round++) {
            var (sum, length, price) = Read(bytes);
            lines.Add(string.Create(CultureInfo.InvariantCulture, $"{sum} {length} {price:F2}"));
        }

        return string.Join("\n", lines);
    }
}

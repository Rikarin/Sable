using System.Buffers.Binary;

// Port of inline-append.sb: a `List` of structs, made or read from bytes.
[Benchmark("library/inline-append", "made")]
[Benchmark("library/inline-append", "from-bytes")]
static class LibraryInlineAppend {
    record struct Pair(uint A, uint B);

    sealed class Journal(uint id) {
        public uint Id { get; } = id;

        public List<Pair> Codes { get; } = [];
    }

    public static Func<string> Setup(string from) => () => Run(from);

    static Journal Start(string from) {
        if (from == "made") {
            return new Journal(1);
        }

        byte[] bytes = [1, 0, 0, 0, 0];
        var read = new Journal(BinaryPrimitives.ReadUInt32LittleEndian(bytes));
        for (var i = 0; i < bytes[4]; i++) {
            read.Codes.Add(default);
        }

        return read;
    }

    static string Run(string from) {
        var total = 0L;
        for (var round = 0; round < 20; round++) {
            var journal = Start(from);
            for (var i = 0; i < 20_000; i++) {
                journal.Codes.Add(new Pair((uint)i, 1));
            }

            foreach (var pair in journal.Codes) {
                total = checked(total + pair.A + pair.B);
            }
        }

        return $"{total}";
    }
}

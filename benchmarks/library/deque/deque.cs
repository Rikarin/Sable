// Port of deque.sb. .NET has no double-ended queue: its Queue, which cannot
// be read by position, is read as the array it gives.
[Benchmark("library/deque")]
static class LibraryDeque {
    static readonly string[] names = Enumerable.Range(0, 10_000).Select(i => $"a name that is not short, {i}").ToArray();

    public static string Run() {
        var queue = new Queue<long>();
        long x = 12345;
        for (var i = 0; i < 1_000_000; i++) {
            x = checked((x * 1103515245 + 12345) % 2147483648);
            queue.Enqueue(x);
        }

        long total = 0;
        var values = queue.ToArray();
        for (var i = 0; i < values.Length; i++) {
            total = total * 31 + values[i];
        }

        foreach (var value in queue) {
            total = total * 33 + value;
        }

        for (var i = 0; i < 500_000; i++) {
            total = total * 31 + queue.Dequeue();
        }

        queue = new Queue<long>();
        for (var i = 0; i < 1000; i++) {
            queue.Enqueue(i);
        }

        for (var i = 0; i < 2_000_000; i++) {
            var value = queue.Dequeue();
            total += value;
            queue.Enqueue(value + 1);
        }

        var line = new Queue<string>(names);
        for (var i = 0; i < 50_000; i++) {
            var name = line.Dequeue();
            total += name.Length;
            line.Enqueue(name);
        }

        return $"{total} {queue.Count} {line.Peek()}";
    }
}

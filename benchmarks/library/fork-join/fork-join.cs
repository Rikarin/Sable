// Port of fork-join.sb: the tree built by Parallel.Invoke, each half of the
// items' order and of the node slots a span of the same arrays.
[Benchmark("library/fork-join")]
static class LibraryForkJoin {
    const int Cutoff = 4096;

    public static Func<string> Setup() {
        var keys = new long[1_000_000];
        long x = 12345;
        for (var i = 0; i < keys.Length; i++) {
            x = unchecked(x * 1103515245 + 12345) & 0x7fffffff;
            keys[i] = (x >> 8) % 100_000;
        }

        return () => Run(keys);
    }

    static void Build(long[] keys, long[] order, int start, int count, long[] nodes, int slot) {
        if (count == 1) {
            nodes[slot] = order[start];
            return;
        }

        var items = order.AsSpan(start, count);
        long sum = 0;
        foreach (var item in items) {
            sum += keys[item];
        }

        var middle = 0;
        for (var k = 0; k < items.Length; k++) {
            if (keys[items[k]] * count < sum) {
                (items[k], items[middle]) = (items[middle], items[k]);
                middle++;
            }
        }

        var left = middle == 0 || middle == count ? count / 2 : middle;
        nodes[slot] = -left;
        var rightSlot = slot + 2 * left;
        if (count >= Cutoff) {
            Parallel.Invoke(
                () => Build(keys, order, start, left, nodes, slot + 1),
                () => Build(keys, order, start + left, count - left, nodes, rightSlot));
        } else {
            Build(keys, order, start, left, nodes, slot + 1);
            Build(keys, order, start + left, count - left, nodes, rightSlot);
        }
    }

    static string Run(long[] keys) {
        var count = keys.Length;
        var order = new long[count];
        for (var i = 0; i < count; i++) {
            order[i] = i;
        }

        var nodes = new long[2 * count - 1];
        Build(keys, order, 0, count, nodes, 0);
        long check = 0;
        foreach (var node in nodes) {
            check = unchecked(check * 31 + node);
        }

        return $"{order[0]} {order[count / 2]} {nodes[1]} {check}";
    }
}

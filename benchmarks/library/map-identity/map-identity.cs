// Port of map-identity.sb: objects as keys by identity, ReferenceEqualityComparer.
[Benchmark("library/map-identity")]
static class LibraryMapIdentity {
    sealed class Node(long id) {
        public long Id { get; } = id;
    }

    public static Func<string> Setup() {
        const int n = 200000;
        var nodes = new List<Node>();
        var others = new List<Node>();
        for (var i = 0; i < n; i++) {
            nodes.Add(new Node(i));
            others.Add(new Node(i));
        }
        return () => Run(nodes, others);
    }

    static string Run(List<Node> nodes, List<Node> others) {
        checked {
            var n = nodes.Count;
            var map = new Dictionary<Node, long>(ReferenceEqualityComparer.Instance);
            for (var i = 0; i < n; i++) {
                map[nodes[i]] = nodes[i].Id;
            }

            long sum = 0;
            for (var round = 0; round < 3; round++) {
                foreach (var node in nodes) {
                    sum += map.TryGetValue(node, out var value) ? value : 0;
                }
            }

            long misses = 0;
            foreach (var node in others) {
                if (!map.ContainsKey(node)) {
                    misses++;
                }
            }

            for (var i = 0; i < n; i += 2) {
                map.Remove(nodes[i]);
            }

            long hits = 0;
            foreach (var node in nodes) {
                if (map.ContainsKey(node)) {
                    hits++;
                }
            }

            return $"{map.Count} {sum} {misses} {hits}";
        }
    }
}

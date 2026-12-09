// Port of tree-rewrite.sb: an immutable node, each rewrite a new one.
[Benchmark("programs/tree-rewrite")]
static class ProgramsTreeRewrite {
    sealed class Node(long key, long value, Node? left, Node? right) {
        public readonly long Key = key;
        public readonly long Value = value;
        public readonly Node? Left = left;
        public readonly Node? Right = right;
    }

    static Node? Build(long low, long high) {
        checked {
            if (low >= high) {
                return null;
            }

            var middle = low + (high - low) / 2;
            return new Node(middle, middle, Build(low, middle), Build(middle + 1, high));
        }
    }

    static Node? Bump(Node? tree) =>
        tree is null ? null : checked(new Node(tree.Key, tree.Value + 1, Bump(tree.Left), Bump(tree.Right)));

    static Node Insert(Node? tree, long key) {
        checked {
            if (tree is null) {
                return new Node(key, key, null, null);
            }

            if (key < tree.Key) {
                return new Node(tree.Key, tree.Value, Insert(tree.Left, key), tree.Right);
            }

            if (key > tree.Key) {
                return new Node(tree.Key, tree.Value, tree.Left, Insert(tree.Right, key));
            }

            return new Node(tree.Key, tree.Value + key, tree.Left, tree.Right);
        }
    }

    static long Sum(Node? tree) => tree is null ? 0 : checked(tree.Value + Sum(tree.Left) + Sum(tree.Right));

    static long Count(Node? tree) => tree is null ? 0 : checked(1 + Count(tree.Left) + Count(tree.Right));

    public static string Run() {
        checked {
            const long size = 1L << 16;
            var tree = Build(0, size);
            for (var round = 0; round < 20; round++) {
                tree = Bump(tree);
            }

            for (long i = 0; i < 20000; i++) {
                tree = Insert(tree, i * 7919 % (size * 2));
            }

            return $"{Count(tree)} nodes, values summing to {Sum(tree)}";
        }
    }
}

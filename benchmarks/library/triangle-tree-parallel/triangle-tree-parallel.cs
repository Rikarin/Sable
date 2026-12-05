using System.Numerics;

// Port of triangle-tree-parallel.sb: Vixen's TriangleTree, as
// triangle-tree-query's port has it, asked by several threads under
// Parallel.For, in the same 64 chunks, their sums added in order.
[Benchmark("library/triangle-tree-parallel", 1)]
[Benchmark("library/triangle-tree-parallel", 10)]
static class LibraryTriangleTreeParallel {
    public static Func<string> Setup(int degree) {
        var (vertices, indices) = VixenTriangleTree.Terrain(128);
        var tree = new VixenTriangleTree(vertices, indices);
        return () => Run(tree, degree);
    }

    static string Run(VixenTriangleTree tree, int degree) {
        checked {
            var hits = new int[64];
            var along = new double[64];
            var near = new double[64];
            Parallel.For(0, 64, new ParallelOptions { MaxDegreeOfParallelism = degree }, chunk => {
                for (var i = chunk * 256; i < chunk * 256 + 256; i++) {
                    var x = (i % 128) * 0.9937f + 0.311f;
                    var y = (i / 128) * 0.9937f + 0.173f;
                    // Sable's Ray is of a unit direction; Vixen's reach is its direction's length.
                    var direction = Vector3.Normalize(new Vector3((i % 7) * 0.05f - 0.15f, (i % 5) * 0.05f - 0.1f, -1));
                    var hit = tree.Raycast(new Vector3(x, y, 10), direction * 1000);
                    if (hit.Triangle >= 0) {
                        hits[chunk]++;
                        along[chunk] += hit.Distance * 1000;
                    }

                    near[chunk] += tree.Closest(new Vector3(y, x, (i % 9) * 0.5f + 1)).DistanceSquared;
                }
            });
            var totalHits = 0;
            var totalAlong = 0.0;
            var totalNear = 0.0;
            for (var chunk = 0; chunk < 64; chunk++) {
                totalHits += hits[chunk];
                totalAlong += along[chunk];
                totalNear += near[chunk];
            }

            return $"{totalHits} {(long)(totalAlong / 10)} {(long)(totalNear / 10)}";
        }
    }
}

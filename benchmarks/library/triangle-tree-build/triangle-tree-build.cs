using System.Numerics;

// Port of triangle-tree-build.sb: .NET has no tree of triangles, so Vixen's
// TriangleTree (VixenTriangleTree, beside triangle-tree-query.cs), which
// splits at the median of the longest axis.
[Benchmark("library/triangle-tree-build")]
static class LibraryTriangleTreeBuild {
    public static Func<string> Setup() {
        var (vertices, indices) = VixenTriangleTree.Terrain(128);
        return () => Run(vertices, indices);
    }

    static string Run(Vector3[] vertices, int[] indices) {
        checked {
            var total = 0;
            var top = 0f;
            for (var round = 0; round < 10; round++) {
                var tree = new VixenTriangleTree(vertices, indices);
                total += tree.TriangleCount;
                top += tree.Bounds.Maximum.Z;
            }

            return $"{total} {top:0.0}";
        }
    }
}

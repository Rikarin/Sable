using System.Numerics;

// Port of triangle-tree-query.sb: .NET has no tree of triangles, so Vixen's
// TriangleTree (Vixen.Core.Mathematics, which Sable's is to stand in for),
// its build, Closest and Raycast as they are there, on System.Numerics.
[Benchmark("library/triangle-tree-query")]
static class LibraryTriangleTreeQuery {
    public static Func<string> Setup() {
        var (vertices, indices) = VixenTriangleTree.Terrain(128);
        var tree = new VixenTriangleTree(vertices, indices);
        return () => Run(tree);
    }

    static string Run(VixenTriangleTree tree) {
        checked {
            var hits = 0;
            var along = 0.0;
            var near = 0.0;
            for (var i = 0; i < 4096; i++) {
                var x = (i % 64) * 1.9937f + 0.311f;
                var y = (i / 64) * 1.9937f + 0.173f;
                // Sable's Ray is of a unit direction; Vixen's reach is its direction's length.
                var direction = Vector3.Normalize(new Vector3((i % 7) * 0.05f - 0.15f, (i % 5) * 0.05f - 0.1f, -1));
                var hit = tree.Raycast(new Vector3(x, y, 10), direction * 1000);
                if (hit.Triangle >= 0) {
                    hits++;
                    along += hit.Distance * 1000;
                }

                near += tree.Closest(new Vector3(y, x, (i % 9) * 0.5f + 1)).DistanceSquared;
            }

            return $"{hits} {(long)(along / 10)} {(long)(near / 10)}";
        }
    }
}

sealed class VixenTriangleTree {
    const int LeafSize = 4;
    const int MaxDepth = 64;
    const float ZeroTolerance = 1e-6f;

    readonly Vector3[] vertices;
    readonly int[] indices;
    readonly int[] order;
    readonly Node[] nodes;

    public readonly record struct Box(Vector3 Minimum, Vector3 Maximum) {
        public static readonly Box Empty = new(new Vector3(float.PositiveInfinity), new Vector3(float.NegativeInfinity));
        public static Box Merge(Box a, Box b) => new(Vector3.Min(a.Minimum, b.Minimum), Vector3.Max(a.Maximum, b.Maximum));
    }

    public readonly record struct Hit(int Triangle, Vector3 Point, float Distance, Vector3 Barycentric, bool Backface);

    public readonly record struct Nearest(int Triangle, Vector3 Point, float DistanceSquared, Vector3 Barycentric);

    readonly record struct Node(Box Bounds, int Start, int Count, int Left, int Right);

    public static (Vector3[], int[]) Terrain(int n) {
        var vertices = new List<Vector3>();
        for (var y = 0; y <= n; y++) {
            for (var x = 0; x <= n; x++) {
                vertices.Add(new Vector3(x, y, (x * 7 + y * 13) % 17 * 0.25f));
            }
        }

        var indices = new List<int>();
        for (var y = 0; y < n; y++) {
            for (var x = 0; x < n; x++) {
                var corner = y * (n + 1) + x;
                indices.AddRange([corner, corner + 1, corner + n + 2, corner, corner + n + 2, corner + n + 1]);
            }
        }

        return (vertices.ToArray(), indices.ToArray());
    }

    public Box Bounds => nodes.Length > 0 ? nodes[0].Bounds : Box.Empty;

    public int TriangleCount => order.Length;

    public VixenTriangleTree(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices) {
        this.vertices = [..vertices];
        this.indices = [..indices];
        var count = indices.Length / 3;
        order = new int[count];
        var centroids = new Vector3[count];
        var boxes = new Box[count];
        for (var triangle = 0; triangle < count; triangle++) {
            order[triangle] = triangle;
            Triangle(triangle, out var a, out var b, out var c);
            centroids[triangle] = (a + b + c) / 3f;
            boxes[triangle] = new(Vector3.Min(a, Vector3.Min(b, c)), Vector3.Max(a, Vector3.Max(b, c)));
        }

        var built = new List<Node>(Math.Max(1, 2 * count / LeafSize + 1));
        Build(built, centroids, boxes, 0, count, 0, -1);
        nodes = [..built];
    }

    public Nearest Closest(Vector3 point) {
        if (order.Length == 0) {
            return new(-1, point, float.PositiveInfinity, Vector3.Zero);
        }

        Span<int> stack = stackalloc int[MaxDepth];
        var depth = 0;
        stack[depth++] = 0;
        var best = float.PositiveInfinity;
        var found = -1;
        var nearest = point;
        var weights = Vector3.Zero;
        while (depth > 0) {
            var node = nodes[stack[--depth]];
            if (DistanceSquaredToBox(point, node.Bounds) >= best) {
                continue;
            }

            if (node.Count > 0) {
                for (var slot = node.Start; slot < node.Start + node.Count; slot++) {
                    var triangle = order[slot];
                    Triangle(triangle, out var a, out var b, out var c);
                    var closest = ClosestPointOnTriangle(point, a, b, c, out var barycentric);
                    var distance = Vector3.DistanceSquared(point, closest);
                    if (distance < best) {
                        best = distance;
                        found = triangle;
                        nearest = closest;
                        weights = barycentric;
                    }
                }

                continue;
            }

            var left = node.Left;
            var right = node.Right;
            if (DistanceSquaredToBox(point, nodes[left].Bounds) < DistanceSquaredToBox(point, nodes[right].Bounds)) {
                stack[depth++] = right;
                stack[depth++] = left;
            } else {
                stack[depth++] = left;
                stack[depth++] = right;
            }
        }

        return new(found, nearest, best, weights);
    }

    public Hit Raycast(Vector3 origin, Vector3 direction) {
        var miss = new Hit(-1, origin, float.PositiveInfinity, Vector3.Zero, false);
        if (order.Length == 0) {
            return miss;
        }

        const float ParallelInverse = 1e30f;
        var inverse = new Vector3(
            direction.X == 0 ? ParallelInverse : 1f / direction.X,
            direction.Y == 0 ? ParallelInverse : 1f / direction.Y,
            direction.Z == 0 ? ParallelInverse : 1f / direction.Z
        );
        Span<int> stack = stackalloc int[MaxDepth];
        var depth = 0;
        stack[depth++] = 0;
        var nearest = 1f;
        var best = miss;
        while (depth > 0) {
            var node = nodes[stack[--depth]];
            if (!IntersectsBox(origin, inverse, node.Bounds, nearest)) {
                continue;
            }

            if (node.Count > 0) {
                for (var slot = node.Start; slot < node.Start + node.Count; slot++) {
                    var triangle = order[slot];
                    Triangle(triangle, out var a, out var b, out var c);
                    if (!IntersectsTriangle(origin, direction, a, b, c, out var distance, out var behind, out var weights) || distance >= nearest) {
                        continue;
                    }

                    nearest = distance;
                    best = new(triangle, origin + direction * distance, distance, weights, behind);
                }

                continue;
            }

            stack[depth++] = node.Left;
            stack[depth++] = node.Right;
        }

        return best;
    }

    int Build(List<Node> built, Vector3[] centroids, Box[] boxes, int start, int count, int depth, int split) {
        var bounds = Box.Empty;
        for (var slot = start; slot < start + count; slot++) {
            bounds = Box.Merge(bounds, boxes[order[slot]]);
        }

        var self = built.Count;
        built.Add(new(bounds, start, count, 0, 0));
        if (count <= LeafSize || depth >= MaxDepth - 2) {
            if (split >= 0) {
                Ordered(centroids, start, count, split, count);
            }

            return self;
        }

        var axis = LongestAxis(bounds);
        var middle = count / 2;
        Ordered(centroids, start, count, axis, middle);
        var left = Build(built, centroids, boxes, start, middle, depth + 1, axis);
        var right = Build(built, centroids, boxes, start + middle, count - middle, depth + 1, axis);
        built[self] = built[self] with { Count = 0, Left = left, Right = right };
        return self;
    }

    void Ordered(Vector3[] centroids, int start, int count, int axis, int lower) {
        var slice = order.AsSpan(start, count);
        var keys = new float[count];
        for (var slot = 0; slot < count; slot++) {
            keys[slot] = Component(centroids[slice[slot]], axis);
        }

        var ids = slice.ToArray();
        if (lower >= count) {
            Array.Sort(keys, ids);
            StabiliseTies(keys, ids);
        } else {
            Select(keys, ids, lower);
        }

        ids.CopyTo(slice);
    }

    static void Select(float[] keys, int[] ids, int nth) {
        var (low, high) = (0, keys.Length - 1);
        while (low < high) {
            var middle = low + ((high - low) >> 1);
            if (Before(keys, ids, middle, low)) {
                Swap(keys, ids, middle, low);
            }

            if (Before(keys, ids, high, low)) {
                Swap(keys, ids, high, low);
            }

            if (Before(keys, ids, high, middle)) {
                Swap(keys, ids, high, middle);
            }

            var (key, id) = (keys[middle], ids[middle]);
            var (up, down) = (low, high);
            while (up <= down) {
                while (Compare(keys[up], ids[up], key, id) < 0) {
                    up++;
                }

                while (Compare(keys[down], ids[down], key, id) > 0) {
                    down--;
                }

                if (up <= down) {
                    Swap(keys, ids, up, down);
                    up++;
                    down--;
                }
            }

            if (nth <= down) {
                high = down;
            } else if (nth >= up) {
                low = up;
            } else {
                return;
            }
        }
    }

    static int Compare(float key, int id, float otherKey, int otherId) {
        var keyed = key.CompareTo(otherKey);
        return keyed != 0 ? keyed : id.CompareTo(otherId);
    }

    static bool Before(float[] keys, int[] ids, int first, int second) => Compare(keys[first], ids[first], keys[second], ids[second]) < 0;

    static void Swap(float[] keys, int[] ids, int first, int second) {
        (keys[first], keys[second]) = (keys[second], keys[first]);
        (ids[first], ids[second]) = (ids[second], ids[first]);
    }

    static void StabiliseTies(float[] keys, int[] ids) {
        for (var start = 0; start < keys.Length;) {
            var end = start + 1;
            while (end < keys.Length && keys[end] == keys[start]) {
                end++;
            }

            if (end - start > 1) {
                Array.Sort(ids, start, end - start);
            }

            start = end;
        }
    }

    void Triangle(int triangle, out Vector3 a, out Vector3 b, out Vector3 c) {
        a = vertices[indices[triangle * 3]];
        b = vertices[indices[triangle * 3 + 1]];
        c = vertices[indices[triangle * 3 + 2]];
    }

    static int LongestAxis(Box bounds) {
        var size = bounds.Maximum - bounds.Minimum;
        if (size.X >= size.Y && size.X >= size.Z) {
            return 0;
        }

        return size.Y >= size.Z ? 1 : 2;
    }

    static float Component(Vector3 value, int axis) => axis switch { 0 => value.X, 1 => value.Y, _ => value.Z };

    static float DistanceSquaredToBox(Vector3 point, Box bounds) {
        var clamped = Vector3.Min(Vector3.Max(point, bounds.Minimum), bounds.Maximum);
        return Vector3.DistanceSquared(point, clamped);
    }

    static bool IntersectsBox(Vector3 origin, Vector3 inverse, Box bounds, float limit) {
        var low = (bounds.Minimum - origin) * inverse;
        var high = (bounds.Maximum - origin) * inverse;
        var near = Vector3.Min(low, high);
        var far = Vector3.Max(low, high);
        var entry = MathF.Max(MathF.Max(near.X, near.Y), near.Z);
        var exit = MathF.Min(MathF.Min(far.X, far.Y), far.Z);
        return exit >= MathF.Max(entry, 0f) && entry <= limit;
    }

    static bool IntersectsTriangle(Vector3 origin, Vector3 direction, Vector3 a, Vector3 b, Vector3 c, out float distance, out bool backface, out Vector3 barycentric) {
        distance = 0;
        backface = false;
        barycentric = Vector3.Zero;
        var edge1 = b - a;
        var edge2 = c - a;
        var across = Vector3.Cross(direction, edge2);
        var determinant = Vector3.Dot(edge1, across);
        var span = edge1.LengthSquared() * across.LengthSquared();
        if (determinant * determinant <= ZeroTolerance * ZeroTolerance * span) {
            return false;
        }

        var inverse = 1f / determinant;
        var toOrigin = origin - a;
        var u = Vector3.Dot(toOrigin, across) * inverse;
        if (u is < 0f or > 1f) {
            return false;
        }

        var along = Vector3.Cross(toOrigin, edge1);
        var v = Vector3.Dot(direction, along) * inverse;
        if (v < 0f || u + v > 1f) {
            return false;
        }

        distance = Vector3.Dot(edge2, along) * inverse;
        if (distance <= 0f || distance * distance * direction.LengthSquared() <= ZeroTolerance * ZeroTolerance * edge1.LengthSquared()) {
            return false;
        }

        backface = determinant < 0;
        barycentric = new(1f - u - v, u, v);
        return true;
    }

    static Vector3 ClosestPointOnTriangle(Vector3 point, Vector3 a, Vector3 b, Vector3 c, out Vector3 barycentric) {
        var ab = b - a;
        var ac = c - a;
        var ap = point - a;
        var d1 = Vector3.Dot(ab, ap);
        var d2 = Vector3.Dot(ac, ap);
        if (d1 <= 0 && d2 <= 0) {
            barycentric = new(1f, 0f, 0f);
            return a;
        }

        var bp = point - b;
        var d3 = Vector3.Dot(ab, bp);
        var d4 = Vector3.Dot(ac, bp);
        if (d3 >= 0 && d4 <= d3) {
            barycentric = new(0f, 1f, 0f);
            return b;
        }

        var vc = d1 * d4 - d3 * d2;
        if (vc <= 0 && d1 >= 0 && d3 <= 0) {
            var length = d1 - d3;
            if (length <= 0) {
                barycentric = new(1f, 0f, 0f);
                return a;
            }

            var along = d1 / length;
            barycentric = new(1f - along, along, 0f);
            return a + ab * along;
        }

        var cp = point - c;
        var d5 = Vector3.Dot(ab, cp);
        var d6 = Vector3.Dot(ac, cp);
        if (d6 >= 0 && d5 <= d6) {
            barycentric = new(0f, 0f, 1f);
            return c;
        }

        var vb = d5 * d2 - d1 * d6;
        if (vb <= 0 && d2 >= 0 && d6 <= 0) {
            var length = d2 - d6;
            if (length <= 0) {
                barycentric = new(1f, 0f, 0f);
                return a;
            }

            var along = d2 / length;
            barycentric = new(1f - along, 0f, along);
            return a + ac * along;
        }

        var va = d3 * d6 - d5 * d4;
        if (va <= 0 && d4 - d3 >= 0 && d5 - d6 >= 0) {
            var length = d4 - d3 + (d5 - d6);
            if (length <= 0) {
                barycentric = new(0f, 1f, 0f);
                return b;
            }

            var along = (d4 - d3) / length;
            barycentric = new(0f, 1f - along, along);
            return b + (c - b) * along;
        }

        var area = va + vb + vc;
        var extent = MathF.Max(ab.LengthSquared(), ac.LengthSquared());
        if (area <= ZeroTolerance * extent * extent) {
            return NearestOnEdges(point, a, b, c, out barycentric);
        }

        var denominator = 1f / area;
        var second = vb * denominator;
        var third = vc * denominator;
        barycentric = new(1f - second - third, second, third);
        return a + ab * second + ac * third;
    }

    static Vector3 NearestOnEdges(Vector3 point, Vector3 a, Vector3 b, Vector3 c, out Vector3 barycentric) {
        var best = ClosestOnSegment(point, a, b, out var along);
        var bestDistance = Vector3.DistanceSquared(point, best);
        var edge = 0;
        foreach (var (index, from, to) in ((int Index, Vector3 From, Vector3 To)[])[(1, b, c), (2, c, a)]) {
            var candidate = ClosestOnSegment(point, from, to, out var parameter);
            var distance = Vector3.DistanceSquared(point, candidate);
            if (distance < bestDistance) {
                best = candidate;
                bestDistance = distance;
                along = parameter;
                edge = index;
            }
        }

        barycentric = edge switch {
            0 => new(1f - along, along, 0f),
            1 => new(0f, 1f - along, along),
            _ => new(along, 0f, 1f - along)
        };
        return best;
    }

    static Vector3 ClosestOnSegment(Vector3 point, Vector3 from, Vector3 to, out float along) {
        var direction = to - from;
        var lengthSquared = direction.LengthSquared();
        if (lengthSquared <= 0f) {
            along = 0f;
            return from;
        }

        along = Math.Clamp(Vector3.Dot(point - from, direction) / lengthSquared, 0f, 1f);
        return from + direction * along;
    }
}

// A path built every frame into the same object: 600 contours (a move, two
// lines, a quadratic and a cubic, closed) built into a path of two Lists
// cleared, which keeps their capacity, scaled in place, measured (the
// curves' extremes, not their control points) and made lines to a quarter
// of a unit into a second path kept likewise. .NET's own library has no
// path of floats off Windows (System.Drawing is Windows-only), so this is
// Sable.Drawing's Path2D written in C#.
[Benchmark("library/path-frame")]
static class LibraryPathFrame {
    enum Verb { Move, Line, Quad, Cubic, Close }

    sealed class Path {
        public readonly List<Verb> Verbs = new();
        public readonly List<(float X, float Y)> Points = new();

        public void Clear() { Verbs.Clear(); Points.Clear(); }
        public void Move((float, float) p) { Verbs.Add(Verb.Move); Points.Add(p); }
        public void Line((float, float) p) { Verbs.Add(Verb.Line); Points.Add(p); }
        public void Quad((float, float) c, (float, float) p) { Verbs.Add(Verb.Quad); Points.Add(c); Points.Add(p); }
        public void Cubic((float, float) a, (float, float) b, (float, float) p) {
            Verbs.Add(Verb.Cubic);
            Points.Add(a);
            Points.Add(b);
            Points.Add(p);
        }
        public void Close() => Verbs.Add(Verb.Close);
    }

    public static Func<string> Setup() {
        var scene = Scene();
        var path = new Path();
        var flat = new Path();
        return () => Frame(scene, path, flat);
    }

    static (float X, float Y)[] Scene() {
        uint state = 5;
        float Next() {
            state = unchecked(state * 1103515245 + 12345);
            return (float)(state >> 8) / 16777216f;
        }
        var points = new List<(float, float)>();
        for (var i = 0; i < 600; i++) {
            var x = Next() * 1000;
            var y = Next() * 1000;
            var size = 4 + Next() * 28;
            points.Add((x, y));
            points.Add((x + size, y));
            points.Add((x + size, y + size * Next()));
            points.Add((x + size * Next(), y + size * 1.5f));
            points.Add((x, y + size));
            points.Add((x - size * Next(), y + size * 0.75f));
            points.Add((x - size * Next(), y + size * 0.25f));
            points.Add((x, y));
        }
        return points.ToArray();
    }

    static string Frame((float X, float Y)[] scene, Path path, Path flat) {
        path.Clear();
        for (var i = 0; i < scene.Length; i += 8) {
            path.Move(scene[i]);
            path.Line(scene[i + 1]);
            path.Line(scene[i + 2]);
            path.Quad(scene[i + 3], scene[i + 4]);
            path.Cubic(scene[i + 5], scene[i + 6], scene[i + 7]);
            path.Close();
        }
        // Matrix3x2(scale: 1.25): x m11 + y m21 + m31.
        var pts = path.Points;
        for (var i = 0; i < pts.Count; i++) {
            var (x, y) = pts[i];
            pts[i] = (x * 1.25f + y * 0f + 0f, x * 0f + y * 1.25f + 0f);
        }
        var (bx, by, bw, bh) = Bounds(path);
        Flatten(path, 0.25f, flat);
        return $"{flat.Verbs.Count} {(int)bx} {(int)by} {(int)bw} {(int)bh}";
    }

    static (float, float, float, float) Bounds(Path path) {
        var pts = path.Points;
        if (pts.Count == 0) {
            return (0, 0, 0, 0);
        }
        float minX = pts[0].X, minY = pts[0].Y, maxX = minX, maxY = minY;
        void Add((float X, float Y) p) {
            minX = minX < p.X ? minX : p.X;
            minY = minY < p.Y ? minY : p.Y;
            maxX = maxX > p.X ? maxX : p.X;
            maxY = maxY > p.Y ? maxY : p.Y;
        }
        var at = 0;
        var last = pts[0];
        foreach (var verb in path.Verbs) {
            switch (verb) {
                case Verb.Move:
                case Verb.Line:
                    Add(pts[at]);
                    break;
                case Verb.Quad: {
                    var c = pts[at];
                    var e = pts[at + 1];
                    Add(e);
                    var tx = QuadExtreme(last.X, c.X, e.X);
                    if (tx is float t1) {
                        Add(QuadAt(last, c, e, t1));
                    }
                    var ty = QuadExtreme(last.Y, c.Y, e.Y);
                    if (ty is float t2) {
                        Add(QuadAt(last, c, e, t2));
                    }
                    break;
                }
                case Verb.Cubic: {
                    var c1 = pts[at];
                    var c2 = pts[at + 1];
                    var e = pts[at + 2];
                    Add(e);
                    var (a0, a1) = CubicExtremes(last.X, c1.X, c2.X, e.X);
                    var (b0, b1) = CubicExtremes(last.Y, c1.Y, c2.Y, e.Y);
                    foreach (var t in (ReadOnlySpan<float>)[a0, a1, b0, b1]) {
                        if (t > 0 && t < 1) {
                            Add(CubicAt(last, c1, c2, e, t));
                        }
                    }
                    break;
                }
            }
            at += Count(verb);
            if (at > 0) {
                last = pts[at - 1];
            }
        }
        return (minX, minY, maxX - minX, maxY - minY);
    }

    static int Count(Verb verb) => verb switch {
        Verb.Move or Verb.Line => 1,
        Verb.Quad => 2,
        Verb.Cubic => 3,
        _ => 0,
    };

    static float? QuadExtreme(float a, float b, float c) {
        var den = a - 2 * b + c;
        if (den == 0) {
            return null;
        }
        var t = (a - b) / den;
        return t > 0 && t < 1 ? t : null;
    }

    static (float, float) CubicExtremes(float a, float b, float c, float d) {
        var qa = -a + 3 * b - 3 * c + d;
        var qb = 2 * (a - 2 * b + c);
        var qc = b - a;
        float first = -1, second = -1;
        if (MathF.Abs(qa) < 1e-12f) {
            if (qb != 0) {
                first = -qc / qb;
            }
        } else {
            var disc = qb * qb - 4 * qa * qc;
            if (disc >= 0) {
                var s = MathF.Sqrt(disc);
                first = (-qb + s) / (2 * qa);
                second = (-qb - s) / (2 * qa);
            }
        }
        return (first, second);
    }

    static (float, float) QuadAt((float X, float Y) p0, (float X, float Y) c, (float X, float Y) p1, float t) {
        var u = 1 - t;
        return (u * u * p0.X + 2 * u * t * c.X + t * t * p1.X, u * u * p0.Y + 2 * u * t * c.Y + t * t * p1.Y);
    }

    static (float, float) CubicAt((float X, float Y) p0, (float X, float Y) c1, (float X, float Y) c2, (float X, float Y) p1, float t) {
        var u = 1 - t;
        var a = u * u * u;
        var b = 3 * u * u * t;
        var c = 3 * u * t * t;
        var d = t * t * t;
        return (a * p0.X + b * c1.X + c * c2.X + d * p1.X, a * p0.Y + b * c1.Y + c * c2.Y + d * p1.Y);
    }

    static int Segments(float wanted) => !(wanted >= 1) ? 1 : (wanted >= 1000 ? 1000 : (int)MathF.Ceiling(wanted));

    static void Flatten(Path path, float tolerance, Path flat) {
        flat.Clear();
        var tol = tolerance > 0.001f ? tolerance : 0.001f;
        var pts = path.Points;
        var at = 0;
        (float X, float Y) last = (0, 0);
        var open = false;
        foreach (var verb in path.Verbs) {
            switch (verb) {
                case Verb.Move:
                    last = pts[at];
                    flat.Move(last);
                    open = true;
                    break;
                case Verb.Line:
                    last = pts[at];
                    flat.Line(last);
                    break;
                case Verb.Quad: {
                    var c = pts[at];
                    var e = pts[at + 1];
                    var ddx = last.X - 2 * c.X + e.X;
                    var ddy = last.Y - 2 * c.Y + e.Y;
                    var dd = MathF.Sqrt(ddx * ddx + ddy * ddy);
                    var n = Segments(MathF.Sqrt(dd / (4 * tol)));
                    var step = 1 / (float)n;
                    for (var i = 1; i < n; i++) {
                        flat.Line(QuadAt(last, c, e, i * step));
                    }
                    flat.Line(e);
                    last = e;
                    break;
                }
                case Verb.Cubic: {
                    var c1 = pts[at];
                    var c2 = pts[at + 1];
                    var e = pts[at + 2];
                    var ax = last.X - 2 * c1.X + c2.X;
                    var ay = last.Y - 2 * c1.Y + c2.Y;
                    var bx = c1.X - 2 * c2.X + e.X;
                    var by = c1.Y - 2 * c2.Y + e.Y;
                    var p = ax * ax + ay * ay;
                    var q = bx * bx + by * by;
                    var dd = MathF.Sqrt(p > q ? p : q);
                    var n = Segments(MathF.Sqrt(dd * 0.75f / tol));
                    var step = 1 / (float)n;
                    for (var i = 1; i < n; i++) {
                        flat.Line(CubicAt(last, c1, c2, e, i * step));
                    }
                    flat.Line(e);
                    last = e;
                    break;
                }
                case Verb.Close:
                    if (open) {
                        flat.Close();
                    }
                    open = false;
                    break;
            }
            at += Count(verb);
        }
    }
}

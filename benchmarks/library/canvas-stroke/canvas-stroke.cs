// 900 paths stroked on a canvas of 512 by 512: zigzags of four segments with
// miter joins, circles of four cubics with round joins, and lines dashed 4 on
// 3 off with round caps. .NET's own library has no anti-aliasing rasteriser
// off Windows (System.Drawing is Windows-only), so this is Sable.Drawing's
// algorithm written in C#: the path made lines to a hundredth of a pixel, cut
// into dashes, each contour's two sides offset by half the width and joined
// into one outline (or, where an inner side would fold, a rectangle for each
// segment and a wedge for each join), and the outline filled non-zero as
// canvas-fill fills: area accumulated in a buffer of its window, swept a row
// at a time, composited source-over in premultiplied 8 bits.
[Benchmark("library/canvas-stroke")]
static class LibraryCanvasStroke {
    const int Size = 512;
    const float Kappa = 0.5522847498f;
    const float Tolerance = 0.02f;

    enum Verb { Move, Line, Cubic, Close }
    enum Cap { Butt, Round }
    enum Join { Miter, Round }

    sealed class Shape {
        public readonly List<Verb> Verbs = new();
        public readonly List<(float X, float Y)> Points = new();
        public bool Drawing;
        public float Width;
        public Cap Cap;
        public Join Join;
        public float[] Dash = [];
        public byte R, G, B, A;

        public void Move(float x, float y) {
            if (Drawing && Verbs[^1] == Verb.Move) {
                Points[^1] = (x, y);
            } else {
                Verbs.Add(Verb.Move);
                Points.Add((x, y));
            }
            Drawing = true;
        }
        public void Line(float x, float y) { Verbs.Add(Verb.Line); Points.Add((x, y)); }
        public void Cubic(float ax, float ay, float bx, float by, float x, float y) {
            Verbs.Add(Verb.Cubic);
            Points.Add((ax, ay));
            Points.Add((bx, by));
            Points.Add((x, y));
        }
        public void Close() {
            if (Drawing) {
                Verbs.Add(Verb.Close);
                Drawing = false;
            }
        }
    }

    public static Func<string> Setup() {
        var shapes = Scene();
        return () => Run(shapes);
    }

    static List<Shape> Scene() {
        uint state = 11;
        float Next() {
            state = unchecked(state * 1103515245 + 12345);
            return (float)(state >> 8) / 16777216f;
        }
        var shapes = new List<Shape>();
        for (var i = 0; i < 900; i++) {
            var x = Next() * 512;
            var y = Next() * 512;
            var size = 8 + Next() * 40;
            float r = Next(), g = Next(), b = Next(), a = 0.5f + Next() * 0.5f;
            var s = new Shape();
            switch (i % 3) {
                case 0:
                    s.Move(x, y);
                    for (var k = 1; k < 5; k++) {
                        s.Line(x + k * size / 4, y + (k % 2 == 1 ? Next() * size : 0));
                    }
                    s.Width = 1 + Next() * 6;
                    break;
                case 1: {
                    var radius = size / 2;
                    float left = x - radius, top = y - radius, w = 2 * radius, h = 2 * radius;
                    float cx = left + w / 2, cy = top + h / 2, rx = w / 2, ry = h / 2;
                    float kx = rx * Kappa, ky = ry * Kappa;
                    s.Move(cx + rx, cy);
                    s.Cubic(cx + rx, cy + ky, cx + kx, cy + ry, cx, cy + ry);
                    s.Cubic(cx - kx, cy + ry, cx - rx, cy + ky, cx - rx, cy);
                    s.Cubic(cx - rx, cy - ky, cx - kx, cy - ry, cx, cy - ry);
                    s.Cubic(cx + kx, cy - ry, cx + rx, cy - ky, cx + rx, cy);
                    s.Close();
                    s.Width = 1 + Next() * 4;
                    s.Join = Join.Round;
                    break;
                }
                default:
                    s.Move(x, y);
                    s.Line(x + size, y + Next() * size);
                    s.Width = 1 + Next() * 3;
                    s.Cap = Cap.Round;
                    s.Dash = [4, 3];
                    break;
            }
            // Color.rgba8, then premultiplied.
            byte R8 = ToU8(r), G8 = ToU8(g), B8 = ToU8(b), A8 = ToU8(a);
            s.R = Premultiply(R8, A8);
            s.G = Premultiply(G8, A8);
            s.B = Premultiply(B8, A8);
            s.A = A8;
            shapes.Add(s);
        }
        return shapes;
    }

    static byte ToU8(float v) => (byte)MathF.Round(Math.Clamp(v, 0f, 1f) * 255, MidpointRounding.AwayFromZero);

    static byte Premultiply(byte c, byte a) {
        var t = (uint)c * a + 128;
        return (byte)((t + (t >> 8)) >> 8);
    }

    static string Run(List<Shape> shapes) {
        var canvas = new Canvas();
        foreach (var s in shapes) {
            var outliner = new Outliner(s, s.Width / 2, Tolerance);
            outliner.Add(s, Tolerance / 2);
            var outline = outliner.Path;
            outline.R = s.R;
            outline.G = s.G;
            outline.B = s.B;
            outline.A = s.A;
            canvas.Fill(outline);
        }
        long check = 0;
        var px = canvas.Pixels;
        for (var i = 0; i < Size * Size; i++) {
            check += px[i * 4] + 3 * px[i * 4 + 1] + 7 * px[i * 4 + 2];
        }
        return $"{check}";
    }

    readonly record struct V(float X, float Y) {
        public static V operator +(V a, V b) => new(a.X + b.X, a.Y + b.Y);
        public static V operator -(V a, V b) => new(a.X - b.X, a.Y - b.Y);
        public static V operator *(V a, float s) => new(a.X * s, a.Y * s);
        public static V operator /(V a, float s) => new(a.X / s, a.Y / s);
        public float Length => MathF.Sqrt(X * X + Y * Y);
        public float Distance(V o) => (o - this).Length;
    }

    static V LeftOf(V d) => new(-d.Y, d.X);
    static float Cross(V a, V b) => a.X * b.Y - a.Y * b.X;
    static float Dot(V a, V b) => a.X * b.X + a.Y * b.Y;

    static V Direction(V from, V to) {
        var d = to - from;
        var length = d.Length;
        return length > 0 ? d / length : new V(1, 0);
    }

    sealed class Outliner {
        readonly Cap cap;
        readonly Join join;
        readonly float miterLimit = 4;
        readonly float[] intervals;
        readonly float dashOffset = 0;
        readonly float half;
        readonly float arcStep;
        public readonly Shape Path = new();
        readonly List<V> points = new();
        List<V> piece = new();
        bool drew;

        public Outliner(Shape stroke, float half, float tolerance) {
            cap = stroke.Cap;
            join = stroke.Join;
            intervals = stroke.Dash;
            this.half = half;
            var ratio = 1 - tolerance / (4 * half);
            arcStep = ratio <= 0 ? MathF.PI / 2 : MathF.Min(2 * MathF.Acos(ratio), MathF.PI / 2);
        }

        // Path2D.walk, with flattenCubic, into the sink below.
        public void Add(Shape s, float tolerance) {
            var at = 0;
            V last = default;
            var inContour = false;
            var tol = tolerance > 0.001f ? tolerance : 0.001f;
            foreach (var verb in s.Verbs) {
                switch (verb) {
                    case Verb.Move:
                        if (inContour) {
                            End(false);
                        }
                        last = new V(s.Points[at].X, s.Points[at].Y);
                        Start(last);
                        inContour = true;
                        at += 1;
                        break;
                    case Verb.Line:
                        last = new V(s.Points[at].X, s.Points[at].Y);
                        LineTo(last);
                        at += 1;
                        break;
                    case Verb.Cubic: {
                        var c1 = new V(s.Points[at].X, s.Points[at].Y);
                        var c2 = new V(s.Points[at + 1].X, s.Points[at + 1].Y);
                        var e = new V(s.Points[at + 2].X, s.Points[at + 2].Y);
                        FlattenCubic(last, c1, c2, e, tol);
                        last = e;
                        at += 3;
                        break;
                    }
                    case Verb.Close:
                        if (inContour) {
                            End(true);
                        }
                        inContour = false;
                        break;
                }
            }
            if (inContour) {
                End(false);
            }
        }

        void FlattenCubic(V p0, V c1, V c2, V p1, float tolerance) {
            var ax = p0.X - 2 * c1.X + c2.X;
            var ay = p0.Y - 2 * c1.Y + c2.Y;
            var bx = c1.X - 2 * c2.X + p1.X;
            var by = c1.Y - 2 * c2.Y + p1.Y;
            var aa = ax * ax + ay * ay;
            var bb = bx * bx + by * by;
            var dd = MathF.Sqrt(aa > bb ? aa : bb);
            var wanted = MathF.Sqrt(dd * 0.75f / tolerance);
            var n = !(wanted >= 1) ? 1 : wanted >= 1000 ? 1000 : (int)MathF.Ceiling(wanted);
            var step = 1 / (float)n;
            for (var i = 1; i < n; i++) {
                var t = i * step;
                var u = 1 - t;
                var a = u * u * u;
                var b = 3 * u * u * t;
                var c = 3 * u * t * t;
                var d = t * t * t;
                LineTo(new V(a * p0.X + b * c1.X + c * c2.X + d * p1.X, a * p0.Y + b * c1.Y + c * c2.Y + d * p1.Y));
            }
            LineTo(p1);
        }

        void Start(V p) {
            drew = false;
            points.Add(p);
        }

        void LineTo(V p) {
            drew = true;
            if (points[^1].Distance(p) > 0) {
                points.Add(p);
            }
        }

        void End(bool closed) => Finish(closed);

        void Finish(bool closed) {
            if (points.Count == 0 || !(drew || closed)) {
                points.Clear();
                return;
            }
            if (closed && points.Count > 1 && points[^1].Distance(points[0]) <= 1e-6f * (half + 1)) {
                points.RemoveAt(points.Count - 1);
            }
            if (intervals.Length > 0) {
                DashContour(closed);
            } else if (closed && points.Count > 1) {
                OutlineClosed();
            } else {
                OutlineOpen(points, points.Count > 1 ? Direction(points[0], points[1]) : new V(1, 0));
            }
            points.Clear();
        }

        void DashContour(bool closed) {
            var count = intervals.Length;
            float total = 0;
            foreach (var d in intervals) {
                total += d;
            }
            var offset = dashOffset - MathF.Floor(dashOffset / total) * total;
            var k = 0;
            while (offset >= intervals[k] && offset > 0) {
                offset -= intervals[k];
                k = (k + 1) % count;
            }
            var remaining = intervals[k] - offset;
            var on = k % 2 == 0;
            var startsOn = on;
            var first = new List<V>();
            var firstDirection = new V(1, 0);
            var started = false;
            var cut = false;
            piece.Clear();
            if (on) {
                piece.Add(points[0]);
            }
            var segments = closed ? points.Count : points.Count - 1;
            var pieceDirection = points.Count > 1 ? Direction(points[0], points[1]) : new V(1, 0);
            var budget = 10_000_000;
            for (var i = 0; i < segments; i++) {
                var a = points[i];
                var b = points[(i + 1) % points.Count];
                var length = a.Distance(b);
                var d = Direction(a, b);
                float t = 0;
                while (length - t > remaining && budget > 0) {
                    budget -= 1;
                    t += remaining;
                    var at = a + d * t;
                    if (on) {
                        piece.Add(at);
                        if (!started && startsOn && closed) {
                            first = new List<V>(piece);
                            firstDirection = pieceDirection;
                        } else {
                            OutlineOpen(new List<V>(piece), pieceDirection);
                        }
                        started = true;
                        piece.Clear();
                    } else {
                        piece.Add(at);
                        pieceDirection = d;
                    }
                    cut = true;
                    on = !on;
                    k = (k + 1) % count;
                    remaining = intervals[k];
                }
                remaining -= length - t;
                if (on) {
                    piece.Add(b);
                }
            }
            if (!on) {
                if (first.Count > 0) {
                    OutlineOpen(first, firstDirection);
                }
                return;
            }
            if (closed && !cut) {
                OutlineClosed();
                return;
            }
            if (first.Count > 0) {
                for (var j = 1; j < first.Count; j++) {
                    piece.Add(first[j]);
                }
            }
            OutlineOpen(new List<V>(piece), pieceDirection);
        }

        List<V> Distinct(List<V> pts) {
            var line = new List<V>();
            foreach (var p in pts) {
                if (line.Count == 0 || line[^1].Distance(p) > 1e-6f * (half + 1)) {
                    line.Add(p);
                }
            }
            return line;
        }

        void OutlineOpen(List<V> pts, V facing) {
            var line = Distinct(pts);
            var n = line.Count;
            if (n == 1) {
                if (cap == Cap.Butt) {
                    return;
                }
                var p = line[0];
                var side = LeftOf(facing) * half;
                MoveTo(p + side);
                CapAt(p, facing);
                LineTo2(p - side);
                CapAt(p, new V(0, 0) - facing);
                Path.Close();
                return;
            }
            if (FoldsInside(line, false)) {
                OutlinePieces(line, false);
                return;
            }
            Side(line, false);
            CapAt(line[n - 1], Direction(line[n - 2], line[n - 1]));
            line.Reverse();
            Side(line, true);
            CapAt(line[n - 1], Direction(line[n - 2], line[n - 1]));
            Path.Close();
        }

        void OutlineClosed() {
            var line = Distinct(points);
            if (line.Count == 1) {
                OutlineOpen(line, new V(1, 0));
                return;
            }
            if (FoldsInside(line, true)) {
                OutlinePieces(line, true);
                return;
            }
            LoopSide(line);
            line.Reverse();
            LoopSide(line);
        }

        bool FoldsInside(List<V> line, bool closed) {
            var n = line.Count;
            var last = closed ? n : n - 1;
            for (var i = closed ? 0 : 1; i < last; i++) {
                var p = line[(i + n - 1) % n];
                var c = line[i];
                var q = line[(i + 1) % n];
                var before = Direction(p, c);
                var after = Direction(c, q);
                var turn = Cross(before, after);
                var cosine = Dot(before, after);
                if (MathF.Abs(turn) > 1e-6f || cosine <= 0) {
                    if (1 + cosine <= 1e-6f) {
                        return true;
                    }
                    var along = half * MathF.Abs(turn) / (1 + cosine);
                    if (along > 0.5f * MathF.Min(p.Distance(c), c.Distance(q))) {
                        return true;
                    }
                }
            }
            return false;
        }

        void OutlinePieces(List<V> line, bool closed) {
            var n = line.Count;
            var segments = closed ? n : n - 1;
            for (var i = 0; i < segments; i++) {
                var a = line[i];
                var b = line[(i + 1) % n];
                var side = LeftOf(Direction(a, b)) * half;
                MoveTo(a + side);
                LineTo2(b + side);
                LineTo2(b - side);
                LineTo2(a - side);
                Path.Close();
            }
            var last = closed ? n : n - 1;
            for (var i = closed ? 0 : 1; i < last; i++) {
                var c = line[i];
                var before = Direction(line[(i + n - 1) % n], c);
                var after = Direction(c, line[(i + 1) % n]);
                var turn = Cross(before, after);
                if (MathF.Abs(turn) > 1e-6f || Dot(before, after) <= 0) {
                    MoveTo(c);
                    if (turn > 1e-6f) {
                        OuterJoin(c, new V(0, 0) - after, new V(0, 0) - before);
                    } else {
                        OuterJoin(c, before, after);
                    }
                    Path.Close();
                }
            }
            if (!closed && cap != Cap.Butt) {
                foreach (var (end, facing) in new[] { (line[n - 1], Direction(line[n - 2], line[n - 1])), (line[0], Direction(line[1], line[0])) }) {
                    var side = LeftOf(facing) * half;
                    MoveTo(end + side);
                    CapAt(end, facing);
                    LineTo2(end - side);
                    Path.Close();
                }
            }
        }

        void Side(List<V> line, bool continuing) {
            var n = line.Count;
            var before = Direction(line[0], line[1]);
            var start = line[0] + LeftOf(before) * half;
            if (continuing) {
                LineTo2(start);
            } else {
                MoveTo(start);
            }
            for (var i = 1; i < n - 1; i++) {
                var after = Direction(line[i], line[i + 1]);
                JoinAt(line[i], before, after);
                before = after;
            }
            LineTo2(line[n - 1] + LeftOf(before) * half);
        }

        void LoopSide(List<V> line) {
            var n = line.Count;
            for (var i = 0; i < n; i++) {
                var c = line[i];
                JoinAt(c, Direction(line[(i + n - 1) % n], c), Direction(c, line[(i + 1) % n]));
            }
            Path.Close();
        }

        void JoinAt(V c, V before, V after) {
            var turn = Cross(before, after);
            var cosine = Dot(before, after);
            if (MathF.Abs(turn) <= 1e-6f && cosine > 0) {
                LinePoint(c + LeftOf(after) * half);
            } else if (turn > 1e-6f) {
                LinePoint(c + (LeftOf(before) + LeftOf(after)) * (half / (1 + cosine)));
            } else {
                OuterJoin(c, before, after);
            }
        }

        void OuterJoin(V c, V before, V after) {
            var na = LeftOf(before);
            var nb = LeftOf(after);
            var cosine = Dot(before, after);
            LinePoint(c + na * half);
            if (join == Join.Miter) {
                if (1 + cosine > 1e-6f && 2 / (1 + cosine) <= miterLimit * miterLimit) {
                    LinePoint(c + (na + nb) * (half / (1 + cosine)));
                }
            } else {
                ArcPoints(c, na, before - after);
            }
            LinePoint(c + nb * half);
        }

        void CapAt(V end, V facing) {
            if (cap == Cap.Round) {
                ArcPoints(end, LeftOf(facing), facing);
            }
        }

        void ArcPoints(V center, V from, V through) {
            var m = through.Length > 0 ? through / through.Length : new V(1, 0);
            var halfAngle = MathF.Acos(Math.Clamp(Dot(from, m), -1f, 1f));
            var sweep = 2 * halfAngle * (Cross(from, m) >= 0 ? 1 : -1);
            var count = (int)MathF.Ceiling(MathF.Abs(sweep) / arcStep);
            if (count <= 1) {
                return;
            }
            var begin = MathF.Atan2(from.Y, from.X);
            var step = sweep / count;
            for (var i = 1; i < count; i++) {
                var a = begin + step * i;
                LinePoint(center + new V(MathF.Cos(a), MathF.Sin(a)) * half);
            }
        }

        void MoveTo(V p) => Path.Move(p.X, p.Y);

        void LineTo2(V p) => Path.Line(p.X, p.Y);

        void LinePoint(V p) {
            if (!Path.Drawing) {
                Path.Move(p.X, p.Y);
            } else {
                Path.Line(p.X, p.Y);
            }
        }
    }

    sealed class Canvas {
        public readonly byte[] Pixels = new byte[Size * Size * 4];
        float[] cells = [];
        readonly byte[] coverage = new byte[Size];
        int left, top, width, height;
        float firstX, firstY, lastX, lastY;

        public Canvas() => Array.Fill(Pixels, (byte)255);

        public void Fill(Shape s) {
            if (!Window(s)) {
                return;
            }
            var needed = (width + 2) * height;
            if (cells.Length < needed) {
                Array.Resize(ref cells, needed);
            }
            Walk(s);
            int sr = s.R, sg = s.G, sb = s.B, sa = s.A;
            for (var y = 0; y < height; y++) {
                Sweep(y, false);
                var rowStart = ((top + y) * Size + left) * 4;
                for (var x = 0; x < width; x++) {
                    int c = coverage[x];
                    if (c == 0) {
                        continue;
                    }
                    var at = rowStart + x * 4;
                    if (c == 255 && sa == 255) {
                        Pixels[at] = (byte)sr;
                        Pixels[at + 1] = (byte)sg;
                        Pixels[at + 2] = (byte)sb;
                        Pixels[at + 3] = (byte)sa;
                        continue;
                    }
                    var ca = c == 255 ? sa : Div255(sa * c);
                    var keep = 255 - ca;
                    var r = (c == 255 ? sr : Div255(sr * c)) + Div255(Pixels[at] * keep);
                    var g = (c == 255 ? sg : Div255(sg * c)) + Div255(Pixels[at + 1] * keep);
                    var b = (c == 255 ? sb : Div255(sb * c)) + Div255(Pixels[at + 2] * keep);
                    var a = ca + Div255(Pixels[at + 3] * keep);
                    Pixels[at] = (byte)Math.Min(r, 255);
                    Pixels[at + 1] = (byte)Math.Min(g, 255);
                    Pixels[at + 2] = (byte)Math.Min(b, 255);
                    Pixels[at + 3] = (byte)Math.Min(a, 255);
                }
            }
        }

        static int Div255(int x) {
            var y = x + 128;
            return (y + (y >> 8)) >> 8;
        }

        bool Window(Shape s) {
            float minX = s.Points[0].X, minY = s.Points[0].Y, maxX = minX, maxY = minY;
            foreach (var (x, y) in s.Points) {
                minX = minX < x ? minX : x;
                minY = minY < y ? minY : y;
                maxX = maxX > x ? maxX : x;
                maxY = maxY > y ? maxY : y;
            }
            var x0 = minX <= 0 ? 0 : (int)MathF.Floor(minX < Size ? minX : Size);
            var y0 = minY <= 0 ? 0 : (int)MathF.Floor(minY < Size ? minY : Size);
            var x1 = maxX >= Size ? Size : (maxX <= 0 ? 0 : (int)MathF.Ceiling(maxX));
            var y1 = maxY >= Size ? Size : (maxY <= 0 ? 0 : (int)MathF.Ceiling(maxY));
            if (x1 <= x0 || y1 <= y0) {
                return false;
            }
            left = x0;
            top = y0;
            width = x1 - x0;
            height = y1 - y0;
            return true;
        }

        void Walk(Shape s) {
            var at = 0;
            float lx = 0, ly = 0;
            var open = false;
            foreach (var verb in s.Verbs) {
                switch (verb) {
                    case Verb.Move:
                        if (open) {
                            Line(firstX, firstY);
                        }
                        (lx, ly) = s.Points[at];
                        firstX = lastX = lx;
                        firstY = lastY = ly;
                        open = true;
                        at += 1;
                        break;
                    case Verb.Line:
                        (lx, ly) = s.Points[at];
                        Line(lx, ly);
                        at += 1;
                        break;
                    case Verb.Cubic: {
                        var (c1x, c1y) = s.Points[at];
                        var (c2x, c2y) = s.Points[at + 1];
                        var (ex, ey) = s.Points[at + 2];
                        Cubic(lx, ly, c1x, c1y, c2x, c2y, ex, ey);
                        lx = ex;
                        ly = ey;
                        at += 3;
                        break;
                    }
                    case Verb.Close:
                        if (open) {
                            Line(firstX, firstY);
                        }
                        open = false;
                        break;
                }
            }
            if (open) {
                Line(firstX, firstY);
            }
        }

        void Cubic(float p0x, float p0y, float c1x, float c1y, float c2x, float c2y, float p1x, float p1y) {
            var ax = p0x - 2 * c1x + c2x;
            var ay = p0y - 2 * c1y + c2y;
            var bx = c1x - 2 * c2x + p1x;
            var by = c1y - 2 * c2y + p1y;
            var aa = ax * ax + ay * ay;
            var bb = bx * bx + by * by;
            var dd = MathF.Sqrt(aa > bb ? aa : bb);
            var wanted = MathF.Sqrt(dd * 0.75f / Tolerance);
            var n = !(wanted >= 1) ? 1 : wanted >= 1000 ? 1000 : (int)MathF.Ceiling(wanted);
            var step = 1 / (float)n;
            for (var i = 1; i < n; i++) {
                var t = i * step;
                var u = 1 - t;
                var a = u * u * u;
                var b = 3 * u * u * t;
                var c = 3 * u * t * t;
                var d = t * t * t;
                Line(a * p0x + b * c1x + c * c2x + d * p1x, a * p0y + b * c1y + c * c2y + d * p1y);
            }
            Line(p1x, p1y);
        }

        void Line(float x, float y) {
            AddLine(lastX, lastY, x, y);
            lastX = x;
            lastY = y;
        }

        void AddLine(float x0, float y0, float x1, float y1) {
            var ax = x0 - left;
            var ay = y0 - top;
            var bx = x1 - left;
            var by = y1 - top;
            if (ay == by) {
                return;
            }
            ClipLeft(ax, ay, bx, by);
        }

        void ClipLeft(float ax, float ay, float bx, float by) {
            if (ax >= 0 && bx >= 0) {
                ClipRight(ax, ay, bx, by);
            } else if (ax <= 0 && bx <= 0) {
                Accumulate(0, ay, 0, by);
            } else {
                var my = ay + (0 - ax) * (by - ay) / (bx - ax);
                if (ax < 0) {
                    Accumulate(0, ay, 0, my);
                    ClipRight(0, my, bx, by);
                } else {
                    ClipRight(ax, ay, 0, my);
                    Accumulate(0, my, 0, by);
                }
            }
        }

        void ClipRight(float ax, float ay, float bx, float by) {
            float w = width;
            if (ax <= w && bx <= w) {
                Accumulate(ax, ay, bx, by);
            } else if (ax < w || bx < w) {
                var my = ay + (w - ax) * (by - ay) / (bx - ax);
                if (ax < w) {
                    Accumulate(ax, ay, w, my);
                } else {
                    Accumulate(w, my, bx, by);
                }
            }
        }

        void Accumulate(float ax, float ay, float bx, float by) {
            if (ay == by) {
                return;
            }
            var down = ay < by;
            var dir = down ? 1f : -1f;
            var x0 = down ? ax : bx;
            var y0 = down ? ay : by;
            var x1 = down ? bx : ax;
            var y1 = down ? by : ay;
            float fh = height;
            if (y1 <= 0 || y0 >= fh) {
                return;
            }
            var dxdy = (x1 - x0) / (y1 - y0);
            var rowFirst = y0 <= 0 ? 0 : (int)y0;
            var rowEnd = y1 >= fh ? height : (int)MathF.Ceiling(y1);
            var x = x0;
            if (y0 < 0) {
                x -= y0 * dxdy;
            }
            float maxX = width;
            x = x < 0 ? 0 : (x > maxX ? maxX : x);
            var stride = width + 2;
            for (var row = rowFirst; row < rowEnd; row++) {
                float rowTop = row;
                var lo1 = rowTop + 1 < y1 ? rowTop + 1 : y1;
                var hi0 = rowTop > y0 ? rowTop : y0;
                var dy = lo1 - hi0;
                var xnext = x + dxdy * dy;
                if (xnext < 0) {
                    xnext = 0;
                } else if (xnext > maxX) {
                    xnext = maxX;
                }
                var d = dy * dir;
                var lo = x < xnext ? x : xnext;
                var hi = x < xnext ? xnext : x;
                var lineStart = row * stride;
                var loFloor = MathF.Floor(lo);
                var loCell = (int)loFloor;
                var hiCeiling = MathF.Ceiling(hi);
                var hiCell = (int)hiCeiling;
                if (hiCell <= loCell + 1) {
                    var mid = 0.5f * (x + xnext) - loFloor;
                    cells[lineStart + loCell] += d - d * mid;
                    cells[lineStart + loCell + 1] += d * mid;
                } else {
                    var s = 1 / (hi - lo);
                    var loFrac = lo - loFloor;
                    var a0 = 0.5f * s * (1 - loFrac) * (1 - loFrac);
                    var hiFrac = hi - hiCeiling + 1;
                    var am = 0.5f * s * hiFrac * hiFrac;
                    cells[lineStart + loCell] += d * a0;
                    if (hiCell == loCell + 2) {
                        cells[lineStart + loCell + 1] += d * (1 - a0 - am);
                    } else {
                        var a1 = s * (1.5f - loFrac);
                        cells[lineStart + loCell + 1] += d * (a1 - a0);
                        for (var xi = loCell + 2; xi < hiCell - 1; xi++) {
                            cells[lineStart + xi] += d * s;
                        }
                        var a2 = a1 + (hiCell - loCell - 3) * s;
                        cells[lineStart + hiCell - 1] += d * (1 - a2 - am);
                    }
                    cells[lineStart + hiCell] += d * am;
                }
                x = xnext;
            }
        }

        void Sweep(int row, bool evenOdd) {
            var lineStart = row * (width + 2);
            float sum = 0;
            for (var x = 0; x < width; x++) {
                sum += cells[lineStart + x];
                cells[lineStart + x] = 0;
                var a = MathF.Abs(sum);
                if (evenOdd) {
                    a -= MathF.Floor(a * 0.5f) * 2;
                    if (a > 1) {
                        a = 2 - a;
                    }
                    coverage[x] = (byte)(a * 255 + 0.5f);
                } else {
                    coverage[x] = a >= 1 ? (byte)255 : (byte)(a * 255 + 0.5f);
                }
            }
            cells[lineStart + width] = 0;
            cells[lineStart + width + 1] = 0;
        }
    }
}

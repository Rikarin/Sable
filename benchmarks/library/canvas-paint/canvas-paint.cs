// 600 paths filled with gradients on a canvas of 512 by 512: triangles and
// circles of four cubics by turns, each painted with a linear, a radial (its
// focus off the center) or a conic gradient of three stops, padded, repeated
// or reflected. .NET's own library has no anti-aliasing rasterizer with
// gradients off Windows (System.Drawing is Windows-only), so this is
// Sable.Drawing's algorithm written in C#: the path's coverage a row at a
// time as canvas-fill finds it, each covered pixel's color found at its
// center with the stops interpolated premultiplied, and composited
// source-over in premultiplied 8 bits.
[Benchmark("library/canvas-paint")]
static class LibraryCanvasPaint {
    const int Size = 512;
    const float Kappa = 0.5522847498f;
    const float Tolerance = 0.02f;

    enum Verb { Move, Line, Cubic, Close }

    enum Kind { Linear, Radial, Conic }

    enum Spread { Pad, Repeat, Reflect }

    sealed class Shape {
        public readonly List<Verb> Verbs = new();
        public readonly List<(float X, float Y)> Points = new();
        public Kind Kind;
        public Spread Spread;
        // Linear: start, end. Radial: center, radius, focus, focal radius.
        // Conic: center, start angle.
        public float A, B, C, D, E, F;
        public readonly float[] Offsets = new float[3];
        public readonly (float R, float G, float B, float A)[] Colors = new (float, float, float, float)[3];

        public void Move(float x, float y) { Verbs.Add(Verb.Move); Points.Add((x, y)); }
        public void Line(float x, float y) { Verbs.Add(Verb.Line); Points.Add((x, y)); }
        public void Cubic(float ax, float ay, float bx, float by, float x, float y) {
            Verbs.Add(Verb.Cubic);
            Points.Add((ax, ay));
            Points.Add((bx, by));
            Points.Add((x, y));
        }
        public void Close() => Verbs.Add(Verb.Close);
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
        for (var i = 0; i < 600; i++) {
            var x = Next() * 512;
            var y = Next() * 512;
            var size = 8 + Next() * 56;
            var s = new Shape();
            if (i % 2 == 0) {
                s.Move(x, y);
                s.Line(x + size, y + Next() * size);
                s.Line(x + Next() * size, y + size);
                s.Close();
            } else {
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
            }
            for (var k = 0; k < 3; k++) {
                float r = Next(), g = Next(), b = Next(), a = 0.4f + Next() * 0.6f;
                s.Offsets[k] = k * 0.5f;
                a = a < 0 ? 0 : (a > 1 ? 1 : a);
                s.Colors[k] = (r * a, g * a, b * a, a);
            }
            s.Spread = i % 3 == 0 ? Spread.Pad : (i % 3 == 1 ? Spread.Repeat : Spread.Reflect);
            float centerX = x + size / 2, centerY = y + size / 2;
            switch (i % 3) {
                case 0:
                    s.Kind = Kind.Linear;
                    (s.A, s.B, s.C, s.D) = (x, y, x + size * 0.4f, y + size * 0.3f);
                    break;
                case 1:
                    s.Kind = Kind.Radial;
                    (s.A, s.B, s.C, s.D, s.E, s.F) = (centerX, centerY, size / 3, centerX + size / 8, centerY, 1);
                    break;
                default:
                    s.Kind = Kind.Conic;
                    (s.A, s.B, s.C) = (centerX, centerY, Next() * 6);
                    break;
            }
            shapes.Add(s);
        }
        return shapes;
    }

    static string Run(List<Shape> shapes) {
        var canvas = new Canvas();
        foreach (var s in shapes) {
            canvas.Fill(s);
        }
        long check = 0;
        var px = canvas.Pixels;
        for (var i = 0; i < Size * Size; i++) {
            check += px[i * 4] + 3 * px[i * 4 + 1] + 7 * px[i * 4 + 2];
        }
        return $"{check}";
    }

    /// A gradient made ready: the stops, and what its kind needs.
    sealed class Shader {
        readonly Kind kind;
        readonly Spread spread;
        readonly float[] offsets;
        readonly float[] colors;
        readonly float p0, p1, p2, p3, p4, p5, p6;

        public Shader(Shape s) {
            kind = s.Kind;
            spread = s.Spread;
            offsets = new float[3];
            colors = new float[12];
            var last = 0f;
            for (var k = 0; k < 3; k++) {
                var at = s.Offsets[k] < 0 ? 0 : (s.Offsets[k] > 1 ? 1 : s.Offsets[k]);
                if (at < last) {
                    at = last;
                }
                last = at;
                offsets[k] = at;
                (colors[k * 4], colors[k * 4 + 1], colors[k * 4 + 2], colors[k * 4 + 3]) = s.Colors[k];
            }
            switch (kind) {
                case Kind.Linear: {
                    var dx = s.C - s.A;
                    var dy = s.D - s.B;
                    var squared = dx * dx + dy * dy;
                    (p0, p1, p2, p3) = (s.A, s.B, dx / squared, dy / squared);
                    break;
                }
                case Kind.Radial:
                    p0 = s.D;
                    p1 = s.E;
                    p2 = s.A - s.D;
                    p3 = s.B - s.E;
                    p4 = s.F;
                    p5 = s.C - s.F;
                    p6 = FocalQuadratic(s);
                    break;
                default:
                    p0 = s.A;
                    p1 = s.B;
                    p2 = s.C;
                    p3 = (s.C + 2 * MathF.PI) - s.C;
                    break;
            }
        }

        /// The a of a radial gradient's quadratic, 0 where the focus is on the
        /// circle's edge but for the rounding of its coordinates.
        static float FocalQuadratic(Shape s) {
            var x = (double)s.A - s.D;
            var y = (double)s.B - s.E;
            var r = (double)s.C - s.F;
            var a = x * x + y * y - r * r;
            double size = MathF.Max(MathF.Max(MathF.Abs(s.A), MathF.Abs(s.B)), MathF.Max(MathF.Abs(s.D), MathF.Abs(s.E)));
            const double Epsilon = 1.1920929e-7f;
            var rounding = Epsilon * (size * (Math.Abs(x) + Math.Abs(y)) + 4 * r * r);
            return Math.Abs(a) <= rounding ? 0 : (float)a;
        }

        float Parameter(float x, float y) {
            switch (kind) {
                case Kind.Linear:
                    return (x - p0) * p2 + (y - p1) * p3;
                case Kind.Radial: {
                    var px = x - p0;
                    var py = y - p1;
                    var b = px * p2 + py * p3 + p4 * p5;
                    var c = px * px + py * py - p4 * p4;
                    if (p6 == 0) {
                        if (b == 0) {
                            return float.NaN;
                        }
                        var t = c / (2 * b);
                        return p4 + t * p5 >= 0 ? t : float.NaN;
                    }
                    var d = b * b - p6 * c;
                    if (d < 0) {
                        return float.NaN;
                    }
                    var root = MathF.Sqrt(d);
                    var q = b >= 0 ? b + root : b - root;
                    var t1 = q / p6;
                    var t2 = q == 0 ? 0 : c / q;
                    var hi = t1 > t2 ? t1 : t2;
                    var lo = t1 > t2 ? t2 : t1;
                    if (p4 + hi * p5 >= 0) {
                        return hi;
                    }
                    return p4 + lo * p5 >= 0 ? lo : float.NaN;
                }
                default: {
                    var angle = MathF.Atan2(y - p1, x - p0) - p2;
                    var turn = 2 * MathF.PI;
                    angle -= MathF.Floor(angle / turn) * turn;
                    return angle / p3;
                }
            }
        }

        float Apply(float t) {
            switch (spread) {
                case Spread.Pad:
                    return t < 0 ? 0 : (t > 1 ? 1 : t);
                case Spread.Repeat:
                    return t - MathF.Floor(t);
                default: {
                    var m = t - MathF.Floor(t * 0.5f) * 2;
                    return m > 1 ? 2 - m : m;
                }
            }
        }

        static byte ToByte(float v) => v >= 255 ? (byte)255 : (v > 0 ? (byte)(v + 0.5f) : (byte)0);

        /// The pixel's color, premultiplied 8-bit, into r, g, b, a.
        public void Shade(float x, float y, out int r, out int g, out int b, out int a) {
            var t = Parameter(x, y);
            if (float.IsNaN(t)) {
                r = g = b = a = 0;
                return;
            }
            var s = Apply(t);
            var n = offsets.Length;
            float cr, cg, cb, ca;
            if (s <= offsets[0]) {
                (cr, cg, cb, ca) = (colors[0], colors[1], colors[2], colors[3]);
            } else if (s >= offsets[n - 1]) {
                var k = (n - 1) * 4;
                (cr, cg, cb, ca) = (colors[k], colors[k + 1], colors[k + 2], colors[k + 3]);
            } else {
                var i = 0;
                while (s >= offsets[i + 1]) {
                    i += 1;
                }
                var f = (s - offsets[i]) / (offsets[i + 1] - offsets[i]);
                var k = i * 4;
                cr = colors[k] + (colors[k + 4] - colors[k]) * f;
                cg = colors[k + 1] + (colors[k + 5] - colors[k + 1]) * f;
                cb = colors[k + 2] + (colors[k + 6] - colors[k + 2]) * f;
                ca = colors[k + 3] + (colors[k + 7] - colors[k + 3]) * f;
            }
            r = ToByte(cr * 255);
            g = ToByte(cg * 255);
            b = ToByte(cb * 255);
            a = ToByte(ca * 255);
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
            var shader = new Shader(s);
            for (var y = 0; y < height; y++) {
                Sweep(y, false);
                var rowStart = ((top + y) * Size + left) * 4;
                var py = top + y + 0.5f;
                var px = left + 0.5f;
                for (var x = 0; x < width; x++, px += 1) {
                    int c = coverage[x];
                    if (c == 0) {
                        continue;
                    }
                    shader.Shade(px, py, out var sr, out var sg, out var sb, out var sa);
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

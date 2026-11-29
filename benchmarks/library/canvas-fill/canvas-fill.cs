// 1500 paths filled on a canvas of 512 by 512: triangles, circles of four
// cubics, and five-pointed stars even-odd. .NET's own library has no
// anti-aliasing rasteriser off Windows (System.Drawing is Windows-only), so
// this is Sable.Drawing's algorithm written in C#: curves made lines to a
// fiftieth of a pixel, the exact area of each line accumulated in a buffer of
// the path's window, swept a row at a time, and composited source-over in
// premultiplied 8 bits.
[Benchmark("library/canvas-fill")]
static class LibraryCanvasFill {
    const int Size = 512;
    const float Kappa = 0.5522847498f;
    const float Tolerance = 0.02f;

    enum Verb { Move, Line, Cubic, Close }

    sealed class Shape {
        public readonly List<Verb> Verbs = new();
        public readonly List<(float X, float Y)> Points = new();
        public byte R, G, B, A;
        public bool EvenOdd;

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
        uint state = 7;
        float Next() {
            state = unchecked(state * 1103515245 + 12345);
            return (float)(state >> 8) / 16777216f;
        }
        var shapes = new List<Shape>();
        for (var i = 0; i < 1500; i++) {
            var x = Next() * 512;
            var y = Next() * 512;
            var size = 4 + Next() * 40;
            float r = Next(), g = Next(), b = Next(), a = 0.5f + Next() * 0.5f;
            var s = new Shape();
            switch (i % 3) {
                case 0:
                    s.Move(x, y);
                    s.Line(x + size, y + Next() * size);
                    s.Line(x + Next() * size, y + size);
                    s.Close();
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
                    break;
                }
                default:
                    s.Move(x, y - size);
                    s.Line(x + size * 0.588f, y + size * 0.809f);
                    s.Line(x - size * 0.951f, y - size * 0.309f);
                    s.Line(x + size * 0.951f, y - size * 0.309f);
                    s.Line(x - size * 0.588f, y + size * 0.809f);
                    s.Close();
                    s.EvenOdd = true;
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
            canvas.Fill(s);
        }
        long check = 0;
        var px = canvas.Pixels;
        for (var i = 0; i < Size * Size; i++) {
            check += px[i * 4] + 3 * px[i * 4 + 1] + 7 * px[i * 4 + 2];
        }
        return $"{check}";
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
                Sweep(y, s.EvenOdd);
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

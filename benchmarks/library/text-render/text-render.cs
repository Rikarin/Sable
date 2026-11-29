// 30 lines of 60 characters drawn on a canvas of 512 by 512, at 8 to 24
// pixels to the em, in the font FontSample makes (as the Sable side makes
// it). .NET has no cross-platform font rasteriser of its own
// (System.Drawing is Windows-only), so this is Sable.Drawing's algorithm in
// C#: each line shaped as SimpleShaper does (cmap, advances, kern pairs),
// its glyphs' outlines put in place as one path (support/dotnet/
// FontSample.cs), quadratics made lines to a fiftieth of a pixel, the exact
// area of each line accumulated in a buffer of the path's window, swept a
// row at a time and composited source-over in premultiplied 8 bits, as
// canvas-fill does.
[Benchmark("library/text-render")]
static class LibraryTextRender {
    const int Size = 512;
    const float Tolerance = 0.02f;

    public static Func<string> Setup() {
        var font = new FontSample.Font(FontSample.Make());
        var text = Lines();
        return () => Run(font, text);
    }

    static List<string> Lines() {
        uint state = 9;
        var lines = new List<string>();
        for (var i = 0; i < 30; i++) {
            var line = new System.Text.StringBuilder();
            for (var k = 0; k < 60; k++) {
                state = unchecked(state * 1103515245 + 12345);
                line.Append((char)(32 + (int)(state >> 16) % 95));
            }
            lines.Add(line.ToString());
        }
        return lines;
    }

    static List<(int, int)> Shape(FontSample.Font font, string text) {
        var glyphs = new List<(int Glyph, int Advance)>();
        foreach (var rune in text.EnumerateRunes()) {
            var g = font.Glyph(rune.Value);
            if (glyphs.Count > 0) {
                var (lastGlyph, lastAdvance) = glyphs[^1];
                glyphs[^1] = (lastGlyph, lastAdvance + font.Kerning(lastGlyph, g));
            }
            glyphs.Add((g, font.Advance(g)));
        }
        return glyphs;
    }

    static string Run(FontSample.Font font, List<string> text) {
        var canvas = new Canvas();
        for (var i = 0; i < text.Count; i++) {
            var size = (float)(8 + (i % 5) * 4);
            canvas.Fill(font.PathOf(Shape(font, text[i]), 2, 14 + i * 16, size));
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

        public void Fill(FontSample.Path s) {
            if (!Window(s)) {
                return;
            }
            var needed = (width + 2) * height;
            if (cells.Length < needed) {
                Array.Resize(ref cells, needed);
            }
            Walk(s);
            for (var y = 0; y < height; y++) {
                Sweep(y, false);
                var rowStart = ((top + y) * Size + left) * 4;
                for (var x = 0; x < width; x++) {
                    int c = coverage[x];
                    if (c == 0) {
                        continue;
                    }
                    var at = rowStart + x * 4;
                    if (c == 255) {
                        Pixels[at] = 0;
                        Pixels[at + 1] = 0;
                        Pixels[at + 2] = 0;
                        Pixels[at + 3] = 255;
                        continue;
                    }
                    var keep = 255 - c;
                    Pixels[at] = (byte)Math.Min(Div255(Pixels[at] * keep), 255);
                    Pixels[at + 1] = (byte)Math.Min(Div255(Pixels[at + 1] * keep), 255);
                    Pixels[at + 2] = (byte)Math.Min(Div255(Pixels[at + 2] * keep), 255);
                    Pixels[at + 3] = (byte)Math.Min(c + Div255(Pixels[at + 3] * keep), 255);
                }
            }
        }

        static int Div255(int x) {
            var y = x + 128;
            return (y + (y >> 8)) >> 8;
        }

        bool Window(FontSample.Path s) {
            if (s.Points.Count == 0) {
                return false;
            }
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

        void Walk(FontSample.Path s) {
            var at = 0;
            float lx = 0, ly = 0;
            var open = false;
            foreach (var verb in s.Verbs) {
                switch (verb) {
                    case FontSample.Verb.Move:
                        if (open) {
                            Line(firstX, firstY);
                        }
                        (lx, ly) = s.Points[at];
                        firstX = lastX = lx;
                        firstY = lastY = ly;
                        open = true;
                        at += 1;
                        break;
                    case FontSample.Verb.Line:
                        (lx, ly) = s.Points[at];
                        Line(lx, ly);
                        at += 1;
                        break;
                    case FontSample.Verb.Quad: {
                        var (cx, cy) = s.Points[at];
                        var (ex, ey) = s.Points[at + 1];
                        Quad(lx, ly, cx, cy, ex, ey);
                        lx = ex;
                        ly = ey;
                        at += 2;
                        break;
                    }
                    case FontSample.Verb.Close:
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

        void Quad(float p0x, float p0y, float cx, float cy, float p1x, float p1y) {
            var ddx = p0x - 2 * cx + p1x;
            var ddy = p0y - 2 * cy + p1y;
            var dd = MathF.Sqrt(ddx * ddx + ddy * ddy);
            var wanted = MathF.Sqrt(dd / (4 * Tolerance));
            var n = !(wanted >= 1) ? 1 : wanted >= 1000 ? 1000 : (int)MathF.Ceiling(wanted);
            var step = 1 / (float)n;
            for (var i = 1; i < n; i++) {
                var t = i * step;
                var u = 1 - t;
                Line(u * u * p0x + 2 * u * t * cx + t * t * p1x, u * u * p0y + 2 * u * t * cy + t * t * p1y);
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

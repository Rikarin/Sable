// An RGBA image of 1024 by 768 made 400 by 300 with Lanczos3 and with the
// bilinear filter, and one of 512 by 384 made twice as large with each, all
// premultiplied in linear light. .NET's own library has no resampler
// (System.Drawing is Windows-only, and ImageSharp, which #250 names, is a
// package), so this is Sable.Drawing's algorithm written in C#: per-column
// and per-row weight tables worked out once, the rows resampled four
// channels at a time (Vector4), then the columns a row of the result at a
// time (Vector<float>), sRGB decoded through a table of 256 and encoded
// through one of 4097 read between steps.
using System.Numerics;
using System.Runtime.InteropServices;

[Benchmark("library/resize")]
static class LibraryResize {
    sealed class Image {
        public readonly int Width, Height;
        public readonly byte[] Pixels;
        public Image(int width, int height) { Width = width; Height = height; Pixels = new byte[width * height * 4]; }
    }

    enum Filter { Bilinear, Lanczos3 }

    public static Func<string> Setup() {
        var large = Source(1024, 768);
        var small = Source(512, 384);
        return () => Run(large, small);
    }

    static Image Source(int width, int height) {
        uint state = 7;
        var img = new Image(width, height);
        var i = 0;
        for (var y = 0; y < height; y++) {
            for (var x = 0; x < width; x++) {
                state = unchecked(state * 1103515245 + 12345);
                var n = (int)((state >> 16) & 15);
                img.Pixels[i++] = (byte)((x * 255 / width + n) & 255);
                img.Pixels[i++] = (byte)((y * 255 / height + n) & 255);
                img.Pixels[i++] = (byte)(((x + y) & 127) + n);
                img.Pixels[i++] = (byte)(255 - (x & 63) - n);
            }
        }
        return img;
    }

    static string Run(Image large, Image small) {
        var outputs = new[] {
            Resize(large, 400, 300, Filter.Lanczos3),
            Resize(large, 400, 300, Filter.Bilinear),
            Resize(small, 1024, 768, Filter.Lanczos3),
            Resize(small, 1024, 768, Filter.Bilinear),
        };
        var check = "";
        foreach (var img in outputs) {
            long r = 0, g = 0, b = 0, a = 0;
            var p = img.Pixels;
            for (var i = 0; i < p.Length; i += 4) {
                r += p[i];
                g += p[i + 1];
                b += p[i + 2];
                a += p[i + 3];
            }
            long n = img.Width * img.Height;
            check += $"{(r * 10 + n / 2) / n} {(g * 10 + n / 2) / n} {(b * 10 + n / 2) / n} {(a * 10 + n / 2) / n} ";
        }
        return check;
    }

    static double Support(Filter f) => f == Filter.Bilinear ? 1 : 3;

    static double Sinc(double x) => x == 0 ? 1 : Math.Sin(Math.PI * x) / (Math.PI * x);

    static double Weight(Filter f, double x) {
        x = Math.Abs(x);
        return f == Filter.Bilinear ? (x < 1 ? 1 - x : 0) : (x < 3 ? Sinc(x) * Sinc(x / 3) : 0);
    }

    sealed class Weights {
        public int Taps;
        public int[] Starts = [];
        public float[] Values = [];
    }

    static Weights Resampling(int n, int m, Filter filter) {
        var scale = (double)n / m;
        var filterScale = scale > 1 ? scale : 1;
        var support = Support(filter) * filterScale;
        var taps = Math.Min((int)Math.Ceiling(support) * 2 + 1, n);
        var starts = new int[m];
        var values = new float[m * taps];
        var row = new double[taps];
        for (var i = 0; i < m; i++) {
            var center = (i + 0.5) * scale;
            var lo = Math.Max(0, (int)Math.Floor(center - support + 0.5));
            var hi = Math.Min(n, (int)Math.Floor(center + support + 0.5));
            if (hi - lo > taps) hi = lo + taps;
            var start = lo + taps > n ? n - taps : lo;
            starts[i] = start;
            Array.Clear(row);
            double total = 0;
            for (var j = lo; j < hi; j++) {
                var w = Weight(filter, (j - center + 0.5) / filterScale);
                row[j - start] = w;
                total += w;
            }
            for (var k = 0; k < taps; k++) values[i * taps + k] = (float)(row[k] / total);
        }
        return new Weights { Taps = taps, Starts = starts, Values = values };
    }

    static float Decode(float v) => v <= 0.04045f ? v / 12.92f : MathF.Pow((v + 0.055f) / 1.055f, 2.4f);

    static float Encode(float v) => v <= 0.0031308f ? v * 12.92f : 1.055f * MathF.Pow(v, 1 / 2.4f) - 0.055f;

    static Image Resize(Image src, int tw, int th, Filter filter) {
        int w = src.Width, h = src.Height;
        // Premultiplied linear light, four floats a pixel.
        var table = new float[256];
        for (var i = 0; i < 256; i++) table[i] = Decode(i / 255f);
        var work = new float[w * h * 4];
        var px = src.Pixels;
        for (var i = 0; i < w * h; i++) {
            var a = px[i * 4 + 3] / 255f;
            work[i * 4] = table[px[i * 4]] * a;
            work[i * 4 + 1] = table[px[i * 4 + 1]] * a;
            work[i * 4 + 2] = table[px[i * 4 + 2]] * a;
            work[i * 4 + 3] = a;
        }
        // The rows.
        var across = Resampling(w, tw, filter);
        var mid = new float[tw * h * 4];
        var source = MemoryMarshal.Cast<float, Vector4>(work);
        var middle = MemoryMarshal.Cast<float, Vector4>(mid);
        for (var y = 0; y < h; y++) {
            var baseIndex = y * w;
            for (var i = 0; i < tw; i++) {
                var s = baseIndex + across.Starts[i];
                var wb = i * across.Taps;
                var sum = Vector4.Zero;
                for (var k = 0; k < across.Taps; k++) sum += source[s + k] * across.Values[wb + k];
                middle[y * tw + i] = sum;
            }
        }
        // The columns, a row of the result at a time.
        var down = Resampling(h, th, filter);
        var n = tw * 4;
        var result = new float[th * n];
        var lanes = Vector<float>.Count;
        for (var y = 0; y < th; y++) {
            var to = y * n;
            for (var k = 0; k < down.Taps; k++) {
                var wt = down.Values[y * down.Taps + k];
                if (wt == 0) continue;
                var from = (down.Starts[y] + k) * n;
                var vw = new Vector<float>(wt);
                var j = 0;
                for (; j + lanes <= n; j += lanes) {
                    var acc = new Vector<float>(result, to + j) + vw * new Vector<float>(mid, from + j);
                    acc.CopyTo(result, to + j);
                }
                for (; j < n; j++) result[to + j] += wt * mid[from + j];
            }
        }
        // Back to straight sRGB bytes.
        var encode = new float[4098];
        for (var i = 0; i < 4097; i++) encode[i] = Encode(i / 4096f);
        encode[4097] = 1;
        var img = new Image(tw, th);
        var o = img.Pixels;
        var all = MemoryMarshal.Cast<float, Vector4>(result);
        for (var i = 0; i < tw * th; i++) {
            var v = Vector4.Clamp(all[i], Vector4.Zero, Vector4.One);
            var a = v.W;
            if (a > 0) {
                v = Vector4.Min(v / a, Vector4.One);
                v.W = a;
            } else {
                v = Vector4.Zero;
            }
            o[i * 4] = ToByte(Lookup(encode, v.X));
            o[i * 4 + 1] = ToByte(Lookup(encode, v.Y));
            o[i * 4 + 2] = ToByte(Lookup(encode, v.Z));
            o[i * 4 + 3] = ToByte(a);
        }
        return img;
    }

    static float Lookup(float[] encode, float c) {
        var t = c * 4096;
        var j = (int)t;
        var f = t - j;
        return encode[j] + (encode[j + 1] - encode[j]) * f;
    }

    static byte ToByte(float v) => (byte)(v * 255 + 0.5f);
}

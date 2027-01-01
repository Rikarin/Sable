// Port of mp3-decode.sb: .NET has no MP3 decoder of its own, so
// Sable.Audio's Mp3Decoder as it is, of what these frames need: MPEG-1's
// header and side information, the bit reservoir, the Huffman codes of four
// tables, requantizing, middle and side, alias reduction, and the filter
// bank's fast forms, four lanes of a Vector128 at a time.
using System.Buffers.Binary;
using System.Runtime.Intrinsics;

[Benchmark("library/mp3-decode", 762)]
[Benchmark("library/mp3-decode", 0)]
static class LibraryMp3Decode {
    // The trees of tables 13, 10, 7 and the quadruples' A: in a node's low 16
    // bits the child for a 0 bit, in its high 16 for a 1, a leaf negative.
    static readonly int[] Tree = [
        -65535, 16580610, 15728643, 13500420, 11206661, 9043974, 7143431, 5505032, 4325385, 3342346, 2424843,
        1900556, 1507341, 1310734, 1245199, -16777200, -15597551, -16646126, -16515327, -14614768, 1441813,
        -13566191, -12517599, 1835032, 1703961, -13500668, 1834787, -15270064, -14483693, 2228254, 2162719,
        -12517344, -13435131, -10420460, 2359331, -15335674, -14352574, 3014694, 2818087, 2687016, -16253072,
        2817843, -10354863, -16252884, 3014513, -8257664, 3211311, 3211045, -12320942, -7339982, -16122060,
        3866676, 3670069, 3604534, -6226153, -14221470, 3801145, -15139062, -12255405, 4194364, 4063293,
        -15990864, -15990721, -15073483, 4325312, -14155918, 5046339, 4718660, 4587589, -15859760, -1048505,
        -10223727, 4915273, -11272118, -6160586, -5177268, -14090366, 5439566, 5308495, -4128688, -14024905,
        5439302, -11141276, -15794208, 6291541, 6029398, 5832791, 5832463, -15007931, 5963866, -9175269,
        -14876782, 6226013, 6225693, -917551, -14745631, 6815841, 6619234, 6553699, -6095073, -8126678,
        6750310, -5046472, -12058764, 7077993, 7012458, -10092757, -7078058, -3997895, 8388718, 7929967,
        7602288, 7536753, -3014542, -8061140, -1900755, 7798901, 7798600, -12910685, -12844936, -7995546,
        8192122, -13762437, -4980612, -9896104, 8323198, -13631502, -11010187, 8781953, 8716418, 8650883,
        -12845133, -11927660, -2883645, 8913031, -5963971, -1900407, -8978614, 10485899, 9896076, 9568397,
        9437326, 9436990, -786585, 9568063, -6946997, 9765011, -3932012, -7930023, 9895756, -5898377,
        10289304, 10158233, 10158036, -6881446, 10288987, -8847481, -11730786, 10485611, -7733368, 10879137,
        10682530, -11599900, 10813604, -11534348, -4849815, 11141287, 11075752, -10682427, -9764954,
        -10616875, 12779692, 12058797, 11665582, 11534511, -10551323, -10551119, -6815755, 11862195,
        -9699148, -4784263, 11993270, -5767226, -6750342, 12386489, 12255418, -9568298, -3735364, -7667800,
        12583102, 12582780, -4653159, 12714177, -5636213, -7536742, 13172932, 12976325, -9502746, 13107399,
        -9437194, -8650825, 13435082, -2686773, 13434765, -6553671, -1572995, 14876879, 14483664, 14024913,
        13893842, -1572653, -2555960, 14024590, -458838, 14287063, 14221528, -3539057, -4522084, 14418139,
        -2490453, -3473507, 14680286, 14679934, -8388617, 14811361, -6357015, -6291463, 15335652, 15270117,
        15204582, -2490137, -4456532, -327763, -5308438, 15597803, 15532268, -4390965, -2359377, -1376017,
        -3342403, 16384241, 16187634, 16056563, 16056254, -4194309, -1310474, -3276836, 16318712, -196658,
        -2228273, 16515323, -2162707, -2097155, -1113858, -65554, -65280, 20775169, 20513026, 19661059,
        18809092, 18219269, 17826054, 17629447, 17498376, 17432841, -6750328, -5701751, -4718324, -6684790,
        17760526, -5636213, -3604582, 18153745, 18022674, -4587636, -6553324, -5505110, -7471144, 18612503,
        18481432, -7405287, -458853, 18612125, -3473478, -1572579, 18808825, -4456532, 19398944, 19071265,
        19070862, -2490423, 19267876, -1441499, -5373990, 19398574, -4390965, 19530025, -6357015, 19660703,
        -5242886, 20316461, 20119854, 20054319, 19988784, -4325413, -262196, -4259861, 20250932, -2293825,
        -196659, 20447543, -3211284, -2228273, -1179334, 20709691, -2162707, -2097155, -1048578, -65217,
        23068992, 22872385, 22348098, 22085955, 21758276, 21627205, 21561670, 21496135, -4522070, -5439573,
        -4456502, -1441461, -5373990, 21954893, 21954478, -3407878, 22085551, -3342404, 22282578, -1375917,
        -4325413, -4194370, 22741334, 22675799, 22610264, -2293765, -196659, -3211284, -1244836, -2228273,
        -1179298, 23068638, -2097155, -1048578, -65182, 23920995, 23724388, 23593317, 23527782, -983052,
        -917518, -654999, -327688, 23855467, -196615, -786443, 24052078, -65539, -524293,
    ];

    static readonly int[] LongBands = [0, 4, 8, 12, 16, 20, 24, 30, 36, 44, 52, 62, 74, 90, 110, 134, 162, 196, 238, 288, 342, 418, 576];

    // The synthesis window D, in units of 2^-16.
    static readonly int[] Window = [
        0, -1, -1, -1, -1, -1, -1, -2, -2, -2, -2, -3, -3, -4, -4, -5, -5, -6, -7, -7, -8, -9, -10, -11, -13,
        -14, -16, -17, -19, -21, -24, -26, -29, -31, -35, -38, -41, -45, -49, -53, -58, -63, -68, -73, -79,
        -85, -91, -97, -104, -111, -117, -125, -132, -139, -147, -154, -161, -169, -176, -183, -190, -196,
        -202, -208, 213, 218, 222, 225, 227, 228, 228, 227, 224, 221, 215, 208, 200, 189, 177, 163, 146, 127,
        106, 83, 57, 29, -2, -36, -72, -111, -153, -197, -244, -294, -347, -401, -459, -519, -581, -645,
        -711, -779, -848, -919, -991, -1064, -1137, -1210, -1283, -1356, -1428, -1498, -1567, -1634, -1698,
        -1759, -1817, -1870, -1919, -1962, -2001, -2032, -2057, -2075, -2085, -2087, -2080, -2063, 2037,
        2000, 1952, 1893, 1822, 1739, 1644, 1535, 1414, 1280, 1131, 970, 794, 605, 402, 185, -45, -288, -545,
        -814, -1095, -1388, -1692, -2006, -2330, -2663, -3004, -3351, -3705, -4063, -4425, -4788, -5153,
        -5517, -5879, -6237, -6589, -6935, -7271, -7597, -7910, -8209, -8491, -8755, -8998, -9219, -9416,
        -9585, -9727, -9838, -9916, -9959, -9966, -9935, -9863, -9750, -9592, -9389, -9139, -8840, -8492,
        -8092, -7640, -7134, 6574, 5959, 5288, 4561, 3776, 2935, 2037, 1082, 70, -998, -2122, -3300, -4533,
        -5818, -7154, -8540, -9975, -11455, -12980, -14548, -16155, -17799, -19478, -21189, -22929, -24694,
        -26482, -28289, -30112, -31947, -33791, -35640, -37489, -39336, -41176, -43006, -44821, -46617,
        -48390, -50137, -51853, -53534, -55178, -56778, -58333, -59838, -61289, -62684, -64019, -65290,
        -66494, -67629, -68692, -69679, -70590, -71420, -72169, -72835, -73415, -73908, -74313, -74630,
        -74856, -74992, 75038, 74992, 74856, 74630, 74313, 73908, 73415, 72835, 72169, 71420, 70590, 69679,
        68692, 67629, 66494, 65290, 64019, 62684, 61289, 59838, 58333, 56778, 55178, 53534, 51853, 50137,
        48390, 46617, 44821, 43006, 41176, 39336, 37489, 35640, 33791, 31947, 30112, 28289, 26482, 24694,
        22929, 21189, 19478, 17799, 16155, 14548, 12980, 11455, 9975, 8540, 7154, 5818, 4533, 3300, 2122,
        998, -70, -1082, -2037, -2935, -3776, -4561, -5288, -5959, 6574, 7134, 7640, 8092, 8492, 8840, 9139,
        9389, 9592, 9750, 9863, 9935, 9966, 9959, 9916, 9838, 9727, 9585, 9416, 9219, 8998, 8755, 8491, 8209,
        7910, 7597, 7271, 6935, 6589, 6237, 5879, 5517, 5153, 4788, 4425, 4063, 3705, 3351, 3004, 2663, 2330,
        2006, 1692, 1388, 1095, 814, 545, 288, 45, -185, -402, -605, -794, -970, -1131, -1280, -1414, -1535,
        -1644, -1739, -1822, -1893, -1952, -2000, 2037, 2063, 2080, 2087, 2085, 2075, 2057, 2032, 2001, 1962,
        1919, 1870, 1817, 1759, 1698, 1634, 1567, 1498, 1428, 1356, 1283, 1210, 1137, 1064, 991, 919, 848,
        779, 711, 645, 581, 519, 459, 401, 347, 294, 244, 197, 153, 111, 72, 36, 2, -29, -57, -83, -106,
        -127, -146, -163, -177, -189, -200, -208, -215, -221, -224, -227, -228, -228, -227, -225, -222, -218,
        213, 208, 202, 196, 190, 183, 176, 169, 161, 154, 147, 139, 132, 125, 117, 111, 104, 97, 91, 85, 79,
        73, 68, 63, 58, 53, 49, 45, 41, 38, 35, 31, 29, 26, 24, 21, 19, 17, 16, 14, 13, 11, 10, 9, 8, 7, 7,
        6, 5, 5, 4, 4, 3, 3, 2, 2, 2, 2, 1, 1, 1, 1, 1, 1,
    ];

    static int Root(int table) => table switch { 13 => 0, 10 => 255, 7 => 318, _ => 353 };

    struct Granule {
        public int Length, BigValues, Gain, Table0, Table1, Table2, Region0, Region1, Step;
    }

    ref struct BitReader(ReadOnlySpan<byte> bytes, int at) {
        readonly ReadOnlySpan<byte> bytes = bytes;
        public int At = at;

        public readonly ulong Peek() {
            var first = At >> 3;
            if (first + 8 <= bytes.Length) {
                return BinaryPrimitives.ReadUInt64BigEndian(bytes[first..]) << (At & 7);
            }

            ulong word = 0;
            for (var i = 0; i < 8; i++) {
                word = word << 8 | (first + i < bytes.Length ? bytes[first + i] : 0UL);
            }

            return word << (At & 7);
        }

        public int Read(int count) {
            if (count == 0) {
                return 0;
            }

            if (At + count > bytes.Length * 8) {
                throw new InvalidDataException();
            }

            var value = (int)(Peek() >> (64 - count));
            At += count;
            return value;
        }

        public int Huffman(int table) {
            var word = Peek();
            var node = Root(table);
            var used = 0;
            while (true) {
                var children = Tree[node];
                var next = (word >> (63 - used) & 1) == 0 ? (short)children : children >> 16;
                used++;
                if (next < 0) {
                    At += used;
                    return -1 - next;
                }

                node = next;
            }
        }
    }

    sealed class Decoder {
        byte[] reservoir = new byte[4096];
        int held;
        readonly Granule[] granules = new Granule[4];
        readonly int[] quantized = new int[1152];
        readonly float[] spectrum = new float[1152];
        readonly int[] spectrumEnd = new int[2];
        readonly float[] overlap = new float[1152];
        readonly float[] hybrid = new float[32 * 20];
        readonly float[] sets = new float[2 * 32 * 36];
        readonly float[] power = new float[8207];
        readonly float[] quarters = new float[436];
        readonly float[] halves = new float[31];
        readonly float[] windows = new float[36];
        readonly float[] taps = new float[512];
        static readonly float[] Cs = [0.857492925712f, 0.881741997318f, 0.949628649103f, 0.983314592492f, 0.995517816065f, 0.999160558175f, 0.999899195243f, 0.999993155067f];
        static readonly float[] Ca = [-0.5144957554270f, -0.4717319685650f, -0.3133774542040f, -0.1819131996110f, -0.0945741925262f, -0.0409655828852f, -0.0141985685725f, -0.0036999746738f];
        static readonly float[] BeforeRe = [0.9990482215818578f, 0.9762960071199334f, 0.9238795325112867f, 0.8433914458128857f, 0.737277336810124f, 0.6087614290087207f, 0.4617486132350339f, 0.3007057995042731f, 0.13052619222005157f];
        static readonly float[] BeforeIm = [-0.043619387365336f, -0.21643961393810288f, -0.3826834323650898f, -0.5372996083468239f, -0.6755902076156602f, -0.7933533402912352f, -0.8870108331782217f, -0.9537169507482269f, -0.9914448613738104f];
        static readonly float[] AfterRe = [1f, 0.984807753012208f, 0.9396926207859084f, 0.8660254037844387f, 0.766044443118978f, 0.6427876096865394f, 0.5f, 0.3420201433256688f, 0.17364817766693041f];
        static readonly float[] AfterIm = [0f, -0.17364817766693033f, -0.3420201433256687f, -0.49999999999999994f, -0.6427876096865393f, -0.766044443118978f, -0.8660254037844386f, -0.9396926207859083f, -0.984807753012208f];

        public Decoder() {
            for (var i = 0; i < power.Length; i++) {
                power[i] = (float)Math.Pow(i, 4.0 / 3.0);
            }

            for (var i = 0; i < quarters.Length; i++) {
                quarters[i] = (float)Math.Pow(2, 0.25 * (i - 390));
            }

            var at = 0;
            for (var n = 32; n > 1; n /= 2) {
                for (var k = 0; k < n / 2; k++) {
                    halves[at++] = (float)((n == 2 ? 1 : 2) * Math.Cos((2 * k + 1) * Math.PI / (2 * n)));
                }
            }

            for (var i = 0; i < 36; i++) {
                windows[i] = (float)Math.Sin(Math.PI / 36 * (i + 0.5));
            }

            for (var j = 0; j < 32; j++) {
                for (var m = 0; m < 8; m++) {
                    var even = Window[j + 64 * m] / 65536f;
                    taps[j * 16 + m] = j == 16 ? 0 : j < 16 ? even : -even;
                    taps[j * 16 + 8 + m] = -(Window[j + 64 * m + 32] / 65536f);
                }
            }
        }

        public void Reset() {
            held = 0;
            Array.Clear(overlap);
            Array.Clear(sets);
        }

        public int Decode(ReadOnlySpan<byte> frame, Span<float> samples) {
            if (frame[0] != 0xFF || frame[1] != 0xFB || frame.Length < 417) {
                throw new InvalidDataException();
            }

            var bits = new BitReader(frame, 32);
            var begin = bits.Read(9);
            bits.Read(3 + 8);
            for (var g = 0; g < 4; g++) {
                ref var granule = ref granules[g];
                granule.Length = bits.Read(12);
                granule.BigValues = bits.Read(9);
                granule.Gain = bits.Read(8);
                if (bits.Read(4) != 0 || bits.Read(1) != 0) {
                    throw new InvalidDataException();
                }

                granule.Table0 = bits.Read(5);
                granule.Table1 = bits.Read(5);
                granule.Table2 = bits.Read(5);
                granule.Region0 = bits.Read(4);
                granule.Region1 = bits.Read(3);
                bits.Read(1);
                granule.Step = bits.Read(1) == 1 ? 4 : 2;
                bits.Read(1);
            }

            var own = frame[36..];
            samples[..2304].Clear();
            var start = held - begin;
            own.CopyTo(reservoir.AsSpan(held));
            held += own.Length;
            reservoir.AsSpan(held, 8).Clear();
            var main = new BitReader(reservoir.AsSpan(0, held + 8), start * 8);
            for (var gr = 0; gr < 2; gr++) {
                for (var ch = 0; ch < 2; ch++) {
                    ref var granule = ref granules[gr * 2 + ch];
                    var end = main.At + granule.Length;
                    if (end > held * 8) {
                        throw new InvalidDataException();
                    }

                    ReadLines(ref main, granule, ch, end);
                    main.At = end;
                    Requantize(granule, ch);
                }

                for (var i = 0; i < 576; i++) {
                    var l = spectrum[i];
                    var r = spectrum[576 + i];
                    spectrum[i] = (l + r) * 0.70710678118654752f;
                    spectrum[576 + i] = (l - r) * 0.70710678118654752f;
                }

                spectrumEnd[0] = spectrumEnd[1] = Math.Max(spectrumEnd[0], spectrumEnd[1]);
                for (var ch = 0; ch < 2; ch++) {
                    Antialias(ch);
                    Synthesize(ch, samples[(gr * 1152 + ch)..]);
                }
            }

            if (held > 1024) {
                reservoir.AsSpan(held - 511, 511).CopyTo(reservoir);
                held = 511;
            }

            return 1152;
        }

        void ReadLines(ref BitReader bits, in Granule g, int ch, int end) {
            var lines = quantized.AsSpan(ch * 576, 576);
            var region1 = LongBands[Math.Min(g.Region0 + 1, 22)];
            var region2 = LongBands[Math.Min(g.Region0 + g.Region1 + 2, 22)];
            var i = 0;
            while (i < g.BigValues * 2) {
                var value = bits.Huffman(i < region1 ? g.Table0 : i < region2 ? g.Table1 : g.Table2);
                var x = value >> 4;
                var y = value & 15;
                if (x != 0 && bits.Read(1) == 1) {
                    x = -x;
                }

                if (y != 0 && bits.Read(1) == 1) {
                    y = -y;
                }

                if (bits.At > end) {
                    break;
                }

                lines[i] = x;
                lines[i + 1] = y;
                i += 2;
            }

            while (bits.At < end && i < 576) {
                var value = bits.Huffman(32);
                for (var j = 0; j < 4; j++) {
                    var v = value >> (3 - j) & 1;
                    if (v != 0 && bits.Read(1) == 1) {
                        v = -v;
                    }

                    if (i + j < 576) {
                        lines[i + j] = v;
                    }
                }

                if (bits.At > end) {
                    break;
                }

                i += 4;
            }

            var last = Math.Min(i, 576);
            lines[last..].Clear();
            spectrumEnd[ch] = last;
        }

        void Requantize(in Granule g, int ch) {
            var into = ch * 576;
            for (var b = 0; b < 22; b++) {
                var factor = quarters[g.Gain - 210 + 390];
                for (var i = LongBands[b]; i < LongBands[b + 1]; i++) {
                    var q = quantized[into + i];
                    spectrum[into + i] = (q == 0 ? 0 : q < 0 ? -power[-q] : power[q]) * factor;
                }
            }
        }

        void Antialias(int ch) {
            var into = ch * 576;
            var limit = Math.Min((spectrumEnd[ch] + 17) / 18, 31);
            for (var sb = 0; sb < limit; sb++) {
                for (var i = 0; i < 8; i++) {
                    var up = into + sb * 18 + 17 - i;
                    var down = into + (sb + 1) * 18 + i;
                    var bu = spectrum[up];
                    var bd = spectrum[down];
                    spectrum[up] = bu * Cs[i] - bd * Ca[i];
                    spectrum[down] = bd * Cs[i] + bu * Ca[i];
                }
            }

            spectrumEnd[ch] = Math.Min(spectrumEnd[ch] + 18, 576);
        }

        static Vector128<float> Load(float[] from, int at) => Vector128.Create(from.AsSpan(at));

        void Put(Vector128<float> v, int sb, int i) {
            var at = sb * 20 + i;
            var odd = (i & 1) == 1;
            hybrid[at] = v[0];
            hybrid[at + 20] = odd ? -v[1] : v[1];
            hybrid[at + 40] = v[2];
            hybrid[at + 60] = odd ? -v[3] : v[3];
        }

        void Finish(Vector128<float> now, Vector128<float> next, int sb, int i, int over) {
            Put(now + Load(overlap, over + i * 4), sb, i);
            next.CopyTo(overlap, over + i * 4);
        }

        void Synthesize(int ch, Span<float> samples) {
            Span<Vector128<float>> y = stackalloc Vector128<float>[18];
            for (var sb = 0; sb < 32; sb += 4) {
                var over = ch * 576 + sb * 18;
                if (sb * 18 >= spectrumEnd[ch]) {
                    for (var i = 0; i < 18; i++) {
                        Put(Load(overlap, over + i * 4), sb, i);
                        Vector128<float>.Zero.CopyTo(overlap, over + i * 4);
                    }

                    continue;
                }

                LongBlocks(spectrum.AsSpan(ch * 576 + sb * 18, 72), y);
                for (var i = 0; i < 9; i++) {
                    Finish(y[9 + i] * windows[i], y[8 - i] * -windows[18 + i], sb, i, over);
                    Finish(y[17 - i] * -windows[9 + i], y[i] * -windows[27 + i], sb, 9 + i, over);
                }
            }

            Transform(ch);
            WindowSets(ch, samples);
        }

        static void LongBlocks(ReadOnlySpan<float> lines, Span<Vector128<float>> y) {
            Span<Vector128<float>> x = stackalloc Vector128<float>[18];
            Span<Vector128<float>> re = stackalloc Vector128<float>[9];
            Span<Vector128<float>> im = stackalloc Vector128<float>[9];
            for (var m = 0; m < 18; m++) {
                x[m] = Vector128.Create(lines[m], lines[18 + m], lines[36 + m], lines[54 + m]);
            }

            for (var n = 0; n < 9; n++) {
                var a = x[2 * n];
                var b = x[17 - 2 * n];
                re[n] = a * BeforeRe[n] - b * BeforeIm[n];
                im[n] = a * BeforeIm[n] + b * BeforeRe[n];
            }

            for (var j = 0; j < 3; j++) {
                Third(re, im, j, j + 3, j + 6);
            }

            Turn(re, im, 4, 0.766044443118978f, -0.6427876096865393f);
            Turn(re, im, 7, 0.17364817766693041f, -0.984807753012208f);
            Turn(re, im, 5, 0.17364817766693041f, -0.984807753012208f);
            Turn(re, im, 8, -0.9396926207859083f, -0.3420201433256689f);
            for (var j = 0; j < 3; j++) {
                Third(re, im, j * 3, j * 3 + 1, j * 3 + 2);
            }

            for (var k = 0; k < 9; k++) {
                var at = k / 3 + k % 3 * 3;
                y[2 * k] = re[at] * AfterRe[k] - im[at] * AfterIm[k];
                y[17 - 2 * k] = -(re[at] * AfterIm[k] + im[at] * AfterRe[k]);
            }
        }

        static void Third(Span<Vector128<float>> re, Span<Vector128<float>> im, int a, int b, int c) {
            const float Sine = 0.8660254037844386f;
            var sumRe = re[b] + re[c];
            var sumIm = im[b] + im[c];
            var turnRe = (im[b] - im[c]) * Sine;
            var turnIm = (re[c] - re[b]) * Sine;
            var midRe = re[a] - sumRe * 0.5f;
            var midIm = im[a] - sumIm * 0.5f;
            re[a] += sumRe;
            im[a] += sumIm;
            re[b] = midRe + turnRe;
            im[b] = midIm + turnIm;
            re[c] = midRe - turnRe;
            im[c] = midIm - turnIm;
        }

        static void Turn(Span<Vector128<float>> re, Span<Vector128<float>> im, int at, float c, float s) {
            var a = re[at];
            var b = im[at];
            re[at] = a * c - b * s;
            im[at] = a * s + b * c;
        }

        void Transform(int ch) {
            var rows = ch * 32 * 36;
            for (var row = 0; row < 32; row++) {
                sets.AsSpan(rows + row * 36 + 18, 15).CopyTo(sets.AsSpan(rows + row * 36));
            }

            Span<Vector128<float>> a = stackalloc Vector128<float>[32];
            Span<Vector128<float>> b = stackalloc Vector128<float>[32];
            for (var t = 0; t < 18; t += 4) {
                for (var k = 0; k < 32; k++) {
                    a[k] = Load(hybrid, k * 20 + t);
                }

                Halve(a, b, 32, 0);
                Halve(b, a, 16, 16);
                Halve(a, b, 8, 24);
                Halve(b, a, 4, 28);
                Halve(a, b, 2, 30);
                Join(b, a, 4);
                Join(a, b, 8);
                Join(b, a, 16);
                Join(a, b, 32);
                for (var n = 0; n < 32; n++) {
                    b[n].CopyTo(sets, rows + n * 36 + 15 + t);
                }
            }
        }

        void Halve(Span<Vector128<float>> from, Span<Vector128<float>> to, int n, int at) {
            for (var start = 0; start < 32; start += n) {
                for (var k = 0; k < n / 2; k++) {
                    var a = from[start + k];
                    var b = from[start + n - 1 - k];
                    to[start + k] = a + b;
                    to[start + n / 2 + k] = (a - b) * halves[at + k];
                }
            }
        }

        static void Join(Span<Vector128<float>> from, Span<Vector128<float>> to, int n) {
            for (var start = 0; start < 32; start += n) {
                var odd = from[start + n / 2] * 0.5f;
                to[start] = from[start];
                to[start + 1] = odd;
                for (var k = 1; k < n / 2; k++) {
                    odd = from[start + n / 2 + k] - odd;
                    to[start + 2 * k] = from[start + k];
                    to[start + 2 * k + 1] = odd;
                }
            }
        }

        void WindowSets(int ch, Span<float> samples) {
            var rows = ch * 32 * 36;
            var most = Vector128.Create(1f);
            for (var j = 0; j < 32; j++) {
                var even = rows + (j < 16 ? 16 + j : j == 16 ? 0 : 48 - j) * 36 + 15;
                var odd = rows + (j <= 16 ? 16 - j : j - 16) * 36 + 14;
                var at = j * 2;
                for (var t = 0; t < 18; t += 4) {
                    var sum = Vector128<float>.Zero;
                    for (var m = 0; m < 8; m++) {
                        sum += Load(sets, even + t - 2 * m) * taps[j * 16 + m];
                        sum += Load(sets, odd + t - 2 * m) * taps[j * 16 + 8 + m];
                    }

                    sum = Vector128.Min(Vector128.Max(sum, -most), most);
                    samples[at] = sum[0];
                    samples[at + 64] = sum[1];
                    if (t < 16) {
                        samples[at + 128] = sum[2];
                        samples[at + 192] = sum[3];
                    }

                    at += 256;
                }
            }
        }
    }

    static byte[] Frame(ref ulong seed, int granuleBits) {
        var bytes = new byte[417];
        var count = 0;
        void Write(long value, int width) {
            for (var i = width - 1; i >= 0; i--) {
                if ((value >> i & 1) == 1) {
                    bytes[count / 8] |= (byte)(0x80 >> (count % 8));
                }

                count++;
            }
        }

        Write(0xFFFB_9060, 32);
        Write(0, 20);
        for (var g = 0; g < 4; g++) {
            Write(granuleBits, 12);
            Write(granuleBits == 0 ? 0 : 90, 9);
            Write(168, 8);
            Write(0, 5);
            Write(13, 5);
            Write(10, 5);
            Write(7, 5);
            Write(5, 4);
            Write(5, 3);
            Write(0, 3);
        }

        for (var i = 0; i < granuleBits * 4; i++) {
            seed = unchecked(seed * 6364136223846793005 + 1442695040888963407);
            Write((long)(seed >> 63), 1);
        }

        return bytes;
    }

    public static Func<string> Setup(int granuleBits) {
        ulong seed = 1;
        var frames = new byte[100][];
        for (var i = 0; i < frames.Length; i++) {
            frames[i] = Frame(ref seed, granuleBits);
        }

        var decoder = new Decoder();
        var samples = new float[2304];
        return () => {
            decoder.Reset();
            var total = 0.0;
            foreach (var frame in frames) {
                decoder.Decode(frame, samples);
                foreach (var s in samples) {
                    total += Math.Abs(s);
                }
            }

            return $"{(long)Math.Round(total * 10, MidpointRounding.AwayFromZero)}";
        };
    }
}

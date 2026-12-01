// Port of text-linebreaks.sb. .NET has no line breaking (UAX #14) a program
// can call, so this is Sable.Text's LineBreaks.sb in C#, over UTF-16 code
// points: the same classes, staged as .NET stages its own (a block index and
// blocks of 128, made once from runs that tools/unicode-tables.py writes
// below), the same rules, read as the text is with a window of five units
// and nothing allocated, and checked for overflow as Sable's are. An
// opportunity is where Sable's is, in UTF-8 bytes, counted as it reads.
[Benchmark("library/text-linebreaks")]
static class LibraryTextLinebreaks {
    const string Sentences = "Typography is the craft of arranging type to make written language legible, readable and appealing. "
        + "Типографика - это искусство оформления текста, его набора и вёрстки. "
        + "Η τυπογραφία είναι η τέχνη της διάταξης των γραμμάτων στη σελίδα. "
        + "Kerning, ligatures and the shapes of AVAWAY are the shaper's work; where a line ends is the wrapper's. ";

    public static Func<string> Setup() {
        checked {
            LineBreaks.Load();
            var text = string.Concat(Enumerable.Repeat(Sentences, 20));
            return () => Run(text);
        }
    }

    static string Run(string text) {
        checked {
            long count = 0, mandatory = 0, offsets = 0;
            var iterator = new LineBreaks.Iterator(text);
            while (iterator.Next(out var offset, out var isMandatory)) {
                count++;
                offsets += offset;
                if (isMandatory) mandatory++;
            }
            return $"{count} {mandatory} {offsets}";
        }
    }

    static class LineBreaks {
        // Line_Break as LineBreaks.sb's classes.
        public const int AL = 0, BK = 1, CR = 2, LF = 3, NL = 4, CM = 5, ZWJ = 6, WJ = 7, ZW = 8, GL = 9, SP = 10,
            B2 = 11, BA = 12, BB = 13, HY = 14, CB = 15, CL = 16, CP = 17, EX = 18, IN = 19, NS = 20, OP = 21,
            QU = 22, QUPi = 23, QUPf = 24, IS = 25, NU = 26, PO = 27, PR = 28, SY = 29, EB = 30, EM = 31, H2 = 32,
            H3 = 33, HL = 34, ID = 35, JL = 36, JV = 37, JT = 38, RI = 39, AK = 40, AP = 41, AS = 42, VF = 43, VI = 44;

        // A unit: its class, these flags, and its UTF-8 offset shifted by Shift; None for sot and eot.
        const long EastAsian = 64, Pictographic = 128, Joined = 256, DottedCircle = 512, Hyphen = 1024;
        const int Shift = 11;
        const long None = -1;

        static ushort[] index = [];
        static byte[] blocks = [];

        // The class runs, staged: an index of blocks of 128 code points, each block kept once.
        public static void Load() {
            checked {
                if (index.Length != 0) return;
                var values = new byte[0x110000];
                var records = ClassRuns.Length / 7;
                for (var r = 0; r < records; r++) {
                    var start = Number(ClassRuns, r * 7, 5);
                    var end = r + 1 < records ? Number(ClassRuns, (r + 1) * 7, 5) : 0x110000;
                    var value = (byte)Number(ClassRuns, r * 7 + 5, 2);
                    for (var c = start; c < end; c++) values[c] = value;
                }
                var found = new Dictionary<string, int>();
                var list = new List<byte>();
                index = new ushort[0x110000 >> 7];
                for (var b = 0; b < index.Length; b++) {
                    var key = Convert.ToBase64String(values, b << 7, 128);
                    if (!found.TryGetValue(key, out var at)) {
                        at = found.Count;
                        found[key] = at;
                        list.AddRange(new ArraySegment<byte>(values, b << 7, 128));
                    }
                    index[b] = (ushort)at;
                }
                blocks = list.ToArray();
            }
        }

        static int Number(string text, int at, int width) {
            checked {
                var value = 0;
                for (var i = 0; i < width; i++) value = value * 32 + (text[at + i] - '0');
                return value;
            }
        }

        static int ValueOf(int code) => blocks[index[code >> 7] << 7 | code & 127];

        static int Kind(long unit) => unit < 0 ? -1 : (int)(unit & 63);

        static bool Has(long unit, long flag) => unit >= 0 && (unit & flag) != 0;

        static bool IsQuote(int kind) => kind == QU || kind == QUPi || kind == QUPf;

        static bool IsSyllableBase(long unit) {
            var kind = Kind(unit);
            return kind == AK || kind == AS || kind == AL && Has(unit, DottedCircle);
        }

        public struct Iterator(string text) {
            readonly string text = text;
            int at;
            int utf8;
            int pendingCode = -1, pendingValue, pendingOffset;
            long beforeLast = None, last = None, current = None, following = None, afterFollowing = None;
            long spaced = None, beforeSpaced = None;
            int regionalRun;
            bool inNumber, wasInNumber, started, finished;

            public bool Next(out int offset, out bool mandatory) {
                checked {
                    offset = 0;
                    mandatory = false;
                    if (finished) return false;
                    if (!started) {
                        started = true;
                        current = ReadUnit();
                        following = ReadUnit();
                        afterFollowing = ReadUnit();
                        if (current == None) {
                            finished = true;
                            return false;
                        }
                    }
                    while (true) {
                        Advance();
                        if (current == None) {
                            finished = true;
                            var kind = Kind(last);
                            offset = utf8;
                            mandatory = kind == BK || kind == CR || kind == LF || kind == NL;
                            return true;
                        }
                        var decision = Decide();
                        if (decision != 0) {
                            offset = (int)(current >> Shift);
                            mandatory = decision < 0;
                            return true;
                        }
                    }
                }
            }

            void Advance() {
                checked {
                    var kind = Kind(current);
                    if (kind != SP) {
                        beforeSpaced = last;
                        spaced = current;
                    }
                    regionalRun = kind == RI ? regionalRun + 1 : 0;
                    wasInNumber = inNumber;
                    if (kind == NU) inNumber = true;
                    else if (kind != SY && kind != IS) inNumber = false;
                    beforeLast = last;
                    last = current;
                    current = following;
                    following = afterFollowing;
                    afterFollowing = ReadUnit();
                }
            }

            // The next scalar: its code, and the UTF-8 offset moved past it.
            int ReadScalar() {
                checked {
                    int code = text[at];
                    if (char.IsHighSurrogate(text[at])) {
                        code = char.ConvertToUtf32(text[at], text[at + 1]);
                        at += 2;
                    } else {
                        at++;
                    }
                    utf8 += code < 0x80 ? 1 : code < 0x800 ? 2 : code < 0x10000 ? 3 : 4;
                    return code;
                }
            }

            long ReadUnit() {
                checked {
                    var code = pendingCode;
                    var value = pendingValue;
                    var offset = pendingOffset;
                    if (code < 0) {
                        if (at >= text.Length) return None;
                        offset = utf8;
                        code = ReadScalar();
                        value = ValueOf(code);
                    }
                    pendingCode = -1;
                    var kind = value & 63;
                    var attaches = kind == CM || kind == ZWJ;
                    var baseKind = attaches ? AL : kind; // LB10
                    long unit = baseKind + (value & (EastAsian + Pictographic));
                    if (kind == ZWJ) unit += Joined;
                    if (code == 0x25CC) unit += DottedCircle;
                    else if (code == 0x2010) unit += Hyphen;
                    var takesMarks = baseKind != BK && baseKind != CR && baseKind != LF && baseKind != NL
                        && baseKind != SP && baseKind != ZW;
                    while (at < text.Length) {
                        var nextOffset = utf8;
                        var next = ReadScalar();
                        var nextValue = ValueOf(next);
                        kind = nextValue & 63;
                        if (!takesMarks || kind != CM && kind != ZWJ) {
                            pendingCode = next;
                            pendingValue = nextValue;
                            pendingOffset = nextOffset;
                            break;
                        }
                        // LB9: the unit takes the mark.
                        if ((unit & Joined) != 0) unit -= Joined;
                        if (kind == ZWJ) unit += Joined;
                    }
                    return unit + ((long)offset << Shift);
                }
            }

            readonly int Decide() {
                var a = Kind(last);
                var b = Kind(current);
                // Within a word: no rule before LB28 breaks there, and LB28 does not.
                if ((a == AL || a == HL) && (b == AL || b == HL)) return 0;
                if (a == BK) return -1; // LB4
                if (a == CR && b == LF) return 0; // LB5
                if (a == CR || a == LF || a == NL) return -1; // LB5
                if (b == BK || b == CR || b == LF || b == NL) return 0; // LB6
                if (b == SP || b == ZW) return 0; // LB7
                var spacedFrom = Kind(spaced);
                if (spacedFrom == ZW) return 1; // LB8
                if (Has(last, Joined)) return 0; // LB8a
                if (a == WJ || b == WJ) return 0; // LB11
                if (a == GL) return 0; // LB12
                if (b == GL && a != SP && a != BA && a != HY) return 0; // LB12a
                if (b == CL || b == CP || b == EX || b == SY) return 0; // LB13
                if (spacedFrom == OP) return 0; // LB14
                if (spacedFrom == QUPi) {
                    // LB15a
                    var opener = Kind(beforeSpaced);
                    if (opener == -1 || opener == BK || opener == CR || opener == LF || opener == NL || opener == OP
                        || IsQuote(opener) || opener == GL || opener == SP || opener == ZW) {
                        return 0;
                    }
                }
                var next = Kind(following);
                if (b == QUPf) {
                    // LB15b
                    if (next == -1 || next == SP || next == GL || next == WJ || next == CL || IsQuote(next) || next == CP
                        || next == EX || next == IS || next == SY || next == BK || next == CR || next == LF || next == NL
                        || next == ZW) {
                        return 0;
                    }
                }
                if (a == SP && b == IS && next == NU) return 1; // LB15c
                if (b == IS) return 0; // LB15d
                if ((spacedFrom == CL || spacedFrom == CP) && b == NS) return 0; // LB16
                if (spacedFrom == B2 && b == B2) return 0; // LB17
                if (a == SP) return 1; // LB18
                if (b == QU || b == QUPf || a == QU || a == QUPi) return 0; // LB19
                if (IsQuote(b) && (!Has(last, EastAsian) || !Has(following, EastAsian))) return 0; // LB19a
                if (IsQuote(a) && (!Has(current, EastAsian) || !Has(beforeLast, EastAsian))) return 0; // LB19a
                if (a == CB || b == CB) return 1; // LB20
                var before = Kind(beforeLast);
                if ((a == HY || Has(last, Hyphen)) && b == AL) {
                    // LB20a
                    if (before == -1 || before == BK || before == CR || before == LF || before == NL || before == SP
                        || before == ZW || before == CB || before == GL) {
                        return 0;
                    }
                }
                if (b == BA || b == HY || b == NS || a == BB) return 0; // LB21
                if ((a == HY || a == BA && !Has(last, EastAsian)) && before == HL && b != HL) return 0; // LB21a
                if (a == SY && b == HL) return 0; // LB21b
                if (b == IN) return 0; // LB22
                var letter = a == AL || a == HL;
                var toLetter = b == AL || b == HL;
                if (letter && b == NU || a == NU && toLetter) return 0; // LB23
                if (a == PR && (b == ID || b == EB || b == EM) || (a == ID || a == EB || a == EM) && b == PO) return 0; // LB23a
                if ((a == PR || a == PO) && toLetter || letter && (b == PR || b == PO)) return 0; // LB24
                if (NumberJoins(a, b, next)) return 0; // LB25
                var jamo = a == JL || a == JV || a == JT || a == H2 || a == H3;
                if (a == JL && (b == JL || b == JV || b == H2 || b == H3) || (a == JV || a == H2) && (b == JV || b == JT)
                    || (a == JT || a == H3) && b == JT) {
                    return 0; // LB26
                }
                var toJamo = b == JL || b == JV || b == JT || b == H2 || b == H3;
                if (jamo && b == PO || a == PR && toJamo) return 0; // LB27
                if (letter && toLetter) return 0; // LB28
                if (a == AP && IsSyllableBase(current) || IsSyllableBase(last) && (b == VF || b == VI)
                    || a == VI && IsSyllableBase(beforeLast) && (b == AK || b == AL && Has(current, DottedCircle))
                    || IsSyllableBase(last) && IsSyllableBase(current) && next == VF) {
                    return 0; // LB28a
                }
                if (a == IS && toLetter) return 0; // LB29
                if ((letter || a == NU) && b == OP && !Has(current, EastAsian)
                    || a == CP && !Has(last, EastAsian) && (toLetter || b == NU)) {
                    return 0; // LB30
                }
                if (a == RI && b == RI) return regionalRun % 2 == 1 ? 0 : 1; // LB30a
                if (b == EM && (a == EB || Has(last, Pictographic))) return 0; // LB30b
                return 1; // LB31
            }

            readonly bool NumberJoins(int a, int b, int next) {
                if (b == PO || b == PR) return a == CL || a == CP ? wasInNumber : inNumber;
                if (a == PO || a == PR) {
                    if (b == NU) return true;
                    if (b == OP) return next == NU || next == IS && Kind(afterFollowing) == NU;
                    return false;
                }
                if ((a == HY || a == IS) && b == NU) return true;
                return b == NU && inNumber;
            }
        }

    // From here to its end, tools/unicode-tables.py writes this.
    // Line_Break as LB1 resolves it (as LineBreaks.sb's classes) + 64 for East_Asian_Width F, W or H and
    // 128 for an unassigned Extended_Pictographic code point, as runs: the first code point (5 digits of
    // base 32, '0' to 'O') and the value (2), from Unicode 16.0.0.
    const string ClassRuns =
        "0000005000090<0000:030000;010000=020000>05000100:000110B000120F0001300000140L000150K" +
        "0001600000170F000180E000190A0001:000001;0L0001<0I0001=0>0001>0I0001?0M0001@0J0001J0I" +
        "0001L000001O0B00020000002K0E0002L0L0002M0A0002N000003K0E0003L0<0003M0@0003N000003O05" +
        "000450400046050005009000510E000520K000530L00056000005;0G0005<000005=0<0005>000005@0K" +
        "0005A0L0005B000005D0=0005E000005K0H0005L000005O0E0006000000F80=000F900000F<0=000F=00" +
        "000FO0=000G000000H005000J?09000J@05000JL09000K305000K@00000KN0I000KO0000143050014:00" +
        "001<90I001<:0<001<;00001<?0L001<@00001<A05001=N0<001=O05001>000001>105001>300001>405" +
        "001>60B001>705001>800001>@12001?;00001??12001?C00001@00J001@600001@90K001@<0I001@>00" +
        "001@@05001@K0B001@L05001@M0B001A000001B;05001C00J001C:0K001C;0J001C=00001C@05001CA00" +
        "001FD0B001FE00001FF05001FM0J001FN00001FO05001G500001G705001G900001G:05001G>00001G@0J" +
        "001GJ00001HA05001HB00001I@05001J;00001M605001MA00001N00J001N:00001O;05001OD00001OH0I" +
        "001OI0B001OJ00001OM05001ON0L00200000020F050020J000020K050021400002150500218000021905" +
        "0021>000022I050022L000024@0J0024B000024G0500250000026:05002720J002730500284000029J05" +
        "0029M000029N05002:@00002:A05002:H00002;205002;40<002;60J002;@00002<105002<400002=L05" +
        "002=M00002=N05002>500002>705002>900002>;05002>>00002>G05002>H00002?205002?400002?60J" +
        "002?@00002?B0K002?D00002?I0K002?J00002?K0L002?L00002?N05002?O00002@105002@400002AL05" +
        "002AM00002AN05002B300002B705002B900002B;05002B>00002BA05002BB00002C60J002C@05002CB00" +
        "002CE05002CF00002D105002D400002EL05002EM00002EN05002F600002F705002F:00002F;05002F>00" +
        "002G205002G400002G60J002G@00002GA0L002GB00002GJ05002H000002H105002H400002IL05002IM00" +
        "002IN05002J500002J705002J900002J;05002J>00002JE05002JH00002K205002K400002K60J002K@00" +
        "002L205002L300002MN05002N300002N605002N900002N:05002N>00002NG05002NH00002O60J002O@00" +
        "002OI0L002OJ00003000500305000031L050031M000031N050032500003260500329000032:050032>00" +
        "0032E050032G0000332050033400003360J0033@000033G0=0033H000034105003440=00345000035L05" +
        "0035M000035N050036500003660500369000036:050036>000036E050036G0000372050037400003760J" +
        "0037@000037C050037D00003800500384000039K050039M000039N05003:500003:605003:900003::05" +
        "003:>00003:G05003:H00003;205003;400003;60J003;@00003;I0K003;J00003<105003<400003>:05" +
        "003>;00003>?05003>E00003>F05003>G00003>H05003?000003?60J003?@00003?B05003?D00003AA05" +
        "003AB00003AD05003AK00003AO0L003B000003B705003B?00003B@0J003BJ0<003BL00003EA05003EB00" +
        "003ED05003EM00003F805003F?00003F@0J003FJ00003H10=003H500003H60=003H809003H90=003H;0<" +
        "003H<09003H=0B003HB09003HC00003HD0B003HE00003HH05003HJ00003I00J003I:00003ID0<003IE05" +
        "003IF00003IG05003IH00003II05003IJ0E003IK0@003IL0E003IM0@003IN05003J000003KA05003KO0<" +
        "003L005003L50<003L605003L800003L=05003LH00003LI05003MM00003MN0<003N000003N605003N700" +
        "003N@0=003NB0<003NC0=003ND00003NI09003NK000041;050041O00004200J0042:0<0042<000042F05" +
        "0042J000042N0500431000043205004350000437050043>000043A050043E0000442050044>000044?05" +
        "0044@0J0044J050044N000048034004;015004=816004@000004JM05004K000004K10<004K200005000<" +
        "0050100005D00<005D100005DK0E005DL0@005DM00005G;0<005G>00005HB05005HF00005IB05005IE0<" +
        "005IG00005JB05005JD00005KB05005KD00005MD05005ND0<005NF0D005NG00005NH0<005NI00005NJ0<" +
        "005NK0L005NL00005NM05005NN00005O00J005O:00006020B006040<006060=0060700006080B0060:00" +
        "0060;050060>090060?050060@0J0060J000064505006470000659050065:0000690050069<000069@05" +
        "0069L00006:40B006:60J006:@00006>@0J006>K00006@G05006@L00006BE05006BO00006C005006CM00" +
        "006CO05006D00J006D:00006D@0J006DJ00006E@05006F?00006H005006H518006ID05006J41<006J518" +
        "006J=00006J>0<006J@1:006JJ0<006JL13006JM0<006K113006K;05006KD13006KM0<006L005006L300" +
        "006M105006M>00006M@0J006MJ00006N01:006O605006OB1;006OD0000714050071H000071K0<007200J" +
        "0072:000072@0J0072J000073N0<00740000076@050076C000076D0500779000077=050077>000077D05" +
        "0077E000077G050077J00007>005007>=09007>>05007?L09007?M05007@000007OM0=007ON00008000<" +
        "0080709008080<0080;080080<050080=060080>050080@0<0080A090080B0<0080D0;0080E000080H0G" +
        "0080I0H0080J0E0080K0G0080M0H0080N0E0080O0G0081000008140C008170<00818010081:050081?09" +
        "0081@0K0081H000081I0G0081J0H0081K000081L0D0081N00008240I008250E008260@008270D0082:00" +
        "0082F0<0082G0K0082H0<0082L000082M0<0083007008310000836050083@000083M0E0083N0@0083O00" +
        "0084=0E0084>0@0084?00008500L008570K008580L008592L0085:0L0085F0K0085G0L0085K0K0085L0L" +
        "0085N0K0085O0L008600K008610L0086@050087A00008830K0088400008890K0088:000088F0L0088G00" +
        "008@B0L008@D00008G?0C008G@00008H80E008H90@008H:0E008H;0@008H<00008HJ33008HL00008I92E" +
        "008I:2@008I;00008O920008O=00008O@33008OA13008OC33008OD00009?M20009?O00009@013009@400" +
        "009@D33009@F00009@H13009@I00009@J13009@M0N009@N13009A000009A@20009AH00009AI13009AL00" +
        "009B820009BD00009C813009C900009CO33009D000009D:20009D@00009DC20009DD00009E120009E200" +
        "009E:20009E<00009EM33009EO13009F433009F613009F900009F=13009F>20009F?13009FB00009FC13" +
        "009FD33009FE00009FH13009FJ00009FL13009FM00009FO13009G200009G:33009G;00009GA13009GB33" +
        "009GD13009GE33009GF00009GG13009GI0N009GJ33009GK00009GM33009GN13009H520009H600009H813" +
        "009H:2N009H<0N009H>00009I820009I900009J<20009J=00009J>20009J?00009JC20009JF00009JG20" +
        "009JH00009JK0F009K100009K20B009K413009K500009K80E009K90@009K:0E009K;0@009K<0E009K=0@" +
        "009K>0E009K?0@009K@0E009KA0@009KB0E009KC0@009KD0E009KE0@009KF00009LE20009LH00009M@20" +
        "009MA00009MO20009N000009N50E009N60@009N700009O60E009O70@009O80E009O90@009O:0E009O;0@" +
        "009O<0E009O=0@009O>0E009O?0@009O@0000:<30E00:<40@00:<50E00:<60@00:<70E00:<80@00:<90E" +
        "00:<:0@00:<;0E00:<<0@00:<=0E00:<>0@00:<?0E00:<@0@00:<A0E00:<B0@00:<C0E00:<D0@00:<E0E" +
        "00:<F0@00:<G0E00:<H0@00:<I0000:>H0E00:>I0@00:>J0E00:>K0@00:>L0000:?L0E00:?M0@00:?N00" +
        "00:HK2000:HM0000:J@2000:JA0000:JE2000:JF0000;7?0500;7B0000;7I0B00;7J0<00;7M0000;7N0B" +
        "00;7O0<00;800000;;@0<00;;A0000;;O0500;<00000;?00500;@00F00;@20G00;@30H00;@40G00;@50H" +
        "00;@60F00;@90G00;@:0H00;@;0F00;@<0G00;@=0H00;@>0<00;@F0000;@G0<00;@H0E00;@I0<00;@J00" +
        "00;@L0G00;@M0H00;@N0000;A00G00;A10H00;A20E00;A30@00;A40E00;A50@00;A60E00;A70@00;A80E" +
        "00;A90@00;A:0<00;A>0B00;A?0000;A@0<00;AB0000;AC0<00;AE0000;AJ0;00;AL0<00;AO0000;B00<" +
        "00;B20E00;B30<00;B;0000;B<0<00;B=0000;B>0<00;B@0000;BC0B00;BE0E00;BF0A00;BG0E00;BH0A" +
        "00;BI0E00;BJ0A00;BK0E00;BL0A00;BM0<00;BN0000;D03300;DJ0000;DK3300;GD0000;H03300;NF00" +
        "00;O@3300<002<00<012@00<033300<052D00<063300<082E00<092@00<0:2E00<0;2@00<0<2E00<0=2@" +
        "00<0>2E00<0?2@00<0@2E00<0A2@00<0B3300<0D2E00<0E2@00<0F2E00<0G2@00<0H2E00<0I2@00<0J2E" +
        "00<0K2@00<0L2D00<0M2E00<0N2@00<103300<1:2500<1@3300<1E2500<1F3300<1K2D00<1M3300<1O13" +
        "00<200000<212D00<223300<232D00<243300<252D00<263300<272D00<283300<292D00<2:3300<332D" +
        "00<343300<432D00<443300<452D00<463300<472D00<483300<4>2D00<4?3300<4E2D00<4G0000<4I25" +
        "00<4K2D00<4O3300<502D00<523300<532D00<543300<552D00<563300<572D00<583300<592D00<5:33" +
        "00<632D00<643300<732D00<743300<752D00<763300<772D00<783300<7>2D00<7?3300<7E2D00<7G33" +
        "00<7K2D00<7O3300<800000<853300<9@0000<9A3300<<?0000<<@3300<?60000<??3300<?@2D00<@033" +
        "00<@O0000<A03300<B80000<B@3300C>02000C@0330180E2D0180F330194=000194@3301967000197N0<" +
        "0198000019@=0<019@>0B019@?0<019@@00019A00J019A:00019C?05019CC00019CD05019CN00019DN05" +
        "019E000019G@05019GB00019GC0<019GH0001:020501:030001:060501:070001:0;0501:0<0001:1305" +
        "01:180001:1<0501:1=0001:1H0K01:1I0001:3D0=01:3F0B01:3H0001:400501:420001:5D0501:6600" +
        "01:6>0<01:6@0J01:6J0001:700501:7B0001:7L0=01:7M0001:7O0501:800J01:8:0001:960501:9>0<" +
        "01:9@0001::70501::D0001:;03401:;M0001:<00501:<41801:=C0501:>01<01:>11301:>70<01:>:13" +
        "01:>>0001:>?0<01:>@1:01:>J0001:>N1301:?00001:?50501:?60001:?@0J01:?J0001:@01:01:A905" +
        "01:AG0001:B00<01:B30501:B40<01:B<0501:B>0001:B@1:01:BJ0001:BL1301:BM0<01:C00001:CK05" +
        "01:CN0001:E@0501:EA0001:EB0501:EE0001:EG0501:EI0001:EN0501:F00001:F10501:F20001:G;05" +
        "01:G@0<01:GB0001:GE0501:GG0001:O30501:O;0<01:O<0501:O>0001:O@0J01:OJ0001;003001;0131" +
        "01;0L3001;0M3101;1H3001;1I3101;2D3001;2E3101;3@3001;3A3101;4<3001;4=3101;583001;5931" +
        "01;643001;653101;703001;713101;7L3001;7M3101;8H3001;8I3101;9D3001;9E3101;:@3001;:A31" +
        "01;;<3001;;=3101;<83001;<93101;=43001;=53101;>03001;>13101;>L3001;>M3101;?H3001;?I31" +
        "01;@D3001;@E3101;A@3001;AA3101;B<3001;B=3101;C83001;C93101;D43001;D53101;E03001;E131" +
        "01;EL3001;EM3101;FH3001;FI3101;GD3001;GE3101;H@3001;HA3101;I<3001;I=3101;J83001;J931" +
        "01;K43001;K53101;L03001;L13101;LL3001;LM3101;MH3001;MI3101;ND3001;NE3101;O@3001;OA31" +
        "01<0<3001<0=3101<183001<193101<243001<253101<303001<313101<3L3001<3M3101<4H3001<4I31" +
        "01<5D3001<5E3101<6@3001<6A3101<7<3001<7=3101<883001<893101<943001<953101<:03001<:131" +
        "01<:L3001<:M3101<;H3001<;I3101<<D3001<<E3101<=@3001<=A3101<><3001<>=3101<?83001<?931" +
        "01<@43001<@53101<A03001<A13101<AL3001<AM3101<BH3001<BI3101<CD3001<CE3101<D@3001<DA31" +
        "01<E<3001<E=3101<F83001<F93101<G43001<G53101<H03001<H13101<HL3001<HM3101<IH3001<II31" +
        "01<JD3001<JE3101<K@3001<KA3101<L<3001<L=3101<M83001<M93101<N43001<N53101<O03001<O131" +
        "01<OL3001<OM3101=0H3001=0I3101=1D3001=1E3101=2@3001=2A3101=3<3001=3=3101=483001=4931" +
        "01=543001=553101=603001=613101=6L3001=6M3101=7H3001=7I3101=8D3001=8E3101=9@3001=9A31" +
        "01=:<3001=:=3101=;83001=;93101=<43001=<53101==03001==13101==L3001==M3101=>H3001=>I31" +
        "01=?D3001=?E3101=@@3001=@A3101=A<3001=A=3101=B83001=B93101=C43001=C53101=D03001=D131" +
        "01=DL3001=DM3101=EH3001=EI3101=FD3001=FE3101=G@3001=GA3101=H<3001=H=3101=I83001=I931" +
        "01=J43001=J53101=K03001=K13101=KL3001=KM3101=LH3001=LI3101=MD3001=ME3101=N@3001=NA31" +
        "01=O<3001=O=3101>083001>093101>143001>153101>203001>213101>2L3001>2M3101>3H3001>3I31" +
        "01>4D3001>4E3101>5@3001>5A3101>6<3001>6=3101>783001>793101>843001>853101>903001>9131" +
        "01>9L3001>9M3101>:H3001>:I3101>;D3001>;E3101><@3001><A3101>=<3001>==3101>>83001>>931" +
        "01>?43001>?53101>@03001>@13101>@L3001>@M3101>AH3001>AI3101>BD3001>BE3101>C@3001>CA31" +
        "01>D<3001>D=3101>E83001>E93101>F43001>F53101>G03001>G13101>GL3001>GM3101>HH3001>HI31" +
        "01>ID3001>IE3101>J@3001>JA3101>K<3001>K=3101>L83001>L93101>M43001>M53101>N03001>N131" +
        "01>NL3001>NM3101>OH3001>OI3101?0D3001?0E3101?1@3001?1A3101?2<3001?2=3101?383001?3931" +
        "01?443001?453101?503001?513101?5L3001?5M3101?6H3001?6I3101?7D3001?7E3101?8@3001?8A31" +
        "01?9<3001?9=3101?:83001?:93101?;43001?;53101?<03001?<13101?<L3001?<M3101?=H3001?=I31" +
        "01?>D3001?>E3101??@3001??A3101?@<3001?@=3101?A83001?A93101?B43001?B53101?C03001?C131" +
        "01?CL3001?CM3101?DH3001?DI3101?ED3001?EE3101?F@3001?FA3101?G<3001?G=3101?H83001?H931" +
        "01?I43001?I53101?J03001?J13101?JL3001?JM3101?KH3001?KI3101?LD3001?LE3101?M@3001?MA31" +
        "01?N<3001?N=3101?O83001?O93101@043001@053101@103001@113101@1L3001@1M3101@2H3001@2I31" +
        "01@3D3001@3E3101@4@3001@4A3101@5<3001@5=3101@683001@693101@743001@753101@803001@8131" +
        "01@8L3001@8M3101@9H3001@9I3101@:D3001@:E3101@;@3001@;A3101@<<3001@<=3101@=83001@=931" +
        "01@>43001@>53101@?03001@?13101@?L3001@?M3101@@H3001@@I3101@AD3001@AE3101@B@3001@BA31" +
        "01@C<3001@C=3101@D83001@D93101@E43001@E53101@F03001@F13101@FL3001@FM3101@GH3001@GI31" +
        "01@HD3001@HE3101@I@3001@IA3101@J<3001@J=3101@K83001@K93101@L43001@L53101@M03001@M131" +
        "01@ML3001@MM3101@NH3001@NI3101@OD3001@OE3101A0@3001A0A3101A1<3001A1=3101A283001A2931" +
        "01A343001A353101A403001A413101A4L3001A4M3101A5H3001A5I3101A6D3001A6E3101A7@3001A7A31" +
        "01A8<3001A8=3101A983001A993101A:43001A:53101A;03001A;13101A;L3001A;M3101A<H3001A<I31" +
        "01A=D3001A=E3101A>@3001A>A3101A?<3001A?=3101A@83001A@93101AA43001AA53101AB03001AB131" +
        "01ABL3001ABM3101ACH3001ACI3101ADD3001ADE3101AE@3001AEA3101AF<3001AF=3101AG83001AG931" +
        "01AH43001AH53101AI03001AI13101AIL3001AIM3101AJH3001AJI3101AKD3001AKE3101AL@3001ALA31" +
        "01AM<3001AM=3101AN83001AN93101AO43001AO53101B003001B013101B0L3001B0M3101B1H3001B1I31" +
        "01B2D3001B2E3101B3@3001B3A3101B4<3001B4=3101B583001B593101B643001B653101B703001B7131" +
        "01B7L3001B7M3101B8H3001B8I3101B9D3001B9E3101B:@3001B:A3101B;<3001B;=3101B<83001B<931" +
        "01B=43001B=53101B>03001B>13101B>L3001B>M3101B?H3001B?I3101B@D3001B@E3101BA@3001BAA31" +
        "01BB<3001BB=3101BC83001BC93101BD43001BD53101BE03001BE13101BEL3001BEM3101BFH3001BFI31" +
        "01BGD3001BGE3101BH@3001BHA3101BI<3001BI=3101BJ83001BJ93101BK43001BK53101BL03001BL131" +
        "01BLL3001BLM3101BMH3001BMI3101BND3001BNE3101BO@3001BOA3101C0<3001C0=3101C183001C1931" +
        "01C243001C253101C303001C313101C3L3001C3M3101C4H3001C4I3101C5D3001C5E3101C6@3001C6A31" +
        "01C7<3001C7=3101C883001C893101C943001C953101C:03001C:13101C:L3001C:M3101C;H3001C;I31" +
        "01C<D3001C<E3101C=@3001C=A3101C><3001C>=3101C?83001C?93101C@43001C@53101CA03001CA131" +
        "01CAL3001CAM3101CBH3001CBI3101CCD3001CCE3101CD@3001CDA3101CE<3001CE=3101CF83001CF931" +
        "01CG43001CG53101CH03001CH13101CHL3001CHM3101CIH3001CII3101CJD3001CJE3101CK@3001CKA31" +
        "01CL<3001CL=3101CM83001CM93101CN43001CN53101CO03001CO13101COL3001COM3101D0H3001D0I31" +
        "01D1D3001D1E3101D2@3001D2A3101D3<3001D3=3101D483001D493101D543001D553101D603001D6131" +
        "01D6L3001D6M3101D7H3001D7I3101D8D3001D8E3101D9@3001D9A3101D:<3001D:=3101D;83001D;931" +
        "01D<43001D<53101D=03001D=13101D=L3001D=M3101D>H3001D>I3101D?D3001D?E3101D@@3001D@A31" +
        "01DA<3001DA=3101DB83001DB93101DC43001DC53101DD03001DD13101DDL3001DDM3101DEH3001DEI31" +
        "01DFD3001DFE3101DG@3001DGA3101DH<3001DH=3101DI83001DI93101DJ43001DJ53101DK03001DK131" +
        "01DKL3001DKM3101DLH3001DLI3101DMD3001DME3101DN@3001DNA3101DO<3001DO=3101E083001E0931" +
        "01E143001E153101E203001E213101E2L3001E2M3101E3H3001E3I3101E4D3001E4E3101E5@3001E5A31" +
        "01E6<3001E6=3101E783001E793101E843001E853101E903001E913101E9L3001E9M3101E:H3001E:I31" +
        "01E;D3001E;E3101E<@3001E<A3101E=<3001E==3101E>83001E>93101E?43001E?53101E@03001E@131" +
        "01E@L3001E@M3101EAH3001EAI3101EBD3001EBE3101EC@3001ECA3101ED<3001ED=3101EE83001EE931" +
        "01EF43001EF53101EG03001EG13101EGL3001EGM3101EHH3001EHI3101EID3001EIE3101EJ@3001EJA31" +
        "01EK<3001EK=3101EL83001EL93101EM40001EM@1501EN70001EN;1601EOL0001N803301NH00001NHM12" +
        "01NHN0501NHO1201NI90001NI:1201NIG0001NIH1201NIM0001NIN1201NIO0001NJ01201NJ20001NJ312" +
        "01NJ50001NJ61201NJ@0001O9N0@01O9O0E01O:00001O?L0K01O?M0001O@00501O@@2@01O@C2D01O@E2B" +
        "01O@G2E01O@H2@01O@I2C01O@J0001OA00901OA10501OA20901OA30501OA40901OA50501OA60901OA805" +
        "01OA90901OA:0501OA;0901OA<0501OA=0901OA?0501OA@3301OAE2E01OAF2@01OAG2E01OAH2@01OAI2E" +
        "01OAJ2@01OAK2E01OAL2@01OAM2E01OAN2@01OAO2E01OB02@01OB12E01OB22@01OB32E01OB42@01OB533" +
        "01OB72E01OB82@01OB93301OB@2@01OBA3301OBB2@01OBC0001OBD2D01OBF2B01OBH3301OBI2E01OBJ2@" +
        "01OBK2E01OBL2@01OBM2E01OBN2@01OBO3301OC70001OC83301OC92L01OC:2K01OC;3301OC<0001OGO07" +
        "01OH00001OH12B01OH23301OH42L01OH52K01OH63301OH82E01OH92@01OH:3301OH<2@01OH=3301OH>2@" +
        "01OH?3301OHJ2D01OHL3301OHO2B01OI03301OIK2E01OIL3301OIM2@01OIN3301OJK2E01OJL3301OJM2@" +
        "01OJN3301OJO2E01OK02@01OK22E01OK32@01OK52D01OK63301OK72D01OKA3301OLN2D01OM03301OMO00" +
        "01ON23301ON80001ON:3301ON@0001ONB3301ONH0001ONJ3301ONM0001OO02K01OO12L01OO23301OO52L" +
        "01OO70001OO82001OO?0001OOI0501OOL0?01OOM00020800<0208300020?M05020?N00020G005020G100" +
        "020KF05020KK00020LO0<020M000020N@0<020NA00021500J0215:000222G0<0222H000228O0<0229000" +
        "022@105022@400022@505022@700022@<05022@@00022AH05022AK00022AO05022B000022B@0<022BH00" +
        "022G505022G700022G@0<022GF0C022GG00022II0<022J000023940502398000239@0J0239J00023:00J" +
        "023::00023;905023;>0<023;?00023E;05023E=0<023E>00023GL05023H000023J605023JA00023L205" +
        "023L6000240005024031902405180241H05024261<024270<02429130242>000242B13024361:0243@05" +
        "0243A180243C050243E180243F000243O09024400502443000245@050245K000245M0J0245N0<0246205" +
        "02463000246=0J0246>000247@0J0247J000248005024830002497050249E000249F0J024:00<024:400" +
        "024:505024:700024;C05024;D00024;E0=024;F00024<005024<300024=C05024>100024>50<024>700" +
        "024>80<024>905024>=00024>>05024>@0J024>J00024>K0=024>L00024>M0<024?000024A<05024AH0<" +
        "024AJ00024AK0<024AM00024AN05024AO00024B105024B200024E90<024E:00024FO05024G;00024G@0J" +
        "024GJ00024H005024H400024H518024H=00024H?18024HA00024HC18024I900024I:18024IA00024IB18" +
        "024ID00024IE18024IJ00024IK05024IM0<024IN05024J500024J705024J900024J;05024J=1<024J>00" +
        "024J@1:024JA00024JG05024JH00024JM0<024JN1:024K018024K205024K400024K605024K=00024K@05" +
        "024KE00024L01:024L:00024L;1:024L<00024L>1:024L?00024L@1:024LB18024MF00024MG13024MH05" +
        "024N100024N205024N300024N505024N600024N705024N;00024N<05024N@1<024NA19024NB05024NC13" +
        "024NF00024NG13024NI00024O105024O3000251E0502527000252;0<0252?000252@0J0252J0<0252L00" +
        "0252N050252O000255@0502564000256@0J0256J00025=?05025=F00025=H05025>10=025>20<025>40B" +
        "025>600025>90<025>H00025>L05025>N00025A@05025B10<025B300025B@0J025BJ00025C00=025C=00" +
        "025E;05025EH00025F00J025F:00025F@0J025G400025HM05025I<00025I@0J025IJ00025IL0<025IO00" +
        "0261<050261K00026700J0267:000268018026870002689180268:000268<180268D000268E180268G00" +
        "0268H180269@050269F000269G050269I000269K050269N1<0269O19026:005026:119026:205026:40<" +
        "026:700026:@1:026:J00026>A05026>H00026>J05026?100026?20=026?300026?405026?500026@105" +
        "026@;00026AC05026AJ00026AK05026AO0=026B000026B10<026B50=026B600026B705026B800026BA05" +
        "026BL00026D:05026DJ0<026DM00026DN0=026E10<026E300026H00=026H:00026O@0J026OJ000271?05" +
        "0271G000271H050272000027210<02726000272@0J0272J000273@0=0273A0B0273B000274B050275800" +
        "02759050275G000279A050279G000279J050279K000279L050279N000279O05027:600027:705027:800" +
        "027:@0J027:J00027<:05027<?00027<@05027<B00027<C05027<H00027=00J027=:00027G01:027GB0<" +
        "027GC05027GG0<027GI00027H005027H219027H305027H418027HA00027HB18027ID05027IK00027IN05" +
        "027J21<027J30<027J513027J@1:027JJ05027JK00027NM0K027O100027OO0<02800000293@0<0293E00" +
        "02<BH0E02<BK0@02<BN0002<D20@02<D30002<D60E02<D70@02<D80E02<D90@02<D:0002<KI0E02<KJ0@" +
        "02<KL0002=1?0E02=1@0902=1G0E02=1H0@02=1I0902=1L0E02=1M0@02=1N0E02=1O0@02=200502=2100" +
        "02=270502=2F0002A>>0E02A>?0@02A>@0002H801:02H8N0502H9@1:02H9J0002JC00J02JC:0002JC>0<" +
        "02JC@0002JF00J02JF:0002JG@0502JGE0<02JGF0002JI@0502JIG0<02JIJ0002JJ40<02JJ50002JJ@0J" +
        "02JJJ0002K;>0<02K;@0J02K;J0002KDG0<02KDI0002KJ?0502KJ@0002KJA0502KL80002KL?0502KLC00" +
        "02KO02D02KO42902KO50002KO@2502KOB0002L0033031OH000320033032H0200336F000337O200338033" +
        "033890003;O@2003;OD0003;OE2003;OL0003;OM2003;OO0003<003303<930003<9B2D03<9C0003<:@2D" +
        "03<:C0003<:E2D03<:F0003<;42D03<;80003<;@3303<GL0003?4M0503?4O0<03?500503?540003C7@0J" +
        "03C7J0003CH00503CI>0003CI@0503CJ70003D;50503D;:0003D;=0503D<30003D<50503D<<0003D=:05" +
        "03D=>0003DB20503DB50003DH02003DJG0003DK02003DKG0003EN>0J03F000003F@00503FAG0003FAK05" +
        "03FC=0003FCE0503FCF0003FD40503FD50003FD70<03FD;0003FDK0503FE00003FE10503FE@0003H0005" +
        "03H070003H080503H0I0003H0K0503H120003H130503H150003H160503H1;0003H4?0503H4@0003H9@05" +
        "03H9G0003H:00J03H::0003HE>0503HE?0003HG<0503HG@0J03HGJ0003HGO0L03HH00003I7<0503I7@0J" +
        "03I7J0003I?>0503I?@0003I?A0J03I?K0003J6@0503J6G0003J:40503J:;0003J:@0J03J:J0003J:N0E" +
        "03J;00003K5<0K03K5=0003K5@0K03K5A0003L001303L043303L051303L1<5303L1@1303L4D5303L5013" +
        "03L5?5303L5A1303L605303L611303L6?3303L6@5303L6A1303L7F5303L800003L<>2003L<?0003L<A20" +
        "03L<K0003L=>5303L?61703L@03303L@35303L@@3303LAL5303LB03303LB95303LB@3303LBB5303LC033" +
        "03LC65303LH03303LI11303LI=3303LIF1303LIG3303LKM1303LKN3303LL52N03LL63303LLD1303LLL00" +
        "03LLN1303LM03303LME2003LMG3303LML2003LMM3303LN22N03LN53303LN72N03LN83303LN:2N03LN;0N" +
        "03LN=1303LN?3303LND1303LO03303LOA1303LOD3303LOE1303LOH3303LOK2O03M003303M1O1303M2033" +
        "03M211303M222N03M243303M262N03M2A3303M362N03M3I3303M3L2N03M3M3303M412N03M443303M452N" +
        "03M483303M4?2N03M4@3303M4A2N03M4B3303M502003M513303M522003M533303M542003M553303M5:2N" +
        "03M5;3303M5?2003M5@3303M5A2003M5C3303M7M1303M7O3303M802003M873303M8G2003M953303M9B20" +
        "03M9N0003M::1303M:;3303M:?1303M:@3303M;81303M;D0N03M;F1303M;J2N03M;K1303M<@0N03M<A13" +
        "03M<E2N03M<G1303M=43303M=51303M>D0003M>L1303M?D0003M?J1303M?K3303MB52N03MB83303MB;2N" +
        "03MB@0003MCF0F03MCI0D03MCL0003MD03303ME32N03ME43303MED2N03MEG3303MF02N03MF13303MF613" +
        "03MF<2N03MF=1303MF@3303MFC1303MFE3303MFH5303MFL3303MG01303MG;3303MG=5303MG@1303MGD33" +
        "03MGM5303MH00003MKD1303MKG5303MKK1303ML00003MNE1303MNJ5303MO03303MO<5303MO@3303MOA53" +
        "03N000003N0<4003N0@0003N284003N2@0003N2J4003N300003N484003N4@0003N5>4003N5@0003N5L40" +
        "03N600003N624003N800003N8<2N03N8=3303N8?2N03N8@3303N8H2N03N903303N962N03N973303N9@2N" +
        "03N9J3303N9K1303N9L2N03N9O3303N:61303N:73303N;G2N03N;H3303N=E2N03N=G3303N=H2N03N=J33" +
        "03N=K2N03N=L3303N>=2N03N>@3303N>A2N03N>N3303N@00003NBD5303NC01303NC>5303NC@3303NCM53" +
        "03ND03303ND:5303ND?3303NF32N03NF63303NF75303NF>3303NFM5303NFO3303NG:5303NG@2N03NGI53" +
        "03NH00003NO@0J03NOJ0003O005303OON00040003305OON00060003307OON000L001050L002000L01005" +
        "0L040000L080050L0?@00";
    // The end of what tools/unicode-tables.py writes.
    }
}

using System.Numerics;
using Sable.SIL;

namespace Sable.CodeGen;

/// <summary>
///     The SIMD builtins (<see cref="SimdBuiltins" />) as LLVM's vector
///     instructions and intrinsics on <c>&lt;N x T&gt;</c>, each lane doing
///     what the scalar builtin of its name does — an integer's checked
///     arithmetic traps if any lane overflows — so that the interpreter,
///     which computes them lane by lane, agrees.
/// </summary>
public sealed partial class LlvmEmitter {
    /// <summary>The vector intrinsics the module's functions call, declared once each after them.</summary>
    readonly SortedSet<string> _simdDeclarations = new(StringComparer.Ordinal);

    sealed partial class FunctionEmitter {
        void Simd(BuiltinInst builtin, string[] operands, Func<string> Result) {
            var op = SimdBuiltins.Op(builtin.Name);
            var first = builtin.Operands[0].Type as VectorType;
            switch (op) {
                case "splat": {
                    var vector = (VectorType)builtin.Type;
                    Line($"{Result()} = {SplatOf(vector, operands[0])}");
                    return;
                }

                // Every element's index checked, in one comparison: then one
                // load, at the element's alignment.
                case "load": {
                    var vector = (VectorType)builtin.Type;
                    var start = SliceElement(operands[0], operands[1], (SliceType)builtin.Operands[0].Type, elements: vector.Count);
                    Line($"{Result()} = load {Type(vector)}, ptr {start}, align {TypeLayout.Align(vector.Element)}");
                    return;
                }

                case "store": {
                    var vector = (VectorType)builtin.Operands[1].Type;
                    NegativeOffsetTraps(operands[2]);
                    var lastIndex = Fresh();
                    Line($"{lastIndex} = add i64 {operands[2]}, {vector.Count - 1}");
                    // An array's element is reached inline when the array is
                    // its buffer's only reference; a slice's through the runtime.
                    var last = ((AddressType)builtin.Operands[0].Type).Pointee is ArrayType array
                        ? MutableElement(operands[0], lastIndex, array)
                        : SliceMutableElement(operands[0], lastIndex, (SliceType)((AddressType)builtin.Operands[0].Type).Pointee);
                    var start = Fresh();
                    Line($"{start} = getelementptr inbounds {Type(vector.Element)}, ptr {last}, i64 {1 - vector.Count}");
                    Line($"store {Type(vector)} {operands[1]}, ptr {start}, align {TypeLayout.Align(vector.Element)}");
                    return;
                }

                // The only reference to its buffer already: the last element's
                // index checked, and no call but the trap.
                case "store_unique": {
                    var vector = (VectorType)builtin.Operands[1].Type;
                    var stored = ((AddressType)builtin.Operands[0].Type).Pointee;
                    var held = Fresh();
                    Line($"{held} = load {Type(stored)}, ptr {operands[0]}");
                    var start = stored is SliceType slice
                        ? SliceElement(held, operands[2], slice, elements: vector.Count)
                        : InlineElement(held, operands[2], ((ArrayType)stored).Element, elements: vector.Count);
                    Line($"store {Type(vector)} {operands[1]}, ptr {start}, align {TypeLayout.Align(vector.Element)}");
                    return;
                }

                case "extract":
                    LaneIndexTraps(operands[1], first!.Count);
                    Line($"{Result()} = extractelement {Type(first)} {operands[0]}, i64 {operands[1]}");
                    return;

                case "insert":
                    LaneIndexTraps(operands[2], first!.Count);
                    Line($"{Result()} = insertelement {Type(first)} {operands[0]}, {Type(first.Element)} {operands[1]}, i64 {operands[2]}");
                    return;

                case "select": {
                    var chosen = (VectorType)builtin.Operands[1].Type;
                    Line($"{Result()} = select {Type(first!)} {operands[0]}, {Type(chosen)} {operands[1]}, {Type(chosen)} {operands[2]}");
                    return;
                }

                // Each index checked, then each lane read and put in place:
                // with indices known as it is compiled, LLVM makes the
                // chain one shuffle.
                case "swizzle": {
                    var indices = (VectorType)builtin.Operands[1].Type;
                    var outside = Fresh();
                    Line($"{outside} = icmp uge {Type(indices)} {operands[1]}, {Constant(indices, first!.Count.ToString())}");
                    TrapIf(Any(outside, indices.Count), "SIMD lane index out of range");
                    var result = (VectorType)builtin.Type;
                    var built = "poison";
                    for (var i = 0; i < result.Count; i++) {
                        var (index, lane) = (Fresh(), Fresh());
                        Line($"{index} = extractelement {Type(indices)} {operands[1]}, i64 {i}");
                        Line($"{lane} = extractelement {Type(first)} {operands[0]}, {Type(indices.Element)} {index}");
                        var next = i == result.Count - 1 ? Result() : Fresh();
                        Line($"{next} = insertelement {Type(result)} {built}, {Type(result.Element)} {lane}, i64 {i}");
                        built = next;
                    }

                    return;
                }

                case "multiply_add_adjacent":
                    _names[builtin] = MultiplyAddAdjacent(first!, (VectorType)builtin.Operands[1].Type, (VectorType)builtin.Type, operands[0], operands[1]);
                    return;

                case "sum_absolute_differences":
                    _names[builtin] = SumAbsoluteDifferences(first!, (VectorType)builtin.Type, operands[0], operands[1]);
                    return;

                case "lookup":
                    _names[builtin] = Lookup(first!, (VectorType)builtin.Type, operands[0], operands[1]);
                    return;

                // A bit a lane: the first lane's the lowest, as every target
                // here is little-endian (x86's movemask, WebAssembly's bitmask).
                case "mask_bits": {
                    var bits = first!.Count == 64 ? Result() : Fresh();
                    Line($"{bits} = bitcast {Type(first)} {operands[0]} to i{first.Count}");
                    if (first.Count < 64) {
                        Line($"{Result()} = zext i{first.Count} {bits} to i64");
                    }

                    return;
                }

                case "concat":
                    Line($"{Result()} = {Shuffle(first!, operands[0], operands[1], Enumerable.Range(0, first!.Count * 2))}");
                    return;

                case "low_half" or "high_half": {
                    var half = first!.Count / 2;
                    Line($"{Result()} = {Shuffle(first, operands[0], "poison", Enumerable.Range(op == "low_half" ? 0 : half, half))}");
                    return;
                }

                case "zip_low" or "zip_high": {
                    var (n, from) = (first!.Count, op == "zip_low" ? 0 : first.Count / 2);
                    Line($"{Result()} = {Shuffle(first, operands[0], operands[1], Enumerable.Range(0, n / 2).SelectMany(i => new[] { from + i, n + from + i }))}");
                    return;
                }

                case "unzip_even" or "unzip_odd": {
                    var (n, parity) = (first!.Count, op == "unzip_even" ? 0 : 1);
                    Line($"{Result()} = {Shuffle(first, operands[0], operands[1], Enumerable.Range(0, n).Select(i => 2 * i + parity))}");
                    return;
                }

                // One instruction's worth of bits seen as other lanes; a
                // BF16's lane is its bits already.
                case "reinterpret":
                    if (Type(first!) == Type(builtin.Type)) {
                        _names[builtin] = operands[0];
                    } else {
                        Line($"{Result()} = bitcast {Type(first!)} {operands[0]} to {Type(builtin.Type)}");
                    }

                    return;

                case "convert":
                    _names[builtin] = ConvertLanes(first!, (VectorType)builtin.Type, operands[0]);
                    return;
            }

            if (SimdBuiltins.Reductions.Contains(op)) {
                _names[builtin] = Reduce(op, first!, operands[0]);
                return;
            }

            _names[builtin] = LaneWise(op, first!, operands);
        }

        /// <summary>
        ///     Two neighbours' products added (<see cref="SimdBuiltins" />):
        ///     on x86-64 pmaddwd, which SSE2 has, or pmaddubsw, which the
        ///     baseline lacks (it is SSSE3's) and the AVX2 and AVX-512 builds
        ///     have, a register at a time; elsewhere the lanes multiplied,
        ///     widened, and added.
        /// </summary>
        string MultiplyAddAdjacent(VectorType left, VectorType right, VectorType result, string a, string b) {
            var words = left.Element == SilType.I16;
            if (OnRegisters(left.Count * SimdBuiltins.LaneBits(left.Element) / 8, words ? 16 : 32) is { } bytes) {
                var name = (bytes, words) switch {
                    (16, true) => "llvm.x86.sse2.pmadd.wd",
                    (32, true) => "llvm.x86.avx2.pmadd.wd",
                    (64, true) => "llvm.x86.avx512.pmaddw.d.512",
                    (16, false) => "llvm.x86.ssse3.pmadd.ub.sw.128",
                    (32, false) => "llvm.x86.avx2.pmadd.ub.sw",
                    _ => "llvm.x86.avx512.pmaddubs.w.512",
                };

                return ByRegisters(left, right, result, a, b, bytes, name);
            }

            var wide = new VectorType(result.Element, result.Count);
            string Half(VectorType of, string value, int parity, bool signed) {
                var (picked, widened) = (Fresh(), Fresh());
                Line($"{picked} = {Shuffle(of, value, "poison", Enumerable.Range(0, result.Count).Select(i => 2 * i + parity))}");
                Line($"{widened} = {(signed ? "sext" : "zext")} {Type(new VectorType(of.Element, result.Count))} {picked} to {Type(wide)}");
                return widened;
            }

            var (even, odd) = (Fresh(), Fresh());
            Line($"{even} = mul {Type(wide)} {Half(left, a, 0, words)}, {Half(right, b, 0, true)}");
            Line($"{odd} = mul {Type(wide)} {Half(left, a, 1, words)}, {Half(right, b, 1, true)}");
            if (!words) {
                // A byte's product is within sixteen bits; the two's sum saturates.
                return CallLanes("llvm.sadd.sat", wide, even, odd);
            }

            var sum = Fresh();
            Line($"{sum} = add {Type(wide)} {even}, {odd}");
            return sum;
        }

        /// <summary>
        ///     Of each eight bytes the sum of their absolute differences:
        ///     psadbw a register at a time on x86-64; elsewhere the
        ///     differences, widened, added eight by eight.
        /// </summary>
        string SumAbsoluteDifferences(VectorType bytes, VectorType result, string a, string b) {
            if (OnRegisters(bytes.Count, 16) is { } size) {
                var name = size switch {
                    16 => "llvm.x86.sse2.psad.bw",
                    32 => "llvm.x86.avx2.psad.bw",
                    _ => "llvm.x86.avx512.psad.bw.512",
                };

                return ByRegisters(bytes, bytes, result, a, b, size, name);
            }

            var (words, longs) = (new VectorType(SilType.I16, bytes.Count), new VectorType(SilType.U64, bytes.Count));
            var (x, y, difference, wide) = (Fresh(), Fresh(), Fresh(), Fresh());
            Line($"{x} = zext {Type(bytes)} {a} to {Type(words)}");
            Line($"{y} = zext {Type(bytes)} {b} to {Type(words)}");
            Line($"{difference} = sub {Type(words)} {x}, {y}");
            var absolute = Fresh();
            Line($"{absolute} = call {Type(words)} {Intrinsic($"llvm.abs.{Suffix(words)}", Type(words), Type(words), "i1")}({Type(words)} {difference}, i1 false)");
            Line($"{wide} = zext {Type(words)} {absolute} to {Type(longs)}");
            var sum = "";
            for (var k = 0; k < 8; k++) {
                var part = Fresh();
                Line($"{part} = {Shuffle(longs, wide, "poison", Enumerable.Range(0, result.Count).Select(i => 8 * i + k))}");
                if (k == 0) {
                    sum = part;
                    continue;
                }

                var next = Fresh();
                Line($"{next} = add {Type(result)} {sum}, {part}");
                sum = next;
            }

            return sum;
        }

        /// <summary>
        ///     The size of the x86-64 registers an operation of this many bytes
        ///     is done in, a register at a time, or null where it is not: off
        ///     x86-64, under 16 bytes, or under what the instruction needs
        ///     ('least' — 32 where it is not in SSE2).
        /// </summary>
        int? OnRegisters(int total, int least) {
            if (module._arch != "x86_64" || total < 16) {
                return null;
            }

            var registers = VectorBytes(suffix);
            if (registers < least && least > 16) {
                return null;
            }

            var size = Math.Min(registers, total);
            return total % size == 0 ? size : null;
        }

        /// <summary>An x86 intrinsic of two operands applied a register's worth of bytes at a time, the results put side by side.</summary>
        string ByRegisters(VectorType left, VectorType right, VectorType result, string a, string b, int bytes, string intrinsic) {
            var leftBits = SimdBuiltins.LaneBits(left.Element);
            var parts = left.Count * leftBits / 8 / bytes;
            var (inLeft, inRight, outPart) = (bytes * 8 / leftBits, bytes * 8 / SimdBuiltins.LaneBits(right.Element), result.Count / parts);
            var (leftPart, rightPart, resultPart) = (new VectorType(left.Element, inLeft), new VectorType(right.Element, inRight), new VectorType(result.Element, outPart));
            var callee = Intrinsic(intrinsic, Type(resultPart), Type(leftPart), Type(rightPart));
            var results = new List<string>();
            for (var p = 0; p < parts; p++) {
                var (x, y) = (a, b);
                if (parts > 1) {
                    (x, y) = (Fresh(), Fresh());
                    Line($"{x} = {Shuffle(left, a, "poison", Enumerable.Range(p * inLeft, inLeft))}");
                    Line($"{y} = {Shuffle(right, b, "poison", Enumerable.Range(p * inRight, inRight))}");
                }

                var r = Fresh();
                Line($"{r} = call {Type(resultPart)} {callee}({Type(leftPart)} {x}, {Type(rightPart)} {y})");
                results.Add(r);
            }

            // Side by side, two at a time.
            var type = resultPart;
            while (results.Count > 1) {
                var joined = new List<string>();
                for (var i = 0; i < results.Count; i += 2) {
                    var j = Fresh();
                    Line($"{j} = {Shuffle(type, results[i], results[i + 1], Enumerable.Range(0, type.Count * 2))}");
                    joined.Add(j);
                }

                results = joined;
                type = new VectorType(type.Element, type.Count * 2);
            }

            return results[0];
        }

        /// <summary>
        ///     Each byte replaced by the table's entry it numbers, or zero where
        ///     the table has none: NEON's tbl of up to four registers, and
        ///     elsewhere — SSE2 has no such shuffle — a lane at a time.
        /// </summary>
        string Lookup(VectorType table, VectorType result, string entries, string indices) {
            var block = new VectorType(SilType.U8, 16);
            if (module._arch == "arm64" && table.Count is 16 or 32 or 64 && result.Count is 16 or 32 or 64) {
                if (result.Count > 16) {
                    // A wider vector of indices by halves.
                    var half = new VectorType(SilType.U8, result.Count / 2);
                    var parts = new string[2];
                    for (var i = 0; i < 2; i++) {
                        var part = Fresh();
                        Line($"{part} = {Shuffle(result, indices, "poison", Enumerable.Range(i * half.Count, half.Count))}");
                        parts[i] = Lookup(table, half, entries, part);
                    }

                    var whole = Fresh();
                    Line($"{whole} = {Shuffle(half, parts[0], parts[1], Enumerable.Range(0, result.Count))}");
                    return whole;
                }

                var blocks = new List<string>();
                for (var i = 0; i < table.Count / 16; i++) {
                    var part = entries;
                    if (table.Count > 16) {
                        part = Fresh();
                        Line($"{part} = {Shuffle(table, entries, "poison", Enumerable.Range(i * 16, 16))}");
                    }

                    blocks.Add(part);
                }

                var t = Type(block);
                var found = Fresh();
                var callee = Intrinsic($"llvm.aarch64.neon.tbl{blocks.Count}.v16i8", t, [..blocks.Select(_ => t), t]);
                Line($"{found} = call {t} {callee}({string.Join(", ", blocks.Select(b => $"{t} {b}"))}, {t} {indices})");
                return found;
            }

            var (masked, inside, kept) = (Fresh(), Fresh(), Fresh());
            Line($"{masked} = and {Type(result)} {indices}, {Constant(result, (table.Count - 1).ToString())}");
            var built = "poison";
            for (var i = 0; i < result.Count; i++) {
                var (index, lane, next) = (Fresh(), Fresh(), Fresh());
                Line($"{index} = extractelement {Type(result)} {masked}, i64 {i}");
                Line($"{lane} = extractelement {Type(table)} {entries}, i8 {index}");
                Line($"{next} = insertelement {Type(result)} {built}, i8 {lane}, i64 {i}");
                built = next;
            }

            Line($"{inside} = icmp ult {Type(result)} {indices}, {Constant(result, table.Count.ToString())}");
            Line($"{kept} = select <{result.Count} x i1> {inside}, {Type(result)} {built}, {Type(result)} zeroinitializer");
            return kept;
        }

        /// <summary>A lane's index outside 0..<count traps.</summary>
        void LaneIndexTraps(string index, int count) {
            var outside = Fresh();
            Line($"{outside} = icmp uge i64 {index}, {count}");
            TrapIf(outside, "SIMD lane index out of range");
        }

        /// <summary>Whether any lane of a mask is true: an i1.</summary>
        string Any(string mask, int count) {
            var any = Fresh();
            Line($"{any} = call i1 {Intrinsic($"llvm.vector.reduce.or.v{count}i1", "i1", $"<{count} x i1>")}(<{count} x i1> {mask})");
            return any;
        }

        /// <summary>An intrinsic's name, declared for the module the first time it is called: the callee, '@' and all.</summary>
        string Intrinsic(string name, string result, params string[] parameters) {
            module._simdDeclarations.Add($"declare {result} @{name}({string.Join(", ", parameters)})");
            return $"@{name}";
        }

        /// <summary>A call of an intrinsic on vectors of one type, each operand of it: '@llvm.smin.v4i32'.</summary>
        string CallLanes(string intrinsic, VectorType vector, params string[] operands) {
            var t = Type(vector);
            var result = Fresh();
            var callee = Intrinsic($"{intrinsic}.{Suffix(vector)}", t, [..operands.Select(_ => t)]);
            Line($"{result} = call {t} {callee}({string.Join(", ", operands.Select(o => $"{t} {o}"))})");
            return result;
        }

        /// <summary>An intrinsic's type suffix for a vector: 'v4f32', 'v8i16', 'v2bf16'.</summary>
        static string Suffix(VectorType vector) => $"v{vector.Count}{ElementSuffix(vector.Element)}";

        static string ElementSuffix(SilType element) =>
            element == SilType.BF16 ? "bf16"
            : SilType.FloatBits(element) is { } bits ? $"f{bits}"
            : element == SilType.Bool ? "i1"
            : $"i{SilType.IntegerInfo(element)!.Value.Bits}";

        /// <summary>A constant vector of one value in every lane.</summary>
        static string Constant(VectorType vector, string value) =>
            $"<{string.Join(", ", Enumerable.Repeat($"{Type(vector.Element)} {value}", vector.Count))}>";

        /// <summary>The instruction that makes a vector of one value in every lane.</summary>
        string SplatOf(VectorType vector, string value) {
            var single = Fresh();
            Line($"{single} = insertelement {Type(vector)} poison, {Type(vector.Element)} {value}, i64 0");
            return $"shufflevector {Type(vector)} {single}, {Type(vector)} poison, <{vector.Count} x i32> zeroinitializer";
        }

        /// <summary>A shuffle of two vectors' lanes (the second's numbered after the first's) into as many as the mask has.</summary>
        static string Shuffle(VectorType vector, string a, string b, IEnumerable<int> mask) {
            var lanes = mask.ToList();
            return $"shufflevector {Type(vector)} {a}, {Type(vector)} {b}, <{lanes.Count} x i32> <{string.Join(", ", lanes.Select(static i => $"i32 {i}"))}>";
        }

        /// <summary>
        ///     A lane-wise builtin: the scalar's instruction, or its intrinsic,
        ///     on the whole vector. A BF16's are computed in wider floats and
        ///     rounded back, as the scalar's are: an F32 for the arithmetic, a
        ///     double for the IEEE operations, so that each rounds as the
        ///     interpreter's lane does.
        /// </summary>
        string LaneWise(string op, VectorType vector, string[] operands) {
            var element = vector.Element;
            var t = Type(vector);
            if (element == SilType.BF16) {
                var arithmetic = op is "add" or "sub" or "mul" or "div" or "rem" or "neg" or "abs" or "min" or "max" || op.StartsWith("cmp_", StringComparison.Ordinal);
                var wide = new VectorType(arithmetic ? SilType.F32 : SilType.F64, vector.Count);
                var widened = operands.Select(o => arithmetic ? Bf16LanesToFloat(vector.Count, o) : Bf16LanesToDouble(vector.Count, o)).ToArray();

                var computed = LaneWise(op, wide, widened);
                if (op.StartsWith("cmp_", StringComparison.Ordinal)) {
                    return computed;
                }

                return arithmetic ? FloatLanesToBf16(vector.Count, computed) : DoubleLanesToBf16(vector.Count, computed);
            }

            var result = Fresh();
            if (SilType.IsFloat(element)) {
                switch (op) {
                    case "add" or "sub" or "mul" or "div" or "rem":
                        Line($"{result} = f{op} {t} {operands[0]}, {operands[1]}");
                        return result;
                    case "neg":
                        Line($"{result} = fneg {t} {operands[0]}");
                        return result;
                    case "abs":
                        return CallLanes("llvm.fabs", vector, operands[0]);
                    case "min" or "max":
                        return CallLanes(op == "min" ? "llvm.minnum" : "llvm.maxnum", vector, operands);
                    case "sqrt" or "floor" or "ceil" or "trunc" or "round" or "copysign" or "minimum" or "maximum" or "fma":
                        return CallLanes($"llvm.{op}", vector, operands);
                    // To nearest, ties to even, as the scalar's: 'nearbyint' (LlvmEmitter's NumericIntrinsic says why).
                    case "round_even":
                        return CallLanes("llvm.nearbyint", vector, operands[0]);
                }

                var predicate = op[4..] switch { "eq" => "oeq", "ne" => "une", "lt" => "olt", "le" => "ole", "gt" => "ogt", _ => "oge" };
                Line($"{result} = fcmp {predicate} {t} {operands[0]}, {operands[1]}");
                return result;
            }

            if (element == SilType.Bool) {
                switch (op) {
                    case "and" or "or" or "xor":
                        Line($"{result} = {op} {t} {operands[0]}, {operands[1]}");
                        return result;
                    case "not":
                        Line($"{result} = xor {t} {operands[0]}, {Constant(vector, "true")}");
                        return result;
                    default:
                        Line($"{result} = icmp {op[4..]} {t} {operands[0]}, {operands[1]}");
                        return result;
                }
            }

            var (bits, signed) = SilType.IntegerInfo(element)!.Value;
            var s = signed ? "s" : "u";
            switch (op) {
                case "add" or "sub" or "mul":
                    return CheckedLanes($"{s}{op}", vector, operands[0], operands[1]);

                case "neg":
                    return CheckedLanes($"{s}sub", vector, "zeroinitializer", operands[0]);

                case "wrapping_add" or "wrapping_sub" or "wrapping_mul":
                    Line($"{result} = {op[9..]} {t} {operands[0]}, {operands[1]}");
                    return result;

                case "wrapping_neg":
                    Line($"{result} = sub {t} zeroinitializer, {operands[0]}");
                    return result;

                case "div" or "rem": {
                    var zero = Fresh();
                    Line($"{zero} = icmp eq {t} {operands[1]}, zeroinitializer");
                    TrapIf(Any(zero, vector.Count), "division by zero");
                    if (signed) {
                        var (isMin, isMinusOne, both) = (Fresh(), Fresh(), Fresh());
                        Line($"{isMin} = icmp eq {t} {operands[0]}, {Constant(vector, (-(BigInteger.One << (bits - 1))).ToString())}");
                        Line($"{isMinusOne} = icmp eq {t} {operands[1]}, {Constant(vector, "-1")}");
                        Line($"{both} = and <{vector.Count} x i1> {isMin}, {isMinusOne}");
                        TrapIf(Any(both, vector.Count), "integer overflow");
                    }

                    Line($"{result} = {s}{op} {t} {operands[0]}, {operands[1]}");
                    return result;
                }

                case "shl" or "shr": {
                    var outside = Fresh();
                    Line($"{outside} = icmp uge {t} {operands[1]}, {Constant(vector, bits.ToString())}");
                    TrapIf(Any(outside, vector.Count), "shift out of range");
                    Line($"{result} = {(op == "shl" ? "shl" : signed ? "ashr" : "lshr")} {t} {operands[0]}, {operands[1]}");
                    return result;
                }

                case "and" or "or" or "xor":
                    Line($"{result} = {op} {t} {operands[0]}, {operands[1]}");
                    return result;

                case "not":
                    Line($"{result} = xor {t} {operands[0]}, {Constant(vector, "-1")}");
                    return result;

                case "abs": {
                    var isMin = Fresh();
                    Line($"{isMin} = icmp eq {t} {operands[0]}, {Constant(vector, (-(BigInteger.One << (bits - 1))).ToString())}");
                    TrapIf(Any(isMin, vector.Count), "integer overflow");
                    var (negated, negative) = (Fresh(), Fresh());
                    Line($"{negated} = sub {t} zeroinitializer, {operands[0]}");
                    Line($"{negative} = icmp slt {t} {operands[0]}, zeroinitializer");
                    Line($"{result} = select <{vector.Count} x i1> {negative}, {t} {negated}, {t} {operands[0]}");
                    return result;
                }

                case "min" or "max":
                    return CallLanes($"llvm.{s}{op}", vector, operands);

                case "add_saturating" or "sub_saturating":
                    return CallLanes($"llvm.{s}{op[..3]}.sat", vector, operands);
            }

            var relation = op[4..];
            var integerPredicate = relation is "eq" or "ne" ? relation : s + relation;
            Line($"{result} = icmp {integerPredicate} {t} {operands[0]}, {operands[1]}");
            return result;
        }

        /// <summary>Checked arithmetic on every lane: a trap if any overflows.</summary>
        string CheckedLanes(string intrinsic, VectorType vector, string left, string right) {
            var t = Type(vector);
            var pair = $"{{ {t}, <{vector.Count} x i1> }}";
            var (called, overflowed, result) = (Fresh(), Fresh(), Fresh());
            var callee = Intrinsic($"llvm.{intrinsic}.with.overflow.{Suffix(vector)}", pair, t, t);
            Line($"{called} = call {pair} {callee}({t} {left}, {t} {right})");
            Line($"{overflowed} = extractvalue {pair} {called}, 1");
            TrapIf(Any(overflowed, vector.Count), "integer overflow");
            Line($"{result} = extractvalue {pair} {called}, 0");
            return result;
        }

        /// <summary>
        ///     Every lane combined into one. An integer's are LLVM's reductions,
        ///     which no order changes; a float's are halved and added (or
        ///     compared) pairwise, lane i with lane i + N/2, down to one — the
        ///     order the interpreter computes them in — and three lanes are
        ///     (a + b) + c.
        /// </summary>
        string Reduce(string op, VectorType vector, string value) {
            var element = vector.Element;
            var t = Type(element);
            if (!SilType.IsFloat(element)) {
                var (_, signed) = SilType.IntegerInfo(element) ?? (1, false);
                var kind = op switch {
                    "reduce_add" => "add",
                    "reduce_min" => signed ? "smin" : "umin",
                    "reduce_max" => signed ? "smax" : "umax",
                    _ => op[7..],
                };

                var reduced = Fresh();
                var callee = Intrinsic($"llvm.vector.reduce.{kind}.{Suffix(vector)}", t, Type(vector));
                Line($"{reduced} = call {t} {callee}({Type(vector)} {value})");
                return reduced;
            }

            var lane = op switch { "reduce_add" => "add", "reduce_min" => "min", _ => "max" };
            if ((vector.Count & (vector.Count - 1)) != 0) {
                var one = new VectorType(element, 1);
                var accumulated = Fresh();
                Line($"{accumulated} = {Shuffle(vector, value, "poison", [0])}");
                for (var i = 1; i < vector.Count; i++) {
                    var next = Fresh();
                    Line($"{next} = {Shuffle(vector, value, "poison", [i])}");
                    accumulated = LaneWise(lane, one, [accumulated, next]);
                }

                var single = Fresh();
                Line($"{single} = extractelement {Type(one)} {accumulated}, i64 0");
                return single;
            }

            var (current, count) = (value, vector.Count);
            while (count > 1) {
                var whole = new VectorType(element, count);
                var half = count / 2;
                var (low, high) = (Fresh(), Fresh());
                Line($"{low} = {Shuffle(whole, current, "poison", Enumerable.Range(0, half))}");
                Line($"{high} = {Shuffle(whole, current, "poison", Enumerable.Range(half, half))}");
                current = LaneWise(lane, new VectorType(element, half), [low, high]);
                count = half;
            }

            var result = Fresh();
            Line($"{result} = extractelement <1 x {t}> {current}, i64 0");
            return result;
        }

        /// <summary>
        ///     Each lane converted as 'unchecked as' converts it (the scalar
        ///     'wrap_' builtins): an integer keeps its low bits; a float to an
        ///     integer goes toward zero and saturates, NaN giving zero; to a
        ///     float rounds once. A BF16 goes through a double, as the scalar
        ///     does; an integer to an F16 too.
        /// </summary>
        string ConvertLanes(VectorType from, VectorType to, string value) {
            var (a, b) = (from.Element, to.Element);
            if (a == b || Type(a) == Type(b)) {
                return value;
            }

            var result = Fresh();
            var wide = new VectorType(SilType.F64, from.Count);
            if (a == SilType.BF16) {
                return ConvertLanes(wide, to, Bf16LanesToDouble(from.Count, value));
            }

            if (b == SilType.BF16) {
                return DoubleLanesToBf16(to.Count, a == SilType.F64 ? value : ConvertLanes(from, wide, value));
            }

            if (b == SilType.F16 && SilType.IsInteger(a)) {
                var asDouble = a == SilType.F64 ? value : ConvertLanes(from, wide, value);
                Line($"{result} = fptrunc {Type(wide)} {asDouble} to {Type(to)}");
                return result;
            }

            var fromInteger = SilType.IntegerInfo(a);
            var toInteger = SilType.IntegerInfo(b);
            if (fromInteger is var (fromBits, fromSigned) && toInteger is var (toBits, _)) {
                Line($"{result} = {(toBits < fromBits ? "trunc" : fromSigned ? "sext" : "zext")} {Type(from)} {value} to {Type(to)}");
                return result;
            }

            if (fromInteger is var (_, signedSource)) {
                Line($"{result} = {(signedSource ? "sitofp" : "uitofp")} {Type(from)} {value} to {Type(to)}");
                return result;
            }

            if (toInteger is var (_, signedTarget)) {
                // A half is widened first, exactly, for the saturating conversion.
                var source = from;
                if (a == SilType.F16) {
                    source = new VectorType(SilType.F32, from.Count);
                    var widened = Fresh();
                    Line($"{widened} = fpext {Type(from)} {value} to {Type(source)}");
                    value = widened;
                }

                var callee = Intrinsic($"llvm.{(signedTarget ? "fptosi" : "fptoui")}.sat.{Suffix(to)}.{Suffix(source)}", Type(to), Type(source));
                Line($"{result} = call {Type(to)} {callee}({Type(source)} {value})");
                return result;
            }

            var fromWidth = SilType.FloatBits(a)!.Value;
            var toWidth = SilType.FloatBits(b)!.Value;
            Line($"{result} = {(toWidth > fromWidth ? "fpext" : "fptrunc")} {Type(from)} {value} to {Type(to)}");
            return result;
        }
            // A BF16 lane is its bits, an i16, as a scalar BF16 is (LlvmEmitter's
        // Bf16ToFloat says why): these are the scalar's widening and
        // narrowing, lane by lane, so a lane rounds as the scalar does.

        /// <summary>A constant vector of one i32 in every lane.</summary>
        static string I32Lanes(int count, string value) => Constant(new VectorType(SilType.I32, count), value);

        /// <summary>The floats BF16 lanes widen to exactly: each one's bits, the float's top sixteen.</summary>
        string Bf16LanesToFloat(int count, string value) {
            var (wide, shifted, result) = (Fresh(), Fresh(), Fresh());
            Line($"{wide} = zext <{count} x i16> {value} to <{count} x i32>");
            Line($"{shifted} = shl <{count} x i32> {wide}, {I32Lanes(count, "16")}");
            Line($"{result} = bitcast <{count} x i32> {shifted} to <{count} x float>");
            return result;
        }

        /// <summary>The doubles BF16 lanes widen to exactly.</summary>
        string Bf16LanesToDouble(int count, string value) {
            var result = Fresh();
            Line($"{result} = fpext <{count} x float> {Bf16LanesToFloat(count, value)} to <{count} x double>");
            return result;
        }

        /// <summary>Each float rounded to the nearest BF16, ties to even; a NaN stays one, made quiet.</summary>
        string FloatLanesToBf16(int count, string value) {
            var i = $"<{count} x i32>";
            var (bits, high, odd, bias, rounded, roundedHigh, quiet, isNaN, chosen, result) =
                (Fresh(), Fresh(), Fresh(), Fresh(), Fresh(), Fresh(), Fresh(), Fresh(), Fresh(), Fresh());
            Line($"{bits} = bitcast <{count} x float> {value} to {i}");
            Line($"{high} = lshr {i} {bits}, {I32Lanes(count, "16")}");
            Line($"{odd} = and {i} {high}, {I32Lanes(count, "1")}");
            Line($"{bias} = add {i} {odd}, {I32Lanes(count, "32767")}");
            Line($"{rounded} = add {i} {bits}, {bias}");
            Line($"{roundedHigh} = lshr {i} {rounded}, {I32Lanes(count, "16")}");
            Line($"{quiet} = or {i} {high}, {I32Lanes(count, "64")}");
            Line($"{isNaN} = fcmp uno <{count} x float> {value}, {value}");
            Line($"{chosen} = select <{count} x i1> {isNaN}, {i} {quiet}, {i} {roundedHigh}");
            Line($"{result} = trunc {i} {chosen} to <{count} x i16>");
            return result;
        }

        /// <summary>
        ///     Each double rounded once to the nearest BF16: through a float
        ///     rounded to odd, as the scalar's DoubleToBf16, so the second
        ///     rounding never lands on a tie the first made. A NaN is the quiet one.
        /// </summary>
        string DoubleLanesToBf16(int count, string value) {
            var (f, d, i) = ($"<{count} x float>", $"<{count} x double>", $"<{count} x i32>");
            var (single, back, inexact, magnitude, finite, adjust, bits) = (Fresh(), Fresh(), Fresh(), Fresh(), Fresh(), Fresh(), Fresh());
            var (backMagnitude, valueMagnitude, away, down, towardZero, odd, adjusted, oddSingle, isNaN, result) =
                (Fresh(), Fresh(), Fresh(), Fresh(), Fresh(), Fresh(), Fresh(), Fresh(), Fresh(), Fresh());
            var infinity = Constant(new VectorType(SilType.F32, count), "0x7FF0000000000000");
            Line($"{single} = fptrunc {d} {value} to {f}");
            Line($"{back} = fpext {f} {single} to {d}");
            Line($"{inexact} = fcmp one {d} {back}, {value}");
            Line($"{magnitude} = call {f} {Intrinsic($"llvm.fabs.v{count}f32", f, f)}({f} {single})");
            Line($"{finite} = fcmp one {f} {magnitude}, {infinity}");
            Line($"{adjust} = and <{count} x i1> {inexact}, {finite}");
            Line($"{bits} = bitcast {f} {single} to {i}");
            Line($"{backMagnitude} = call {d} {Intrinsic($"llvm.fabs.v{count}f64", d, d)}({d} {back})");
            Line($"{valueMagnitude} = call {d} {Intrinsic($"llvm.fabs.v{count}f64", d, d)}({d} {value})");
            Line($"{away} = fcmp ogt {d} {backMagnitude}, {valueMagnitude}");
            Line($"{down} = sub {i} {bits}, {I32Lanes(count, "1")}");
            Line($"{towardZero} = select <{count} x i1> {away}, {i} {down}, {i} {bits}");
            Line($"{odd} = or {i} {towardZero}, {I32Lanes(count, "1")}");
            Line($"{adjusted} = select <{count} x i1> {adjust}, {i} {odd}, {i} {bits}");
            Line($"{oddSingle} = bitcast {i} {adjusted} to {f}");
            var narrowed = FloatLanesToBf16(count, oddSingle);
            Line($"{isNaN} = fcmp uno {d} {value}, {value}");
            Line($"{result} = select <{count} x i1> {isNaN}, <{count} x i16> {Constant(new VectorType(SilType.BF16, count), "32704")}, <{count} x i16> {narrowed}");
            return result;
        }
    }
}

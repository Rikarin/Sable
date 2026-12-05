using System.Text;
using Sable.SIL;

namespace Sable.CodeGen;

/// <summary>
///     <c>@vectorised</c> functions (docs/04 §3.8): compiled once for the
///     target's baseline and, on x86-64, once more for a processor with AVX2
///     and once for one with AVX-512, with a function of the plain name that
///     calls the one the processor the program runs on can run. They do
///     exactly the same: what LLVM makes of the same IR with more
///     instructions to choose from, and nothing fused or reassociated, as
///     nothing says it may be. The one thing that differs is the builtin
///     <c>vector_bytes</c>, each build's registers' size (16, 32 or 64), with
///     which the library takes steps of a register where the build has wider
///     ones (<see cref="VectorBytes" />).
/// </summary>
public sealed partial class LlvmEmitter {
    const string BaselineSuffix = "$baseline";
    const string WideSuffix = "$avx2";
    const string WidestSuffix = "$avx512";

    /// <summary>What the runtime's <c>PROCESSOR_AVX2</c> (processor.c) promises.</summary>
    internal const string WideFeatures = "+avx2,+bmi,+bmi2,+popcnt";

    /// <summary>What its <c>PROCESSOR_AVX512</c> promises: those, and AVX-512's F, VL, BW and DQ.</summary>
    internal const string WidestFeatures = WideFeatures + ",+avx512f,+avx512vl,+avx512bw,+avx512dq";

    /// <summary>The features of the AVX2 build and of the functions it has copies of (<see cref="BuildCopies" />).</summary>
    internal const string WideTarget = $"\"target-features\"=\"{WideFeatures}\"";

    /// <summary>The same for AVX-512.</summary>
    internal const string WidestTarget = $"\"target-features\"=\"{WidestFeatures}\"";

    internal const string WideAttributes = $"noinline {WideTarget}";

    internal const string WidestAttributes = $"noinline {WidestTarget}";

    /// <summary>The size of the vector registers a build of a function has: what <c>vector_bytes</c> is in it.</summary>
    static int VectorBytes(string suffix) => suffix switch {
        WideSuffix => 32,
        WidestSuffix => 64,
        _ => 16,
    };

    void Function(SilFunction function, StringBuilder output) {
        if (!Dispatched(function) || BuildCopies(function) is not { } copies) {
            output.Append(new FunctionEmitter(this, function).Emit()).Append('\n');
            return;
        }

        // Every copy is known before any build that calls it is written.
        var fresh = copies.Where(c => _buildCopied.Add(c.Name)).ToList();
        output.Append(new FunctionEmitter(this, function, BaselineSuffix).Emit()).Append('\n');
        output.Append(new FunctionEmitter(this, function, WideSuffix).Emit()).Append('\n');
        output.Append(new FunctionEmitter(this, function, WidestSuffix).Emit()).Append('\n');
        foreach (var copy in fresh) {
            output.Append(new FunctionEmitter(this, copy, WideSuffix, copy: true).Emit()).Append('\n');
            output.Append(new FunctionEmitter(this, copy, WidestSuffix, copy: true).Emit()).Append('\n');
        }

        var type = ReturnType(function.Type);
        var parameters = function.Entry.Arguments.Select(static (a, i) => a.Type is AddressType ? $"ptr noalias %p{i}" : $"{ParameterType(a.Type)} %p{i}");
        var arguments = string.Join(", ", function.Entry.Arguments.Select(static (a, i) => a.Type is AddressType ? $"ptr %p{i}" : $"{ParameterType(a.Type)} %p{i}"));
        string Call(string suffix) =>
            type == "void"
                ? $"  tail call void @{Global(function.Name + suffix)}({arguments})\n  ret void\n"
                : $"  %{suffix[1..]}.result = tail call {type} @{Global(function.Name + suffix)}({arguments})\n  ret {type} %{suffix[1..]}.result\n";

        var linkage = Linkage(function.Name);
        var comdat = Comdat("@" + Global(function.Name), linkage) is { Length: > 0 } ? " comdat" : "";
        var inline = function.Inline == SilInline.Never ? " noinline" : "";
        // Asked once for the program, and kept in the runtime's word (1 is
        // AVX2, 2 AVX-512 and never without 1). sable_vector_available asks;
        // the word is read again after it, for the AVX-512 bit.
        output.Append($"define {linkage}{type} @{Global(function.Name)}({string.Join(", ", parameters)}) nounwind{inline}{comdat} {{\n")
            .Append("entry:\n  %known = load atomic i32, ptr @sable_processor_known monotonic, align 4\n")
            .Append("  %asked = icmp ne i32 %known, 0\n")
            .Append("  br i1 %asked, label %choose, label %ask, !prof !{!\"branch_weights\", i32 1000, i32 1}\n")
            .Append("ask:\n  %answer = call zeroext i1 @sable_vector_available()\n  %found = load atomic i32, ptr @sable_processor_known monotonic, align 4\n  br label %choose\n")
            .Append("choose:\n  %features = phi i32 [ %known, %entry ], [ %found, %ask ]\n")
            .Append("  %widest.bit = and i32 %features, 2\n  %widest = icmp ne i32 %widest.bit, 0\n")
            .Append("  br i1 %widest, label %avx512, label %narrower\n")
            .Append("narrower:\n  %wide.bit = and i32 %features, 1\n  %wide = icmp ne i32 %wide.bit, 0\n")
            .Append("  br i1 %wide, label %avx2, label %baseline\n")
            .Append("avx512:\n").Append(Call(WidestSuffix))
            .Append("avx2:\n").Append(Call(WideSuffix))
            .Append("baseline:\n").Append(Call(BaselineSuffix))
            .Append("}\n\n");
    }

    /// <summary>
    ///     Whether the function is compiled for each width, with a function of
    ///     the plain name choosing: <c>@vectorised</c>, on x86-64, taking and
    ///     giving no vector. One that passes a value held in memory keeps its
    ///     own signature: it is written once.
    /// </summary>
    bool Dispatched(SilFunction function) =>
        function.Vectorised && _target.Triple.StartsWith("x86_64", StringComparison.Ordinal) && !PassesVectors(function)
        && !ReturnsInMemory(function.Type) && !ThrowsInMemory(function.Type) && !function.Type.Parameters.Any(SilType.IsInMemory);

    /// <summary>
    ///     The functions every build of a <c>@vectorised</c> one has copies
    ///     of its own (same suffix, same features) for the AVX2 and AVX-512
    ///     builds, whose calls go to those copies (<see cref="FunctionEmitter" />'s
    ///     <c>Callee</c>).
    /// </summary>
    readonly HashSet<string> _buildCopied = new(StringComparer.Ordinal);

    /// <summary>
    ///     The functions a build of <paramref name="function" /> for AVX2 or
    ///     AVX-512 must have its own copies of, or null where one has no body
    ///     here to copy and a vector crosses the call: then the function is
    ///     compiled once, for the baseline.
    ///     <para>
    ///         Two kinds. One whose call passes or gives a vector: a vector is
    ///         in registers that are not the same with AVX2 as without
    ///         (a 32-byte one in a ymm register, or in two xmm ones or memory;
    ///         a mask in a k register with AVX-512), so the two sides of the
    ///         call must be compiled for the same features. And one that is
    ///         <c>alwaysinline</c>: LLVM inlines it into the build at any
    ///         optimisation level, so it is part of the build, and its own
    ///         calls must be the build's; and <c>vector_bytes</c> in it is the
    ///         build's, as it is where the optimiser inlined it in SIL. Without
    ///         this, a debug build inlined an unfeatured <c>alwaysinline</c>
    ///         function into the AVX2 one, whose calls then passed 32-byte
    ///         vectors from AVX2 code to code without it: what clang 23 read
    ///         one way and LLVM 18 and 19 another (Adler-32's sums were wrong).
    ///     </para>
    ///     <para>
    ///         Copies rather than marking those functions <c>alwaysinline</c>:
    ///         one may be recursive or large, and inlining changes nothing of
    ///         what the program does but its size. Rather than compiling them
    ///         unfeatured with vectors passed in memory: the build would then
    ///         be slower than the baseline. Only what each build reaches is
    ///         copied, once for the program.
    ///     </para>
    /// </summary>
    List<SilFunction>? BuildCopies(SilFunction function) {
        var found = new List<SilFunction>();
        var seen = new HashSet<string>(StringComparer.Ordinal) { function.Name };
        var work = new Stack<SilFunction>();
        work.Push(function);
        while (work.TryPop(out var caller)) {
            foreach (var instruction in caller.Blocks.SelectMany(static b => b.Instructions)) {
                if (instruction is not (ApplyInst or TryApplyInst)) {
                    continue;
                }

                var vectors = HoldsVector(instruction is TryApplyInst tried ? tried.ResultType : instruction.Type) || instruction.Operands.Skip(1).Any(static o => HoldsVector(o.Type));
                var callee = instruction.Operands[0] is FunctionRefInst reference ? _module!.Find(reference.Function) : null;
                if (callee is { Blocks.Count: > 0 } && !callee.Type.IsAsync && !Dispatched(callee) && (vectors || callee.Inline == SilInline.Always)) {
                    if (seen.Add(callee.Name)) {
                        found.Add(callee);
                        work.Push(callee);
                    }
                } else if (vectors) {
                    return null;
                }
            }
        }

        return found;
    }

    /// <summary>The name a build with <paramref name="suffix" /> calls <paramref name="callee" /> by: its own copy, if it has one.</summary>
    string BuildCallee(string callee, string suffix) =>
        suffix is WideSuffix or WidestSuffix && _buildCopied.Contains(callee) ? callee + suffix : callee;

    /// <summary>
    ///     Whether the function gives a vector to another function, or takes
    ///     one: in registers, which are not the same ones with AVX2 as without,
    ///     so that the two sides of a call would not agree.
    /// </summary>
    static bool PassesVectors(SilFunction function) =>
        HoldsVector(function.Type.Result) || function.Entry.Arguments.Any(static a => HoldsVector(a.Type))
        || function.Blocks.SelectMany(static b => b.Instructions)
            .Any(static i => i is ApplyInst or TryApplyInst && (HoldsVector(i is TryApplyInst tried ? tried.ResultType : i.Type) || i.Operands.Any(static o => HoldsVector(o.Type))));

    /// <summary>Whether a value of the type is, or has in it, a vector — not behind a reference.</summary>
    static bool HoldsVector(SilType type) =>
        type switch {
            VectorType => true,
            TupleType tuple => tuple.Elements.Any(HoldsVector),
            StructType structType => structType.Fields.Any(static f => HoldsVector(f.Type)),
            EnumType enumType => enumType.Cases.Any(static c => c.Payload is { } payload && HoldsVector(payload)),
            _ => false,
        };
}

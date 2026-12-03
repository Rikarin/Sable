using System.Diagnostics;

namespace Sable.CodeGen.Tests;

/// <summary>
///     C interop, built and run (SYNTAX.md §24): Sable calling C's functions
///     with C's calling convention, and C calling Sable's — scalars, and
///     structs of each shape the ABI passes differently.
/// </summary>
/// <remarks>Like every native test, these pass vacuously where there is no C compiler.</remarks>
public sealed class InteropTests {
    const string Structs = """
                           struct Small {
                               a: U8
                               b: Bool
                               c: I16
                           }

                           struct Mixed {
                               x: F64
                               n: I32
                           }

                           struct Big {
                               a: Int
                               b: Int
                               c: Int
                               d: I8
                           }

                           struct F3 {
                               a: F32
                               b: F32
                               c: F32
                           }

                           """;

    [Fact]
    public void SableCallsTheCLibrary() {
        if (!Programs.CanBuild) {
            return;
        }

        var run = Programs.BuildAndRun(
            """
            module Main

            struct DivT {
                quot: I32
                rem: I32
            }

            struct LDivT {
                quot: Int
                rem: Int
            }

            struct Complex {
                re: F64
                im: F64
            }

            @extern("c", "abs")
            fn cAbs(_ x: I32) -> I32

            @extern("c")
            fn llabs(_ x: Int) -> Int

            @extern("c", "div")
            fn cDiv(_ a: I32, _ b: I32) -> DivT

            @extern("c", "lldiv")
            fn cLdiv(_ a: Int, _ b: Int) -> LDivT

            @extern("c", "cabs")
            fn cAbsComplex(_ z: Complex) -> F64

            fn main() {
                print(cAbs(-5))
                print(llabs(-50000000000))
                let d = cDiv(17, 5)
                print("\(d.quot) \(d.rem)")
                let l = cLdiv(100000000000, 7)
                print("\(l.quot) \(l.rem)")
                print(cAbsComplex(Complex(re: 3.0, im: 4.0)))
            }
            """
        );

        Assert.Equal("5\n50000000000\n3 2\n14285714285 5\n5.0\n", run.Stdout);
    }

    [Fact]
    public void CCallsSableThroughItsExportedName() {
        if (!Programs.CanBuild) {
            return;
        }

        // C's own compiler on the other side: what it passes and expects is
        // the platform's convention, not this compiler's idea of it.
        const string c = """
                         #include <stdint.h>
                         #include <stdbool.h>
                         typedef struct { uint8_t a; bool b; int16_t c; } Small;
                         typedef struct { double x; int32_t n; } Mixed;
                         typedef struct { int64_t a, b, c; int8_t d; } Big;
                         typedef struct { float a, b, c; } F3;
                         Big sable_grow(Big big, int64_t by);
                         Mixed sable_mix(Mixed m, Small s);
                         bool sable_negative(int8_t n);
                         Big c_grow(Big big, int64_t by) { Big r = sable_grow(big, by); r.a += 1000; return r; }
                         Mixed c_mix(Mixed m, Small s) { Mixed r = sable_mix(m, s); r.n += 1000; return r; }
                         F3 c_rotate(F3 f) { F3 r = { f.c, f.a, f.b + 0.5f }; return r; }
                         Small c_small(Small s) { Small r = { (uint8_t)(s.a + 1), !s.b, (int16_t)(s.c * 2) }; return r; }
                         int32_t c_negatives(int8_t a, int8_t b) { return sable_negative(a) + sable_negative(b); }
                         """;

        var source = $$"""
                       module Main

                       {{Structs}}
                       @export("c", "sable_grow")
                       fn grow(_ big: Big, _ by: Int) -> Big {
                           return Big(a: big.a + by, b: big.b + by, c: big.c + by, d: big.d + 1)
                       }

                       @export("c", "sable_mix")
                       fn mix(_ m: Mixed, _ s: Small) -> Mixed {
                           return Mixed(x: m.x * 2.0, n: m.n + I32(s.c) + I32(s.a))
                       }

                       @export("sable_negative")
                       fn negative(_ n: I8) -> Bool => n < 0

                       @extern("c", "c_grow")
                       fn cGrow(_ big: Big, _ by: Int) -> Big

                       @extern("c", "c_mix")
                       fn cMix(_ m: Mixed, _ s: Small) -> Mixed

                       @extern("c")
                       fn c_rotate(_ f: F3) -> F3

                       @extern("c")
                       fn c_small(_ s: Small) -> Small

                       @extern("c")
                       fn c_negatives(_ a: I8, _ b: I8) -> I32

                       fn main() {
                           let g = cGrow(Big(a: 1, b: 2, c: 3, d: 4), 10)
                           print("\(g.a) \(g.b) \(g.c) \(g.d)")
                           let m = cMix(Mixed(x: 1.5, n: 7), Small(a: 200, b: true, c: -3))
                           print("\(m.x) \(m.n)")
                           let f = c_rotate(F3(a: 1.0, b: 2.0, c: 3.0))
                           print("\(f.a) \(f.b) \(f.c)")
                           let s = c_small(Small(a: 41, b: false, c: -300))
                           print("\(s.a) \(s.b) \(s.c)")
                           print(c_negatives(-1, 1))
                       }
                       """;

        Assert.Equal("1011 12 13 5\n3.0 1204\n3.0 1.0 2.5\n42 true -600\n1\n", BuildWithC(source, c));
    }

    // Shapes System V x86-64 passes in registers only while enough are left.
    const string RegisterStructs = """
                                   struct Pair {
                                       a: Int
                                       b: Int
                                   }

                                   struct DPair {
                                       x: F64
                                       y: F64
                                   }

                                   struct Mixed {
                                       x: F64
                                       n: I32
                                   }

                                   struct Big {
                                       a: Int
                                       b: Int
                                       c: Int
                                       d: I8
                                   }

                                   struct Triple {
                                       x: F64
                                       y: F64
                                       z: F64
                                   }

                                   """;

    const string RegisterC = """
                             #include <stdint.h>
                             typedef struct { int64_t a, b; } Pair;
                             typedef struct { double x, y; } DPair;
                             typedef struct { double x; int32_t n; } Mixed;
                             typedef struct { int64_t a, b, c; int8_t d; } Big;
                             int64_t sable_five(int64_t a, int64_t b, int64_t c, int64_t d, int64_t e, Pair p, int64_t f);
                             int64_t c_five(int64_t a, int64_t b, int64_t c, int64_t d, int64_t e, Pair p, int64_t f) {
                                 return a + b + c + d + e + p.a * 100 + p.b * 1000 + f * 10000;
                             }
                             double c_many(double a, double b, double c, double d, double e, double f, double g, DPair p, double h) {
                                 return a + b + c + d + e + f + g + p.x * 100 + p.y * 1000 + h * 10000;
                             }
                             Mixed c_tail(int64_t a, int64_t b, int64_t c, int64_t d, int64_t e, Mixed m) {
                                 Mixed r = { m.x + (double)(a + b + c + d + e), m.n * 2 };
                                 return r;
                             }
                             Big c_sret(int64_t a, int64_t b, int64_t c, int64_t d, Pair p) {
                                 Big r = { a + b + c + d, p.a, p.b, 9 };
                                 return r;
                             }
                             int64_t c_calls_five(void) { Pair p = { 6, 7 }; return sable_five(1, 2, 3, 4, 5, p, 8); }
                             typedef struct { double x, y, z; } Triple;
                             Triple sable_triple(double x);
                             Triple c_triple(Triple t) { Triple r = { t.z, t.x + 1, t.y * 2 }; return r; }
                             double c_calls_triple(void) { Triple t = sable_triple(2); return t.x + t.y * 10 + t.z * 100; }
                             """;

    const string RegisterProgram = $$"""
                                     module Main

                                     {{RegisterStructs}}
                                     @extern("c")
                                     fn c_five(_ a: Int, _ b: Int, _ c: Int, _ d: Int, _ e: Int, _ p: Pair, _ f: Int) -> Int

                                     @extern("c")
                                     fn c_many(_ a: F64, _ b: F64, _ c: F64, _ d: F64, _ e: F64, _ f: F64, _ g: F64, _ p: DPair, _ h: F64) -> F64

                                     @extern("c")
                                     fn c_tail(_ a: Int, _ b: Int, _ c: Int, _ d: Int, _ e: Int, _ m: Mixed) -> Mixed

                                     @extern("c")
                                     fn c_sret(_ a: Int, _ b: Int, _ c: Int, _ d: Int, _ p: Pair) -> Big

                                     @extern("c")
                                     fn c_calls_five() -> Int

                                     // Three doubles: in memory on x86-64, in d0-d2 on arm64 (a homogeneous aggregate).
                                     @extern("c")
                                     fn c_triple(_ t: Triple) -> Triple

                                     @extern("c")
                                     fn c_calls_triple() -> F64

                                     @export("sable_triple")
                                     fn triple(_ x: F64) -> Triple {
                                         return Triple(x: x, y: x * 3.0, z: x * 5.0)
                                     }

                                     @export("sable_five")
                                     fn five(_ a: Int, _ b: Int, _ c: Int, _ d: Int, _ e: Int, _ p: Pair, _ f: Int) -> Int {
                                         return a + b + c + d + e + p.a * 100 + p.b * 1000 + f * 10000
                                     }

                                     fn main() {
                                         print(c_five(1, 2, 3, 4, 5, Pair(a: 6, b: 7), 8))
                                         print(c_many(1.0, 2.0, 3.0, 4.0, 5.0, 6.0, 7.0, DPair(x: 8.0, y: 9.0), 10.0))
                                         let m = c_tail(1, 2, 3, 4, 5, Mixed(x: 1.5, n: 7))
                                         print("\(m.x) \(m.n)")
                                         let s = c_sret(1, 2, 3, 4, Pair(a: 5, b: 6))
                                         print("\(s.a) \(s.b) \(s.c) \(s.d)")
                                         print(c_calls_five())
                                         let t = c_triple(Triple(x: 1.5, y: 2.5, z: 3.5))
                                         print("\(t.x) \(t.y) \(t.z)")
                                         print(c_calls_triple())
                                     }
                                     """;

    const string RegisterOutput = "87615\n109828.0\n16.5 14\n10 5 6 9\n87615\n3.5 2.5 5.0\n1062.0\n";

    /// <summary>
    ///     A struct whose parts no longer all fit in the registers left goes
    ///     whole on the stack, as System V x86-64 says — after five integers,
    ///     a pair of them; after seven doubles, a pair of those; after an
    ///     sret pointer and four integers, a pair again — while one that fits
    ///     the registers left still goes in them. Run on this machine, and on
    ///     x86-64 where this one can run it (natively, or under Rosetta).
    /// </summary>
    [Fact]
    public void AStructGoesWholeOnTheStackWhenTheRegistersRunOut() {
        if (!Programs.CanBuild) {
            return;
        }

        Assert.Equal(RegisterOutput, BuildWithC(RegisterProgram, RegisterC));
        if (NativeTarget.Host.Arch != "x86_64" && OperatingSystem.IsMacOS() && Rosetta()) {
            Assert.Equal(RegisterOutput, BuildWithC(RegisterProgram, RegisterC, NativeTarget.Of("x86_64-apple-darwin")));
        }
    }

    const string LayoutC = """
                           #include <stdint.h>
                           #include <stddef.h>
                           typedef struct __attribute__((packed)) { uint8_t tag; uint32_t length; uint16_t flags; } Header;
                           typedef struct { _Alignas(16) float x; float y; } Vec;
                           typedef struct { uint8_t a; Vec v; Header h; } Holder;
                           Header sable_header(Header h);
                           Header c_header(Header h) { Header r = sable_header(h); r.length += 1000; return r; }
                           Vec c_vec(Vec v) { Vec r = { v.y, v.x + 1 }; return r; }
                           Holder c_holder(Holder h) { h.a += 1; h.v.y += 1; h.h.length += 2; return h; }
                           int64_t c_layout(void) {
                               return (int64_t)(sizeof(Header) * 1000000 + sizeof(Vec) * 10000 + sizeof(Holder) * 100 + offsetof(Holder, h));
                           }
                           """;

    const string LayoutProgram = """
                                 module Main

                                 @packed
                                 struct Header {
                                     var tag: U8
                                     var length: U32
                                     var flags: U16
                                 }

                                 @align(16)
                                 struct Vec {
                                     var x: F32
                                     var y: F32
                                 }

                                 struct Holder {
                                     var a: U8
                                     var v: Vec
                                     var h: Header
                                 }

                                 @export("c", "sable_header")
                                 fn header(_ h: Header) -> Header {
                                     return Header(tag: h.tag + 1, length: h.length * 2, flags: h.flags + 3)
                                 }

                                 @extern("c")
                                 fn c_header(_ h: Header) -> Header

                                 @extern("c")
                                 fn c_vec(_ v: Vec) -> Vec

                                 @extern("c")
                                 fn c_holder(_ h: Holder) -> Holder

                                 @extern("c")
                                 fn c_layout() -> Int

                                 fn main() {
                                     let h = c_header(Header(tag: 7, length: 21, flags: 40000))
                                     print("\(h.tag) \(h.length) \(h.flags)")
                                     let v = c_vec(Vec(x: 1.5, y: 2.5))
                                     print("\(v.x) \(v.y)")
                                     let held = c_holder(Holder(a: 1, v: Vec(x: 3, y: 4), h: Header(tag: 9, length: 70000, flags: 1)))
                                     print("\(held.a) \(held.v.x) \(held.v.y) \(held.h.tag) \(held.h.length) \(held.h.flags)")
                                     print(c_layout())
                                 }
                                 """;

    /// <summary>
    ///     '@packed' and '@align(16)' lay a struct out as C's packed and
    ///     '_Alignas(16)' ones are, and C passes them as it would its own: a
    ///     packed struct with misaligned fields in memory on x86-64, an
    ///     over-aligned one in an even pair of registers on arm64, a struct
    ///     holding both, padded, through memory.
    /// </summary>
    [Fact]
    public void PackedAndAlignedStructsAreCs() {
        if (!Programs.CanBuild) {
            return;
        }

        const string output = "8 1042 40003\n2.5 2.5\n2 3.0 5.0 9 70002 1\n7164832\n";
        Assert.Equal(output, BuildWithC(LayoutProgram, LayoutC));
        if (NativeTarget.Host.Arch != "x86_64" && OperatingSystem.IsMacOS() && Rosetta()) {
            Assert.Equal(output, BuildWithC(LayoutProgram, LayoutC, NativeTarget.Of("x86_64-apple-darwin")));
        }
    }

    /// <summary>The declarations each target's C sees, as clang declares the same C functions.</summary>
    [Theory]
    [InlineData("x86_64-unknown-linux-gnu", "declare i64 @\"c_five\"(i64, i64, i64, i64, i64, ptr byval({ i64, i64 }) align 8, i64)")]
    [InlineData("x86_64-unknown-linux-gnu", "declare double @\"c_many\"(double, double, double, double, double, double, double, ptr byval({ double, double }) align 8, double)")]
    [InlineData("x86_64-unknown-linux-gnu", "declare { double, i64 } @\"c_tail\"(i64, i64, i64, i64, i64, { double, i64 })")]
    [InlineData("x86_64-unknown-linux-gnu", "declare void @\"c_sret\"(ptr sret({ i64, i64, i64, i8 }) align 8, i64, i64, i64, i64, ptr byval({ i64, i64 }) align 8)")]
    [InlineData("wasm32-wasi", "declare void @\"c_tail\"(ptr sret({ double, i32 }) align 8, i64, i64, i64, i64, i64, ptr byval({ double, i32 }) align 8)")]
    [InlineData("wasm32-wasi", "declare i64 @\"c_five\"(i64, i64, i64, i64, i64, ptr byval({ i64, i64 }) align 8, i64)")]
    [InlineData("wasm32-wasi", "declare i32 @\"c_one\"(i32, ptr byval({ float, float, float }) align 4)")]
    [InlineData("wasm32-wasi", "declare void @\"c_f3\"(ptr sret({ float, float, float }) align 4, ptr byval({ float, float, float }) align 4)")]
    // Three doubles, 24 bytes: a homogeneous aggregate AAPCS64 returns in d0-d2, as it passes one; x86-64 through memory.
    [InlineData("aarch64-apple-darwin", "declare [3 x double] @\"c_d3\"([3 x double])")]
    [InlineData("aarch64-unknown-linux-gnu", "declare [3 x double] @\"c_d3\"([3 x double])")]
    [InlineData("x86_64-unknown-linux-gnu", "declare void @\"c_d3\"(ptr sret({ double, double, double }) align 8, ptr byval({ double, double, double }) align 8)")]
    public void EachTargetPassesStructsAsItsC(string triple, string declaration) {
        const string extra = """
                             struct One {
                                 v: I32
                             }

                             struct F3 {
                                 a: F32
                                 b: F32
                                 c: F32
                             }

                             @extern("c")
                             fn c_one(_ o: One, _ f: F3) -> One

                             @extern("c")
                             fn c_f3(_ f: F3) -> F3

                             struct D3 {
                                 a: F64
                                 b: F64
                                 c: F64
                             }

                             @extern("c")
                             fn c_d3(_ d: D3) -> D3

                             """;
        var target = NativeTarget.Of(triple);
        var source = RegisterProgram.Replace("fn main() {", extra + "fn main() {\n    print(c_one(One(v: 1), F3(a: 1.0, b: 2.0, c: 3.0)).v)\n    print(c_f3(F3(a: 1.0, b: 2.0, c: 3.0)).a)\n    print(c_d3(D3(a: 1.0, b: 2.0, c: 3.0)).c)", StringComparison.Ordinal);
        var tree = SyntaxTree.Parse(new SourceText(source, "test.sb"), Pipeline.ParseOptionsFor(true, target));
        var result = Pipeline.Compile([tree], target: target);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        Assert.Contains(declaration + "\n", result.LlvmIr!, StringComparison.Ordinal);
    }

    /// <summary>
    ///     A variadic C function (CVarArg...): each call declares it for the
    ///     types it passes, and calls it with C's '...' and its promotions.
    /// </summary>
    [Fact]
    public void SableCallsAVariadicCFunction() {
        if (!Programs.CanBuild) {
            return;
        }

        // C reads what follows its fixed parameters as its default
        // promotions leave it: an I8 and a Bool as an int, an F32 as a double.
        const string c = """
                         #include <stdarg.h>
                         #include <stdint.h>
                         int64_t c_add(int32_t n, ...) {
                             va_list args;
                             va_start(args, n);
                             int64_t total = 0;
                             for (int32_t i = 0; i < n; i++) total += va_arg(args, int64_t);
                             va_end(args);
                             return total;
                         }
                         double c_mix(int32_t tag, ...) {
                             va_list args;
                             va_start(args, tag);
                             int64_t a = va_arg(args, int64_t);
                             int b = va_arg(args, int);
                             double f = va_arg(args, double);
                             int t = va_arg(args, int);
                             uint32_t u = va_arg(args, uint32_t);
                             double d = va_arg(args, double);
                             va_end(args);
                             return tag * 1000000.0 + a * 1000 + b * 100 + f * 10 + t + u + d;
                         }
                         """;

        const string source = """
                              module Main

                              @extern("c")
                              fn c_add(_ n: I32, _ values: CVarArg...) -> Int

                              @extern("c")
                              fn c_mix(_ tag: I32, _ rest: CVarArg...) -> F64

                              fn main() {
                                  print(c_add(0))
                                  print(c_add(3, 1, 20, 300))
                                  let small: I8 = -3
                                  let half: F32 = 0.5
                                  let big: U32 = 4000000000
                                  print(c_mix(2, 7, small, half, true, big, 0.25))
                              }
                              """;

        Assert.Equal("0\n321\n4002006706.25\n", BuildWithC(source, c));
        if (NativeTarget.Host.Arch != "x86_64" && OperatingSystem.IsMacOS() && Rosetta()) {
            Assert.Equal("0\n321\n4002006706.25\n", BuildWithC(source, c, NativeTarget.Of("x86_64-apple-darwin")));
        }
    }

    /// <summary>
    ///     '@export var': C reads and writes the variable's storage by its C
    ///     name, and sees what Sable wrote, the initial value among it.
    /// </summary>
    [Fact]
    public void CReadsAndWritesAnExportedVariable() {
        if (!Programs.CanBuild) {
            return;
        }

        const string c = """
                         #include <stdint.h>
                         #include <stdbool.h>
                         extern int64_t sable_counter;
                         extern double sable_scale;
                         extern bool sable_ready;
                         extern const int32_t sable_limit;
                         int64_t c_bump(void) { sable_counter += 10; sable_ready = !sable_ready; return sable_counter * (int64_t)sable_scale + sable_limit; }
                         """;

        const string source = """
                              module Main

                              @export("sable_counter")
                              var counter: Int = 5

                              @export("c", "sable_scale")
                              var scale: F64 = 2.0

                              @export("sable_ready")
                              var ready = false

                              @export("sable_limit")
                              let limit: I32 = 7

                              @extern("c")
                              fn c_bump() -> Int

                              fn main() {
                                  counter = counter + 1
                                  print(c_bump())
                                  print("\(counter) \(ready)")
                                  scale = 3.0
                                  print(c_bump())
                              }
                              """;

        Assert.Equal("39\n16 true\n85\n", BuildWithC(source, c));
    }

    const string PointerC = """
                            #include <stdint.h>
                            #include <stdlib.h>
                            typedef struct { double x, y; } DPair;
                            typedef struct { int64_t a, b, c; int8_t d; } Big;
                            typedef struct Node { struct Node *next; int32_t value; } Node;
                            typedef DPair (*scale)(DPair, float, void *);
                            typedef Big (*grow)(Big, int8_t, void *);
                            double c_scale(scale f, void *context) { DPair p = { 1.5, 2.5 }; DPair r = f(p, 2.0f, context); return r.x * 100 + r.y; }
                            int64_t c_grow(grow f, void *context) { Big b = { 1, 2, 3, 4 }; Big r = f(b, -1, context); return r.a * 1000 + r.b * 100 + r.c * 10 + r.d; }
                            int32_t c_total(const Node *node) { int32_t t = 0; for (; node; node = node->next) t += node->value; return t; }
                            Node c_second(Node first) { return *first.next; }
                            void *c_same(void *p) { return p; }
                            static int32_t twice(int32_t n) { return n * 2; }
                            int32_t (*c_twice(void))(int32_t) { return twice; }
                            int32_t c_call(int32_t (*f)(int32_t)) { return f ? f(20) : -1; }
                            """;

    const string PointerProgram = """
                                  module Main

                                  import Sable.Interop

                                  struct DPair {
                                      x: F64
                                      y: F64
                                  }

                                  struct Big {
                                      a: Int
                                      b: Int
                                      c: Int
                                      d: I8
                                  }

                                  struct Node {
                                      next: RawPtr<Node>
                                      value: CInt
                                  }

                                  @extern("c")
                                  unsafe fn c_scale(_ f: CFunction<(DPair, F32, RawPtr<Opaque>) -> DPair>, _ context: RawPtr<Opaque>) -> F64

                                  @extern("c")
                                  unsafe fn c_grow(_ f: CFunction<(Big, I8, RawPtr<Opaque>) -> Big>, _ context: RawPtr<Opaque>) -> Int

                                  @extern("c")
                                  unsafe fn c_total(_ node: RawPtr<Node>) -> CInt

                                  @extern("c")
                                  unsafe fn c_second(_ first: Node) -> Node

                                  @extern("c")
                                  unsafe fn c_same(_ p: RawPtr<Opaque>) -> RawPtr<Opaque>

                                  @extern("c")
                                  fn c_twice() -> CFunction<(CInt) -> CInt>

                                  @extern("c")
                                  unsafe fn c_call(_ f: CFunction<(CInt) -> CInt>) -> CInt

                                  fn main() {
                                      var calls = 0
                                      let scaled = withCallback({ (p: DPair, by: F32, context: RawPtr<Opaque>) -> DPair in
                                          calls += 1
                                          return DPair(x: p.x * F64(by), y: p.y + F64(by))
                                      }) { (f: CFunction<(DPair, F32, RawPtr<Opaque>) -> DPair>, context: RawPtr<Opaque>) -> F64 in
                                          unsafe { return c_scale(f, context) }
                                      }
                                      print(scaled)
                                      let grown = withCallback({ (b: Big, by: I8, context: RawPtr<Opaque>) -> Big in
                                          calls += 1
                                          return Big(a: b.a + 1, b: b.b + 1, c: b.c + 1, d: b.d + by)
                                      }) { (f: CFunction<(Big, I8, RawPtr<Opaque>) -> Big>, context: RawPtr<Opaque>) -> Int in
                                          unsafe { return c_grow(f, context) }
                                      }
                                      print("\(grown) \(calls)")
                                      unsafe {
                                          let nodes = RawPtr<Node>.allocate(count: 2)
                                          defer { nodes.deallocate() }
                                          nodes.initialize(to: Node(next: RawPtr<Node>.null, value: 40), at: 1)
                                          nodes.initialize(to: Node(next: nodes.advanced(by: 1), value: 2))
                                          print(c_total(nodes))
                                          print(c_second(nodes.load()).value)
                                          print(c_same(nodes.cast(to: Opaque.self)) == nodes.cast(to: Opaque.self))
                                          print(c_twice().function()(21))
                                          print(c_call(c_twice()))
                                          print(c_call(cFunction { (n: CInt) -> CInt in n + 1 }))
                                          print(c_call(CFunction<(CInt) -> CInt>.null))
                                      }
                                  }
                                  """;

    /// <summary>
    ///     Pointers, functions and closures with a context cross both ways, and
    ///     a callback is passed structs and floats as C's own function is
    ///     (Sable.Interop): C's compiler on the other side.
    /// </summary>
    [Fact]
    public void PointersAndCallbacksCrossAsCs() {
        if (!Programs.CanBuild) {
            return;
        }

        const string output = "304.5\n2343 2\n42\n40\ntrue\n42\n40\n21\n-1\n";
        Assert.Equal(output, BuildWithC(PointerProgram, PointerC));
        if (NativeTarget.Host.Arch != "x86_64" && OperatingSystem.IsMacOS() && Rosetta()) {
            Assert.Equal(output, BuildWithC(PointerProgram, PointerC, NativeTarget.Of("x86_64-apple-darwin")));
        }
    }

    // Structs with inline arrays in them, and unions as their storage (as
    // bindgen binds them), of floats, of integers and of both: of one to four
    // elements, which go in registers, and larger, which go through memory.
    const string ArrayC = """
                          #include <stdint.h>
                          typedef struct { float q[4]; } Q4;
                          typedef struct { double d[2]; } D2;
                          typedef struct { float q[3]; } F3;
                          typedef struct { float f[2]; int32_t n; } FN;
                          typedef struct { int32_t i[4]; } I4;
                          typedef struct { int8_t b[3]; } B3;
                          typedef struct { float q[5]; } F5;
                          typedef struct { int64_t a[3]; } L3;
                          typedef struct { struct { float r[2]; } m[2]; } M22;
                          typedef union { float f; uint32_t u; } FU;
                          typedef union { float a[2]; float b; } FF;
                          Q4 c_q4(Q4 v, float k) { Q4 r; for (int i = 0; i < 4; i++) r.q[i] = v.q[3 - i] * k; return r; }
                          D2 c_d2(D2 v) { D2 r = {{ v.d[1], v.d[0] + 0.5 }}; return r; }
                          F3 c_f3(F3 v) { F3 r = {{ v.q[2], v.q[0], v.q[1] + 0.25f }}; return r; }
                          FN c_fn(FN v) { FN r = {{ v.f[1], v.f[0] }, v.n * 3}; return r; }
                          I4 c_i4(I4 v) { I4 r; for (int i = 0; i < 4; i++) r.i[i] = v.i[i] * 10 + i; return r; }
                          B3 c_b3(B3 v) { B3 r = {{ (int8_t)(v.b[2] - 1), v.b[0], (int8_t)-v.b[1] }}; return r; }
                          F5 c_f5(F5 v) { F5 r; for (int i = 0; i < 5; i++) r.q[i] = v.q[i] + (float)i; return r; }
                          L3 c_l3(L3 v, int64_t by) { L3 r = {{ v.a[0] + by, v.a[1] * by, v.a[2] - by }}; return r; }
                          M22 c_m22(M22 v) { M22 r = {{ {{ v.m[0].r[0], v.m[1].r[0] }}, {{ v.m[0].r[1], v.m[1].r[1] }} }}; return r; }
                          FU c_fu(FU v) { FU r; r.u = v.u ^ 0x80000000u; return r; }
                          FF c_ff(FF v) { FF r = {{ v.a[1], v.a[0] * 2 }}; return r; }
                          Q4 sable_q4(Q4 v);
                          FN sable_fn(FN v);
                          F5 sable_f5(F5 v);
                          I4 sable_i4(I4 v, int32_t by);
                          FF sable_ff(FF v);
                          Q4 c_via_q4(Q4 v) { return sable_q4(v); }
                          FN c_via_fn(FN v) { return sable_fn(v); }
                          F5 c_via_f5(F5 v) { return sable_f5(v); }
                          I4 c_via_i4(I4 v) { return sable_i4(v, 7); }
                          FF c_via_ff(FF v) { return sable_ff(v); }
                          """;

    const string ArrayProgram = """
                                module Main

                                struct Q4 {
                                    var q: F32[4]
                                }
                                struct D2 {
                                    var d: F64[2]
                                }
                                struct F3 {
                                    var q: F32[3]
                                }
                                struct FN {
                                    var f: F32[2]
                                    var n: I32
                                }
                                struct I4 {
                                    var i: I32[4]
                                }
                                struct B3 {
                                    var b: I8[3]
                                }
                                struct F5 {
                                    var q: F32[5]
                                }
                                struct L3 {
                                    var a: Int[3]
                                }
                                struct Row {
                                    var r: F32[2]
                                }
                                struct M22 {
                                    var m: Row[2]
                                }
                                struct FU {
                                    var storage: U32[1]
                                }
                                struct FF {
                                    var storage: F32[2]
                                }

                                @extern("c")
                                fn c_q4(_ v: Q4, _ k: F32) -> Q4
                                @extern("c")
                                fn c_d2(_ v: D2) -> D2
                                @extern("c")
                                fn c_f3(_ v: F3) -> F3
                                @extern("c")
                                fn c_fn(_ v: FN) -> FN
                                @extern("c")
                                fn c_i4(_ v: I4) -> I4
                                @extern("c")
                                fn c_b3(_ v: B3) -> B3
                                @extern("c")
                                fn c_f5(_ v: F5) -> F5
                                @extern("c")
                                fn c_l3(_ v: L3, _ by: Int) -> L3
                                @extern("c")
                                fn c_m22(_ v: M22) -> M22
                                @extern("c")
                                fn c_fu(_ v: FU) -> FU
                                @extern("c")
                                fn c_ff(_ v: FF) -> FF
                                @extern("c")
                                fn c_via_q4(_ v: Q4) -> Q4
                                @extern("c")
                                fn c_via_fn(_ v: FN) -> FN
                                @extern("c")
                                fn c_via_f5(_ v: F5) -> F5
                                @extern("c")
                                fn c_via_i4(_ v: I4) -> I4
                                @extern("c")
                                fn c_via_ff(_ v: FF) -> FF

                                @export("sable_q4")
                                fn q4(_ v: Q4) -> Q4 => Q4(q: [v.q[1], v.q[0], v.q[3] + 1.0, v.q[2]])
                                @export("sable_fn")
                                fn fn_(_ v: FN) -> FN => FN(f: [v.f[0] + 0.5, v.f[1]], n: v.n - 1)
                                @export("sable_f5")
                                fn f5(_ v: F5) -> F5 => F5(q: [v.q[4], v.q[3], v.q[2], v.q[1], v.q[0]])
                                @export("sable_i4")
                                fn i4(_ v: I4, _ by: I32) -> I4 => I4(i: [v.i[0] + by, v.i[1] + by, v.i[2] - by, v.i[3]])
                                @export("sable_ff")
                                fn ff(_ v: FF) -> FF => FF(storage: [v.storage[1], v.storage[0] + 1.0])

                                fn main() {
                                    let q = c_q4(Q4(q: [1.0, 2.0, 3.0, 4.0]), 2.0)
                                    print("q4 \(q.q[0]) \(q.q[1]) \(q.q[2]) \(q.q[3])")
                                    let d = c_d2(D2(d: [1.5, 2.5]))
                                    print("d2 \(d.d[0]) \(d.d[1])")
                                    let f3 = c_f3(F3(q: [1.0, 2.0, 3.0]))
                                    print("f3 \(f3.q[0]) \(f3.q[1]) \(f3.q[2])")
                                    let n = c_fn(FN(f: [1.5, 2.5], n: 7))
                                    print("fn \(n.f[0]) \(n.f[1]) \(n.n)")
                                    let i = c_i4(I4(i: [1, 2, 3, 4]))
                                    print("i4 \(i.i[0]) \(i.i[1]) \(i.i[2]) \(i.i[3])")
                                    let b = c_b3(B3(b: [5, -6, 7]))
                                    print("b3 \(b.b[0]) \(b.b[1]) \(b.b[2])")
                                    let f5 = c_f5(F5(q: [1.0, 2.0, 3.0, 4.0, 5.0]))
                                    print("f5 \(f5.q[0]) \(f5.q[1]) \(f5.q[2]) \(f5.q[3]) \(f5.q[4])")
                                    let l = c_l3(L3(a: [10, 20, 30]), 3)
                                    print("l3 \(l.a[0]) \(l.a[1]) \(l.a[2])")
                                    let m = c_m22(M22(m: [Row(r: [1.0, 2.0]), Row(r: [3.0, 4.0])]))
                                    print("m22 \(m.m[0].r[0]) \(m.m[0].r[1]) \(m.m[1].r[0]) \(m.m[1].r[1])")
                                    let u = c_fu(FU(storage: [1065353216]))
                                    print("fu \(u.storage[0])")
                                    let ff = c_ff(FF(storage: [1.5, 2.5]))
                                    print("ff \(ff.storage[0]) \(ff.storage[1])")
                                    let vq = c_via_q4(Q4(q: [1.0, 2.0, 3.0, 4.0]))
                                    print("via q4 \(vq.q[0]) \(vq.q[1]) \(vq.q[2]) \(vq.q[3])")
                                    let vn = c_via_fn(FN(f: [1.0, 2.0], n: 9))
                                    print("via fn \(vn.f[0]) \(vn.f[1]) \(vn.n)")
                                    let v5 = c_via_f5(F5(q: [1.0, 2.0, 3.0, 4.0, 5.0]))
                                    print("via f5 \(v5.q[0]) \(v5.q[1]) \(v5.q[2]) \(v5.q[3]) \(v5.q[4])")
                                    let vi = c_via_i4(I4(i: [1, 2, 3, 4]))
                                    print("via i4 \(vi.i[0]) \(vi.i[1]) \(vi.i[2]) \(vi.i[3])")
                                    let vf = c_via_ff(FF(storage: [1.5, 2.5]))
                                    print("via ff \(vf.storage[0]) \(vf.storage[1])")
                                }
                                """;

    const string ArrayOutput = """
                               q4 8.0 6.0 4.0 2.0
                               d2 2.5 2.0
                               f3 3.0 1.0 2.25
                               fn 2.5 1.5 21
                               i4 10 21 32 43
                               b3 6 5 6
                               f5 1.0 3.0 5.0 7.0 9.0
                               l3 13 60 27
                               m22 1.0 3.0 2.0 4.0
                               fu 3212836864
                               ff 2.5 3.0
                               via q4 2.0 1.0 5.0 3.0
                               via fn 1.5 2.0 8
                               via f5 5.0 4.0 3.0 2.0 1.0
                               via i4 8 9 -4 4
                               via ff 2.5 2.5

                               """;

    /// <summary>
    ///     A struct with an inline array in it, and a union as its storage,
    ///     crosses by value both ways as C's compiler passes it (#398): on
    ///     arm64 four floats are a homogeneous aggregate in v0–v3, on x86-64
    ///     they are two SSE eightbytes; larger ones go through memory. Run on
    ///     this machine, and on x86-64 where this one can run it (natively,
    ///     or under Rosetta).
    /// </summary>
    [Fact]
    public void InlineArraysAndUnionsCrossAsCs() {
        if (!Programs.CanBuild) {
            return;
        }

        Assert.Equal(ArrayOutput, BuildWithC(ArrayProgram, ArrayC));
        if (NativeTarget.Host.Arch != "x86_64" && OperatingSystem.IsMacOS() && Rosetta()) {
            Assert.Equal(ArrayOutput, BuildWithC(ArrayProgram, ArrayC, NativeTarget.Of("x86_64-apple-darwin")));
        }
    }

    /// <summary>The declarations each target's C has for structs with inline arrays: as clang declares them.</summary>
    [Theory]
    [InlineData("aarch64-apple-darwin", "declare [4 x float] @\"c_q4\"([4 x float], float)")]
    [InlineData("aarch64-apple-darwin", "declare [2 x i64] @\"c_fn\"([2 x i64])")]
    [InlineData("aarch64-apple-darwin", "declare void @\"c_f5\"(ptr sret({ [5 x float] }) align 8, ptr noundef)")]
    [InlineData("x86_64-unknown-linux-gnu", "declare { <2 x float>, <2 x float> } @\"c_q4\"({ <2 x float>, <2 x float> }, float)")]
    [InlineData("x86_64-unknown-linux-gnu", "declare { <2 x float>, i32 } @\"c_fn\"({ <2 x float>, i32 })")]
    [InlineData("x86_64-pc-windows-msvc", "declare void @\"c_q4\"(ptr sret({ [4 x float] }) align 8, ptr noundef, float)")]
    [InlineData("x86_64-unknown-linux-gnu", "declare <2 x float> @\"c_ff\"(<2 x float>)")]
    [InlineData("x86_64-unknown-linux-gnu", "declare void @\"c_f5\"(ptr sret({ [5 x float] }) align 8, ptr byval({ [5 x float] }) align 8)")]
    [InlineData("x86_64-pc-windows-msvc", "declare i64 @\"c_ff\"(i64)")]
    [InlineData("x86_64-pc-windows-msvc", "declare void @\"c_fn\"(ptr sret({ [2 x float], i32 }) align 8, ptr noundef)")]
    public void EachTargetPassesInlineArraysAsItsC(string triple, string declaration) {
        var target = NativeTarget.Of(triple);
        var tree = SyntaxTree.Parse(new SourceText(ArrayProgram, "test.sb"), Pipeline.ParseOptionsFor(true, target));
        var result = Pipeline.Compile([tree], target: target);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        Assert.Contains(declaration + "\n", result.LlvmIr!, StringComparison.Ordinal);
    }

    /// <summary>A pointer is C's pointer on every target, WebAssembly's 32 bits among them.</summary>
    [Theory]
    [InlineData("x86_64-unknown-linux-gnu")]
    [InlineData("aarch64-apple-darwin")]
    [InlineData("wasm32-wasi")]
    public void APointerIsDeclaredAsCs(string triple) {
        const string source = """
                              module Main

                              @extern("c")
                              unsafe fn c_point(_ p: RawPtr<U8>, _ n: I32, _ rest: CVarArg...) -> NonNull<U8>

                              fn main() {
                                  unsafe {
                                      print(c_point(RawPtr<U8>.null, 1, RawPtr<U8>.null).pointer.address)
                                  }
                              }
                              """;
        var target = NativeTarget.Of(triple);
        var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "test.sb"), Pipeline.ParseOptionsFor(true, target))], target: target);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        Assert.Contains("declare ptr @\"c_point\"(ptr, i32, ...)\n", result.LlvmIr!, StringComparison.Ordinal);
    }

    /// <summary>The worked binding of docs/06 ("Calling C"), as it stands there, linked with zlib and run.</summary>
    [Fact]
    public void TheDocumentedBindingOfZlibRuns() {
        if (!Programs.CanBuild || OperatingSystem.IsWindows()) {
            return;
        }

        var document = File.ReadAllText(Path.Combine(DocExampleTests.RepositoryRoot, "docs", "06-runtime-and-stdlib.md"));
        var start = document.IndexOf("module Zlib\n", StringComparison.Ordinal);
        Assert.True(start > 0);
        var source = document[start..document.IndexOf("\n```", start, StringComparison.Ordinal)] + "\n";
        var output = BuildWithC(source, "int sable_interop_unused;\n", null, "-lz");
        Assert.Matches(@"^zlib 1\.[\d.]+\S*: 60 bytes in \d\d\nthe same words, and the same words again, and the same words\n$", output);
    }

    /// <summary>What may be given to C as a function: by its type, and by what it captures.</summary>
    [Theory]
    [InlineData("    let n: CInt = 3\n    _ = cFunction { (m: CInt) -> CInt in m + n }", "S3226")]
    [InlineData("    _ = cFunction { (text: String) -> Int in 0 }", "CSignature")]
    [InlineData("    let counter = Counter()\n    _ = CCallback { (context: RawPtr<Opaque>) in\n        counter.count += 1\n    }", "S3236")]
    public void WhatCannotBeACFunctionIsReported(string body, string expected) {
        var source = $"module Main\n\nimport Sable.Interop\n\nfinal class Counter {{\n    var count = 0\n}}\n\nfn main() {{\n{body}\n}}\n";
        var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "test.sb"))], null, false);
        Assert.Contains(expected, string.Join("\n", result.Errors), StringComparison.Ordinal);
    }

    /// <summary>A generic function cannot vouch for what a closure it is given captures.</summary>
    [Fact]
    public void AClosureOfAParameterTypeIsNotKnownToBeSendable() {
        const string source = """
                              module Main

                              import Sable.Interop

                              fn pass<F: CSignature>(_ f: F) {
                                  _ = cFunction(f)
                              }

                              fn main() {
                                  pass { (n: CInt) in }
                              }
                              """;
        var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "test.sb"))], null, false);
        Assert.Contains("S3236", string.Join("\n", result.Errors), StringComparison.Ordinal);
    }

    /// <summary>
    ///     An Objective-C class defined at run time (Sable.Interop's ObjCRuntime, #501), compiled for
    ///     macOS from any machine: the methods' implementations are C entries of the C ABI — NSRect a
    ///     homogeneous aggregate of four doubles on arm64, in memory on x86-64, where it is sent through
    ///     objc_msgSend_stret, which arm64 has none of — and libobjc is loaded only on Apple's systems.
    ///     That AppKit's and Foundation's calls reach them is tests/lib/Sable.Interop/ObjCRuntimeTests.sb's,
    ///     on macOS.
    /// </summary>
    [Theory]
    [InlineData("arm64-apple-macosx13.0")]
    [InlineData("x86_64-apple-macosx13.0")]
    [InlineData("x86_64-unknown-linux-gnu")]
    public void AnObjectiveCClassIsDefinedWithSableMethodsOfCsTypes(string triple) {
        const string source = """
                              module P

                              import Sable.Interop

                              struct Rect {
                                  var x: F64
                                  var y: F64
                                  var width: F64
                                  var height: F64
                              }

                              fn inset(_ me: ObjCObject, _ command: ObjCSelector, _ rect: Rect, _ amount: F64) -> Rect {
                                  return Rect(x: rect.x + amount, y: rect.y + amount, width: rect.width - amount, height: rect.height - amount)
                              }

                              fn main() {
                                  unsafe {
                                      do {
                                          let objc = try ObjCRuntime.load()
                                          let definition = try! objc.defineClass("Insetter", superclass: objc.classNamed("NSObject")!)
                                          let rect = ObjCType.Structure(name: "CGRect", fields: [.F64, .F64, .F64, .F64])
                                          try! definition.addMethod(objc.selector("inset:by:"), cFunction(inset), types: ObjCType.method(returning: rect, rect, .F64))
                                          let insetter = definition.register()
                                          let send: (ObjCObject, ObjCSelector, Rect, F64) -> Rect = objc.structureMessageSender()
                                          print(send(insetter.object, objc.selector("inset:by:"), Rect(x: 0.0, y: 0.0, width: 4.0, height: 4.0), 1.0).width)
                                      } catch {
                                          print(error.description())
                                      }
                                  }
                              }
                              """;
        var target = NativeTarget.Of(triple);
        var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "main.sb"), Pipeline.ParseOptionsFor(false, target))], target: target);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var ir = result.LlvmIr!;
        var entry = ir.Split('\n').Single(static l => l.StartsWith("define internal", StringComparison.Ordinal) && l.Contains("c_entry.P.inset", StringComparison.Ordinal));
        if (target.Arch == "arm64") {
            Assert.StartsWith("define internal [4 x double] ", entry, StringComparison.Ordinal);
            Assert.Contains("(ptr %c0, ptr %c1, [4 x double] %c2, double %c3)", entry, StringComparison.Ordinal);
        } else {
            Assert.StartsWith("define internal void ", entry, StringComparison.Ordinal);
            Assert.Contains("ptr byval(", entry, StringComparison.Ordinal);
        }

        Assert.Equal(target.Os == "macos", ir.Contains("libobjc.A.dylib", StringComparison.Ordinal));
        Assert.Equal(target.Os == "macos", ir.Contains("objc_allocateClassPair", StringComparison.Ordinal));
        Assert.Equal(target.Os == "macos" && target.Arch == "x86_64", ir.Contains("objc_msgSend_stret", StringComparison.Ordinal));
    }

    static bool Rosetta() {
        try {
            using var process = Process.Start(new ProcessStartInfo("/usr/bin/arch", ["-x86_64", "/usr/bin/true"]) { RedirectStandardError = true })!;
            process.StandardError.ReadToEnd();
            process.WaitForExit();
            return process.ExitCode == 0;
        } catch (System.ComponentModel.Win32Exception) {
            return false;
        }
    }

    /// <summary>The program, with the C beside it, built for the target (this machine's by default) and run: what it prints.</summary>
    static string BuildWithC(string source, string c, NativeTarget? target = null, params string[] libraries) {
        var tree = SyntaxTree.Parse(new SourceText(source, "test.sb"), Pipeline.ParseOptionsFor(true, target ?? NativeTarget.Host));
        var result = Pipeline.Compile([tree], target: target);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var options = NativeOptions.Of(true, false) with { Lto = LtoMode.Off, Target = target };

        var directory = Directory.CreateTempSubdirectory("sable-interop-");
        try {
            var cSource = Path.Combine(directory.FullName, "side.c");
            File.WriteAllText(cSource, c);
            var cObject = Path.Combine(directory.FullName, "side.o");
            var compile = Process.Start(new ProcessStartInfo(NativeBuild.CompilerPath, [..target?.ClangFlags ?? [], "-O2", "-c", cSource, "-o", cObject]) { RedirectStandardError = true })!;
            var errors = compile.StandardError.ReadToEnd();
            compile.WaitForExit();
            Assert.True(compile.ExitCode == 0, errors);

            var program = Path.Combine(directory.FullName, "program.o");
            var built = NativeObjects.CompileIr(result.LlvmIr!, program, options);
            Assert.True(built.Succeeded, built.Output);
            var runtime = Path.Combine(directory.FullName, "runtime.o");
            Assert.True(NativeObjects.CompileRuntime(runtime, options).Succeeded);
            var executable = Platform.Executable(Path.Combine(directory.FullName, "program"));
            // C's maths is in libm on POSIX, in the C runtime itself on Windows.
            var linked = NativeObjects.Link([program, runtime, cObject, ..libraries, ..OperatingSystem.IsWindows() ? [] : new[] { "-lm" }], executable, options);
            Assert.True(linked.Succeeded, linked.Output);

            // Another architecture this Mac runs through Rosetta.
            var start = target is null || target.IsHost
                ? new ProcessStartInfo(executable)
                : new ProcessStartInfo("/usr/bin/arch", ["-" + target.Arch, executable]);
            start.RedirectStandardOutput = true;
            var run = Process.Start(start.Utf8())!;
            var output = run.StandardOutput.ReadToEnd();
            run.WaitForExit();
            Assert.Equal(0, run.ExitCode);
            return output;
        } finally {
            directory.Delete(true);
        }
    }
}

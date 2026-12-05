namespace Sable.CodeGen.Tests;

/// <summary>
///     Loops over arrays that LLVM's loop vectoriser should vectorise, checked
///     by its own remarks; and the loop versioning that lets it, held to the
///     same output and the same traps as the unoptimised program.
/// </summary>
[Native]
public sealed class VectorizationTests {
    /// <summary>What LLVM's loop vectoriser made of the program's loops, optimised as a build would be.</summary>
    static IReadOnlyList<VectorizationReport.Loop> Report(string source, NativeTarget? target = null) {
        var directory = Directory.CreateTempSubdirectory("sable-vectorize-");
        try {
            var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "test.sb"))], directory.FullName, checkExclusivity: false, optimised: true, target: target);
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));
            var remarks = NativeBuild.Remarks(result.LlvmIr!, NativeOptions.Of(optimise: true, debug: false) with { Target = target }, VectorizationReport.Flags);
            Assert.True(remarks.Succeeded, remarks.Output);
            return VectorizationReport.Parse(remarks.Output);
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>Whether a loop on the line was vectorised (a versioned loop also leaves its checked copy, which is not).</summary>
    static bool Vectorized(IReadOnlyList<VectorizationReport.Loop> loops, int line) =>
        loops.Any(l => l.Line == line && l.Vectorized);

    const string Loops = """
                         fn copy(_ a: Int[:], _ c: inout Int[>..]) {
                             var i = 0
                             while i < a.count {
                                 c[i] = a[i]
                                 i = i + 1
                             }
                         }

                         fn addFloats(_ a: F64[:], _ b: F64[:], _ c: inout F64[>..]) {
                             var i = 0
                             while i < a.count {
                                 c[i] = a[i] * b[i] + 1.0
                                 i = i + 1
                             }
                         }

                         fn strided(_ a: Int[:], _ c: inout Int[>..]) {
                             var i = 0
                             while i < c.count {
                                 c[i] = a[i]
                                 i = i + 1
                             }
                         }

                         fn largest(_ a: Int[:]) -> Int {
                             var best = a[0]
                             for x in a {
                                 if x > best {
                                     best = x
                                 }
                             }
                             return best
                         }
                         """;

    const string Body = """
                            var a: Int[>..] = []
                            var f: F64[>..] = []
                            var i = 0
                            while i < 100 {
                                a.append(i * 7 % 31)
                                f.append(1.5)
                                i = i + 1
                            }
                            var c = a
                            c[0] = 99
                            copy(a, &c)
                            var g = f
                            addFloats(f, f, &g)
                            var d: Int[>..] = [0, 0, 0]
                            strided(a, &d)
                            print("\(c[0]) \(c[99]) \(g[5]) \(d[2]) \(largest(a))")
                        """;

    [Fact]
    public void LoopsOverArraysVectorize() {
        if (!Programs.CanBuild) {
            return;
        }

        var loops = Report(Programs.Program(Loops, Body));
        // Lines: the module line, then the declarations from line 2.
        Assert.True(Vectorized(loops, 4) || Vectorized(loops, 5), VectorizationReport.Format(loops)); // copy
        Assert.True(Vectorized(loops, 12) || Vectorized(loops, 13), VectorizationReport.Format(loops)); // floats, element-wise
        Assert.True(Vectorized(loops, 20) || Vectorized(loops, 21), VectorizationReport.Format(loops)); // copy, bounded by the destination
        Assert.True(loops.Any(l => l.Line is >= 26 and <= 30 && l.Vectorized), VectorizationReport.Format(loops)); // max
    }

    [Fact]
    public void VersionedLoopsAgreeWithTheInterpreter() =>
        Assert.Equal("0 11 3.25 14 30\n", Programs.AssertAgree(Programs.Program(Loops, Body)).Stdout);

    /// <summary>
    ///     A loop that indexes past an array's end runs as written: what it did
    ///     before the bad index, then the trap, at the access.
    /// </summary>
    [Fact]
    public void AnIndexOutOfRangeStillTrapsWhereItWas() {
        var execution = Programs.AssertAgree(
            Programs.Program(
                """
                fn fill(_ a: Int[:], _ c: inout Int[>..]) {
                    var i = 0
                    while i < a.count {
                        print(i)
                        c[i] = a[i]
                        i = i + 1
                    }
                }
                """,
                """
                    var c: Int[>..] = [0, 0]
                    fill([1, 2, 3, 4], &c)
                    print(c[0])
                """
            )
        );
        Assert.Equal("0\n1\n2\n", execution.Stdout);
        Assert.Contains("array index out of range", execution.Stderr, StringComparison.Ordinal);
        Assert.Contains("test.sb:6:9", execution.Stderr, StringComparison.Ordinal);
    }

    const string Fields = """
                          class Pool {
                              var bytes: U8[>..] = []
                              var starts: Int[>..] = []

                              fn total() -> Int {
                                  var sum = 0
                                  var i = 0
                                  while i < starts.count {
                                      sum = sum + starts[i]
                                      i += 1
                                  }
                                  return sum
                              }

                              fn same(_ from: Int, _ other: U8[>..], _ start: Int, _ count: Int) -> Bool {
                                  var j = 0
                                  while j < count {
                                      if bytes[from + j] != other[start + j] {
                                          return false
                                      }
                                      j += 1
                                  }
                                  return true
                              }
                          }
                          """;

    /// <summary>
    ///     Loops over arrays in an object's fields, checked once before they
    ///     run, at an offset too ('bytes[from + j]'): the same results, and
    ///     where an index is out of range, the trap at the access the loop as
    ///     written stops at, after what it did before.
    /// </summary>
    [Theory]
    [InlineData("print(pool.total())\n    print(pool.same(2, [3, 4, 3], 0, 3))\n    print(pool.same(1, [3, 4], 0, 2))", "21\ntrue\nfalse\n", null)]
    [InlineData("print(pool.same(2, [3, 4, 3, 4], 0, 4))", "", "test.sb:19:16")]
    [InlineData("print(pool.same(0, [3, 4, 3], 0, 4))", "", "test.sb:19:35")]
    [InlineData("print(pool.same(-1, [3], 0, 1))", "", "test.sb:19:16")]
    [InlineData("print(pool.same(9223372036854775807, [3], 0, 1))", "", "test.sb:19:16")]
    [InlineData("pool.starts.append(9223372036854775807)\n    print(pool.total())", "", "test.sb:10:19")]
    public void LoopsOverFieldsTrapWhereTheyAlwaysDid(string body, string output, string? trap) {
        var execution = Programs.AssertAgree(Programs.Program(Fields, "    let pool = Pool()\n    pool.bytes = [3, 4, 3, 4, 3]\n    pool.starts = [5, 7, 9]\n    " + body));
        Assert.Equal(output, execution.Stdout);
        if (trap is not null) {
            Assert.Contains(trap, execution.Stderr, StringComparison.Ordinal);
        }
    }

    const string Wrapping = """
                            fn addAbove(_ rows: inout U8[>..], _ at: Int, _ n: Int) {
                                for i in 0..<n {
                                    rows[at &+ i] = rows[at &+ i] &+ rows[i]
                                }
                            }

                            fn addLeft(_ rows: inout U8[>..], _ from: Int, _ back: Int) {
                                for i in from..<rows.count {
                                    rows[i] = rows[i] &+ rows[i &- back]
                                }
                            }
                            """;

    /// <summary>
    ///     Indices at a wrapping offset (<c>at &amp;+ i</c>, <c>i &amp;- back</c>)
    ///     are checked once before the loop as checked ones are: an offset
    ///     added up, which vectorises; and one that would wrap round to an
    ///     index in range is refused by the check, so the loop as written
    ///     traps at the access.
    /// </summary>
    [Theory]
    [InlineData("addAbove(&rows, 4, 4)\n    addLeft(&rows, 1, 1)\n    print(rows)", "[1, 3, 6, 10, 12, 16, 22, 30]\n", null)]
    [InlineData("addAbove(&rows, 9223372036854775807, 2)", "", "test.sb:4:")]
    [InlineData("addLeft(&rows, 0, 1)", "", "test.sb:10:")]
    [InlineData("addLeft(&rows, 1, -9223372036854775807)", "", "test.sb:10:")]
    public void WrappingOffsetsAreCheckedOnceAndTrapWhereTheyWere(string body, string output, string? trap) {
        var execution = Programs.AssertAgree(Programs.Program(Wrapping, "    var rows: U8[>..] = [1, 2, 3, 4, 1, 2, 3, 4]\n    " + body));
        Assert.Equal(output, execution.Stdout);
        if (trap is not null) {
            Assert.Contains("array index out of range", execution.Stderr, StringComparison.Ordinal);
            Assert.Contains(trap, execution.Stderr, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void LoopsAtAWrappingOffsetVectorize() {
        if (!Programs.CanBuild) {
            return;
        }

        var loops = Report(Programs.Program(Wrapping, "    var rows: U8[>..] = []\n    while rows.count < 64 {\n        rows.append(U8(rows.count))\n    }\n    addAbove(&rows, rows.count / 2, rows.count / 2)\n    print(rows[40])"));
        Assert.True(Vectorized(loops, 3) || Vectorized(loops, 4), VectorizationReport.Format(loops));
    }

    const string Scaled = """
                          fn sums(_ bytes: U8[:], _ sink: inout Int[>..], _ n: Int) {
                              for i in 0..<n {
                                  let o = i &* 4
                                  sink[i] = Int(bytes[o]) + Int(bytes[o &+ 1]) + Int(bytes[o &+ 2]) + Int(bytes[o &+ 3])
                              }
                          }

                          fn past(_ bytes: U8[:], _ sink: inout Int[>..], _ n: Int) {
                              for i in 0..<n {
                                  sink[i] = Int(bytes[i * 2 + 2])
                              }
                          }
                          """;

    /// <summary>
    ///     Indices scaled by a literal, at a literal offset below it
    ///     (<c>bytes[i * 4 + 3]</c>, a pixel's channels), are checked once
    ///     before the loop: the same results, and the trap at the access
    ///     where one is out of range; an offset of the scale or more is
    ///     checked as written.
    /// </summary>
    [Theory]
    [InlineData("sums(bytes, &sink, 2)\n    print(sink)\n    past(bytes, &sink, 3)\n    print(sink)", "[10, 26, 0]\n[3, 5, 7]\n", null)]
    [InlineData("sums(bytes, &sink, 3)", "", "test.sb:5:")]
    [InlineData("past(bytes, &sink, 4)", "", "test.sb:11:")]
    public void ScaledIndicesAreCheckedOnceAndTrapWhereTheyWere(string body, string output, string? trap) {
        var execution = Programs.AssertAgree(Programs.Program(Scaled, "    let bytes: U8[>..] = [1, 2, 3, 4, 5, 6, 7, 8]\n    var sink: Int[>..] = [0, 0, 0]\n    " + body));
        Assert.Equal(output, execution.Stdout);
        if (trap is not null) {
            Assert.Contains("array index out of range", execution.Stderr, StringComparison.Ordinal);
            Assert.Contains(trap, execution.Stderr, StringComparison.Ordinal);
        }
    }

    /// <summary>A loop that starts below zero reads index -1 first, and traps there.</summary>
    [Fact]
    public void ANegativeStartStillTraps() {
        var execution = Programs.AssertAgree(
            Programs.Program(
                """
                fn sumFrom(_ a: Int[:], _ start: Int) -> Int {
                    var total = 0
                    var i = start
                    while i < a.count {
                        total = total + a[i]
                        i = i + 1
                    }
                    return total
                }
                """,
                """
                    print(sumFrom([1, 2, 3], 1))
                    print(sumFrom([1, 2, 3], -1))
                """
            )
        );
        Assert.Equal("5\n", execution.Stdout);
        Assert.Contains("array index out of range", execution.Stderr, StringComparison.Ordinal);
    }

    /// <summary>What a loop works out leaves either version of it: a running total, the last index.</summary>
    [Fact]
    public void ALoopsResultsLeaveEitherVersion() =>
        Assert.Equal(
            "10 4\n6 3\n",
            Programs.AssertAgree(
                Programs.Program(
                    """
                    fn scan(_ a: Int[:], _ b: Int[:]) {
                        var total = 0
                        var i = 0
                        while i < a.count {
                            total = total + a[i] * b[i]
                            i = i + 1
                        }
                        print("\(total) \(i)")
                    }
                    """,
                    """
                        let short: Int[>..] = [1, 1, 1]
                        scan([1, 2, 3, 4], [1, 1, 1, 1])
                        scan([1, 2, 3], short)
                    """
                )
            ).Stdout
        );

    const string Sums = """
                        fn sum(_ a: Int[:]) -> Int {
                            var total = 0
                            for x in a {
                                total = total + x
                            }
                            return total
                        }

                        fn fall(_ a: Int[:], _ from: Int) -> Int {
                            var left = from
                            var i = 0
                            while i < a.count {
                                left = left - a[i]
                                i = i + 1
                            }
                            return left
                        }

                        fn scaled(_ a: Int[:], _ b: Int[:], _ d: Int[:], _ c: inout Int[>..]) {
                            var i = 0
                            while i < a.count {
                                c[i] = a[i] * b[i] + d[i]
                                i = i + 1
                            }
                        }

                        // Zeros after: a loop of 16 turns or more runs as the copy whose overflow is checked after it.
                        fn long(_ a: Int[>..]) -> Int[>..] {
                            var b = a
                            while b.count < 20 {
                                b.append(blackBox(0))
                            }
                            return b
                        }
                        """;

    /// <summary>Integer sums, differences and element-wise products vectorise, their overflow checked after the loop (the products not on x86-64's baseline).</summary>
    [Fact]
    public void IntegerReductionsAndElementWiseArithmeticVectorize() {
        if (!Programs.CanBuild) {
            return;
        }

        // Arrays of values, not constants: an array of constants is one LLVM
        // can see into, and would fold the loops away. The value comes
        // through blackBox, as SIL folds 'one + 1' to a literal and an
        // array of literals is a constant one.
        var loops = Report(Programs.Program(Sums,
            "    let one = blackBox(1)\n    var c: Int[>..] = [one - 1]\n    scaled([one], [one + 1], [one + 2], &c)\n    print(sum([one, one + 1]) + fall([one], 0) + c[0])"));
        Assert.True(loops.Any(l => l.Line is >= 3 and <= 6 && l.Vectorized), VectorizationReport.Format(loops));
        Assert.True(loops.Any(l => l.Line is >= 11 and <= 16 && l.Vectorized), VectorizationReport.Format(loops));
        // Int products into a third array: not on x86-64's baseline, where
        // SSE2 multiplies 64-bit lanes as three multiplications and their
        // signs' corrections, and clang 23 finds the checked copy no gain
        // (an older clang's cost model took it; I32 products vectorise there,
        // OnX64TheGoldensVectorizeAsThatTargetCan).
        if (System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.X64) {
            Assert.True(loops.Any(l => l.Line is >= 21 and <= 25 && l.Vectorized), VectorizationReport.Format(loops));
        }
    }

    /// <summary>Totals that need the loop as written: large terms, a total that starts large, one that overflows only on the way.</summary>
    [Theory]
    [InlineData("print(sum([1099511627776, 1099511627776, -5]))", "2199023255547\n", null)]
    [InlineData("print(fall([1, 2, 3], -4611686018427387904))", "-4611686018427387910\n", null)]
    [InlineData("print(sum([9223372036854775807, 1, -1]))", "", "test.sb:5:17")]
    [InlineData("print(fall([1, 2, 3], -9223372036854775806))", "", "test.sb:14:16")]
    [InlineData("print(sum(long([1099511627776, 1099511627776, -5])))", "2199023255547\n", null)]
    [InlineData("print(fall(long([1, 2, 3]), -4611686018427387904))", "-4611686018427387910\n", null)]
    [InlineData("print(sum(long([9223372036854775807, 1, -1])))", "", "test.sb:5:17")]
    [InlineData("print(fall(long([1, 2, 3]), -9223372036854775806))", "", "test.sb:14:16")]
    [InlineData("print(sum(long([5, -2, 7])))", "10\n", null)]
    public void ARunningTotalTrapsWhereItAlwaysDid(string body, string output, string? trap) {
        var execution = Programs.AssertAgree(Programs.Program(Sums, "    " + body));
        Assert.Equal(output, execution.Stdout);
        if (trap is not null) {
            Assert.Contains("integer overflow", execution.Stderr, StringComparison.Ordinal);
            Assert.Contains(trap, execution.Stderr, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     Element-wise overflow traps at the operation and the iteration the
    ///     loop as written stops at: the earliest iteration, and in it the
    ///     operation that comes first. (Both operations here have the place of
    ///     their left operand; the interpreter, running the loop as written,
    ///     holds the rest of the report to the same.)
    /// </summary>
    [Theory]
    [InlineData("[1, 1, 4611686018427387904, 1]", "[1, 1, 2, 1]", "[0, 9223372036854775807, 0, 0]", "test.sb:23:16")] // the addition, at 1
    [InlineData("[1, 1, 4611686018427387904, 1]", "[1, 1, 2, 1]", "[0, 0, 0, 9223372036854775807]", "test.sb:23:16")] // the product, at 2
    [InlineData("[1, 4611686018427387904, 1, 1]", "[1, 2, 1, 1]", "[0, 9223372036854775807, 0, 0]", "test.sb:23:16")] // both at 1: the product first
    public void ElementWiseOverflowTrapsAtTheFirst(string a, string b, string d, string trap) {
        var execution = Programs.AssertAgree(Programs.Program(Sums, $"    var c: Int[>..] = [0, 0, 0, 0]\n    scaled({a}, {b}, {d}, &c)\n    print(c[0])"));
        Assert.Equal("", execution.Stdout);
        Assert.Contains("integer overflow", execution.Stderr, StringComparison.Ordinal);
        Assert.Contains(trap, execution.Stderr, StringComparison.Ordinal);

        // Long enough to run as the copy.
        execution = Programs.AssertAgree(Programs.Program(Sums, $"    var c = long([0, 0, 0, 0])\n    scaled(long({a}), long({b}), long({d}), &c)\n    print(c[0])"));
        Assert.Equal("", execution.Stdout);
        Assert.Contains("integer overflow", execution.Stderr, StringComparison.Ordinal);
        Assert.Contains(trap, execution.Stderr, StringComparison.Ordinal);
    }

    const string Products = """
                            fn dot(_ a: F64[:], _ b: F64[:]) -> F64 {
                                var s = 0.0
                                var i = 0
                                while i < a.count {
                                    s = s + a[i] * b[i]
                                    i = i + 1
                                }
                                return s
                            }

                            fn dot32(_ a: I32[:], _ b: I32[:]) -> I32 {
                                var s: I32 = 0
                                var i = 0
                                while i < a.count {
                                    s = s + a[i] * b[i]
                                    i = i + 1
                                }
                                return s
                            }

                            fn product32(_ a: I32[:], _ b: I32[:], _ c: inout I32[>..]) {
                                var i = 0
                                while i < a.count {
                                    c[i] = a[i] * b[i]
                                    i = i + 1
                                }
                            }

                            // Zeros after: a loop of 16 turns or more runs as the copy whose overflow is checked after it.
                            fn long(_ a: I32[>..]) -> I32[>..] {
                                var b = a
                                while b.count < 20 {
                                    b.append(I32(blackBox(0)))
                                }
                                return b
                            }

                            fn dot64(_ a: Int[:], _ b: Int[:]) -> Int {
                                var s = 0
                                var i = 0
                                while i < a.count {
                                    s = s + a[i] * b[i]
                                    i = i + 1
                                }
                                return s
                            }

                            fn long64(_ a: Int[>..]) -> Int[>..] {
                                var b = a
                                while b.count < 20 {
                                    b.append(blackBox(0))
                                }
                                return b
                            }
                            """;

    /// <summary>
    ///     Dot products and products into a third array vectorise: of I32s,
    ///     their overflow checked after the loop as an Int's is; of F64s, in
    ///     order, which arm64 can do without reassociating. An Int dot
    ///     product does not: NEON has no 64-bit multiply, and the cost model
    ///     says so. On x86-64 a strict F64 sum needs the reassociation opt-in.
    /// </summary>
    [Fact]
    public void DotProductsAndProductsIntoAThirdArrayVectorize() {
        if (!Programs.CanBuild || System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture != System.Runtime.InteropServices.Architecture.Arm64) {
            return;
        }

        var loops = Report(Programs.Program(Products,
            "    let one = blackBox(1)\n    let f = F64(one)\n    let h = I32(one)\n    var c: I32[>..] = [h]\n    product32([h], [h + 1], &c)\n    print(\"\\(dot([f], [f])) \\(dot32([h, h], [h, h])) \\(c[0])\")"));
        Assert.True(loops.Any(l => l.Line is >= 4 and <= 8 && l.Vectorized), VectorizationReport.Format(loops));
        Assert.True(loops.Any(l => l.Line is >= 14 and <= 18 && l.Vectorized), VectorizationReport.Format(loops));
        Assert.True(loops.Any(l => l.Line is >= 23 and <= 27 && l.Vectorized), VectorizationReport.Format(loops));
    }

    /// <summary>An I32 total or product overflows, or nearly, where the loop as written says.</summary>
    [Theory]
    [InlineData("print(dot32([46340, 1], [46340, -1]))", "2147395599\n", null)] // a large term: the loop as written, again
    [InlineData("print(dot32([46340, 46340], [46340, 46340]))", "", "test.sb:16:13")] // the total
    [InlineData("print(dot32([1, 46341], [1, 46341]))", "", "test.sb:16:17")] // the product
    [InlineData("var c: I32[>..] = [0, 0, 0]\n    product32([1, 65536, 2], [1, 65536, 2], &c)\n    print(c[0])", "", "test.sb:25:16")]
    [InlineData("var c: I32[>..] = [0, 0, 0]\n    product32([3, -4, 5], [7, 6, 5], &c)\n    print(\"\\(c[0]) \\(c[1]) \\(c[2])\")", "21 -24 25\n", null)]
    [InlineData("print(dot32(long([46340, 1]), long([46340, -1])))", "2147395599\n", null)]
    [InlineData("print(dot32(long([46340, 46340]), long([46340, 46340])))", "", "test.sb:16:13")]
    [InlineData("print(dot32(long([1, 46341]), long([1, 46341])))", "", "test.sb:16:17")]
    [InlineData("print(dot32(long([3, -4, 5]), long([7, 6, 5])))", "22\n", null)]
    [InlineData("var c = long([0, 0, 0])\n    product32(long([1, 65536, 2]), long([1, 65536, 2]), &c)\n    print(c[0])", "", "test.sb:25:16")]
    [InlineData("var c = long([0, 0, 0])\n    product32(long([3, -4, 5]), long([7, 6, 5]), &c)\n    print(\"\\(c[0]) \\(c[1]) \\(c[2]) \\(c[19])\")", "21 -24 25 0\n", null)]
    // The edges of an I32 product, its overflow kept as the bits of its high half: -2^31 fits, 2^31 and -46341 * 46341 do not.
    [InlineData("var c = long([0, 0])\n    product32(long([-32768, 32767]), long([65536, 65537]), &c)\n    print(\"\\(c[0]) \\(c[1])\")", "-2147483648 2147450879\n", null)]
    [InlineData("var c = long([0, 0])\n    product32(long([1, 32768]), long([1, 65536]), &c)\n    print(c[0])", "", "test.sb:25:16")]
    [InlineData("var c = long([0, 0])\n    product32(long([1, -46341]), long([1, 46341]), &c)\n    print(c[0])", "", "test.sb:25:16")]
    // Terms of -2^14, within the bound, and of 2^14, the loop as written again.
    [InlineData("print(dot32(long([-128, -128]), long([128, 128])))", "-32768\n", null)]
    [InlineData("print(dot32(long([128, 128]), long([128, 128])))", "32768\n", null)]
    // A dot product's operands within 2^15 either way (2^31 of an Int's), the product fits; outside, the loop as
    // written again, which finds a product that fits (by 0) or the one that does not.
    [InlineData("print(dot32(long([65536, 1, -32769]), long([0, 3, 0])))", "3\n", null)]
    [InlineData("print(dot32(long([-32768, 1]), long([0, 1])))", "1\n", null)]
    [InlineData("print(dot32(long([1, 65536]), long([1, 65536])))", "", "test.sb:16:17")]
    [InlineData("print(dot32(long([1, -65536]), long([1, 32769])))", "", "test.sb:16:17")]
    [InlineData("print(dot64(long64([4294967296, 1, -2147483649]), long64([0, 5, 0])))", "5\n", null)]
    [InlineData("print(dot64(long64([-3037000499, 7]), long64([3037000499, 1])))", "-9223372030926248994\n", null)]
    [InlineData("print(dot64(long64([1, 4294967296]), long64([1, 4294967296])))", "", "test.sb:43:17")]
    [InlineData("print(dot64(long64([1, 3037000500]), long64([1, 3037000500])))", "", "test.sb:43:17")]
    public void AnI32TotalOrProductTrapsWhereItAlwaysDid(string body, string output, string? trap) {
        var execution = Programs.AssertAgree(Programs.Program(Products, "    " + body));
        Assert.Equal(output, execution.Stdout);
        if (trap is not null) {
            Assert.Contains("integer overflow", execution.Stderr, StringComparison.Ordinal);
            Assert.Contains(trap, execution.Stderr, StringComparison.Ordinal);
        }
    }

    const string Maps = """
                        fn doubled(_ a: Int[>..]) -> Int[>..] => a.map { $0 * 2 + 1 }

                        fn halves(_ a: F64[:]) -> F64[>..] => a.map { $0 * 0.5 }

                        fn names(_ a: Int[>..]) -> String[>..] => a.map { "\($0)" }

                        fn evens(_ a: Int[>..]) -> Int[>..] => a.filter { $0 % 2 == 0 }

                        fn checked(_ a: Int[>..]) throws -> Int[>..] =>
                            try a.map { x in
                                if x < 0 {
                                    throw Refusal("negative")
                                }
                                return x + 1
                            }

                        struct Refusal: Error {
                            let message: String
                            init(_ message: String) {
                                self.message = message
                            }
                        }

                        // Zeros after: long enough for the copy whose overflow is checked after it.
                        fn long(_ a: Int[>..]) -> Int[>..] {
                            var b = a
                            while b.count < 20 {
                                b.append(blackBox(0))
                            }
                            return b
                        }

                        fn biased(_ a: Int[>..]) -> Int[>..] => a.map { 4611686018427387904 + $0 * 2 }
                        """;

    /// <summary>
    ///     'map' over an array of trivial elements into one of trivial results
    ///     vectorises: generic code going through a Sequence's iterator, its
    ///     position promoted out of the iterator's slot, the inlined 'next()''s
    ///     Optional switched on where it is made, and the result made with its
    ///     count up front and written by index.
    /// </summary>
    [Fact]
    public void MapOverAnArrayVectorizes() {
        if (!Programs.CanBuild) {
            return;
        }

        AssertMapsVectorize(target: null);
    }

    /// <summary>
    ///     'map' of an Int array and of an F64 array, each a program of its
    ///     own: the two maps are one line of the library, and a report of the
    ///     same place said the same way twice is kept once (an inlined loop's
    ///     copies), so in one program two maps vectorised alike count as one.
    /// </summary>
    static void AssertMapsVectorize(NativeTarget? target) {
        // Of 'map' specialised for the array, as a default build has it: compiled once, it goes through witnesses.
        using var specialised = SilGen.UseGenerics(GenericsMode.Specialised);
        foreach (var call in new[] { "print(doubled([one, one + 1])[1])", "print(halves([f])[0])" }) {
            var loops = Report(Programs.Program(Maps, $"    let one = blackBox(1)\n    let f = F64(one)\n    {call}"), target);
            // LLVM names a loop by its innermost place: the array iterator's
            // next(), inlined into the map's loop, where the inliner keeps
            // code where it was written (#183).
            Assert.True(loops.Any(static l => (l.File.EndsWith("Sequence+Algorithms.sb", StringComparison.Ordinal) && l.Line == 23 || l.File.EndsWith("Array+Collection.sb", StringComparison.Ordinal) && l.Line == 18) && l.Vectorized), call + "\n" + VectorizationReport.Format(loops));
        }
    }

    /// <summary>
    ///     The array a map writes is new, made before the loop, and nothing in
    ///     the loop but the write has it: its writes are in a scope of their
    ///     own, and the loop's reads of the array mapped are not in it.
    /// </summary>
    [Fact]
    public void AMapsWritesAreScopedApartFromItsReads() {
        using var specialised = SilGen.UseGenerics(GenericsMode.Specialised);
        var directory = Directory.CreateTempSubdirectory("sable-vectorize-");
        try {
            var source = Programs.Program(Maps, "    print(doubled([blackBox(1)])[0])");
            var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "test.sb"))], directory.FullName, checkExclusivity: false, optimised: true);
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));
            var ir = result.LlvmIr!;
            var scope = System.Text.RegularExpressions.Regex.Match(ir, @"store i64 %\w+, ptr %\w+, !tbaa !\d+, !alias\.scope (!\d+)");
            Assert.True(scope.Success, "no write in a scope");
            Assert.Matches(@"load i64, ptr %\w+, !tbaa !\d+, !noalias " + scope.Groups[1].Value + @"[,\n]", ir);
            Assert.Matches(scope.Groups[1].Value + @" = !\{!\d+\}", ir);
            Assert.Contains("!\"Sable arrays\"", ir, StringComparison.Ordinal);
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>
    ///     A map's copy, of a product and a sum, keeps whether each overflowed
    ///     as a running 'or', and runs the loop as written again if one did:
    ///     its writes are to the new array alone, which it does not read. Not
    ///     a running minimum of the iteration, whose 64-bit comparisons SSE2
    ///     has not (map-array was 4.8 times C on x86-64 so); and a product by
    ///     a power of two is tested with an addition, not made in 128 bits,
    ///     which no vector unit has.
    /// </summary>
    [Fact]
    public void AMapsCopyKeepsARunningOrOfItsOverflows() {
        using var specialised = SilGen.UseGenerics(GenericsMode.Specialised);
        var directory = Directory.CreateTempSubdirectory("sable-vectorize-");
        try {
            var x64 = NativeTarget.Parse("x86_64-unknown-linux-gnu", out var error) ?? throw new InvalidOperationException(error);
            var source = Programs.Program(Maps, "    print(doubled([blackBox(1)])[0])");
            var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "test.sb"))], directory.FullName, checkExclusivity: false, optimised: true, target: x64);
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));
            var ir = result.LlvmIr!;
            var map = System.Text.RegularExpressions.Regex.Match(ir, @"\ndefine [^\n]*Sequence\.map[^\n]*\n(.*?)\n\}\n", System.Text.RegularExpressions.RegexOptions.Singleline);
            Assert.True(map.Success, "no map");
            Assert.Contains("smul.with.overflow.i64", map.Value, StringComparison.Ordinal); // the loop as written
            Assert.DoesNotContain("@llvm.smin.i64", map.Value, StringComparison.Ordinal);
            Assert.DoesNotContain("i128", map.Value, StringComparison.Ordinal);
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>A map's results, and its traps and errors, where the loop as written has them.</summary>
    [Theory]
    [InlineData("print(doubled([1, 2, 3]))", "[3, 5, 7]\n", null)]
    [InlineData("print(doubled([]))", "[]\n", null)]
    [InlineData("print(doubled(long([1, 2, 3])).count)", "20\n", null)]
    [InlineData("print(doubled(long([1, 2, 3]))[19])", "1\n", null)]
    [InlineData("print(halves([1.0, 3.0]))", "[0.5, 1.5]\n", null)]
    [InlineData("print(names([4, 5]))", "[\"4\", \"5\"]\n", null)]
    [InlineData("print(evens([1, 2, 3, 4]))", "[2, 4]\n", null)]
    [InlineData("print(doubled([1, 4611686018427387904, 3]))", "", "integer overflow")]
    [InlineData("print(doubled(long([1, 4611686018427387904, 3])))", "", "integer overflow")]
    [InlineData("print(biased(long([1, 2305843009213693952, 4611686018427387904])))", "", "test.sb:34:49")] // the sum first
    [InlineData("print(biased(long([1, 4611686018427387904, 2305843009213693952])))", "", "test.sb:34:71")] // the product first
    [InlineData("do {\n        print(try checked([1, 2]))\n        print(try checked([1, -2, 3]))\n    } catch let error as Refusal {\n        print(error.message)\n    } catch {\n        print(\"other\")\n    }", "[2, 3]\nnegative\n", null)]
    [InlineData("var a = long([5])\n    let b = doubled(a)\n    a[0] = 9\n    print(\"\\(a[0]) \\(b[0]) \\(b.count)\")", "9 11 20\n", null)]
    public void MapGivesWhatTheLoopAsWrittenDoes(string body, string output, string? trap) {
        var execution = Programs.AssertAgree(Programs.Program(Maps, "    " + body));
        Assert.Equal(output, execution.Stdout);
        // A trap's message, at 'doubled''s line; or, given a place, an overflow there.
        if (trap is not null) {
            Assert.Contains(trap.StartsWith("test.sb:", StringComparison.Ordinal) ? "integer overflow" : trap, execution.Stderr, StringComparison.Ordinal);
            Assert.Contains(trap.StartsWith("test.sb:", StringComparison.Ordinal) ? trap : "test.sb:2:", execution.Stderr, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     The goldens as x86-64 has them, built for x86_64-unknown-linux-gnu
    ///     from any host: the baseline x86-64 (SSE2) that CI's Linux and
    ///     Windows machines build for, not x86_64-apple-darwin's newer one. An
    ///     F64 dot product added in order does not vectorise (only with
    ///     <c>@reassociate</c>); an I32 dot product does, and so do products
    ///     of I32s into a third array, their overflow kept as a running 'or'
    ///     in 32 bits; 'map' of an Int or F64 array into a new one does, and so
    ///     does a total added to in a choice, its terms' bound checked with
    ///     64-bit additions and 'or's, which SSE2 has.
    /// </summary>
    [Fact]
    public void OnX64TheGoldensVectorizeAsThatTargetCan() {
        if (!Programs.CanBuild) {
            return;
        }

        var x64 = NativeTarget.Parse("x86_64-unknown-linux-gnu", out var error) ?? throw new InvalidOperationException(error);
        var products = Report(Programs.Program(Products,
            "    let one = blackBox(1)\n    let f = F64(one)\n    let h = I32(one)\n    var c: I32[>..] = [h]\n    product32([h], [h + 1], &c)\n    print(\"\\(dot([f], [f])) \\(dot32([h, h], [h, h])) \\(c[0])\")"), x64);
        Assert.Contains(products, static l => l.Line is >= 4 and <= 8);
        Assert.False(products.Any(l => l.Line is >= 4 and <= 8 && l.Vectorized), VectorizationReport.Format(products)); // F64, in order
        Assert.True(products.Any(l => l.Line is >= 14 and <= 18 && l.Vectorized), VectorizationReport.Format(products)); // I32 dot
        Assert.True(products.Any(l => l.Line is >= 23 and <= 27 && l.Vectorized), VectorizationReport.Format(products)); // I32 products into a third array
        var choices = Report(Programs.Program(Choices, "    let one = blackBox(1)\n    print(positives([one, -one, one + 1]))"), x64);
        Assert.True(choices.Any(l => l.Line is >= 3 and <= 7 && l.Vectorized), VectorizationReport.Format(choices)); // a total in a choice
        AssertMapsVectorize(x64);
    }

    /// <summary>
    ///     An I32 dot product's copy, built for x86-64's baseline, checks its
    ///     products by their operands' bounds, an addition and an 'or' of
    ///     I32s, not by a product made in 64 bits: SSE2 multiplies 64-bit
    ///     lanes as three multiplications and their signs' corrections, which
    ///     made dot-i32 1.28 times C's. It vectorises, at twice the I32s a
    ///     turn as before.
    /// </summary>
    [Fact]
    public void OnX64AnI32DotProductIsCheckedInI32s() {
        if (!Programs.CanBuild) {
            return;
        }

        var x64 = NativeTarget.Parse("x86_64-unknown-linux-gnu", out var error) ?? throw new InvalidOperationException(error);
        var source = Programs.Program(Products, "    let h = I32(blackBox(1))\n    print(dot32([h, h], [h, h]))");
        var directory = Directory.CreateTempSubdirectory("sable-vectorize-");
        try {
            var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "test.sb"))], directory.FullName, checkExclusivity: false, optimised: true, target: x64);
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));
            var ir = result.LlvmIr!;
            var start = ir.IndexOf("@\"sable.Test.dot32\"(", StringComparison.Ordinal);
            Assert.True(start >= 0, ir);
            var dot = ir[start..ir.IndexOf("\n}\n", start, StringComparison.Ordinal)];
            Assert.DoesNotContain("mul i64", dot, StringComparison.Ordinal);
            Assert.DoesNotContain("to i64", dot, StringComparison.Ordinal);
            Assert.Contains("mul i32", dot, StringComparison.Ordinal);
        } finally {
            directory.Delete(true);
        }

        var loops = Report(source, x64);
        Assert.True(loops.Any(l => l.Line is >= 14 and <= 18 && l.Vectorized), VectorizationReport.Format(loops));
    }

    const string Filters = """
                           fn kept(_ a: Int[>..], _ m: Int) -> Int =>
                               a.lazy.filter { $0 % m != 0 }.map { $0 * 2 }.reduce(0) { $0 + $1 }

                           fn firstKept(_ a: Int[>..], _ m: Int) -> Int? {
                               for x in a.lazy.filter({ $0 % m == 0 }) {
                                   return x
                               }
                               return none
                           }
                           """;

    /// <summary>
    ///     A lazy filter over an array, mapped and reduced, is one loop through
    ///     the array, counted: the filter's <c>next()</c>, whose loop pulls from
    ///     the array's iterator, is inlined into the reduce's, and the
    ///     Optionals the filter and the map make in a loop through an array are
    ///     switched on where they are made.
    /// </summary>
    /// <remarks>
    ///     The loop has ways out besides its end (the filter's element found,
    ///     a trap). LLVM 20 and later count a loop by its latch and name such
    ///     exits early exits, so "could not determine number of loop
    ///     iterations" there means the latch is not counted; LLVM 19 and
    ///     before (Apple's clang 17) say it of any loop with an exit they
    ///     cannot count, and cannot tell the two apart. There, the loop is one.
    /// </remarks>
    [Fact]
    public void ALazyFilterOverAnArrayIsOneCountedLoop() {
        if (!Programs.CanBuild) {
            return;
        }

        using var specialised = SilGen.UseGenerics(GenericsMode.Specialised);
        var loops = Report(Programs.Program(Filters, "    print(kept([1, 2, 3, blackBox(4)], 3))"));
        // A loop is named by its innermost place, which may be the array
        // iterator's next() inlined into it (#183).
        var reduced = loops.Where(static l => l.File.EndsWith("Sequence+Algorithms.sb", StringComparison.Ordinal) || l.File.EndsWith("LazyFilterSequence.sb", StringComparison.Ordinal) || l.File.EndsWith("Array+Collection.sb", StringComparison.Ordinal)).ToList();
        // One loop, the reduce's, the filter's own inlined into it.
        Assert.True(reduced.Select(static l => l.Place).Distinct().Count() == 1, VectorizationReport.Format(loops));
        Assert.All(reduced, static l => Assert.DoesNotContain("LazyFilterSequence.sb", l.File, StringComparison.Ordinal));
        if (NativeBuild.CompilerVersion is (var major, var apple) && major >= (apple ? 18 : 20)) {
            Assert.DoesNotContain(reduced, static l => l.Reasons.Any(static r =>
                r.Text.Contains("could not determine number of loop iterations", StringComparison.Ordinal)
                || r.Text.Contains("exact exit count for latch", StringComparison.Ordinal)
                || r.Text.Contains("uncountable", StringComparison.Ordinal)));
        }
    }

    /// <summary>A filter's results, and its traps, where the loops as written have them.</summary>
    [Theory]
    [InlineData("print(kept([1, 2, 3, 4, 5, 6], 3))", "24\n", null)]
    [InlineData("print(kept([], 3))", "0\n", null)]
    [InlineData("print(kept([3, 6, 9], 3))", "0\n", null)]
    [InlineData("print(kept([1, 2, 3], 0))", "", "division by zero")]
    [InlineData("print(kept([3, 4611686018427387904, 1], 3))", "", "integer overflow")]
    [InlineData("print(\"\\(firstKept([1, 2, 6, 9], 3) ?? -1) \\(firstKept([1, 2], 3) ?? -1)\")", "6 -1\n", null)]
    public void AFilterGivesWhatTheLoopAsWrittenDoes(string body, string output, string? trap) {
        var execution = Programs.AssertAgree(Programs.Program(Filters, "    " + body));
        Assert.Equal(output, execution.Stdout);
        if (trap is not null) {
            Assert.Contains(trap, execution.Stderr, StringComparison.Ordinal);
        }
    }

    const string Choices = """
                           fn positives(_ a: Int[:]) -> Int {
                               var total = 0
                               for x in a {
                                   if x > 0 {
                                       total = total + x
                                   }
                               }
                               return total
                           }

                           fn kept(_ a: Int[:], _ m: Int) -> Int {
                               var total = 0
                               for x in a {
                                   if x % m != 0 {
                                       total = total + x * 2
                                   }
                               }
                               return total
                           }

                           // Zeros after: a loop of 16 turns or more runs as the copy whose overflow is checked after it.
                           fn long(_ a: Int[>..]) -> Int[>..] {
                               var b = a
                               while b.count < 20 {
                                   b.append(blackBox(0))
                               }
                               return b
                           }

                           fn over(_ a: Int[>..], _ k: Int) -> Int => a.lazy.filter { $0 > k }.reduce(0) { $0 + $1 }

                           fn keptChained(_ a: Int[>..], _ m: Int) -> Int => a.lazy.filter { $0 % m != 0 }.map { $0 * 2 }.reduce(0) { $0 + $1 }
                           """;

    /// <summary>
    ///     A total added to in one arm of a choice vectorises, its overflow
    ///     checked after the loop: the arm hands where the arms meet what it
    ///     found, and that block keeps the running total and the running checks.
    /// </summary>
    [Fact]
    public void ATotalAddedToInAChoiceVectorizes() {
        if (!Programs.CanBuild) {
            return;
        }

        var loops = Report(Programs.Program(Choices, "    let one = blackBox(1)\n    print(positives([one, -one, one + 1]))"));
        Assert.True(loops.Any(l => l.Line is >= 3 and <= 7 && l.Vectorized), VectorizationReport.Format(loops));
    }

    /// <summary>
    ///     A lazy filter reduced is the same loop: the filter's closure and
    ///     the reduce's, held in the sequence and given to <c>reduce</c>, are
    ///     called directly in the copy of it made for them, and inlined, what
    ///     the filter captured read once before the loop; the filter's loop
    ///     and the reduce's are one, with one header and one block going
    ///     round, versioned, and its total vectorises.
    /// </summary>
    [Fact]
    public void ALazyFilterReducedVectorizes() {
        if (!Programs.CanBuild) {
            return;
        }

        using var specialised = SilGen.UseGenerics(GenericsMode.Specialised);
        var loops = Report(Programs.Program(Choices, "    let one = blackBox(1)\n    print(\"\\(over([one, -one, one + 1], 0)) \\(keptChained([one, one + 1], 3))\")"));
        // Named by its innermost place, perhaps the array iterator's next() inlined into it (#183).
        var reduced = loops.Where(static l => l.File.EndsWith("Sequence+Algorithms.sb", StringComparison.Ordinal) || l.File.EndsWith("Array+Collection.sb", StringComparison.Ordinal)).ToList();
        Assert.True(reduced.Any(static l => l.Vectorized), VectorizationReport.Format(loops));
    }

    const string Doubled = """
                           @vectorised
                           fn doubled(_ a: Int[>..], _ k: Int) -> Int {
                               var total = 0
                               for x in a {
                                   if x > k {
                                       total = total + x * 2
                                   }
                               }
                               return total
                           }

                           @vectorised
                           fn doubledChained(_ a: Int[>..], _ k: Int) -> Int => a.lazy.filter { $0 > k }.map { $0 * 2 }.reduce(0) { $0 + $1 }

                           // Zeros after: a loop of 16 turns or more runs as the copy whose overflow is checked after it.
                           fn long(_ a: Int[>..]) -> Int[>..] {
                               var b = a
                               while b.count < 20 {
                                   b.append(blackBox(0))
                               }
                               return b
                           }
                           """;

    /// <summary>
    ///     A filter's elements doubled and summed (Linq's chain written out,
    ///     its filter a comparison): the product's overflow check and the
    ///     total's are kept as running 'or's and checked after the loop, so
    ///     the copy has no way out but its end, and vectorises where the
    ///     target compares 64-bit lanes: in the builds of a '@vectorised'
    ///     function for AVX2 and AVX-512. (At x86-64's baseline, SSE2, which
    ///     has no 64-bit comparison, and on NEON LLVM's cost model keeps it
    ///     scalar, as it keeps the same loop in C. The chain's loop is
    ///     reduce's copy, which a '@vectorised' caller does not build again.)
    /// </summary>
    [Fact]
    public void AFiltersDoubledTotalVectorizesWhereLanesOf64BitsCompare() {
        if (!Programs.CanBuild) {
            return;
        }

        using var specialised = SilGen.UseGenerics(GenericsMode.Specialised);
        var x64 = NativeTarget.Parse("x86_64-unknown-linux-gnu", out var error) ?? throw new InvalidOperationException(error);
        var loops = Report(Programs.Program(Doubled, "    let one = blackBox(1)\n    print(\"\\(doubled([one, -one, one + 1], 0)) \\(doubledChained([one, one + 1], 1))\")"), x64);
        Assert.True(loops.Any(static l => l.File == "test.sb" && l.Line is >= 3 and <= 11 && l.Vectorized), VectorizationReport.Format(loops));
    }

    /// <summary>A filter's doubled total gives what the loop as written does, and traps where it does.</summary>
    [Theory]
    [InlineData("print(\"\\(doubled(long([5, -2, 7]), 0)) \\(doubledChained(long([5, -2, 7]), 0))\")", "24 24\n", null)]
    [InlineData("print(doubled(long([1, 4611686018427387904, 3]), 0))", "", "test.sb:7:29")]
    [InlineData("print(doubledChained(long([1, 4611686018427387904, 3]), 0))", "", "integer overflow")]
    [InlineData("print(doubled(long([4611686018427387903, 4611686018427387903]), 0))", "", "test.sb:7:21")]
    public void AFiltersDoubledTotalGivesWhatTheLoopAsWrittenDoes(string body, string output, string? trap) {
        var execution = Programs.AssertAgree(Programs.Program(Doubled, "    " + body));
        Assert.Equal(output, execution.Stdout);
        if (trap is not null) {
            Assert.Contains(trap, execution.Stderr, StringComparison.Ordinal);
        }
    }

    /// <summary>
    ///     Totals of a choice, and a remainder by a divisor the loop does not
    ///     change, checked once before the loop: they trap where the loop as
    ///     written does, with the same message, and a divisor of zero or -1
    ///     runs the loop as written.
    /// </summary>
    [Theory]
    [InlineData("print(positives(long([5, -2, 7])))", "12\n", null)]
    [InlineData("print(positives(long([4611686018427387904, -1, 4611686018427387904])))", "", "test.sb:6:21")]
    [InlineData("print(positives(long([9223372036854775807, -5])))", "9223372036854775807\n", null)]
    [InlineData("print(positives([4611686018427387904, 4611686018427387904]))", "", "test.sb:6:21")]
    [InlineData("print(kept(long([1, 2, 3, 4, 5, 6]), 3))", "24\n", null)]
    [InlineData("print(kept(long([1, 2, 3]), 0))", "", "division by zero")]
    [InlineData("print(kept([], 0))", "0\n", null)]
    [InlineData("print(kept(long([1, 2, -9223372036854775807 - 1]), -1))", "", "integer overflow")]
    [InlineData("print(kept(long([1, 2, 3]), -1))", "0\n", null)]
    [InlineData("print(kept(long([1, 4611686018427387904, 3]), 5))", "", "test.sb:16:29")]
    [InlineData("print(kept(long([4611686018427387903, 4611686018427387903]), 5))", "", "test.sb:16:21")]
    [InlineData("print(over(long([5, -2, 7]), 0))", "12\n", null)]
    [InlineData("print(over(long([5, -2, 7]), 6))", "7\n", null)]
    [InlineData("print(over(long([4611686018427387904, -1, 4611686018427387904]), 0))", "", "integer overflow")]
    [InlineData("print(over([4611686018427387904, 4611686018427387904], 0))", "", "integer overflow")]
    [InlineData("print(keptChained(long([1, 2, 3, 4, 5, 6]), 3))", "24\n", null)]
    [InlineData("print(keptChained(long([1, 2, 3]), 0))", "", "division by zero")]
    [InlineData("print(keptChained(long([1, 2, -9223372036854775807 - 1]), -1))", "", "integer overflow")]
    [InlineData("print(keptChained(long([1, 4611686018427387904, 3]), 5))", "", "integer overflow")]
    public void AChoicesTotalAndADivisionTrapWhereTheyAlwaysDid(string body, string output, string? trap) {
        var execution = Programs.AssertAgree(Programs.Program(Choices, "    " + body));
        Assert.Equal(output, execution.Stdout);
        if (trap is not null) {
            Assert.Contains(trap, execution.Stderr, StringComparison.Ordinal);
        }
    }

    const string FloatSums = """
                             @reassociate
                             @inline(never)
                             fn loose(_ a: F64[:]) -> F64 {
                                 var s = 0.0
                                 for x in a {
                                     s = s + x
                                 }
                                 return s
                             }

                             @inline(never)
                             fn strict(_ a: F64[:]) -> F64 {
                                 var s = 0.0
                                 for x in a {
                                     s = s + x
                                 }
                                 return s
                             }

                             // 1e16, 1, -1e16, 1 over and over: in order, each 1 after 1e16 is lost, and the total is 1.
                             fn terms() -> F64[>..] {
                                 var a: F64[>..] = []
                                 while a.count < 64 {
                                     let big = F64(blackBox(10000000000000000))
                                     a.append(big)
                                     a.append(1.0)
                                     a.append(-big)
                                     a.append(1.0)
                                 }
                                 return a
                             }
                             """;

    /// <summary>
    ///     A float sum in a function marked '@reassociate' may add in another
    ///     order: its additions are 'reassoc', and it vectorises with lanes of
    ///     partial sums. Without it, the additions are in order, and the
    ///     total is the one the loop as written makes.
    /// </summary>
    [Fact]
    public void AFloatSumReassociatesOnlyWhenAskedTo() {
        var directory = Directory.CreateTempSubdirectory("sable-vectorize-");
        try {
            var source = Programs.Program(FloatSums, "    print(\"\\(loose(terms())) \\(strict(terms()))\")");
            var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "test.sb"))], directory.FullName, checkExclusivity: false, optimised: true);
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));
            var ir = result.LlvmIr!;
            string Body(string name) {
                var start = ir.IndexOf($"@\"sable.Test.{name}\"(", StringComparison.Ordinal);
                Assert.True(start >= 0, name);
                start = ir.LastIndexOf("define", start, StringComparison.Ordinal);
                return ir[start..ir.IndexOf("\n}\n", start, StringComparison.Ordinal)];
            }

            Assert.Contains("fadd reassoc double", Body("loose"), StringComparison.Ordinal);
            Assert.Contains("fadd double", Body("strict"), StringComparison.Ordinal);
            Assert.DoesNotContain("reassoc", Body("strict"), StringComparison.Ordinal);
        } finally {
            directory.Delete(true);
        }

        if (Programs.CanBuild) {
            var loops = Report(Programs.Program(FloatSums, "    print(\"\\(loose(terms())) \\(strict(terms()))\")"));
            Assert.True(loops.Any(static l => l.Line is >= 5 and <= 8 && l.Vectorized), VectorizationReport.Format(loops));
        }

        Assert.Equal("1.0\n", Programs.AssertAgree(Programs.Program(FloatSums, "    print(strict(terms()))")).Stdout);
    }

    /// <summary>
    ///     'contains' and a byte search have early exits LLVM's loop
    ///     vectoriser does not take over an array it cannot see the end of
    ///     ("potentially faulting early exit loop"), so they are not left to
    ///     it: an Int array's 'contains' is Sable.Core's search a vector at a
    ///     time (Array+VectorSearch.sb), and a byte array's 'firstIndex(of:)'
    ///     the runtime's byte search.
    /// </summary>
    [Fact]
    public void ContainsAndAByteSearchGoAVectorAtATime() {
        var directory = Directory.CreateTempSubdirectory("sable-vectorize-");
        try {
            var source = Programs.Program(
                """
                fn has(_ a: Int[:], _ x: Int) -> Bool => a.contains(x)

                fn position(_ a: U8[:], _ x: U8) -> Int? => a.firstIndex(of: x)
                """,
                "    let a: Int[>..] = [1, 2, 3]\n    let u: U8[>..] = [1, 2, 3]\n    print(\"\\(has(a, 2)) \\(position(u, 3) ?? -1)\")"
            );
            var result = Pipeline.Compile([SyntaxTree.Parse(new SourceText(source, "test.sb"))], directory.FullName, checkExclusivity: false, optimised: true);
            Assert.True(result.Succeeded, string.Join("\n", result.Errors));
            Assert.Matches(@"icmp eq <\d+ x i64>", result.LlvmIr!);
            Assert.Contains("@sable_bytes_find(", result.LlvmIr!, StringComparison.Ordinal);
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary><c>sable build --vectorize-report</c> names each loop by its place, and says why one was not vectorised.</summary>
    [Fact]
    public void TheReportNamesEachLoopAndWhyNot() {
        if (!Programs.CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        File.WriteAllText(Path.Combine(fixture.Root, "loops.sb"), Programs.Program(Loops, Body));
        var report = SableProcess.Run(fixture.Root, fixture.Home, "build", "loops.sb", "--vectorize-report");
        Assert.Equal(0, report.ExitCode);
        Assert.Matches(@"loops\.sb:\d+:\d+: vectorized \(vectorization width: \d+", report.Output);
        Assert.Matches(@"loops\.sb:\d+:\d+: not vectorized\n    \S", report.Output);
        Assert.Matches(@"\d+ of \d+ loops vectorized\n$", report.Output);
        Assert.False(File.Exists(Path.Combine(fixture.Root, Platform.Executable("loops"))));
    }

    /// <summary>Remarks become loops: the reasons before a loop's verdict are its own, and a loop inlined twice is reported once.</summary>
    [Fact]
    public void RemarksAreGroupedByLoop() {
        var loops = VectorizationReport.Parse(
            """
            remark: a.sb:3:5: loop not vectorized: call instruction cannot be vectorized [-Rpass-analysis=loop-vectorize]
            remark: a.sb:3:5: loop not vectorized [-Rpass-missed=loop-vectorize]
            a.sb:9:1: remark: vectorized loop (vectorization width: 4, interleaved count: 2) [-Rpass=loop-vectorize]
            remark: a.sb:3:5: loop not vectorized: call instruction cannot be vectorized [-Rpass-analysis=loop-vectorize]
            remark: a.sb:3:5: loop not vectorized [-Rpass-missed=loop-vectorize]
            """
        );
        Assert.Equal(2, loops.Count);
        Assert.Equal(["call instruction cannot be vectorized"], loops[0].Reasons.Select(static r => r.Text));
        Assert.True(loops[1].Vectorized);
        Assert.Equal("vectorization width: 4, interleaved count: 2", loops[1].How);
        Assert.Equal(
            "a.sb:3:5: not vectorized\n    call instruction cannot be vectorized\na.sb:9:1: vectorized (vectorization width: 4, interleaved count: 2)\n1 of 2 loops vectorized\n",
            VectorizationReport.Format(loops)
        );
    }
}

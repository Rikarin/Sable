using System.Text.RegularExpressions;
using Sable.SIL;
using Sable.Symbols;
using static Sable.CodeGen.Tests.Programs;

namespace Sable.CodeGen.Tests;

/// <summary>
///     A subscript's <c>modify</c> (#366): changing part of what a subscript
///     gives — <c>counts[word, default: 0] += 1</c>, <c>groups[k, default: []].append(v)</c>,
///     <c>bump(&amp;d[k, default: 0])</c> — goes through it, one access, rather
///     than the getter and then the setter; where code evaluated while the
///     reference is held could reach the subscript's receiver, it is read out
///     and set back as before.
/// </summary>
public sealed class SubscriptModifyTests {
    /// <summary>A table that says which of its accessors ran.</summary>
    const string Tally = """
                         final class Log {
                             var text: String = ""
                         }

                         struct Tally {
                             var values: Int[>..] = [0, 0, 0]
                             let log = Log()

                             subscript(at: Int) -> Int {
                                 get {
                                     log.text += "g"
                                     return values[at]
                                 }
                                 set {
                                     log.text += "s"
                                     values[at] = newValue
                                 }
                                 modify {
                                     log.text += "m"
                                     return &values[at]
                                 }
                             }
                         }

                         fn add(_ x: inout Int, _ by: Int) {
                             x += by
                         }

                         fn noted(_ log: Log, _ value: Int) -> Int {
                             log.text += "r"
                             return value
                         }
                         """;

    [Fact]
    public void ChangingPartOfWhatASubscriptGivesGoesThroughItsModify() {
        var output = AssertAgree(Program(Tally, """
                                                    var t = Tally()
                                                    t[0] += 5
                                                    t[1] = 2
                                                    add(&t[1], 3)
                                                    t[2] -= t[0]
                                                    let read = t[1]
                                                    print("\(t.values) \(read) \(t.log.text)")
                                                """)).Stdout;
        // '+=' and the inout argument modify; '=' sets; the right side of
        // '-=' reads with the getter, before the modify; 't[1]' reads.
        Assert.Equal("[5, 5, -5] 5 msmgmg\n", output);
    }

    [Fact]
    public void TheRightSideIsEvaluatedBeforeTheAccessBegins() {
        var output = AssertAgree(Program(Tally, """
                                                    var t = Tally()
                                                    t[0] += noted(t.log, 4)
                                                    t[0] += noted(t.log, 1)
                                                    print("\(t.values[0]) \(t.log.text)")
                                                """)).Stdout;
        Assert.Equal("5 rmrm\n", output);
    }

    [Fact]
    public void ADictionaryCountsAndGroupsInPlace() {
        var output = AssertAgree(Program("""
                                         struct Box {
                                             var counts: [String: Int] = [:]
                                         }

                                         final class Holder {
                                             var groups: [Int: Int[>..]] = [:]
                                         }

                                         fn bump(_ x: inout Int) {
                                             x += 10
                                         }
                                         """, """
                                                  var counts: [String: Int] = [:]
                                                  for w in ["a", "b", "a", "c", "a"] {
                                                      counts[w, default: 0] += 1
                                                  }

                                                  var groups: [Int: Int[>..]] = [:]
                                                  for v in 0..<7 {
                                                      groups[v % 3, default: []].append(v)
                                                  }

                                                  bump(&counts["z", default: 5])
                                                  var box = Box()
                                                  box.counts["q", default: 1] *= 7
                                                  let holder = Holder()
                                                  holder.groups[4, default: [1]].append(2)
                                                  var strings: [Int: String] = [:]
                                                  strings[1, default: "x"] += "y"
                                                  strings[1, default: "x"] += "z"
                                                  let shared = strings
                                                  strings[1, default: ""] += "!"

                                                  // What reads the dictionary itself, evaluated while
                                                  // its value is changed, sees it as it was.
                                                  counts["n", default: 0] += counts.count
                                                  groups[9, default: []].append(groups.count)
                                                  print("\(counts["a"]!) \(counts["c"]!) \(counts["z"]!) \(counts["n"]!) \(box.counts["q"]!)")
                                                  print("\(groups[0]!) \(groups[2]!) \(groups[9]!) \(holder.groups[4]!)")
                                                  print("\(strings[1]!) \(shared[1]!)")
                                              """)).Stdout;
        Assert.Equal("3 1 15 4 7\n[0, 3, 6] [2, 5] [3] [1, 2]\nxyz! xyz\n", output);
    }

    /// <summary>The functions the body of one calls, by the name each ends with.</summary>
    static List<string> Calls(string source, string function) {
        var result = Pipeline.Compile(new SourceText(source, "test.sb"));
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));
        var sil = SilPrinter.Print(result.Sil!);
        var body = Regex.Match(sil, $@"sil @Test\.{Regex.Escape(function)} [^\n]*\n(.*?)\n\}}", RegexOptions.Singleline).Groups[1].Value;
        Assert.NotEmpty(body);
        return [..Regex.Matches(body, @"function_ref @([^\s:]+)").Select(static m => m.Groups[1].Value)];
    }

    /// <summary>Whether a function is a subscript's accessor of that name.</summary>
    static bool IsAccessor(string function, string name) =>
        function.Contains(".subscript", StringComparison.Ordinal) && Regex.IsMatch(function, $@"\.{name}(\$|$)");

    [Fact]
    public void ACompoundAssignmentToADictionaryIsOneProbe() {
        var calls = Calls(Program("""
                                  @inline(never)
                                  fn count(_ counts: inout [String: Int], _ word: String) {
                                      counts[word, default: 0] += 1
                                  }

                                  @inline(never)
                                  fn group(_ groups: inout [Int: Int[>..]], _ key: Int, _ value: Int) {
                                      groups[key, default: []].append(value)
                                  }
                                  """, """
                                           var counts: [String: Int] = [:]
                                           count(&counts, "a")
                                           var groups: [Int: Int[>..]] = [:]
                                           group(&groups, 1, 2)
                                       """), "count");
        Assert.Contains(calls, static c => IsAccessor(c, "modify"));
        Assert.DoesNotContain(calls, static c => IsAccessor(c, "get") || IsAccessor(c, "set"));
    }

    [Fact]
    public void AMutatingCallWhoseArgumentsReachTheReceiverReadsAndSetsBack() {
        const string Declarations = """
                                    @inline(never)
                                    fn grow(_ groups: inout [Int: Int[>..]]) {
                                        groups[1, default: []].append(groups.count)
                                    }

                                    @inline(never)
                                    fn push(_ groups: inout [Int: Int[>..]], _ value: Int) {
                                        groups[1, default: []].append(value)
                                    }
                                    """;
        var source = Program(Declarations, """
                                               var groups: [Int: Int[>..]] = [:]
                                               grow(&groups)
                                               push(&groups, 5)
                                               print("\(groups[1]!)")
                                           """);
        Assert.Equal("[0, 5]\n", AssertAgree(source).Stdout);

        var grow = Calls(source, "grow");
        Assert.DoesNotContain(grow, static c => IsAccessor(c, "modify"));
        Assert.Contains(grow, static c => IsAccessor(c, "set"));

        var push = Calls(source, "push");
        Assert.Contains(push, static c => IsAccessor(c, "modify"));
        Assert.DoesNotContain(push, static c => IsAccessor(c, "set"));
    }

    [Fact]
    public void ACompoundAssignmentWhoseRightSideIsSometimesEvaluatedStoresThroughTheSetter() {
        var source = Program("""
                             struct Maybe {
                                 var values: Int?[>..] = [none, 3]
                                 var log: String = ""

                                 subscript(at: Int) -> Int? {
                                     get { return values[at] }
                                     set {
                                         log += "s"
                                         values[at] = newValue
                                     }
                                     modify {
                                         log += "m"
                                         return &values[at]
                                     }
                                 }
                             }

                             fn seven(_ log: inout String) -> Int {
                                 log += "7"
                                 return 7
                             }
                             """, """
                                      var m = Maybe()
                                      var log = ""
                                      m[0] ??= seven(&log)
                                      m[1] ??= seven(&log)
                                      print("\(m.values[0]!) \(m.values[1]!) \(log) \(m.log)")
                                  """);
        Assert.Equal("7 3 7 ss\n", AssertAgree(source).Stdout);
    }

    /// <summary>
    ///     A reference made of what a 'modify' gives is into the value where
    ///     it is kept: a wrapper's 'modify' gives its storage's, and a
    ///     reference kept in a local holds the receiver until its last use.
    /// </summary>
    [Fact]
    public void AReferenceThroughAModifyIsToTheValueWhereItIsKept() {
        var output = AssertAgree(Program("""
                                         struct Wrapper {
                                             var storage: [String: Int] = [:]

                                             subscript(key: String, default fallback: Int) -> Int {
                                                 get { return storage[key, default: fallback] }
                                                 set { storage[key] = newValue }
                                                 modify { return &storage[key, default: fallback] }
                                             }
                                         }
                                         """, """
                                                  var w = Wrapper()
                                                  w["a", default: 1] += 1
                                                  w["a", default: 1] *= 10
                                                  var counts: [String: Int] = ["b": 3]
                                                  let r = &counts["b", default: 0]
                                                  r += 4
                                                  let s = &counts["c", default: 9]
                                                  s -= 1
                                                  print("\(w.storage["a"]!) \(counts["b"]!) \(counts["c"]!) \(counts.count)")
                                              """)).Stdout;
        Assert.Equal("20 7 8 2\n", output);
    }

    [Fact]
    public void ASlabPoolsValueIsChangedWhereItIs() {
        var source = Program("", """
                                     var pool = SlabPool<Int[>..]>()
                                     let a = pool.insert([1])
                                     let copy = pool
                                     pool[a].append(2)
                                     pool[a][0] += 10
                                     print("\(pool[a]) \(copy[a])")
                                     _ = pool.remove(a)
                                     pool[a][0] += 1
                                 """);
        var run = AssertAgree(source);
        Assert.Equal("[11, 2] [1]\n", run.Stdout);
        Assert.Contains("a stale handle: the value of slot 0, generation 1, was removed; the slot is in generation 2", run.Stderr, StringComparison.Ordinal);
    }

    [Fact]
    public void AReferenceThroughAModifyHoldsItsRoot() {
        var result = Pipeline.Compile(new SourceText(Program("", """
                                                                     var counts: [String: Int] = [:]
                                                                     let r = &counts["b", default: 0]
                                                                     counts["c"] = 1
                                                                     r += 1
                                                                 """), "test.sb"));
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, static e => e.Contains("S3062", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("var x: Int { get { return 1 } set { } modify { return &self.y } }\n    var y: Int = 0", "'modify' is a subscript's")]
    [InlineData("var values: Int[>..] = [0]\n    subscript(at: Int) -> Int { get { return values[at] } modify { return &values[at] } }", "has a 'get' and a 'set' too")]
    [InlineData("var values: Int[>..] = [0]\n    subscript(at: Int) -> Int { get { return values[at] } set { values[at] = newValue } modify(v) { return &values[at] } }", "takes no value")]
    public void AModifyIsASubscriptsWithAGetAndASet(string members, string message) {
        var tree = SyntaxTree.Parse(new SourceText($"module Test\nstruct S {{\n    {members}\n}}\n", "test.sb"));
        var diagnostics = Compilation.Create([tree, ..Library.For(tree)]).GetAllDiagnosticsByFile()
            .Where(d => d.Tree == tree).Select(static d => d.Diagnostic).Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
        var error = Assert.Single(diagnostics);
        Assert.Equal("S3669", error.Id);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AModifyThatGivesAReferenceToALocalIsRefused() {
        var result = Pipeline.Compile(new SourceText(Program("""
                                                             struct S {
                                                                 var values: Int[>..] = [0]
                                                                 subscript(at: Int) -> Int {
                                                                     get { return values[at] }
                                                                     set { values[at] = newValue }
                                                                     modify {
                                                                         var copy = values[at]
                                                                         return &copy
                                                                     }
                                                                 }
                                                             }
                                                             """, "    var s = S()\n    s[0] += 1"), "test.sb"));
        Assert.False(result.Succeeded);
        Assert.Contains(result.Errors, static e => e.Contains("S3061", StringComparison.Ordinal));
    }

    /// <summary>A table of optional values whose 'modify' yields, and says what ran: '&lt;' before the change, '&gt;' after.</summary>
    const string Sparse = """
                          final class Log {
                              var text: String = ""
                          }

                          struct Sparse {
                              var values: Int[>..] = [0, 0, 0]
                              let log = Log()

                              subscript(at: Int) -> Int? {
                                  get {
                                      log.text += "g"
                                      return values[at] == 0 ? none : values[at]
                                  }
                                  set {
                                      log.text += "s"
                                      values[at] = newValue ?? 0
                                  }
                                  modify {
                                      log.text += "<"
                                      var value: Int? = values[at] == 0 ? none : values[at]
                                      yield &value
                                      values[at] = value ?? 0
                                      log.text += ">"
                                  }
                              }
                          }

                          fn noted(_ log: Log, _ value: Int) -> Int {
                              log.text += "r"
                              return value
                          }

                          fn dropTwo(_ value: Int?) -> Int? {
                              return value == 2 ? none : value
                          }

                          struct Pair {
                              var a: Int
                              var b: Int
                          }
                          """;

    [Fact]
    public void AModifyThatYieldsRunsItsCodeBeforeAndAfterTheChange() {
        var output = AssertAgree(Program(Sparse, """
                                                     var s = Sparse()
                                                     s[0] = 1
                                                     s[0]! += noted(s.log, 4)
                                                     s[1] = (s[1] ?? 0) + 2
                                                     s[1] = dropTwo(s[1])
                                                     s[2] = (s[0] ?? 0) + 1
                                                     var i = 0
                                                     s[i] = s[i]! * 2
                                                     print("\(s.values) \(s.log.text)")
                                                 """)).Stdout;
        // '=' sets; '+=' evaluates its right side, then yields; an assignment
        // that reads the same index yields, a call in it too; one that reads
        // another index gets, then sets.
        Assert.Equal("[10, 0, 6] sr<><><>gs<>\n", output);
    }

    [Fact]
    public void ADictionarysValueIsChangedAddedAndRemovedWhereItIs() {
        var output = AssertAgree(Program(Sparse, """
                                                     var d: [String: Pair] = ["p": Pair { a: 1, b: 2 }]
                                                     d["p"]!.b += 40
                                                     d["q"] = d["q"] ?? Pair { a: 0, b: 0 }
                                                     let n = 3
                                                     d["q"]!.a -= n
                                                     var words: [String: Int] = [:]
                                                     for w in ["a", "b", "a", "b"] {
                                                         words[w] = (words[w] ?? 0) + 1
                                                     }

                                                     let shared = words
                                                     words["a"]! += 5
                                                     words["b"] = dropTwo(words["b"])
                                                     print("\(d["p"]!.b) \(d["q"]!.a) \(d.count)")
                                                     print("\(words["a"] ?? -1) \(words["b"] ?? -1) \(words.count) \(shared["a"]!) \(shared.count)")
                                                 """)).Stdout;
        Assert.Equal("42 -3 2\n7 -1 1 2 2\n", output);
    }

    [Fact]
    public void ChangingADictionarysOptionalValueIsOneProbe() {
        var source = Program("""
                             @inline(never)
                             fn bump(_ d: inout [String: Int], _ k: String) {
                                 d[k]! += 1
                             }

                             @inline(never)
                             fn tally(_ d: inout [String: Int], _ k: String) {
                                 d[k] = (d[k] ?? 0) + 1
                             }
                             """, """
                                      var d: [String: Int] = ["a": 1]
                                      bump(&d, "a")
                                      tally(&d, "b")
                                  """);
        // One call, of the 'modify', given what to do with the value: one
        // probe, with no getter or setter.
        foreach (var function in new[] { "bump", "tally" }) {
            var calls = Calls(source, function);
            Assert.Single(calls, static c => IsAccessor(c, "modify"));
            Assert.DoesNotContain(calls, static c => IsAccessor(c, "get") || IsAccessor(c, "set"));
        }
    }

    [Theory]
    [InlineData("var value = values[at] | yield &value | yield &value", "yields once")]
    [InlineData("var value = values[at] | if at > 0 { yield &value }", "as a statement of its body")]
    [InlineData("var value = values[at] | yield &value | return", "does not return")]
    [InlineData("yield values[at]", "'yield &value'")]
    public void AModifyThatYieldsYieldsOnceInPlace(string body, string message) {
        // Each '|' is a line of the body.
        var source = $$"""
                       module Test
                       struct S {
                           var values: Int[>..] = [0]
                           subscript(at: Int) -> Int {
                               get { return values[at] }
                               set { values[at] = newValue }
                               modify {
                                   {{body.Replace(" | ", "\n        ", StringComparison.Ordinal)}}
                               }
                           }
                       }
                       """;
        var tree = SyntaxTree.Parse(new SourceText(source, "test.sb"));
        var diagnostics = Compilation.Create([tree, ..Library.For(tree)]).GetAllDiagnosticsByFile()
            .Where(d => d.Tree == tree).Select(static d => d.Diagnostic).Where(static d => d.Severity == DiagnosticSeverity.Error).ToList();
        var error = Assert.Single(diagnostics);
        Assert.Equal("S3669", error.Id);
        Assert.Contains(message, error.Message, StringComparison.Ordinal);
    }
}

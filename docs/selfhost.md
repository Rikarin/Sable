# Self-hosting: the compiler in Sable (#496)

The compiler was ported from C# (`src/`) to Sable, layer by layer, each
layer held byte for byte to the C# one's output before the next was started.
The C# was released last as 0.9.3; 0.10.0 is the first release of the
compiler in Sable, and `src/` was deleted after it (step 4 of "Switching to
the compiler in Sable", below).

This file is now mostly the port's history: the seams it was compared at,
how it was compared, what the C# leaned on .NET for and what Sable has for
each. Its paths under `src/`, its C# test names and the comparison tools it
names (`tools/selfhost/compare.py` and the rest) are the C#'s, at tag
v0.9.3, where they can be read. The comments of `compiler/src/**` describe
the code as it is and cite none of them. What stays current: the checklist of
"Switching to the compiler in Sable", "The library inside the compiler",
"Bootstrapping" and "The baseline" the compiler may not be slower or bigger than.

## The seams

Every layer's output has a text form that `sable dump` writes, the same
whatever the machine, the time, the cache or the order anything ran in:

| `sable dump …` | What | Written by |
|---|---|---|
| `tokens <file>…` | each file's tokens as the lexer gives them, then the lexer's diagnostics | `Sable.Syntax.SyntaxDump` |
| `tree <file>…` | each file's green tree, then its syntax diagnostics | `Sable.Syntax.SyntaxDump` |
| `roundtrip <file>…` | nothing for each file whose tree gives back its text and whose nodes and tokens tile it; the first place where that fails, and exit status 1 (`tests/compiler/syntax/roundtrip-corpus.sb`) | the driver |
| `symbols <file>…` | what declaring makes of each file: its module's symbol table as the interface holds it, a line each, then the diagnostics of declaring and binding signatures; no body is bound | `Sable.Symbols.SymbolInterface.WriteText` |
| `diagnostics <file>…` | what `sable check <file>` reports, errors then warnings, as printed | the driver |
| `interface <Module>…` | a standard library module's interface (docs/05 §5.4) | the driver |
| `sil <file> [--each-pass]` | the program's SIL after the passes, or after lowering and each pass | `SilPrinter` |
| `ir <file>` | the program's LLVM IR, as `sable build --emit llvm-ir` prints it | `LlvmEmitter` |

All take `-O` (or `-O0` … `-Oz` for `sil` and `ir`) and `--target <triple>`.
A directory stands for every `.sb` file under it, in ordinal order, and
several files' dumps are each headed `=== <file>`. Output is UTF-8 with `\n`.

### The tree

```
CompilationUnit 0..152
  ModuleDeclaration 0..22
    List 0..0
    ModuleKeyword 0..6 "module" trailing=[WhitespaceTrivia 6..7 " "]
    …
        IdentifierToken 16..21 "Hello" terminates trailing=[NewLineTrivia 21..22 "\n"]
        -
```

- A node is its `SyntaxKind`'s name and its full span; its slots follow,
  indented two spaces, an empty slot as `-` so that slots keep their places.
  A list (plain or separated) is `List`.
- A token is its kind, its span (without trivia) and its text, then:
  `missing` (made by error recovery), `terminates` (a statement ends after
  it), `value=` its decoded value, `parts=[…]` an interpolated string token's
  parts (`literal`/`hole`, span, text), and `leading=[…]`/`trailing=[…]` its
  trivia, each kind, span and text.
- Values: `true`/`false`, a quoted string, `integer <decimal>` (up to 128
  bits), `double 0x<16 hex digits>` (the IEEE bits: no one's way of printing
  a double has to agree with another's).
- Every offset is in UTF-8 bytes from the start of the file.
- Text is quoted with `\\`, `\"`, `\n`, `\r`, `\t`, and `\u{X}` for any other
  control character or a lone surrogate; the rest is written as it is.
- A diagnostic is `error`/`warning`, its code, its span and its message, and
  each related place on a line of its own, `  related <span> <message>`.

### The interface

`unit`, `settings`, a `source <file> <sha-256>` line for each file, `module`,
`extension`, `generic <name> [writes]`, `debug-describing` and
`prepared` lines, sorted where the interface keeps a set; then `symbols <n>`
and the symbol section's bytes in hexadecimal, 32 to a line (its format is
`SymbolInterface`'s, which the Sable compiler writes the same); then `sil`
and the unit's SIL text. The compiler's identity is left out: it is what
differs.

### SIL and IR

What a build lowers depends on whether the standard library is known to check
cleanly yet (`LibraryCheck`): the first build in a cache checks and lowers it
whole, later ones only what the program reaches, and the two builds' SIL and
IR differ in what of the library they carry besides. The dump is always the
second kind: when a compile had to check the library whole it compiles again.

## Comparing

```
tools/selfhost/compare.py <layer> --candidate <sable> [<path>…]
```

runs `dump <layer>` with the reference (the C# driver's Debug build, or
`--reference`, or `$SABLE_REFERENCE`) and the candidate over the corpus —
lib/, tests/, examples/, benchmarks/ and tools/fuzz/ by default; every module
of lib/ for `interface`; the programs of examples/, tests/programs,
tests/corpus and benchmarks/ for `sil` and `ir` — at `-O0` and `-O2` and in
both generics modes, and stops at the first difference with the file, the
line of the dump and both lines (`--keep-going` counts them all instead). A
compiler that does not run at all (an exit code other than 0 or 1) is an
error, never agreement. The fuzzers' corpora are generated, not committed:
pass their directory to compare them.

### The command line

```
python -I tools/selfhost/clicmp.py --candidate <sable> [--reference <sable>] [--jobs N]
    [--only <command>]... [--keep-going] [--coverage-only] [--list] [--keep]
```

holds the port's command line to the C# driver's, every command and every
option. The inventory is taken from the reference on each run, so that it
cannot fall behind: the commands and each one's options from
`sable completions bash` (which `CompletionsCommand` makes from each
command's usage), its global options, and what `Program.cs` does before
dispatching (no command, `--help`, `help <command>`, `-V`, `-generics=`, an
unknown command, `--`), checked against `Program.cs`'s text. The cases are
`tools/selfhost/clicases.toml`, with their fixtures in
`tools/selfhost/clifixtures` (a file, a package with tests, benchmarks, a
fuzz target and features, a workspace, a C header); every command also gets,
made by the tool, itself alone, `--help`, `help <command>` and an unknown
option. A (command, option) pair of the inventory that no case covers is
listed, and the exit status is 2: a new option in the C# without a case
fails the tool before anything runs (`--coverage-only` checks just that).

Each case runs with the reference, then with the candidate, in the same
fresh directory under `target/clicmp/` (the port finds `lib/` from there),
`$SABLE_HOME` a fresh directory inside it; set-up steps (a package published
to a registry in a directory, a git repository with a tag, a login) are run
by the reference before either. Registries are directories, and the network
registry is the reference's `sable registry serve` on a loopback port, as
`NetworkRegistryTests` does; sysroot and toolchain downloads go to an empty
local mirror. Standard output, standard error, the exit status and every
file left are compared byte for byte, but for the masks the case file lists,
each with its reason (times, `-V`'s version, temporary names, random tokens
and keys and GUIDs, the build cache and a package's build records, native
binaries by name only, and, for benchmarks and parallel tests only, their
measurements and the order of their lines). Every mask was found by running
the tool with the reference as the candidate too, which must come out all
the same. A candidate that says a thing is not ported, or answers with the
port's own top-level usage, counts as not ported rather than as a
difference. A difference of line endings alone (`\r\n`, as .NET's
`WriteLine` ends a line on Windows, against the port's `\n`) is reported as
such, and does not hide another. The report is a table, command by option,
then the totals and the commands the candidate refuses entirely.

Where it stands, on Windows x86_64, the port at 55ef18fb with the
command-line fixes (and `panic_catch` in the builtins' table, without which
nothing that compiles the library compiles): the C#'s 40 commands, 419
(command, option) pairs in 778 cases; 9 pairs new on master have no case
yet (`--deny-warnings` of `build`, `check` and `test`, `test --affected`
and `--cases-scale`, `debug --gdb`, `--lldbinit` and `-g`, `bindgen
--import`). The port against the reference: 444 cases the same, 214
differ, 117 refused as not ported, 1 not run (the loopback registry did
not start in time), 2 skipped; by pair, 193 the same, 135 with a
difference, 12 partly ported, 78 not ported. It refuses entirely `bench`,
`fuzz`, `install` and `uninstall`. What differs is, but for a few, what
master brought that other parts of the port have still to take:

- the standard library's `WeakKeyDictionary` (a `weak` generic key) does
  not bind, so every package test, check and publish, and `test <file>`,
  fail (65 cases);
- `--deny-warnings`, `debug --gdb`, `bindgen --import`, `toolchain
  default`, `test --cases-scale` and the Android targets are in the C#'s
  usages and not the port's (66);
- an unoptimized `-g` build on Windows writes the library's files under
  `$SABLE_HOME/sources/` for the PDB (34); `--emit llvm-ir` lacks
  `sable_panic_catch`'s declaration and the lifetimes of scratch slots
  (14); `--each-pass` lacks the `borrow-captures` pass (2);
- the build cache's entries in `-v`'s commands, `target/resolution.txt`'s
  key and `$SABLE_HOME/manifests/` are named by each compiler's own build:
  masks now (26);
- `cache list` and `cache prune` see the entries the reference made in the
  set-up as another compiler's (2); `registry serve --listen bogus` is an
  unhandled exception in the C# (1);
- fixed since that run: `toolchain`'s version and `win-x64` platform (3)
  and `build --timings`' resolve and generate phases (1).

## The port

The compiler in Sable is the package in `compiler/` (`sable build` there
makes `target/dev/sable`). It answers `sable dump tokens|tree` as the C#
driver does, so `compare.py` holds the two to the same bytes, and
`sable dump reparse <file>…`, which edits each file all over (an insertion
and a deletion every 41 scalars, each undone again) and requires every
incremental reparse to give the tree and diagnostics a full parse gives.

- `compiler/src/Syntax/Sable.g.sb`, `ErrorCode.g.sb` and
  `SyntaxKindNumbers.g.sb` are generated from `Syntax.xml`,
  `SyntaxKinds.txt` and `ErrorCodes.txt` beside them, by
  `tools/syntax/generate.sb` or `tools/Sable.Syntax.Generator` (the same
  bytes; "When src/ is deleted: the syntax" below): the grammar as a
  `@syntax` union, from which Sable.Syntax's generator makes the kinds,
  views (each node's `make`), the visitor and the rewriter at build time;
  the error codes; and the C#'s kind numbers. `GeneratedCodeTests` (CI's
  `test` job) fails when a committed file is not what the C# tool writes,
  the selfhost job when it is not what the Sable one writes. The parser
  builds a node with its view's `make`, where the C# writes
  `new XGreen(...)`.
- `Lexer.sb`, `DirectiveCondition.sb`, `Parser*.sb` and `Incremental.sb`
  are `Lexer.cs`, `DirectiveCondition.cs`, `Parser.cs`, `IncrementalLexer.cs`
  and `IncrementalReuse.cs`, method for method. The text is UTF-8, so spans
  are in bytes, as the dumps write them already.
- `UnicodeTables.cs` has no port: `SyntaxFacts.isIdentifierStart` and
  `isIdentifierContinue` ask Sable.Core's `Char.isXidStart` and
  `isXidContinue` (of the same Unicode version as the C# table), and NFC is
  Sable.Text's (`String.normalized(.NFC)`), where the C# compiler, under
  invariant globalization, has its own.
- A token's value and whether a statement ends after it are the green
  token's (`GreenNode.value`, `isFlagged`); a string's parts are scanned
  again from its text when asked for (`Lexer.partsOf`).
- What a member's parse read is kept by its node, by identity
  (`ObjectIdentity`), as the C# keys it by reference.

Where it stands (step 1): over the default corpus (6,028 files of lib/,
tests/, examples/, benchmarks/ and tools/fuzz/), `tokens` and `tree` are
identical to the C# compiler's at `-O0` and `-O2`, diagnostics included.
`sable dump reparse` (the port built with `--release`) finds every
incremental reparse equal to a full parse over tests/corpus, tests/negative,
lib/Sable.Syntax and lib/Sable.Core: 405 files, 159,404 edits, 11 minutes.
The rest of the corpus is left out for time alone: each edit costs a full
parse of its file, so large files cost the square of their size.

### Step 2: the binder

`Sable.Symbols` is 41,000 lines, 12,400 of them `Binder.cs`, and every
program binds against Sable.Core declared from source (`Compilation.cs`,
`CoreLibrary.TreesFor`). The layers it is held to, each before the next:

1. `sable dump symbols <file>…`: what declaring makes of the files and the
   library: each module's symbols in `SymbolInterface`'s order (modules,
   members, roots, foreign extensions), their signatures as
   `ToDisplayString` writes types, then the declaration diagnostics
   (`Compilation.GetDiagnostics`: `DeclareAll`, `ResolveImports`,
   `TypeBinder` and its late checks). No bodies are bound.
2. `sable dump bound <file>…`: each body's bound tree (`BoundTree.cs`,
   through `BoundNode.Children`), after flow analysis.
3. `diagnostics`, as now: everything `sable check` reports, which takes
   generators, SIL checks and constant evaluation with it, so it is reached
   with the SIL layer.

The C# driver has `symbols` and `bound`. `bound` writes the roots
`SemanticModel.GetBoundRoots` gives, in the order written: each body a
declaration or an accessor carries (a local function's is in the body
around it) and each stored property's initial value, then every node a
line (`BoundDump`): its kind, its span in bytes, an expression's type or a
pattern's input type, and what the node settled, the symbol a call or an
access names, the operator, the conversion. A local is written with the
byte its declaration starts at, `x@41`, as two locals may share a name.
Parameters' default values and attributes' arguments are not written yet.

Where it stands: the port answers `sable dump symbols`. Declaring is ported:
`Compilation*.sb`, `TypeBinder.sb`, `TypeSubstitution.sb`, `TypeEquivalence.sb`,
`AssociatedTypes.sb`, `Conversions.sb`, `Sendability.sb`, `PlainData.sb`,
`Availability.sb`, and the late checks (`ConformanceChecker.sb`,
`VarianceChecker.sb`, `LayoutChecker.sb`, `CycleChecker.sb`). The port
carries lib/ with `#embed` (`Library.sb`). Over examples/,
tests/corpus, tests/negative and tests/programs, all 160 files are
identical to the C# compiler's at `-O0`, the library's generators
(`@injectable`, `@controller`) run as the C# runs them
(`LibraryGenerators.Expand`), and a manifest's module named by its full
path as the C#'s is. Quick fixes on diagnostics
(`QuickFixes.sb`), the values of the program's own attributes
(`Binder.bindAttribute`) and `@derive(BitPackable)` with `@bits`
(`BinderBitPackable.sb`) are ported, and so is what master's binder
gained after 7dd90d42: `AnyObject` (`ClassBound.sb`), a call's written type
arguments, `unsafe { }` as a value, a `@flags` enum's `Serializable`, and
`unused_import` reading doc examples (`DocExampleBlocks.sb`).

`sable dump bound` is ported: `BoundTree.sb`, `BoundDump.sb`,
`SemanticModel.sb` (the roots and their order, parameter defaults, lazy and
observed properties, constants with `CompileTimeRules.sb` and
`ConstantFolding.sb`, local types' members), and the binder whole, in
`Binder*.sb` by area: names, members, calls and overloads, operators,
statements, patterns and `match`, literals, closures, effects (`try`,
`throw`, `await`, `defer`, `yield`), casts, element access, union cases,
builtins, actors and tasks (`BinderActors.sb`), generators, and the checks
run once a body is bound (flow, definite assignment, escapes, scopes).
`CompilationTesting.sb` checks `@test`, `@bench` and `@fuzz` functions, and
`BinderLogMessage.sb` writes `@logMessage` bodies. Over the same 160 files,
`bound` and `diagnostics` are identical to the C# compiler's at `-O0`
(`diagnostics` is `sable check`'s output, byte for byte). Nothing is left
of the binder: the tooling's questions (`SemanticModel.getSymbolOf`, a
closure's `captureScope`) are answered as the C#'s are, and an expression
of a kind no case binds is refused as the C#'s `Unsupported` refuses it
(ERR_NotSupportedYet), never bound wrong.

TypeEquivalence's union-find is a list searched with `equals`, because types
hash by identity here.

### Step 3: SIL

The SIL model, its printer, the verifier, SilGen whole (`SilGen*.sb`, by
the C#'s partial files: types, globals, functions, statements,
expressions, calls, closures, errors, generators, tasks and actors,
witness tables, reabstraction, unspecialized generics and their shapes,
templates, reflection, SIMD) and every pass `-O0` runs are ported
(`compiler/src`, module `Compiler.SIL`). The port answers
`sable dump sil <file> [--each-pass]` as the C# driver does: the program
bound (its signatures forced, as asking for its diagnostics does), lowered
by file with the library lowered only where the program reaches it,
verified, its unreachable functions dropped, then the passes.
Master's SIL to 55ef18fb is in: `BorrowCaptures` (`unmanaged(…)` fields),
BorrowLets through a struct's `let` and a local of it, frame arrays
appended to a counted number of times (`HeaderlessArrays.appended`, laid
out by the emitter as a count and room), `strong_copy_unowned_value
[borrowed]`, TakePayloads' trap-only cases, `object_address` and
`panic_catch` (interpreted and emitted), and `unsafe { … }` as a value
(the binder's `BoundUnsafeExpression`, SilGen's `unsafeValue`).

Where it stands: all 37 programs in `tests/corpus` and `examples` give
byte for byte what the C# driver gives, after lowering and after each
pass (most corpus files have no entry point and give the C#'s error for
it). Constants are computed by the ported SIL interpreter, and the
library's source generators (`compiler/src/Driver`) run on it. A
package's own generators (`generators/`, `Packages/PackageGenerators.sb`)
and their inputs (`generatorInputs`) run before its build, their output
kept under `target/generated/` and their runs under the cache's
`generated/` (`Generators/GeneratorRuns.sb`); the library's generator runs
are kept there too. `sable test` runs a package's generator snapshot cases
(`Generators/GeneratorSnapshots.sb`, `--bless`), and for a package of
generators alone nothing else. `tools/selfhost/gencmp.py` builds ten
packages copied from `SourceGeneratorTests.cs` (and `examples/06-shop`
twice) with both drivers: nine give the same output, exit status and
generated files, the hint at `sable explain` and `+ debuginfo` included;
in the tenth (attributes misplaced) the C#'s incremental build writes the
errors with no excerpt of the source, which the port's whole build
writes.

The check of the library's bodies is ported (`Driver/LibraryCheck.sb`, the
C#'s `Library.CheckFor`): the first compile with a program that cannot change
the library binds and lowers it whole, and once that succeeds a record under
`$SABLE_HOME/cache/library-checked/<identity>` lets later ones check only the
program's bodies; it is known for the process too, by the library's trees,
and a dependency's files by their text, as the C#'s is. The library's files
are loaded once a process for each target and profile (`Library.module`, the
C#'s `ModuleFor` and `CoreLibrary.TreesFor`), only a file that tests the
profile parsed again for it (`CoreLibrary.parseForProfile`), and a file of
the library a program brings of its own stands in for the embedded one
(`CoreLibrary.brought`). `sable dump diagnostics` is ported
(`Driver/PipelineCheck.sb`, the C#'s `Pipeline.Diagnose`), and so are the
library checked once for the generators' own compile and the editor's and
test cases' generator runs (`ForEditor`, `ForTestCase`).
Dependencies' generators run as the C#'s do: one `GeneratorEngine`, in
`PackageGenerators.sb`, for a build's runs (kept) and the editor's.

The interpreter is ported whole: its tasks, threads, files, file system,
processes, signals and network (`SilInterpreter*.sb`, one file to each C#
partial), the sandbox (`SilSandbox.sb`) and the system builtins. The port
runs a program in it with `sable interpret <file.sb> [--steps N] [-- args]`,
which the C# driver has no command for: it is what the CodeGen tests'
`Programs.AssertAgree` does (`-O0`, debug, 50,000,000 steps, the program's
output on stdout, its errors and the trap's report on stderr, the trap's
exit status). Every program in `examples`, `tests/corpus` and
`tests/programs` with an entry point gives what the C# interpreter gives,
but `examples/08-traceroute.sb`, which neither compiled (S3004 at 42:12):
the port reported it as the C#'s `sable build` does, byte for byte. (Its
`?? none`, meant to flatten a `T??`, keeps the optional since `a ?? b`
with an optional `b` is one, as in Swift; the example now unwraps it.)
What differs from the C#, by design, each partial saying so in its header:
the system is reached through Sable.Core's `Runtime` calls
(`runtime/fs.c`, `process.c`, `net.c`, `watch.c`), where the C# calls
libc or .NET; and a child's inherited output is a pipe the interpreter
copies to the program's, as the C#'s pumps copy it. `net_send_file` and
`net_adopt` say unsupported, as the C#'s do.

-O1 and above: the optimizing passes are ported, each from its C# file
(`Specialize.sb`, `Devirtualize.sb` with SpeculativeDevirtualize,
`Inliner.sb`, `InlineClosures.sb`, `Simplify.sb`, `SpecializeClosures.sb`,
`SplitSlots.sb`, `ExpandViews.sb`, `ExplodeArguments.sb`,
`CanonicalLoops.sb`, `VersionLoops.sb`, `ProveNoOverflow.sb`), and
`SilPassManager.forLevel` gives the C#'s list for each opt-level; `dump
sil` and `dump ir` take `-O<level>`, and lower for an optimized build
above `-O0`. At `-O1` and `-O2`, in the specialized generics mode, every
program of `tests/corpus`, `tests/programs` and `examples` gives the C#'s
SIL after each pass and its IR, `examples/08-traceroute.sb`'s error
included (neither compiled it then). `examples/10-chat.sb` and
`10-orders-controllers.sb` were held to the C#'s IR only: the C# driver ran
out of memory writing their SIL after every pass, which it built as one
string. The port writes each pass's SIL as the pass ends (#676): `dump sil
examples/10-chat.sb -O2 --each-pass` writes its 1.1 GB in under six minutes
on Windows x86_64, at most 1.7 GB in memory. With the C# gone, the two are
not compared after each pass.

Without `--each-pass` the C#'s SIL of a program with async functions
carries more than the port's (1,181 more functions at `-O0` for 10-chat):
every async function's `$resume` and `$drop`, `main$entry`, and the
`share_into` builtins ShareStores adds. `DumpCommand` prints `result.Sil`
after `LlvmEmitter.Emit`, which runs AsyncLowering, ShareStores and
StackHeaders over the module first, so the dump shows the code
generator's lowering as well as the passes. That is the C#'s mistake: the
dump is the program's SIL after the passes, as its own `--each-pass`
ends, and the port prints that. The C# is left as it is.

`CallProfile.cs` is ported (`CallProfile.sb`: InstrumentProfile,
UseProfile and the profile's text) and `Pipeline.compile` takes a
profile's pass; the port's `sable build` refuses `--profile-generate` and
`--profile-use` still, with optimized builds, so it is not run or compared
yet.

Both generics modes: over the 50 programs of `examples`, `tests/corpus`
and `tests/programs` (every file a program or not), `sil --each-pass` and
`ir` at `-O0` give the C#'s output in the specialized and the
unspecialized mode, 100 of 100 each.
At `-O1` and above the unspecialized mode is not yet held to the C# over
the whole corpus; the C# driver itself fails on `examples/09-todo-api.sb`
unspecialized at `-O2` and `-Os` ("a value of type () live across an
await in Sable.Web.AppCore.respond$resume", in AsyncLowering).

### Step 4: LLVM IR

`LlvmEmitter.cs` and its partials are ported in `compiler/src/CodeGen`
(module `Compiler.CodeGen`): the module's text (`LlvmEmitter.sb`), types,
value witnesses and metadata (`LlvmEmitterWitnesses.sb`, `…Layout.sb`,
`…Metadata.sb`), the C calling conventions (`…CAbi.sb`), SIMD, inline
arrays, `@vectorized` functions, hot reload and plugins' starts, and a
function's code in `FunctionEmitter*.sb` (the C#'s nested FunctionEmitter,
top level here: its instructions, builtins and numeric operations by part
of the C# file). `LlvmLifetimes.sb` scans the function's text where the C#
uses regexes, and `SymbolNames.sb` shortens the symbols. Before emitting,
`AsyncLowering`, `ShareStores` and `StackHeaders` (`compiler/src/SIL`) run
as in the C#; the SIL interpreter runs AsyncLowering too. The target is the
host's, as `clang -print-target-triple` says, and the header's data layout
is clang's for it (`NativeTarget.sb`, `NativeBuild.sb`).

The port answers `sable dump ir <file>` at `-O0`, as the C# driver does.
Where it stands: of the 37 programs in `tests/corpus`, `tests/programs`
and `examples`, the 16 that have an entry point give byte for byte the C#
driver's IR (54,033 functions, the largest examples/10-orders-controllers
at 58 MB), and the other 21 give its error. On the three largest the
port (a dev build) took one and a half to four times as long as the C#
driver's Debug build, measured once each on a shared machine.

Debug information (`LlvmEmitter.Debug.cs`, `LlvmEmitterDebug.sb`) is
ported: `sable build <file> --emit llvm-ir -g` prints the IR with it, as
the C# driver does (at `-O0` no SIL pass runs, so every local stays in its
slot), CodeView on Windows and DWARF 5 elsewhere; `tools/selfhost/compare.py
ir-debug` holds it to the C#'s. With it: gdb's printers in a Linux
program's `.debug_gdb_scripts`, the library's files written out for a PDB
to name (`LibrarySourceFiles.sb`), and an `@inline_layout` struct's
variable-size fields; and `sable debug --gdb` and `--lldbinit`.

A plugin unit's imports (`LlvmEmitterPlugins.sb`) and the host object of
its symbols (`NativeBuildPlugins.sb`, linked when the options carry a
plugin host manifest) are ported, and give the C#'s text for the IR of
`examples/07-plugins`, `04-async-service`, `01-hello` and
`tests/programs/json`, on Windows and Linux. The driver reaches them:
`--emit plugin`, `--emit patch`, `--shared`, `--plugin-host`, `--hot` and
`sable run --hot` build through separate units (`IncrementalBuild.sb`),
with `PluginManifest.sb` (each shared module's interface fingerprint) and
`BuildCommandPlugins.sb` (the manifests, and the hot run that rebuilds a
patch when the file changes). `Coverage.cs` is `SIL/Coverage.sb`, for
`sable test --coverage` (below). `-O1` and above
are as Step 3 says. Building and linking are Step 5.
The C# keeps each aggregate's layout in a weak table by the type object;
the port keeps it by a serial each SilType has, for as long as the
compiler runs (gaps 3 and 4): worked out each time, a nested type's layout
cost time exponential in its depth.

### Step 5: building

`NativeBuild.cs`, `NativeObjects.cs`, `BuildCache.cs` (its keys, the
compiler's identity and the cache), `AtomicDirectory.cs`,
`RuntimeProfile.cs` and the rest of `NativeTarget.cs` (sysroots, Apple's
SDKs, Android's NDK) are ported in `compiler/src/CodeGen`; `#embed` is
bound as `EmbeddedFiles.cs` reads it (`compiler/src/Syntax`), so the port
carries the runtime's C, `runtime/browser/*.mjs`, `sable_lldb.py` and
`lib/package.sb` as the C# does. The runtime is compiled once per target
and options into the build cache (`$SABLE_HOME/cache/<key>/`, shared with
nothing the C# writes: the keys carry the compiler's identity), and the
program's IR compiled and linked with it by clang, as on the C#'s
optimized path. The macOS, Linux, WASI and browser branches are ported
but have been run only on Windows so far.

`sable build <file.sb>` and `sable run <file.sb> [-- <arguments>]`
(`compiler/src/Driver/BuildCommand.sb`) build a file, with the C#'s
options and usage text: `-o`, `--emit sil|llvm-ir|obj|staticlib|dylib`,
`-O0` … `-Oz` (default `-O2`, or `-O0` with `-g` and no level: the
level's SIL passes run in the build, `Pipeline.compile` taking the C#'s
exclusivity, overflow, ARC, reflection and library settings), `-g`,
`--exclusivity=checked|unchecked`, `--target`, `--min-os`
(`MinimumOs.sb`), `--sysroot`, `--runtime`, `--deny-reflection` and
`--deny-unsafe` (`PipelineDenied.sb`: S3472, and S3451 under the minimal
runtime profile), `--profile-generate[=<file>]` and `--profile-use
<file>` (`CallProfile.sb`'s passes); errors are each followed by an empty line, then the
hint at `sable explain` (`DiagnosticDocs.writeHint`). Without a file they
build the package found from the current directory (`Packages/`: the
manifest, `package.sb` evaluated by the SIL interpreter into its
canonical TOML and cached in `$SABLE_HOME/manifests` (a `sable.toml`
was read too until #801);
`-p`, `--bin`, `--features`, `--no-default-features`, `--all-features`,
`--locked`, `--`, `--release`, `--profile`, `--target`, `--min-os`,
`--sysroot`, `--runtime`, `--deny-reflection`, `--deny-unsafe`), each
binary to `target/<profile>/` (`target/<triple>/<profile>/` for another
machine), with the profile's settings (the manifest's `Profile`: the dev
profile's debug information; opt-level, exclusivity, overflow-checks,
arc-checks, leak-check, lto, strip, rpath), the root manifest's
`[targets.<triple>]` (min-os, reflection, runtime) and the packages'
`[platforms]`. The options every command takes (`GlobalOptions.sb`:
`-q`, `-v`, `--color`, `--message-format`, `-j`, `--offline`) are taken
from anywhere before `--`.

The package model's local side is ported (`compiler/src/Driver/Packages`,
a file to each C# file): TOML whole (multi-line strings, dates and times,
every integer and float form, the C#'s messages), semantic versions and
requirements, manifests of every kind of dependency (path, registry, git,
dev, build, tools, `when`), features, `[lib]`, profiles, lints,
workspaces and workspace inheritance, the checks of `package.sb` (no
module, no import but `Sable.Build`, no `#if` in its trivia, no effects:
`CheckEffects`, for which `SemanticModel.getSymbolOf` now answers for
names and expressions as the C#'s `GetSymbolOf` does), workspaces of
several members, the PubGrub resolver and its explanations, the resolved
graph with features (weak ones too) and `sable.lock`, the resolution kept
in `target/resolution.txt`, and `sable tree`. A package of only a library
is type-checked.

The network side is ported too (`Registry.sb`, `HttpRegistry.sb`,
`RegistryServer.sb`, `Credentials.sb`, `SourceStore.sb`,
`PackageOperations.sb`, `Scaffold.sb`, `SableManifestEditor.sb`,
`NetworkCommands.sb`): a registry in a directory or served over HTTP
(Sable.Net.Http's client, Sable.Web.Server's server), its index signed
with P-256 keys (Sable.Crypto) and its archives in .NET's ustar layout
(Sable.IO.Archives), so the two compilers read each other's registries,
keys and archives and the same files make the same checksum; registry
packages fetched into `$SABLE_HOME/cache` or read from `vendor/`,
`--offline` and `-q`; and `sable new`, `init`, `add`, `remove`, `update`,
`vendor`, `publish`, `yank`, `search`, `owner`, `login` (asking for the
token on a terminal), `logout`, `install`, `uninstall` and
`registry serve|token`, `package.sb` edited through its syntax tree, as
the C#'s is (and `sable.toml` as text, until #801).

Where it stands, on Windows x86_64 (`buildcmp.py`, kept beside
`ircmp.py`: each program built by the C# driver and by the port at `-O0`
and `-O2`, both run with no arguments and no input, stdout, stderr and
exit status compared, or the build's errors): of the 23 files of
`examples`, `tests/corpus` and `tests/programs` with an entry point, 36
of 46 builds give the same, exit status included, the servers among
them (each serves loopback and is its own client).
`examples/04-async-service` gives what the C#-built one does but for
which worker took which request, which differs between two runs of the
C#-built one too. Four files do not build with either: the port did not
write the C#'s hint after the errors (`08-traceroute`, S3004, and
`browser-canvas`, S3223) and gave S2006 after the other errors rather
than before (`jolt-falling-boxes` and `vulkan-triangle`, built alone),
both since mended (`build-ir` above); at `-O0`, where the C# builds
separately, the C# writes the errors with no excerpt of the source. A package of a library and two binaries builds
to the same programs as the C# builds, and `sable run --bin` runs one.

`--vectorize-report` (`buildcmp.py --printed`: the build's exit status,
stdout and stderr compared, nothing run): the 23 files at `-O2` and `-O3`
print the C#'s report, 46 of 46. An iOS app bundle and a program run for
another machine (`DeviceRun.sb`: the simulator through `simctl`, Android
through `adb`, WASI through wasmtime, the browser target through Node)
are ported but were not run: this Windows machine has no simulator, adb,
wasmtime or WASI and browser sysroot.

The options are held to the C#'s by `compare.py build-ir` (`sable build
<file> --emit llvm-ir` at each level, with `--target` and `--flag`):
the 50 files of `examples`, `tests/programs` and `tests/corpus` give the
C#'s IR or its errors byte for byte, hint included, at `-O0` and `-O2`
(100 of 100); before the hint and the diagnostics' order were mended,
`-O1`, `-O3`, `-Os` and `-Oz` gave the C#'s on every file that compiles.
On `examples/01-hello` and `02-shapes`, the IR for
`x86_64-unknown-linux-gnu`, `aarch64-unknown-linux-gnu`,
`arm64-apple-macosx` and `wasm32-wasi` at `-O0` and `-O2` is the C#'s, as
is the IR with `--min-os`, `--deny-reflection` and `--exclusivity`, the
SIL of `--emit sil -O3`, and a library's `staticlib` and `dylib`.
`--profile-generate` and `--profile-use` (on `examples/02-shapes`,
`06-shop` and `tests/programs/json` at `-O2`) give the C#'s IR, programs
that write the same profile, and the same IR from the C#'s profile; their
errors are the C#'s. The usage text and the errors of `--target`,
`--min-os`, `--runtime`, `--profile` and `--color` are the C#'s, as is a
package's run under `--release`, `-q`, `-j` and a profile of its own
(overflow checks off, leak check on).

Plugins and hot reload (`plugincmp.py`: the scenarios of the C#'s
`PluginTests` and `HotReloadTests` built by the C# driver and by the port,
the host run, stdout, stderr and exit status compared), on Windows x86_64:
a host built with `--plugin-host --shared` and its plugins built with
`--emit plugin --shared`, at `-O0` and `-O2` (loading, calling, unloading,
a plugin built against another interface refused), and a hot host whose
patch is built with `--emit patch` and loaded while it runs: 3 of 3 agree,
with `SABLE_GENERICS=unspecialized` too. `sable run --hot` was run by
hand (a program printing a value, edited while it ran): both drivers
rebuilt and loaded the patch and printed the new value; it is not in a
script, since its outcome hangs on when the edit lands.

Packages (`packagecmp.py`: each case's packages written twice, the same
`sable tree`, `build` and `run` commands run in them by the C# driver and
by the port, each with its own `$SABLE_HOME` and a registry that is not
there; stdout, stderr and exit status, the lock files left and the
canonical TOML of the `package.sb` manifests compared), on Windows
x86_64: 54 of 54 cases agree: path dependencies, a workspace of members
found by glob and `exclude`, run from a member's subdirectory and from
the root, `-p`, features on, off, from the command line and weak ones, a
dependency cycle, `--locked` with a lock file that fits and one that is
missing, version conflicts and a registry that is not there (the same
PubGrub explanation), manifest warnings, 25 manifests with TOML or
manifest errors, `package.sb` and `workspace.sb` (their canonical TOML
too) with and without errors, effects among them, a package of only a
library, several binaries and `src/bin/`; each program built ran to the
same output.

The network side (`netpkgcmp.py`, beside `packagecmp.py`: each case's
packages written twice, the same commands run in them by the C# driver and
by the port, each with its own `$SABLE_HOME` and directory registry, and a
case serving a registry over loopback HTTP with the compiler under test;
stdout, stderr and exit status compared after each step, then every file
the case, the registries and `$SABLE_HOME`'s package cache and credentials
hold, byte for byte, with only the directories, the port, times, keys,
signatures and tokens normalized), on Windows x86_64: 7 of 8 cases (102
commands) agree: `sable new` and `init` (the scaffolds byte for byte,
names made from directories, joining a `workspace.sb` written one member
to a line or on one line, an empty one, a computed one, a `sable.toml`
workspace with and without `members`), `publish` (dry run, the archive
and the signed index the same bytes, already published, `publish = false`,
a path-only dependency, type errors, a dirty and an untagged tree),
`search`, `owner`, `yank` and `--undo`, `add` of registry and path
dependencies into `package.sb` and `sable.toml` laid out several ways and
`remove`, `update`, `vendor`, builds that fetch, `--offline` from the
cache and from `vendor/`, `-q`, and over HTTP: tokens, `login`, `logout`,
namespaces, publishing, searching, yanking and changing owners, the
server's log the same. The one that differed, a package with files under
`tests/`, is published now: its tests are checked, then built and run
first (`PackageOperations.test`), unless `--no-verify`.

The port builds itself: in `compiler/`, the port the C# driver built
(stage 1, copied aside) runs `sable build`, which wrote stage 2 to
`target/dev/sable` in 9.6 minutes (a 50 MB executable, against stage 1's
100 MB with debug information), its memory 3.1 GB when sampled (every four minutes). Stage 2
gives the same `sable dump ir` and `sable dump sil` as stage 1, byte for
byte, on `examples/01-hello`, `02-shapes`, `06-shop`,
`tests/programs/json` and `generators`, and `tests/corpus/19-syntax-coverage`
and `20-coroutines`, in about two thirds of stage 1's time; it runs
`sable run examples/01-hello.sb`. A stage 3 was not built. To get there,
the port's requirement accessors were mended (an abstract class's
abstract property had no getter: the list of accessors is a node of its
own here), a package's files are given the library's generators
(`@syntax`), and the library, its generators and `lib/package.sb` are
found from anywhere in the repository.

Separate and incremental builds are ported (`compiler/src/Driver/Build`:
`IncrementalBuild`, `UnitGraph`, `InterfaceFingerprint`, `InterfaceFile`,
`LibraryUnit`, `ResultCache`, `BuildTimings`; `EmbeddedFiles.Fingerprint`):
a file built at `-O0` is compiled on its own and linked against the
standard library's archive in the build cache (`BuildSeparately`), and a
package is built a unit per package of its graph (more for a large one) with its profile's
settings (debug information, `--target`, `--sysroot`, the runtime
profile, the checks), its objects and interfaces kept in
`target/<profile>/cache`, a registry dependency's archive and interface
in the shared build cache; the units' objects are compiled by as many
clangs at once as `-j` says. In the 30-package workspace of
`tools/incremental` (and in a package of a binary and a six-unit
library), a first build, an unchanged one, a body edit and an interface
edit in `pkg15` compile what the C# compiles (31, 0, 1 and 2 units of
32), the programs give the same output, and the 33 `.sbi` files written
are the same bytes as the C#'s; the port's first build takes 155 s (the
standard library's unit included, which a new build of the compiler
compiles again), its edits 21 s and 28 s, the C#'s 13 s, 2.8 s and
4.9 s. The registry packages of `netpkgcmp.py` build and run as the
C#'s do. `sable build --timings`,
`sable cache list|prune|clean|warm` and `sable clean` are ported; `cache
list` and `prune` print what the C#'s print. A build that reuses
the standard library's unit declares the library from the symbols kept
beside its archive (`LibrarySymbols`; `std.symbols` is the same bytes as
the C#'s) and parses only the library files whose bodies it binds: a
second project of a hello program parses none and builds in 1.0 s, 9.6 s
with `SABLE_LIBRARY_SYMBOLS=source` (the C#: none parsed);
`examples/06-shop.sb` as a package in 13 s rather than 33 s (49 files
parsed; the C#: 48, 5.1 s), `02-shapes.sb` in 26 s rather than 71 s (168;
the C#: 383, 14.5 s). The library's files are loaded once a process for
each module and options and shared by its compilations. A library unit
writes its interface (`.sbi`, `LibraryInterface.sb`), and a dependency
its symbols, beside its archive; a build reuses a dependency's from its
symbols after the standard library's, the unspecialized build takes the
generics compiled once from the `.sbi`, the optimized one links their
inlinable SIL (`linkInlinable`), and a clean build marks the library as
checked (`LibraryCheck.markChecked`); the library's bodies are checked
with the program's. For a package with a git dependency, debug and
release, specialized and not, the `.sbi` files hold what the C#'s hold
(their SIL is compressed by Sable.IO's Brotli, so its bytes differ; with
Google's at the same quality they are the same bytes), the `.symbols`
are the same bytes, and each unit's IR and the program are the C#'s.

`sable test --affected <base>` is ported (`Build/AffectedScopes`,
`Build/AffectedTests`, `TestCommandAffected.sb`; `UnitGraph.direct` and
its aliased imports, `[tests]` in the manifest, `GitSource.run`): the
changed files from git, the units of the workspace, the selection, its
`--list` and `--list --json`, and the runs it makes, each through
`sable test`. In the scenarios of `AffectedTestsTests` (a package in a git
repository of its own: body, interface, committed, global input, data,
unmapped, rename, deleted, no merge base, one system, listed modules,
aliases, test programs) and on the repository's own tests from `lib/`
with made-up changes, it prints what the C# prints, with the same exit
status. Its runs say the same (which harness, how many selected); the
harness they build was not compared, since the port's front end did not
then compile the standard library's `WeakKeyDictionary` (it does now; not
compared again).

What differs from the C#, by design: of separate and incremental builds
(`compiler/src/Driver/Build`), the units are lowered one after another,
and their objects then compiled by clang at once, as many as `-j` says
(one a core by default), where the C# lowers them at once too. The files
are parsed at once, as the C#'s are. `ResultCache` keeps `sable check`'s
answers in `target/check/` and `sable test`'s harness in
`target/harness/`; `--color` and `--message-format json` are
`ConsoleOutput.sb`'s; the compiler's warnings are written and counted
(`WarningCounter.sb`); the language server's projects are
`Packages/LanguageProjects.sb`.

Ported since: a package's `sable lint` and `sable fix` (no paths, `-p`,
`--features`; `LintCommand.lintPackage`, `PackageBuilder.fix`), build
scripts run in the interpreter's sandbox (`Packages/BuildScripts.sb`,
their stamps and link inputs), `[lib] kind` native libraries, git
dependencies from `file://` repositories (`Packages/GitSource.sb`: fetched
into `$SABLE_HOME/cache/git`, locked by commit, named
`(<url>#<commit>)`), a package's tests run before publishing, and the
prebuilt cache entries a release carries (`sable cache warm --output`, read
from `cache/` beside the compiler), a package's tools (`ToolBuilder.sb`:
built for this machine with the release profile into `target/tools/`, run
by `sable tool` and by the build scripts whose `allowExec` names them;
`tests/compiler/packages/tool-tests.sb`), `sable install` and
`uninstall` (`Installer.sb`; `tests/compiler/cli/install-tests.sb`), the
generators' `--timings`, and `sable -V`'s commit (`compiler/build.sb`
writes what `git rev-parse HEAD` says). `tools/selfhost/packagecmp.py` has
cases for each (`lint-*`, `fix-*`, `native-*`, `build-script*`,
`build-dependencies`, `publish-tests`, `git-*`), and `gencmp.py` for
dependencies' generators (`dependents`, `transitive`, `dependency-types`).
On Windows x86_64, 73 of packagecmp's 74 cases agree; `publish-tests`
differed only because the port's binder did not then take master's
`WeakKeyDictionary` (a `weak var` of a class-bound generic), which the
tests' check of the library reaches; it takes it now, and the case has not
been run again. gencmp's 13 agree.

### `sable bindgen`

`Bindgen.cs`, `Bindgen.Layouts.cs`, `Bindgen.Macros.cs`, `CppBindgen.cs`
and `Commands/BindgenCommand.cs` are ported in `compiler/src/Driver/Bindgen`,
C and Objective-C (`--objc`, `--bind-from`, `--import`, `--dynamic`, `--internal`) and
C++ (`--cpp`, `--shim`, `--bind`). As the C# does, clang reads the headers
(`-ast-dump=json`, and a probe unit for what it works out of macros, static
constants and records' layouts) and the dump is read with Sable.Serialize.Json's
`JsonValue` (`BindgenJson.sb`; a key written twice is the last's). The C#'s
regexes of clang's spellings are matched by hand, each as it matches; the
macro scan and Vulkan's handles use Sable.Text's `Regex`. What the C# keys
by a node's or a class's reference is keyed by its id or qualified name.

Where it stands, on Windows x86_64 (`bindgencmp.py`: each case run by the
C# driver and by the port in the same fresh directory, standard output,
standard error, exit status and every file written compared byte for
byte): all 61 cases agree but one, the headers the bindgen tests write
(`BindgenTests.cs`, `CliTests.cs`: SDL's umbrella with `--bind-from` and
`--dynamic`, GL and EGL, OpenXR, WebGPU, packed records, JNI with a
window header, Objective-C, a header taking another module's types with
`--import`), `tests/cpp/shelf` with `--cpp` (with and
without exceptions, `--bind`, `--shim`), the runtime's headers, 13 of the
UCRT's (`stdio.h`, `stdlib.h`, `math.h`, `corecrt_math.h`, …), and bad
usage. The one: where `-o` names a directory that does not exist, the C#
dies of an unhandled exception and the port says `error: cannot write`
and exits 1. Not run on macOS or Linux, nor with an Objective-C SDK at
hand (the `--objc` case is clang's arm64-apple-macosx14 target reading the
test's header alone).

### The source tools

`SyntaxFormatter.cs` is ported in `compiler/src/Syntax/SyntaxFormatter.sb`,
and `FmtCommand.cs`, `ExplainCommand.cs` and `DiagnosticDocs.cs` (the
diagnostics' pages carried with `#embed`), `CompletionsCommand.cs`,
`DocCommand.cs` with `Docs/` (`DocModel.cs`, `HtmlDocWriter.cs`,
`JsonDocWriter.cs`), and what `Program.cs` answers before a command runs
(`--help`, `help <command>`, `<command> --help`, `--version`, an unknown
command) in `compiler/src/Driver` (`ToolCommands.sb` dispatches them).
The commands' lines and usages (`Commands.sb`) are copied from the C#'s.

```
tools/selfhost/toolscmp.py fmt|explain|completions|help|doc --candidate <sable> [<path>…]
```

runs each with the reference and the candidate and compares standard
output, standard error and exit status byte for byte, and for `doc` every
file written. Where it stands, on Windows x86_64:

- `fmt`: `sable fmt -` on every file of lib/, tests/lib, examples,
  tools/fuzz and compiler/src, as written and with every line's
  indentation taken away, then `sable fmt --check` over them: 5,779 cases,
  none differing; tests/negative, tests/corpus, tests/programs and
  benchmarks (syntax errors among them): 741 cases, none differing once a
  diagnostic's column and caret counted UTF-16 units as the C#'s do
  (`LibraryGenerators.format`).
- `explain`: every code `sable explain --list` gives, the list, and codes
  with no page or none: 271 cases, none differing.
- `completions`: bash, zsh, fish, a shell there is not, none: 5 cases,
  none differing.
- `help`: `--help`, `-h`, `help`, nothing, and `help <command>` and
  `<command> --help` for each of the 39 commands, an unknown one: 84
  cases, none differing.
- `doc`: `sable doc --std`, as HTML (1,927 files, 51 modules, 20,100
  declarations) and with `--json`, every file identical; each of the 50
  files of examples, tests/corpus and tests/programs as HTML and with
  `--json` (several do not compile, and give the same errors in the same
  order), and five bad usages: 105 cases, none differing.

`sable lint` and `sable fix` (`LintCommand.cs`, `FixCommand.cs`,
`LintFixer.cs`: `LintCommand.sb`; the lints of Sable.Symbols in
`compiler/src/Symbols/Lints.sb` and the files beside it),
`sable diag` (`DiagCommand.cs`,
`DiagnosticsClient.cs`: `DiagCommand.sb`), `sable dump interface`
(`LibraryInterface.cs` and `SymbolInterface.cs`'s binary form:
`InterfaceDump.sb`, `SymbolText.sb`), `sable dump diagnostics`, and the
global options' colors and JSON (`ConsoleOutput.cs`: `ConsoleOutput.sb`,
put in place by `GlobalOptions.sb`) are ported too:

```
tools/selfhost/toolscmp.py lint|fix|diag|options --candidate <sable> [--each] [<path>…]
tools/selfhost/compare.py interface --jobs 12 [<module>…]
```

compare the two compilers' output as above; `compare.py interface` writes
each module's interface with both. Where it stands, on Windows x86_64:

- `lint`: every file of tests/negative and examples alone and each
  directory, `--list`, levels and bad usages: 286 cases, none differing;
  lib/ and tests/lib whole and each module's directory of them: 110 cases,
  none differing. A directory of lib/ is the library's own files read from
  disk, standing in for those the compiler carries (`CoreLibrary.Brought`,
  in `Library.forProgram`).
- `fix`: `sable fix` and `sable fix --check` on a copy of each file of
  examples, tests/negative and tests/lib the lints find anything in:
  42 files, 84 cases, none differing (what each says, its exit status
  and the file it leaves).
- `diag`: its usages, a pid nothing listens at, `analyze` of three dumps,
  and `counters`, `tasks`, `heap` and `heap --retained` of a program run
  with `SABLE_DIAGNOSTICS=1`: 27 cases, one differing (the program's
  resident memory, which moves between the two asking); `diag dump` of it
  writes the same file but for the time and the memory.
- `dump interface`: every module of lib/ (`compare.py interface --jobs
  12`): specialized, 51 of 51 identical. Unspecialized (not the default),
  8 of 51; the other 43 differ in their SIL alone, where SilGen's
  unspecialized mode is not held to the C# whole yet (step 3): a task's
  deinit in a generic, and witnesses the port does not lower. Their
  headers and symbol sections are the C#'s (looked at in Sable.Caching
  and Sable.Validation).
- `dump diagnostics`: tests/negative, examples, tests/corpus and
  tests/programs at both levels (`compare.py diagnostics`): 320 of 320
  identical.
- the global options: `-q`, `--quiet`, `-v`, `--color always|never`,
  `--color=always`, `--message-format json`, `--message-format=json`,
  `-j 4`, `-j4`, `--offline` and color with JSON, before and after the
  command, on `build` (a good file and a bad one), `fmt --check`, `lint`
  and `explain`, and seven bad options: 151 cases, two differing: `-v
  build` names a different clang command, the port building the file
  whole at -O0 where the C# builds it at -O2 (`sable build` above).
  A build that fails now ends as the C#'s does (BuildCommand.Report): a
  blank line after each error, its errors in the order of
  `GetAllDiagnosticsByFile`, and the line pointing at `sable explain`.

A package's lints (`sable lint` and `sable fix` in a package, `-p`) are
ported (above). `sable diag trace` (`DiagTrace.sb`) reads the program's events and writes
them again as `JsonDocument` and `Utf8JsonWriter` do. `sable doc` in a
package (and `-p`) documents its library, or its binary's, compiled with
its dependencies and no generator run, as the C#'s; `--open` is
`Browser.sb`'s. One difference is held back on purpose: `sable --version`
gives the start of the compiler's identity where the C# gives the commit it
was built from (`TODO(#496)` in `ToolCommands.sb`).

### The language server

`src/Sable.LanguageServer` and `LspCommand.cs` are ported in
`compiler/src/LanguageServer` (`sable lsp [--stdio]`), with what they ask
of the semantic model (`SemanticModel.Tooling.cs`: the token and member at
a position, the symbol a token names, the references to a symbol) in
`compiler/src/Symbols/SemanticModelTooling.sb`. JSON-RPC over standard
input and output, written as System.Text.Json writes it (its escaping
included, so a diagnostics report's result id, a hash of its JSON, is the
same); positions in UTF-16 units over the port's UTF-8 offsets; document
sync, incremental changes reparsed with `ParsedFile.withChange`;
diagnostics pushed or pulled (`textDocument/diagnostic`,
`workspace/diagnostic`), a round once the workspace is quiet for 250 ms,
given way to any message, with the SIL checks; hover, definition and
declaration (a library file shown as a copy under the temporary
directory), type definition, references, document highlights, prepare
rename and rename, the outline, workspace symbols, folding and selection
ranges and semantic tokens; the lints (once a file has no errors of its own) and code
actions: a lint's fix and its '// sable:allow', an error's carried fixes, the import
of a module (the library's index, `LibraryIndex.cs`, built the first time a
fix asks) and a call's label, and `source.fixAll`; the `sable.fixAll`
command, which waits for the client's `workspace/applyEdit` answer (what
arrives meanwhile is handled after it, in order); code lenses and their
resolve, document links, and formatting (whole, a range, on typing `}`);
inlay hints (inferred types, argument names, closures' types, and the
roots root inference recorded, `RootSummaries`), implementation, the call
and type hierarchies (`Hierarchy.sb`); the packages under a folder
(`LanguageProjects.sb`, `Projects.sb`): each file parsed with its package's
features, compiled with its dependencies' files and what the generators of
each write (`PackageGenerators.forEditor`, `forTestCase`), linted at its
`[lints]` levels; and the work done progress of reading them, which at
`initialize` waits for `initialized` to be shown (the C# shows it if the
reading is not over by then).
A related location of a diagnostic is shown in the file of its anchor,
as the C# shows it. `sable lsp` leaves at `exit` (`Process.exit`), its
reader thread waiting on standard input abandoned as the C#'s read is. A panic in a handler, a
round, an analysis or loading a folder is caught (`Task.catchingPanic`),
logged and answered InternalError, as the C# catches an exception; an
analysis that panicked panics again until a file it compiles changes. With
the lints on (`lspcmp.py --lints`, which also asks the code actions of each
diagnostic the C# reports, the file's `source.fixAll` and `sable.fixAll`
with the edit it sends, code lenses, links and formatting, and checks that
each server ends at `exit` with its input open), over the 153 files of
`examples` (but `vulkan`), `tests/corpus` and `tests/negative`: 24,776
answers the same and 39 different, every server ended at `exit`; every
difference is the port binding or parsing the file otherwise (`06-shop`,
`10-orders-controllers`, `19-syntax-coverage`, `99-explicit-type-arguments`,
`99-identity-of-type-parameters`) or the reference predating b647863a
(`40-expressions`), none the lints'. One thread reads the frames, the loop handles
them; the C#'s tasks and cancellation tokens are not needed for that. A
package's analysis is built on a thread of its own, as the C# builds it on
the thread pool (`AnalysisCache.ready`, `startBuild`; up to four at once,
its inputs and the analysis handed over through a `Mutex`), and a package
is lowered for its checks on another, one at a time, over a compilation
of the same files made there (`LoweredChecks.compute`): the loop answers
meanwhile. The round begins building every package it reaches and waits
for each; it gives way to a message between the members of a file, as
the C# takes its gate member by member, so a completion waits for one
member at most. A request that needs an analysis or a lowering not done
yet (inlay hints of roots, a pull without refresh) is put aside
(`LspError.pending`) and handled again, against its own snapshot, once
that has ended, as the C#'s awaits it. Generator programs run one at a
time. A `SourceFile` is `@immutable`,
its parse, tree and header made once by whichever thread asks first, so
both compilations read the same trees, and what the C# keeps
`[ThreadStatic]` in binding and lowering is a `ThreadLocal`. A folder's
files are read and parsed several at once (`ParsedFile` is Sendable), and
so are a compilation's files not parsed yet (`SourceFile.parseAll`).

Where it stands (`tools/selfhost/lspcmp.py`: both servers started from the
repository root with no folder and the lints off, each file opened alone,
asked the file's requests and, at names spread over it, the position's,
then edited and asked again, each answer compared as the JSON text sent):
over the 50 files of `examples` and `tests/corpus` and four of `lib/`
(`Int.sb`, `Optional.sb`, `TextBuilder.sb`, `Deque.sb`), twelve names a
file and four after the edit, 6,198 answers are the same and 2 differ,
both `examples/vulkan/src/vulkan.sb`'s semantic tokens, which the C#
server did not answer within 20 minutes and the port did. Each method the port serves had an answer compared; none was
refused. The port is slower: a file's first diagnostics lower it to SIL
with the debug build of the port, 17 seconds for `examples/01-hello.sb`
and 7 minutes for `examples/10-orders-controllers.sb`, whose library is
lowered whole (the C#'s times were not measured).

Completion, its resolve, signature help and hover (`Completion.sb`,
`Navigation.sb`) bind the member at the caret alone
(`SemanticModel.getMemberModel`), or its new text over the newest
compilation when that is of an older text (`getSpeculativeModel`, the
binder recording the names in scope at the caret for `lookupSymbols`).
References, rename and the code lenses' counts answer from the warm
analysis (the one with the most files bound) or the newest, when every
edit since is inside members' bodies (`BodyEdit.sb`): the edited members
bound speculatively, the rest of their files moved by the edits. `lspcmp.py` asks them first in each pass, so
after the edit the port answers from the speculative model: over ten files
of `tests/corpus` and `examples`, 256 completions, 402 resolves and 76
signature helps the same, none different.

The library's index is built on a thread of its own, begun the first time
anything asks (a round of diagnostics ended, a completion, a fix), as the
C#'s is: completion offers its names once it is ready, and a fix that needs
it waits for it. Not ported, as not needed: the warm-up compilation (the
C#'s first compilation is slower for the JIT; this one's is not).

### `sable check` and `sable test`

`sable check` (`Driver/CheckCommand.sb`, `PipelineCheck.sb`,
`Packages/PackageCheck.sb`) checks a file, a directory or the package, with
the lints (`Symbols/Lint*.sb`) and the `sable explain` note;
`Compilation.getAllDiagnosticsByFile` places each diagnostic in its file as
the C# does, and a file of the library the program brings of its own stands
in for the library's (`Library.brought`). `sable test` (`TestCommand.sb`,
`TestHarness.sb`, `TestRunner.sb`, `DocExamples.sb`) builds the `@test`
functions and, with `--doc`, the doc comments' examples into a harness,
natively, and runs each test in a process of its own, so many at once;
`--coverage`, `--cover`, `--lcov` and `--cobertura` (`SIL/Coverage.sb`,
`CoberturaReport.sb`) count lines and branches. `--deny-warnings` of
`check`, `build` and `test` (`WarningCounter.sb`) counts the warnings
written through `Lines` to standard error, a unit's kept beside its object
(`.warnings`) and the build's in its record, as the C#'s do; `test` takes
`--cases-scale`, and its header gives the seed and the scale the harness's
`--describe` chose.

Compared with `tools/selfhost/clicmp.py` (the `warned` fixture) and by hand
on a package with `#warning`s and a lint: `check`, `build` (a file, a
package, a build that reuses a unit and one that reuses everything) and
`run` with and without `--deny-warnings` say the same and exit the same.
`sable test` of the package could not be compared then: the port's check
of Sable.Testing failed on `WeakKeyDictionary` (S3009, `===` on `Key?`);
nor, for that reason, `--cases-scale` and the run's header. It checks
clean now; they have not been compared since. A file built optimized (`sable build <file>`, the default
-O2) now says the compiler's warnings, as the C#'s does; a build that
fails, a package compiled whole (`IncrementalBuild.whole`) included, says
them before its errors, as the C#'s does
(`tests/compiler/cli/warnings-before-errors.sb`).

Where it stands, on Windows x86_64, against the C# driver:

- `sable check` of each of the 110 files of `tests/negative`: the same
  output, byte for byte, and exit status. Of `lib/Sable.Text`,
  `Sable.Core`, `Sable.Collections`, `Sable.Serialize`, `Sable.IO`,
  `Sable.Testing`, `tests/lib/Sable.Text` and `tests/lib/Sable.Collections`
  as directories: the same (all clean). A package of a library, a binary
  and a test file, checked clean (a warning) and with an error: the same.
- `sable test` of `tests/lib/Sable.Text` (850 tests), `Sable.Collections`
  and `--doc lib/Sable.Text` and `lib/Sable.Collections`: the same lines,
  in the order the tests finished, and counts. `tests/lib/Sable.Core`
  (2,422) and `--doc lib/Sable.Core` (493) fail 4 and 3 tests the C#'s
  pass, all reading an attribute's arguments by reflection, which the
  port does not keep yet (`userAttributesOf`, `CompilationAttributes.sb`).
  The package's `sable test --doc`: the same.
- `sable test tests/lib/Sable.Text --cover Sable.Text --cobertura`: the
  summary, the LCOV file and Cobertura's XML the same, but for the
  timestamp.

`--json` (a file, or `-` for the run as events), `--junit` and `--trx`
(`TestReport.sb`, also on `--affected` runs), `--target`,
`--vectorize-report`, a workspace's members each tested in turn, the
harness kept in `target/harness/`, the checks' answers kept in
`target/check/` and the manifest's `[lints]` levels are ported
(`TestCommandMembers.sb`, `PackageCheck.sb`); a test harness and the
generators' compile check the library's bodies until it is known to check
cleanly (`Library.CheckFor`, `LibraryCheck.sb`). A TRX file's times are
local, as the C#'s are (`TimeZone.system()`).
Run with a harness the C# built (when they were compared, the port's
front end could not build one; with `panic_catch` and `AnyObject` ported
it builds its own), the JUnit, TRX and
JSON files and the `--json -` events are the C#'s but for times and GUIDs
(the TRX test ids the same); a workspace's member headers and summary,
and the several-members refusals, are the C#'s.
Every JSON the port writes escapes strings as `JsonText.quoted`
(`JsonText.sb`) does, which was compared with the C#'s
`JavaScriptEncoder.UnsafeRelaxedJsonEscaping` on every Unicode scalar;
what the C# wrote with its default encoder (the symbol graph, the
registry's files) is escaped so too since #2456, its values the same.

A `tests/` directory has `lib/Sable.Core` (the tests'), so the port, which
looks for the library from the current directory up, takes it for the
library when run in `tests/` or below it; the comparisons ran from the
repository's root and `examples/`.

### `sable bench` and `sable fuzz`

`sable bench` (`Driver/BenchCommand.sb`, with `HarnessProgram.sb`: the
files or the package a harness is built from) builds the `@bench`
functions into a harness at the level asked (`-O2` by default), keeps a
package's in `target/harness/<package>/bench` (`ResultCache`), and runs
it; `--job`, `--compare <ref>` (`git archive`, read with
Sable.IO.Archives' tar), `--history`'s stamp and `--emit sil|asm`
(`CodeGen/NativeAssembly.sb`) are the driver's. `sable fuzz`
(`Driver/FuzzCommand.sb`, `CodeGen/FuzzBuild.sb`,
`Syntax/TokenDictionary.sb`) builds the `@fuzz` targets as a library
(`TestHarness.writeFuzz`) with libFuzzer and the sanitizers, and `sable
test` runs the inputs it kept (`FuzzReplays`). `sable bench
--vectorize-report` compiles the harness and says what LLVM's vectorizer
made of it, as `sable test`'s does. Fuzzing itself runs on Linux and macOS only, as the C#'s does,
and was compared on Windows only as far as it goes there.

### The other commands

`sable repl` (`Commands/ReplCommand.cs`, `Repl/ReplSession.cs`,
`Repl/LineEditor.cs`), `sable debug` (`Commands/DebugCommand.cs`),
`sable toolchain` (`Commands/ToolchainCommand.cs`, `Toolchains.cs`, with
the redirect to the toolchain a directory pins that `Program.cs` makes
before every other command), `sable target` (`Commands/TargetCommand.cs`,
`Sysroots.cs`: the Debian packages read as `ar` archives, their data
through Sable.IO.Compression's zstd and gzip and Sable.IO.Archives' tar),
`sable tool` (`Commands/ToolCommand.cs`) and `Browser.cs` are ported in
`compiler/src/Driver`. The REPL runs each entry with the ported SIL
interpreter's session, as the C#'s does; its line editor reads keys with
Sable.Process's `Console.readKey` in raw mode.

Where it stands, on Windows x86_64 (`tools/selfhost/cmdcmp.py`: each
scenario's commands run by the C# driver and by the port in the same fresh
directory, with `SABLE_HOME` a fresh directory too, standard output,
standard error, exit status and the files left compared, temporary names
normalized): 19 scenarios of 109 commands — `--help`, `help` and `-h` of
each command; the REPL given entries on standard input (values,
declarations, entries over several lines, `:type`, `:reset`, `:help`,
imports, errors, traps, the depth limit), the end of input, bad usages,
and in a package (importing its library, `-p`, a package that does not
compile); `toolchain list`, `install` from a directory, a `.tar` and a
`.tar.gz`, bad sources and versions, a release that is not there,
`uninstall`, `pin` and the redirect to a pinned toolchain (installed, not
installed, already active); `default` (none, not installed, a toolchain of
`sable.dll` alone, set, printed, marked by `list`, refused by `uninstall`,
with `bin\sable.cmd` and `default-toolchain` compared byte for byte);
`target list`, `add` (bad triples, one with no pin, a mirror whose
packages fail their checksums) and `remove`; `tool` in a package and
outside one; `debug` of a file up to lldb's command line (with `--batch`,
`-o` and arguments, lldb missing, a file with errors,
`--write-plugin`). 76 of the 90 gave the same when they were run; the
13 that were then not ported (`sable debug` of a package (4), and the
lock file and `target/resolution.txt` that `sable repl` (5) and `sable
tool` (4) leave in a package) are ported since, and the last, `sable
debug` of a file with errors, whose errors came in another order, is put
right: `Pipeline.compile` places each diagnostic in its file as
`getAllDiagnosticsByFile` does. They have not been run again since. The
comparison runs under `target/cmdcmp/` in the repository, where the port
finds the library.

`sable debug` of a package, `sable repl -p` and `--features` (a
package's dependencies in the session), `sable tool run`, and the lock
file and `resolution.txt` that resolving writes for `sable repl` and
`sable tool` in a package are ported; so is the run path of a device's
and the browser's target (`CodeGen/DeviceRun.sb`, `Browser.sb`), reached by
`--target`. Not tried: the line editor, Tab
and the history on a terminal, and Ctrl-C stopping an entry (the
comparison feeds standard input from a pipe); a download of a toolchain
or a sysroot from the network (only directories and files on disk, and
missing releases).

### When src/ is deleted: the syntax

The compiler's syntax is generated from three files in
`compiler/src/Syntax/`, where they outlive src/:

- `Syntax.xml`, the grammar (it was `src/Sable.Syntax/Syntax.xml`);
- `SyntaxKinds.txt`, every kind in order, a line each: its name, its
  number and, for a token of one spelling, the spelling quoted
  (`PlusToken = 240 "+"`), with `SyntaxKind.cs`'s comments;
- `ErrorCodes.txt`, every diagnostic's code and number, with
  `Diagnostics.cs`'s comments (the numbers retired, among them).

`tools/syntax/generate.sb`, a Sable program, makes `Sable.g.sb`,
`ErrorCode.g.sb` and `SyntaxKindNumbers.g.sb` of them: `sable run
tools/syntax/generate.sb` from the root; with `-- --check` it writes
nothing and fails naming each file it would change. Its output is the C#
generator's, byte for byte (the C# Debug driver and a port build run it
the same). While src/ is there `tools/Sable.Syntax.Generator` writes the
same three files, its own C# node classes, and the two `.txt` files from
`SyntaxKind.cs`, `SyntaxFacts.cs` and `Diagnostics.cs`: a new kind or code
goes in those, and needs the C# generator; a change to `Syntax.xml` alone,
either. The generator is a program under tools/ rather than a `sable`
subcommand: it is the repository's tool, as the C# one is a project of its
own and not the driver's, and no user of `sable` needs it. ci.yml's
selfhost job runs its `--check` with the port; `GeneratedCodeTests` checks
the C# one's.

When src/ goes:

1. In `SyntaxKinds.txt` and `ErrorCodes.txt`, replace the header's last
   paragraph ("While src/ is there this is written ...") with how to add
   to them: a line, its number the next free one of its range, a number
   never used again (a retired one stays a comment, as S0017 and S1000
   do), then `sable run tools/syntax/generate.sb`. In `generate.sb`, its
   own comment's paragraph on the C# generator goes, and the doc comments
   it writes say "SyntaxKinds.txt's numbers" where they say "the C#
   compiler's SyntaxKind" (Sable.g.sb's union, SyntaxKindNumbers'
   struct); run it.
2. `SyntaxKindNumbers.g.sb` stays: its numbers are `SyntaxKinds.txt`'s,
   kept there by hand, so no interface fingerprint changes with the
   switch. (Writing a kind in `InterfaceFingerprint.token` as its place
   in the union, `token.kind`, would make the table unneeded, but change
   every fingerprint and `.sbi`: then bump the build cache's version.)
3. Delete `tools/Sable.Syntax.Generator` with src/ and the C# tests
   (`GeneratedCodeTests` with them); the selfhost job's `--check` step is
   then the only guard, in whichever job builds the compiler.
4. AGENTS.md and CONTRIBUTING.md: "After changing a file of
   `compiler/src/Syntax/` that is not Sable (`Syntax.xml`,
   `SyntaxKinds.txt`, `ErrorCodes.txt`), run `sable run
   tools/syntax/generate.sb`"; "New diagnostics get a code in
   `compiler/src/Syntax/ErrorCodes.txt` and a page under
   `docs/diagnostics/`".

### When src/ is deleted: the tools

Ready now:

- The scripts find `sable` through one helper, `tools/sable_executable.py`
  (Python) or `tools/sable-executable.sh` (shell): `$SABLE`, else the C#
  driver while src/ is there, else `compiler/target/<profile>/sable`
  (release for a Release build, dev for Debug). Once src/ is gone only the
  last matters; drop the helpers' C# branch (and `build=`/`--build`, which
  only build the C# driver) when deleting it.
- The language server's benchmark is `tools/lsp-bench.py` (standard
  library Python, was `tools/Sable.LspBench`), which `baseline.py --lsp`
  and the Benchmarks workflow's `compiler` job run.

Everything else that needs the C# or .NET, and what replaces it, is the
checklist of "Switching to the compiler in Sable", step 4.

## Bootstrapping

With no C#, compiler/ is built by a released compiler: the version
`tools/bootstrap/release.txt` pins, with the checksum of each of its
archives (`python -I tools/bootstrap/bootstrap.py pin <version>` writes it
from the release's SHA256SUMS; an archive that no longer matches is
refused). `bootstrap.py fetch` downloads this machine's archive from the
GitHub release into `target/bootstrap/` and checks it; `bootstrap.py
stages` builds compiler/ with it (stage 1, a dev build), then with stage 1
(stage 2), then with stage 2 (stage 3), and fails unless stages 2 and 3
are the same program. ci.yml's `bootstrap` job runs it on Linux, macOS and
Windows, after checking that the pin is the latest release (a push fails
when it is not, a pull request warns).

A release is built the same way, each stage with `--release`
(`bootstrap.py stages --release`, release.yml, #705): stage 2, built
by stage 1, both optimized, is the compiler shipped, and stage 3, built
optimized by stage 2, must be the same program, so that an optimization
that miscompiles the compiler fails the release instead of shipping; a
slice of the tests runs on stage 2 before it is packaged. Once the
release is published, release.yml's `pin` job opens a pull request moving
`release.txt` to it: compiler/ may use what a release adds to the
language only once it is pinned, and each release moves the pin to itself
(CONTRIBUTING.md, "Releasing").

0.12.0 (release.yml run 48497822596) is the first release made all this
way: on each of its four platforms stage 2 and stage 3 were the same
program, and the slice of tests passed on stage 2 (244 cases of
`tests/compiler`, then Sable.Core, Sable.Collections and Sable.Text). Each
`--release` stage took 490–810 s (stage 3: 619 s on Linux x64, 742 s on
Linux arm64, 490 s on macOS, 789 s on Windows), the whole job about 47
minutes at most. Its pin job opened the pull request that moved the pin
(#781). 0.11.0's pin job pushed its branch but could not open the pull
request, the repository not yet letting workflows open one: the pin was
moved by hand.

The program is the same bytes only with the same C compiler, whose code it
is: 0.12.0's v0.12.0 source, built on Windows by the 0.12.0 it shipped
with clang 23.1.6, is a program of other bytes (66,233,856 against
66,531,840, every section), which built that source again to itself byte
for byte (958 s). `bootstrap.py stages` says which C compiler it builds
with, so that a release's log records it.

The released compiler carries its own library and runtime (the C#'s as
.NET resources, the port's as `#embed` constants). Up to 0.9.2 neither can
be told to read the repository's instead, and against its own lib/ 0.9.2
cannot build compiler/: its `Sable.Syntax` generator refuses the slots of
`SyntaxNode` that `Sable.g.sb` has (S3232), its library lacks what
compiler/ uses of it (`GreenNode.value`, `Char.isXidStart`, ...), and its
language lacks `#embed`. After 0.9.2 both compilers take
`SABLE_LIBRARY_SOURCE=<root>` (docs/05 §5.4, "The library of a checkout"):
they read `<root>/lib/**` and `<root>/runtime/*` from disk, under the names
the embedded copies have, in place of those (one place decides it in each,
`LibrarySource`: `src/Sable.Symbols/LibrarySource.cs`,
`compiler/src/Symbols/LibrarySource.sb`), use the library's source rather
than its built interface (as `SABLE_LIBRARY_SYMBOLS=source`), and hash those
files into the compiler's identity, so nothing cached from the bundled
library is used; the library's generators (`lib/*/generators/`) are among
them. `bootstrap.py stages` sets it to the checkout for stage 1, and
refuses a bootstrap compiler that does not read it (it asks: `sable
--version` under a root that is not there fails on one that does, 0.9.2
ignores it). That lifts the library limit, not the language's: compiler/
is built against the checkout's lib/, but can use only the language of the
pinned release. The first release that can be pinned is the last C# one,
0.9.3, tagged from a master that has `SABLE_LIBRARY_SOURCE` and every
change to the C# that compiler/ and lib/ need: it can when, with it,
`SABLE_LIBRARY_SOURCE=<checkout> sable check` in compiler/ has no error.
Stages 2 and 3 run without it: stage 1 embeds the checkout's lib/ and
runtime/, and builds with them.

Stages 2 and 3 are compared byte for byte: two builds of one program by
one compiler are the same bytes (#686). When they are not, `bootstrap.py`
says where: each section, header field and load command that differs, a
Mach-O's symbol table and debug map entry by entry, and which of the
objects a macOS stage's debug map names differ, kept beside each stage
as `objects/`; ci.yml uploads both programs and the first of those
objects.
What used to differ was the link's record of where and when it ran and of
the names its inputs had: the link's time, the PDB's GUID and its path,
which held the linking process's id (`hello.exe.<pid>.pdb`); the name of
each unit's temporary `.ll` file, which the IR, having no
`source_filename`, was named by (an ELF or COFF file symbol, a bitcode
module's name, the GUIDs ThinLTO gives local functions); the temporary
paths CodeView names the object and clang's directory by, and the time in
a COFF object's header; an archive's members, named by their temporary
paths; and the objects' paths in the build cache, which hash the compiler
that made them and which ThinLTO orders what it imports by, so that a
release build's code moved. Now the IR names itself by its unit, the
runtime is compiled where its source is by its path from there, objects
are archived by their own names, and a link runs in a directory of its
own with each input there under a name that is its place among the
inputs (`NativeBuild.linkIn`), lld-link with `/Brepro`, `/PDBALTPATH`
and `/PDBSOURCEPATH`. On macOS a program with debug information has a
debug map, which names each object by its path, with its time, and which
the UUID and code signature hash: its link takes its objects from
`.<program>.objects` beside it, where they stay for dsymutil and lldb to
read, under names that are their places among the inputs, and runs with
`ZERO_AR_DATE`, which writes their times as 0 (lldb checks no time of 0).
A Linux link asks for a SHA-1 build ID (`--build-id=sha1`), a hash of
the program alone, so that it is the same whichever clang links it: a
distribution's adds a build ID of its own, of another hash under lld than
under GNU ld, and LLVM's own adds none.
A build with debug information names its source files where they are, for
a debugger to find: it is the same bytes when built again in the same
place, and a build without (`--release`) wherever it is built.

Before 0.9.3, on Windows x86_64: 0.9.2 stopped in 30 s at stage 1, on
`@syntax`'s S3232 for every slot of `SyntaxNode` (nodes made by `@syntax`'s
`make` came after it), and compiler/ used `Char.isXidStart`, which came
after it too. With the C# at 6728c924 as stage 1's compiler instead
(`--bootstrap src/Sable.Driver/bin/Release/net11.0/sable.exe`), stage 1
took 702 s, stage 2 (the port building itself) 2,213 s and stage 3
4,856 s, on a loaded machine; stages 2 and 3 were the same program by
`compare` (12 bytes of 169,503,232 differ: the link's time and the PDB's
GUID), and so were stages 1 and 2.

### Switching to the compiler in Sable

The last C# release is 0.9.3. Then:

1. `python -I tools/bootstrap/bootstrap.py pin 0.9.3`, and commit
   `tools/bootstrap/release.txt`. Done (0.9.3, tagged at 6f059dfb, checks
   compiler/ with no error under `SABLE_LIBRARY_SOURCE`).
2. In ci.yml's `bootstrap` job, delete `continue-on-error: true` and the
   comment above it: the job is required from then on. Done.
3. In release.yml, release the compiler in Sable by default:

   ```diff
          compiler:
            description: "The compiler released: csharp (src/) or sable (compiler/, built by the pinned release)"
            type: choice
            options: [csharp, sable]
   -        default: csharp
   +        default: sable
   ...
   -  COMPILER: ${{ inputs.compiler || 'csharp' }}
   +  COMPILER: ${{ inputs.compiler || 'sable' }}
   ...
   -    timeout-minutes: ${{ (inputs.compiler || 'csharp') == 'sable' && 240 || 90 }}
   +    timeout-minutes: ${{ (inputs.compiler || 'sable') == 'sable' && 240 || 90 }}
   ```

   and set the version in `CompilerIdentity.version`
   (`compiler/src/CodeGen/BuildCache.sb`), which the tag must match.
   Done (0.10.0).
4. Delete src/, in one commit (with the C# tests' replacements below
   decided first), and everything that needs it. Each item says what
   replaces it; "the port" is compiler/ built by the pinned release
   (`bootstrap.py stages --stages 1`) where the C# driver was built, or
   by a port already at hand (`sable build` in compiler/,
   `compiler/target/<profile>/sable`).

   The C# itself:

   - [x] `src/` (Sable.Syntax, Sable.Symbols, Sable.SIL, Sable.CodeGen,
     Sable.LanguageServer, Sable.Driver) and `Sable.slnx`.
   - [x] `Directory.Build.props`: `benchmarks/support/dotnet/Benchmarks.csproj`
     takes its `TargetFramework`, `LangVersion`, `Nullable` and
     `ImplicitUsings` from it, so they move into that project (the
     concurrency project sets its own). `.editorconfig`'s
     C# rules stay, for the .NET ports of the benchmarks. (The rest of it,
     `TreatWarningsAsErrors`, `InvariantGlobalization` and the analyzers,
     was the compiler's, and goes.)
   - [x] `tests/Sable.{Syntax,Symbols,SIL,CodeGen,LanguageServer}.Tests`,
     once tag v0.9.3 exists and every test they hold that
     `tests/compiler` does not is in an issue of #695 (below): they are
     ported after the deletion, read from the tag.
   - [x] `tools/Sable.Syntax.Generator`: "When src/ is deleted: the
     syntax" above, its four steps done (the `.txt` headers, `generate.sb`'s
     comments and the doc comments it writes, `Sable.g.sb` and
     `SyntaxKindNumbers.g.sb` written again; AGENTS.md and
     CONTRIBUTING.md). `tools/affected-tests.py` runs the `--check` too for
     a change to the syntax's sources.
   - [x] `tools/Sable.Visualizer` (the tree as HTML or text): dropped;
     `sable dump tree` shows a tree.
   - [x] `tools/lowering-probe` (each type error and each construct
     lowering refuses, in tests/corpus and examples): dropped;
     `tests/compiler/sil/corpus-lowering.sb` lowers them.
   - [x] `tools/fuzz/Sable.Fuzz`, `tools/fuzz/coverage.sh` (SharpFuzz and
     libFuzzer on the C# assemblies), `tools/fuzz/overnight.sh` (the
     C# fuzz tests) and `tools/fuzz/common.sh` (what the two shared): dropped until the compiler's fuzzers are `@fuzz`
     targets (below); `tools/fuzz/run.sh` (the runtime's `fromBytes` under
     sanitizers, built by `sable`) stayed until `sable fuzz` did
     all it did.
   - [x] `tools/ci/codegen-shard.sh`, `codegen-weights.txt` and
     `codegen-weights.py` (the CodeGen project's shards): replaced by
     `tools/compiler-tests.py --shard` and `compiler-test-weights.txt`.
   - [x] `tools/linux/test.sh` (`dotnet test` in a container): rewritten to
     build the port in the container (`bootstrap.py fetch`, `stages
     --stages 1`) and run `tools/compiler-tests.py` and the library's
     tests (`tools/library-tests.py`) with it, in `ubuntu:24.04`.

   Scripts and tools that run the C# driver:

   - [x] `tools/sable_executable.py`, `tools/sable-executable.sh`: drop the
     C# branch and `build=`/`--build` (above).
   - [x] `tools/compiler-tests.py`: its default `sable` (the C# Debug
     driver's path) becomes `sable_executable.sable("Debug")`, the port's
     (with `missing_ok`, so that `--list` and `--weigh` need none built).
     `tools/library-tests.py` takes the same default.
   - [x] `tools/affected-tests.py`: its CodeGen classes and projects
     (`PATH_CLASSES`, the class index, `--run`'s `dotnet build` and
     `dotnet test`) become `tests/compiler` files: a change under
     `compiler/src/<Layer>/` reaches `tests/compiler/<layer>/` (CodeGen and
     Driver: `codegen/`, `cli/`, `packages/`), `--run` runs them with
     `compiler-tests.py`; the library modules, doc examples and coverage
     it prints stay. Beside the layer's directories, a change to the front
     or back end reaches a fixed set of files that build the library and
     the examples (as the C#'s smoke classes did), a runtime file the
     codegen files that run native code, and the old `PATH_CLASSES` became
     test files (`examples/` to `example-program-tests.sb`, `tests/corpus/`
     to the corpus files, ...). `--native` goes: a case says itself
     whether it runs natively.
   - [x] `tools/selfhost/`: the comparisons with the C# go (`compare.py`,
     `lspcmp.py`, `cmdcmp.py`, `clicmp.py` with `clicases.toml` and
     `clifixtures/`, `gencmp.py`, `buildcmp.py`, `packagecmp.py`,
     `plugincmp.py`, `netpkgcmp.py`, `toolscmp.py`, `bindgencmp.py`):
     `tests/compiler` is the specification now. `baseline.py` stays, its
     default compiler the port's release build (`port-release` in the
     record); `history.tsv` keeps the C# rows, the bar each platform's
     port is measured against.
   - [x] `tools/unicode-tables.py`: drop its second output,
     `src/Sable.Syntax/Generated/UnicodeTables.g.cs`.
   - [x] `tools/release/package.sh`: `dotnet publish` and the `cache warm`
     branch (release.yml's item below). `--sable` is required; the port
     warms the dev profile alone, as it refuses to warm the release one
     (its programs are compiled whole: "nothing kept to warm").
   - [x] `examples/vulkan/generate.sh`: its default `sable` (the C# Debug
     driver) through `tools/sable-executable.sh`.
   - [x] `tools/conformance/README.md` ("`dotnet build Sable.slnx`"): how
     to get the port. The conformance references in .NET
     (`geometry/`, `xmlserializer/`, `xpath/` `reference.cs`, telemetry's
     clef-tool) and `tools/time/dotnet-patterns.cs` stay: they are .NET as
     the oracle, not the compiler.

   The workflows (`setup-dotnet` stays only where .NET is an oracle or a
   competitor: benchmarks.yml's `compare` and `concurrency`, telemetry.yml's
   clef-tool):

   - [x] `.github/actions/build-port`: once 0.10.0, the first release of
     the port, is pinned (`bootstrap.py pin 0.10.0`), builds compiler/ with
     it (`bootstrap.py fetch`, then `sable build --release`, or the dev
     profile, in compiler/) rather than with the C# driver, under the same
     artifact names. Not through stage 1 before then: stage 1 by 0.9.3 is a
     dev build, and its release build of the port took about an hour on
     Linux where the C#'s takes ten minutes; nor by 0.9.3 directly at -O3,
     as the C#'s optimizer has bugs fixed only in the port
     (CanonicalLoops, 28a7c42c). Until then the C# builds it, and
     `FormatWriter.alignArrows` in
     `compiler/src/Syntax/SyntaxFormatter.sb` (the `shifts` array, about
     line 439) works around that bug: take it out in the same change, and
     let ci.yml's compiler-tests (C#) job's failure of
     `tests/compiler/sil/passes-b-appends.sb` go with `src/`. Its swap step
     stays (as big a build). Every job below that built `src/Sable.Driver` takes
     the port from it (downloads the artifact, or uses the action in
     workflows of their own). Done: the action fetches the pinned release
     (cached as the bootstrap job caches it) and runs it in compiler/ with
     `SABLE_LIBRARY_SOURCE` set to the checkout, as stage 1 is built; the
     workaround is out. On Linux arm64 the artifact's name ends in
     `-ARM64`, for the test job's arm64 leg (the selfhost job builds there
     too now).
   - [x] ci.yml `test`: "Build" and "Test" (the four C# projects),
     "Compiler tests" (the C# Debug driver: the selfhost-tests shards run
     them), "Symbols against the library's interface" (becomes
     `tests/compiler/symbols` on the port with
     `SABLE_LIBRARY_SYMBOLS=interface`) and "Timing tests" go;
     "Vectorized library code" and "formatted" run the port. Done: the job
     waits for the selfhost job and downloads its OS's port; "Symbols
     against the library's interface" runs `tests/compiler/symbols` on
     Linux x64.
   - [x] ci.yml `library-tests` (added): the library's own tests,
     `sable test tests/lib/<Module>` for each module of `lib/package.sb`
     in the modes (default, `SABLE_GENERICS=unspecialized`; the shared
     check is on in every `sable test`, #652), and its doc examples, on
     the port on Linux, macOS and Windows, by `tools/library-tests.py` in shards weighed by
     `tools/ci/library-test-weights.txt`. It holds the C#
     `TestRunnerTests.TheLibrarysOwnTestsPass` (the codegen shards, one
     mode), which goes with the codegen job; nothing else need replace it.
   - [x] ci.yml `doc-examples`: goes (`library-tests` runs every module's
     doc examples on the port on each OS), or stays on Linux on the port
     if its pull-request selection (`sable test --affected`) is wanted
     before `library-tests` learns it. Gone.
   - [x] ci.yml `selfhost`: "Bodies bound", "SIL after every pass" and
     "LLVM IR" (held to the C#) go, and `SABLE_REFERENCE`; it builds and
     uploads the port, and runs the syntax's `--check`. `selfhost-dev` and
     `selfhost-compare` go with them; the selfhost job gains Linux arm64.
   - [x] ci.yml `selfhost-tests`, `selfhost-browser`, `bootstrap`:
     unchanged (the bootstrap job is required from step 2).
   - [x] ci.yml `codegen` (the C# CodeGen project, 5 shards on 4 OSes,
     with Vulkan): goes; `selfhost-tests` holds its cases, `library-tests`
     its `TheLibrarysOwnTestsPass`. VulkanTriangleTests is not
     moved, so the Vulkan installs go with the job unless it is. Gone,
     the Vulkan installs with it; the C# `compiler-tests` job too.
   - [x] ci.yml `tsan`, `linux-cross`, `windows-cross`: the port in place
     of `dotnet build src/Sable.Driver`.
   - [x] ci.yml `wasi`, `ios`, `android`: their `dotnet test` of the
     CodeGen project (WasiTests, MobileTests) becomes
     `compiler-tests.py --filter wasi`/`mobile` on the port
     (`codegen/wasi-tests.sb`, `mobile-tests.sb`, which `requires:` what
     they need); their `sable test --target` steps run the port. Done,
     with the files as paths rather than `--filter`. The WASI cases
     all run there, and a skipped one fails the job (`--deny-skips`); the
     browser case is selfhost-browser's. `SABLE_WASI_TESTS` and
     `SABLE_MOBILE_TESTS`, which only the C# tests read, go.
   - [x] ci.yml `vscode`: the extension's freshness tests (below).
   - [x] coverage.yml, sparse.yml, telemetry.yml, fuzz.yml `sable-fuzz`,
     benchmarks.yml `compare`, `concurrency`: `SABLE` is the port (a
     release build for the benchmarks: `sable build --release` in
     compiler/ with stage 1). Done with `build-port` (the pinned
     release's release build, not stage 1's); benchmarks.yml and fuzz.yml,
     whose jobs share a runner OS, have a `build` job of their own whose
     artifact the others download.
   - [x] benchmarks.yml `compiler`: `baseline.py --record` measures the
     port's release build; the C# rows stop. It downloads the `build`
     job's port.
   - [x] fuzz.yml `parser`, `compiler`, `differential`, `resolver` (the
     C# projects' `Category=Fuzz` tests) and `coverage` (libfuzzer-dotnet
     on the C# assemblies): go, until the fuzzers are `@fuzz` targets of
     the compiler run by `sable fuzz`. With them go the inputs they took
     (`only`, the seed and the scales).
   - [x] release.yml: the `csharp` choice goes: the input, the `COMPILER`
     variable and the `if:`s on it, `setup-dotnet`, the csproj branch of
     the version job, and `package.sh`'s `dotnet publish` and `cache warm`
     branch (`--sable` becomes the only way; the port's `sable cache warm
     --into` writes the prebuilt entries, and it reads them from `cache/`
     beside the compiler).
   - [x] compiler-tests.yml: follows `build-port`.

   Editors:

   - [x] `editors/vscode/src/sable.js`: in the repository, the server is
     `compiler/target/<release|dev>/sable`, not
     `src/Sable.Driver/bin/<configuration>/net11.0/sable`.
   - [x] `editors/vscode/src/freshness.js`: the sources it watches are
     `compiler/src/**/*.sb` (with `lib/` and `runtime/`, which the port
     embeds), and the rebuild is `sable build --release` in `compiler/`
     with the port itself (or `sable` on PATH when there is none yet),
     not `dotnet build src/Sable.Driver`. The port is run from a copy in a
     temporary directory, as the build replaces it (Windows cannot write
     over a running program).
   - [x] `editors/vscode/test/extension.test.js` (603-690): the freshness
     test's repository is `compiler/package.sb` and `compiler/src/main.sb`,
     and its stand-in for `dotnet` a stand-in `sable` that records `build
     --release`.
   - [x] `editors/vscode/README.md` (38-42): the same.

   Documents:

   - [x] README.md (150-157, "with the .NET 11 SDK", `dotnet publish`):
     building from source is `bootstrap.py fetch` and `stages --stages 1`,
     or `sable build --release` in compiler/ with any released `sable`.
   - [x] CONTRIBUTING.md: the layout (`src/`, the C# test projects,
     `tools/Sable.*`), building and testing (`dotnet build`, `dotnet
     test`, the CodeGen shards and weights), "Releasing" (`<Version>` in
     `Sable.Driver.csproj` becomes `CompilerIdentity.version`), "New
     diagnostics get a code in" (`compiler/src/Syntax/ErrorCodes.txt`),
     "The syntax tree" (Roslyn's red/green trees: the port's
     Sable.Syntax ones).
   - [x] AGENTS.md: the opening ("The compiler is C# (.NET 11)"),
     "Building and testing" (the port's commands; `nice` and `-m:2` for
     `sable -j 2`), the syntax line (above), "run unfiltered the CodeGen
     test classes" (the `tests/compiler` files), "Native tests
     (`SABLE_TEST_NATIVE=all`)" (the `agree: interpret` directive),
     "The library's interface" (`LibrarySymbolsTests`, `LibrarySourceTests`,
     `BuildCacheTests.AWarmBuildParsesNoFileOfTheStandardLibrary`: their
     successors, below, which AGENTS.md names).
   - [x] docs/05-toolchain.md, docs/06-runtime-and-stdlib.md,
     docs/02-memory-model.md, docs/03-type-system.md, docs/07-references.md,
     spec/SYNTAX.md, spec/lexical.md: a `src/.../X.cs` they cite becomes
     the port's `compiler/src/.../X.sb`; a statement about the C# (".NET
     resources", `InvariantGlobalization`) about the port.
     docs/04-implementation-plan.md (73 references) is the plan as it was:
     a note at its top that its paths are the C# compiler's, at tag
     v0.9.3. docs/selfhost.md becomes the port's history the same way; this
     checklist, "The library inside the compiler" and "Bootstrapping" stay
     current. The C# test classes the documents name (`IncrementalTests`,
     `TomlAgreementTests`, ...) are left as names, read against the tag.
   - [x] Comments that cite a C# file (`compiler/src/**` throughout, as
     the port is the C# "method for method", `lib/Sable.Core/GenericType.sb`,
     `runtime/symbols.c`, `tools/gdb/sable_gdb.py`, `tools/lldb/sable_lldb.py`):
     left as they are, read against tag v0.9.3, which the note in
     docs/selfhost.md says. `tests/compiler/syntax/lexer.sb`'s comment is
     part of its expected output: leave it.

### What the C# tests hold that tests/compiler does not

Every xUnit test is accounted for in #695: of 4,086, 3,459 were moved before
`src/` was deleted; 554 were ported after it (#690 unit tests, #687 the
runner, #691 the interface's guards, #692 the fuzzers, #693 the debuggers,
#694 cases the moves missed); 40 were dropped with a reason each, which the
issue lists; and 33 were to be decided, which the table below settles: 12
were held already (7 of them by cases never recorded, which are now), 17
are ported, and 4 are dropped. The C# tests are read as of tag v0.9.3
(`git show v0.9.3:tests/...`).

| C# test | Now |
| --- | --- |
| AsyncTests.SleepingTasksSleepTogether | Dropped: a time told by the clock. That sleepers wake in the order of their deadlines, together, is `sleepersWakeInTheOrderOfTheirDeadlines` and `sleepersOfOneDeadlineWakeInTheOrderTheyBegan` of `tests/lib/Sable.Concurrency/TestClockTests.sb` |
| AsyncTests.AConstrainedExtensionsInitializerSettlesItsType | Held: `codegen/async-tests.sb`, `overloads-do-not-stand-in-for-defaults` |
| BenchRunnerTests.ComparedWithACommit | Ported: `cli/bench-runner-tests.sb`, `a-commits-benchmarks-are-compared-with-these` |
| BrowserTests.AnImportNoPageGivesStopsTheProgram | Ported: `cli/browser-tests.sb`, `an-import-no-page-gives-stops-the-program` |
| FuzzCommandTests.ATargetTakesArbitraryValuesAndAMutator | Ported: `cli/fuzz-command-tests.sb`, `a-target-of-values-is-a-target` and `a-target-of-values-is-called-with-what-the-bytes-choose`. What a mutator may be is `codegen/test-attribute-tests.sb`, `what-a-fuzz-target-may-be`; that it runs, fuzz.yml's targets of `compiler/fuzz` |
| FuzzCommandTests.TheProgramsOwnCodeIsUnderAddressSanitizer | Ported: `cli/fuzz-command-tests.sb`, `sables-own-memory-is-under-asan` |
| IntegerTests.WithoutOverflowChecksTheSilSaysItWraps | Ported: `compiler/tests/Driver/ProfileTests.sb`, `withoutOverflowChecksTheSilSaysItWraps` |
| JoltExampleTests.TheBoxesFallAndComeToRest | Dropped: Jolt is on no CI machine. The example's own `sable test` holds it where Jolt is; the C++ bindings are `cli/cpp-bindgen-tests.sb` |
| LocalizationTests.TheAttributeIsOnAStructOrEnumWithItsDefaultLocaleAndResources | Held: `packages/localization-tests.sb`, `the-attribute-is-on-a-struct-or-enum-that-is-not-generic`, `the-attribute-names-its-default-locale`, `the-default-locale-has-messages`, `the-resources-may-be-elsewhere` |
| MinimumOsTests.APackagesPlatformsAreTheBuildsMinimum | Ported: `codegen/minimum-os-tests.sb`, `a-packages-platforms-are-the-builds-minimum`, a check for macOS from any machine. The version in the program is that file's cases of a Mac |
| MobileTests.AProgramRunsOnTheIosSimulator | Held by ci.yml's job `ios`: `sable test tests/lib/Sable.Core --target arm64-apple-ios-simulator` on a booted simulator |
| MobileTests.AnAppLaunchesOnTheIosSimulator | Held by the same job: the tests are an app, installed with `simctl` and started there (`DeviceRun.sb`) |
| MobileTests.AProgramRunsOnAnAndroidDevice | Held by ci.yml's job `android`: `sable run examples/01-hello.sb`, Sable.Core's tests and an app on an emulator |
| PluginTests.AProgramLoadsCallsUnloadsAndReloadsPlugins | Ported: `codegen/plugin-tests.sb`, `a-program-loads-calls-unloads-and-reloads-plugins` |
| ProfileGuidedTests.ACountedRunGuidesTheNextBuild | Ported: `codegen/profile-tests.sb`, `a-counted-run-guides-the-next-build`; what is guessed is `aProfileGuessIsTestedForAndCalledDirectly` of `compiler/tests/SIL/LoweredPassTests.sb` |
| ProfileTests.ArcChecksTrapOnAnObjectWhoseDeinitHasRun | Ported: `codegen/profile-tests.sb`, `arc-checks-trap-on-an-object-whose-deinit-has-run`, and `arcChecksAreInTheCountingFunctions` of `compiler/tests/Driver/ProfileTests.sb` |
| RandomSourceTests.ADrawWhoseSourceFailsTraps | Ported: `codegen/random-source-tests.sb`, `a-draw-whose-source-fails-traps` (Linux, its `getrandom` the program's own) |
| ReactorTests.AnAcceptWithNoDescriptorsLeftWaits | Ported: `codegen/reactor-tests.sb`, `an-accept-with-no-descriptors-left-waits` (Linux and macOS), without the sleeps |
| ReactorTests.BlockingWorkRunsOffTheWorkers | Ported: `codegen/reactor-tests.sb`, `blocking-work-runs-off-the-workers`, by a barrier and a latch in place of the clock |
| SourceGeneratorTests.ADependencysTypesResolve | Ported: `codegen/source-generator-tests.sb`, `a-dependencys-types-resolve` |
| SourceGeneratorTests.ASnapshotCaseMustCompileWithWhatWasWritten | Ported: `codegen/source-generator-tests.sb`, `a-snapshot-case-is-held-to-what-its-written-code-reports` |
| SysrootTests.ABuildForTheTargetUsesTheSysrootAdded | Ported: `codegen/target-tests.sb`, `a-build-uses-the-sysroot-added-for-its-target` |
| TypeMetadataTests.TheRegistryFindsAConformanceThroughTheSuperclasses | Dropped as a C program against the runtime, whose records it wrote out by hand. What it held is `codegen/existential-registry-tests.sb`, `casts-through-the-registry` (a class's records, then its superclasses'; a struct's), and, for a protocol of another image found by its name, the plugins' case above |
| TypeValueTests.TypesFromTwoImagesAreEqualByName | Ported with the plugins' case above: a type of the module that a plugin and the program share is in both images, and is one type |
| VulkanTriangleTests.TheTriangleIsDrawnPresentedAndValidated | Dropped: no CI machine has Vulkan. The example's own `sable test` holds it where there is a driver |
| WasiTests.AProgramRunsUnderWasmtime | Held: `codegen/wasi-tests.sb`, `a-program-runs-under-wasmtime`, a case for each target; it was skipped until its output was recorded, and runs in the job `wasi` |
| WasiTests.AnExistentialCallsItsWitnessesAndReachesItsValue | Held: `codegen/wasi-tests.sb`, `an-existential-calls-its-witnesses-and-reaches-its-value`, a case for each target; it was skipped until its output was recorded, and runs in the job `wasi` |
| WasiTests.TasksRunOnTheOneThread | Held: `codegen/wasi-tests.sb`, `tasks-run-on-the-one-thread`, a case for each target; it was skipped until its output was recorded, and runs in the job `wasi` |
| WasiTests.ATrapEndsTheModuleAsAnAbortDoes | Held: `codegen/wasi-tests.sb`, `a-trap-ends-the-module-as-an-abort-does`, a case for each target; it was skipped until its output was recorded, and runs in the job `wasi` |
| WasiTests.ThreadsRunOnWasiThreads | Held: `codegen/wasi-tests.sb`, `threads-run-on-wasi-threads`; it was skipped until its output was recorded, and runs in the job `wasi` |
| WasiTests.ATcpConnectionOverLoopback | Held: `codegen/wasi-tests.sb`, `a-tcp-connection-over-loopback`, a case for each target; it was skipped until its output was recorded, and runs in the job `wasi` |
| WasiTests.ADatagramOverLoopback | Held: `codegen/wasi-tests.sb`, `a-datagram-over-loopback`, a case for each target; it was skipped until its output was recorded, and runs in the job `wasi` |
| MetadataLoweringTests.FieldDescriptorsAreCarriedOnlyWhenAProgramReadsThem | Ported: `compiler/tests/SIL/LoweredPassTests.sb`, `fieldDescriptorsAreCarriedOnlyWhenAProgramReadsThem` |

The paths are under `tests/compiler/` where they start with a layer. What
follows is the first sorting, by kind, as it was before the ports.

The moves (tests/compiler/README.md; the commits "Compiler tests ...")
left out, with a reason each, what no `sable` command prints. By kind,
counting the CodeGen classes M-Z's lists (281 entries) and the summaries of
the others (the A-L classes' lists are not in the repository; their kinds
are these):

- **The C#'s API called in process** (148 of the M-Z entries): the
  manifest, `sable.toml` and TOML parsers (ManifestTests 17,
  SableManifestTests 19, TomlTests 8, TomlAgreementTests 2), Semver (9),
  the resolver (13) and registry (21), the unit graph (6), runtime
  profiles (5), symbol names, targets, sysroots, minimum OS versions,
  mobile settings; in the other projects the data-flow and control-flow
  API, the semantic model's tooling (FindMember, speculative models), SIL
  built by API or as text (VerifierTests 49, the SIL parser and printer,
  single passes on hand-made SIL, CompiledGenerics, SilProgram), the
  library interface's format (LibraryInterfaceTests 15), the language
  server's LineIndex and Workspace, SyntaxFacts' predicates and red-node
  identity.
- **Several commands on one state** (21 and 3 in part): `new`, `init`,
  `add`/`remove` on one manifest, `publish`, `clean`, a cache built three
  times; and 14 that start a registry server in the test's process
  (NetworkRegistryTests, ToolDependencyTests).
- **Files a command leaves** (most of the 53 "other"): the lock file, a
  binary's path and size, a directory gone, a scaffold's files; and
  standard error with addresses in it (a trap's backtrace).
- **Harness internals** (12), **timing** (4, and ThroughputTests,
  AnIdleServerCompilesNothing), **SABLE_STATS counters** (6 in part),
  **interpreter counters** (allocations, frames), **IR after clang -O2**.
- **Fuzzers**: the syntax mutator and random soups, the compiler on
  mutated programs, the differential fuzzer, the resolver's (5).
- **Whole classes with no file in tests/compiler** when first sorted:
  DebuggerTests, GdbTests, HostingTests, HotReloadTests, PluginTests and
  ProfileGuidedTests have cases since (the last in `profile-tests.sb`);
  InterfaceCompileTests, LibrarySymbolsTests, LibrarySourceTests,
  LibraryTierTests and LineEditorTests have files under `compiler/tests/`;
  NativeModeTests and TestRunnerStopTests are dropped.

What was to be done after the deletion, each in its issue, and is:

1. **Port as Sable unit tests of the compiler** what tests a function of
   the compiler on values: the parsers and resolvers of the driver
   (Manifest, SableManifest, Toml, Semver, Resolver, Registry's index,
   UnitGraph, RuntimeProfile, SymbolNames, Target, Sysroot, MinimumOs),
   the verifier on SIL the port's `SilParser` reads, SyntaxFacts'
   predicates, LineIndex, and the data-flow API on the corpus
   (DataFlowCorpusTests). They are `@test` functions in files of the
   module they test, under `compiler/tests/<Layer>/`, run by `sable test
   compiler/src compiler/tests` from the root. Not in package mode: a
   package's tests see its library's public API alone, and compiler/ has
   no library (an executable whose 125 files are `module Main`), while
   `sable test <files>` builds the files named as one program, tests in
   any module seeing that module's internals (a probe package showed
   both). Tried with the C# Debug driver: `sable check compiler/src` is
   clean, `#embed` included, and `sable test compiler/src <a file of
   module Compiler.Syntax>` ran its `@test` of `ErrorCode.of` and passed,
   in 6.5 minutes on Windows (the whole compiler built for the tests,
   unoptimized). Not tried with the port. A job (or a selfhost-tests
   shard) of its own.
2. **Give the runner what the multi-step and file cases lack**, then
   move them as cases: `before:` (commands run first in the case's
   directory: `new`, `add`, a first build), `view: file <path>` (a file a
   command wrote) and `check: absent <path>`, and a stderr grep for
   output with addresses. The registry tests then run `sable registry
   serve` (the port has it) as a `before:` in the background, on
   loopback. Done in #687 with `steps`: `file`/`files` show what a
   command wrote or left, `start`, `send`, `signal`, `wait` and `end`
   drive a program in the background, and `sable dump ir --after-llvm`
   shows the IR after clang's passes, which item 5 no longer drops; the
   frame sizes of SlotLifetimesTests are read from the assembly clang
   writes of the optimized IR (a `$ clang` step), and the backtraces,
   with their addresses, through `stderr: grep -o`. The runner's own
   steps and views are cases of `tests/compiler/cli/runner-tests.sb`.
3. **Keep as cases, newly written** what guards the library's interface
   (AGENTS.md "The library's interface"): `LibrarySymbolsTests` and
   `LibrarySourceTests` as `cli/` cases of a build with
   `SABLE_LIBRARY_SYMBOLS=interface` against `source`;
   `BuildCacheTests.AWarmBuildParsesNoFileOfTheStandardLibrary` as a
   second build's `-v` output; `LibraryTierTests` as `sable check lib`
   (S3239). And `sable dump reparse` (the port's own, which the C# lacks)
   over tests/corpus in place of the C#'s incremental-reparse tests.
   Done in #691: `tests/compiler/cli/library-interface.sb` (`dump sil`
   with `SABLE_LIBRARY_SYMBOLS=interface`, and the runner's `agree-env:`
   for `source`), `library-tiers.sb` (S3239 of a core module's import),
   `tests/compiler/syntax/reparse.sb`; what only the API tells (the
   symbols made, a compilation against them, damaged symbols, the
   headers, the tiers' list and import chains, the named incremental
   edits) as `compiler/tests/Driver/LibrarySymbolsTests.sb` and
   `LibraryTierTests.sb`, `compiler/tests/Symbols/LibrarySourceTests.sb`
   and `compiler/tests/Syntax/IncrementalTests.sb`. The warm build's
   guard was already `build-cache-tests.sb`'s
   `a-warm-build-parses-no-file-of-the-standard-library`.
4. **Port the fuzzers as `@fuzz` targets** of the compiler (the mutator,
   the parser's round trip, the resolver), run by `sable fuzz` from
   fuzz.yml: with item 1's file mode, `sable fuzz compiler/src
   compiler/fuzz`. Done in #692: the targets are `compiler/fuzz/`, run
   nightly by fuzz.yml's compiler job; what they hold runs bounded as
   `DifferentialTests.sb` and `ResolverFuzzTests.sb` of
   `compiler/tests/Driver/`, `compiler/tests/SIL/CompilerFuzzTests.sb`, and
   `SyntaxMutatorTests.sb`, `FuzzSeedTests.sb` and `ParserSoupTests.sb` of
   `compiler/tests/Syntax/`.
5. **Drop**: timing and throughput (no test may depend on the clock),
   harness internals (the port's harness is tested by its output),
   interpreter and SABLE_STATS counters, red-node identity, the C# lint plugins and the visualizer (gone). The debugger
   tests (DebuggerTests, GdbTests) are not dropped: they become
   `requires: lldb` (or `gdb`) cases where what they check is a command's
   output (the test job installs lldb; `cli/gdb-scripts-tests.sb` is one
   already).

## The library inside the compiler

The compiler carries lib/, the runtime's C and the diagnostics' docs with
`#embed` (spec/SYNTAX.md §21.1; the C# driver carried them as .NET
resources, and implemented `#embed` so that the Sable compiler could be
built by it):

```sable
let library = #embed(directory: "../../lib", matching: "**/*.sb")     // [(path: String, text: String)]
let runtime = #embed(directory: "../../runtime", matching: "*.c")
```

What is embedded is string literals: the binder turns `#embed` into them, so
SIL, the interface and IR see constants, a library's interface carries them
in its SIL, and nothing is read at run time. A build is keyed by what each
file embeds as well as by its text (`EmbeddedFiles.Fingerprint`). A
program's bytes rather than text are `#embed("logo.png", bytes: true)` (#608;
no file the compiler carries needs them). Not yet: `#embed` in a file of the
standard library itself, which is no file on disk inside the compiler
(S3690).

## The baseline

`tools/selfhost/baseline.py` measures a compiler's wall time and peak memory:
`sable check` of five library modules, a program's SIL and IR at `-O0` and
`-O2` with the library known, a first build in an empty cache and the next,
a body edit and an interface edit in a 30-package workspace
(tools/incremental), and with `--lsp` the language server's latencies
(tools/lsp-bench.py, `--server` for any compiler's). By default it measures
the compiler's release build (`compiler/target/release/sable`, recorded as
`port-release`), and `--record` appends to
`benchmarks/selfhost/history.tsv`, where its rows are compared with the C#
one's of the same platform (`csharp-r2r`, the C# as it was released, up to
0.9.3, kept as the bar). The *Benchmarks* workflow's `compiler` job records
the compiler's on each run, and the C#'s where `history.tsv` has none for
the runner's platform (or on request, `-f csharp=true`): the last C#
release, which `tools/selfhost/csharp-release.txt` pins (`bootstrap.py
fetch --pin`), on a checkout of its own tag `v0.9.3` (`baseline.py
--tree`), since it cannot check today's library. Its rows, with that
tag's commit, are in the job's artifact, and are committed by hand.

### The port's release build (#666)

CI tests the port as `sable build --release` builds it in `compiler/` (-O3,
ThinLTO; `.github/actions/build-port`'s default profile): its dev build,
unoptimized and checked, took 3 to 8 times the C# driver's time on the
tests. Every job that runs the compiler (ci.yml's tests, the nightly
`compiler-tests.yml`, coverage, fuzz, the benchmarks) takes that build. The
dev build, which adds the checks (exclusivity, ARC, the SIL verifier after
every pass, `#if DEBUG`), was built beside it for the comparisons with the
C# (ci.yml's `selfhost-dev` and `selfhost-compare`) until the C# was
deleted; no job builds it now, and `build-port` builds it only when asked
(`profile: dev`). The shards were cut to match: `selfhost-tests` three on
Linux and Windows and six on macOS (from 8 to 10), `library-tests` four and
five (from 28 and 35), balanced by `tools/ci/compiler-test-weights.txt` and
`tools/ci/library-test-weights.txt`, which `tools/compiler-tests.py
--weigh` and `tools/library-tests.py --weigh` rewrite from the times a
run's shards upload.

Measured on Windows (24 cores, 32 GB, shared with other agents), each run
twice, the faster kept; the C# is its Release build (JIT, not ReadyToRun),
and each compiler had a cache of its own, empty at the start:

| Workload | C# Release | port, dev | port, release |
|---|---:|---:|---:|
| Building `compiler/` cold, `-j 2` (C# Release driver) | | 151 s, 10.0 GB | 227 s, 8.3 GB |
| `tools/library-tests.py` Sable.Text, Collections, Serialize (12 units) | 242 s | 842 s | 181 s |
| `tools/compiler-tests.py --jobs 6 --shard 1/8 tests/compiler/codegen` (203 cases) | 131 s | 259 s | 77 s |
| `sable check` in `compiler/` | 56 s | 318 s | 82 s |

The build's memory is the peak of the private bytes of its whole process
tree (the C# driver and the clangs on two units at once). The release
binary is 64 MB, the dev one 181 MB. So the release port is 3.4 to 4.7
times as fast as the dev one, and faster than the C# on the tests; only
`sable check` of `compiler/` (9.6 MB of source) is still slower, by half.
The release port gave the dev port's results on every workload (one lldb
case of the codegen slice failed once on the release port with lldb's own
`lldb-server exiting...` missing from its standard error, and passed on
the second run).

`baseline.py`'s rows for the release port (`port-release`) and the C#
(`csharp-r2r`) on Windows, measured one after the other on 2026-12-08, are
in `benchmarks/selfhost/history.tsv`: the release port took 0.6 to 0.9
times the C#'s time on every measure, and at most its memory (0.5 to 1.0
times). CI's *Benchmarks* `compiler` job measured both on its Windows
runner at ced8f965 (run 48133159014, the rows of that commit): the release
port took 0.65 to 0.96 times the C#'s time on every compile measure
(hello-cold 0.96, the rest at most 0.84) and less memory on all but
`check-Sable.Net.Http` (1,027 MB against 826 MB, 1.24 times). The
language server answers completion and hover as fast, and gives first
diagnostics sooner (679 ms against 734 ms), but `references` just after an
edit took 772 ms at p50 against 333 ms: two places where the port is not
yet "no slower, no bigger". On Linux and macOS that run measured the C#'s
compile rows (Linux: 1.2 to 1.4 times Windows') and then hung in
`tools/lsp-bench.py`, which waited without end for diagnostics; it now
gives up after five minutes, saying on what. No C# rows of theirs were
kept before the C# was deleted, and that job no longer builds the C#: it
now measures the C# release 0.9.3 on its tag where `history.tsv` has no
`csharp-r2r` rows for the runner's platform (above), so Linux's and
macOS's come from its next run, to be committed from its artifact. They
are of the library at v0.9.3, not of today's, which the C# cannot check:
of the same workloads, but not the same files as the port's rows.

Master's nightly *Benchmarks* run 48865028037 (2026-12-11) measured both on
its Linux (ubuntu-24.04, x86_64) and macOS (macos-15, arm64) runners: the
release port at 93233b2, the C# release 0.9.3 on its tag (6f059df). Its
rows are in `history.tsv`. Time and memory are the port's over the C#'s.
The `check-*` rows are of different libraries (today's for the port,
v0.9.3's for the C#, which is smaller), so they favor the C#; the
others are the same programs.

| Measure | Linux: C# | Linux: port | time | memory | macOS: C# | macOS: port | time | memory |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| `check-Sable.Core` | 2,092 ms, 226 MB | 1,263 ms, 204 MB | 0.60× | 0.90× | 1,959 ms, 255 MB | 1,513 ms, 200 MB | 0.77× | 0.78× |
| `check-Sable.Collections` | 3,151 ms, 301 MB | 1,543 ms, 246 MB | 0.49× | 0.82× | 2,915 ms, 316 MB | 1,708 ms, 242 MB | 0.59× | 0.77× |
| `check-Sable.Text` | 3,734 ms, 318 MB | 1,985 ms, 292 MB | 0.53× | 0.92× | 3,286 ms, 336 MB | 2,172 ms, 288 MB | 0.66× | 0.86× |
| `check-Sable.Serialize` | 12,191 ms, 646 MB | 5,503 ms, 675 MB | 0.45× | 1.04× | 9,582 ms, 652 MB | 6,839 ms, 672 MB | 0.71× | 1.03× |
| `check-Sable.Net.Http` | 19,717 ms, 836 MB | 10,036 ms, 1,100 MB | 0.51× | 1.32× | 16,366 ms, 846 MB | 13,573 ms, 1,095 MB | 0.83× | 1.29× |
| `sil-O0` | 4,543 ms, 376 MB | 1,792 ms, 300 MB | 0.39× | 0.80× | 3,051 ms, 374 MB | 2,461 ms, 297 MB | 0.81× | 0.79× |
| `ir-O0` | 4,439 ms, 386 MB | 1,965 ms, 312 MB | 0.44× | 0.81× | 2,965 ms, 384 MB | 2,619 ms, 312 MB | 0.88× | 0.81× |
| `sil-O2` | 5,837 ms, 348 MB | 2,248 ms, 303 MB | 0.39× | 0.87× | 4,007 ms, 378 MB | 2,785 ms, 301 MB | 0.70× | 0.80× |
| `ir-O2` | 5,828 ms, 362 MB | 2,440 ms, 315 MB | 0.42× | 0.87× | 4,419 ms, 350 MB | 2,709 ms, 315 MB | 0.61× | 0.90× |
| `hello-cold` | 8,662 ms, 299 MB | 8,298 ms, 218 MB | 0.96× | 0.73× | 5,523 ms, 297 MB | 7,299 ms, 213 MB | 1.32× | 0.72× |
| `hello-warm` | 2,267 ms, 240 MB | 1,574 ms, 191 MB | 0.69× | 0.80× | 1,432 ms, 268 MB | 1,614 ms, 185 MB | 1.13× | 0.69× |
| `incremental-body` | 2,507 ms, 351 MB | 1,579 ms, 206 MB | 0.63× | 0.59× | 1,630 ms, 364 MB | 1,787 ms, 200 MB | 1.10× | 0.55× |
| `incremental-api` | 3,231 ms, 368 MB | 1,597 ms, 207 MB | 0.49× | 0.56× | 2,468 ms, 386 MB | 1,600 ms, 200 MB | 0.65× | 0.52× |
| `lsp-all-p50` | 3 ms | 4 ms | 1.33× | — | 5 ms | 6 ms | 1.20× | — |
| `lsp-all-p95` | 6 ms | 7 ms | 1.17× | — | 12 ms | 38 ms | 3.17× | — |
| `lsp-hover-p50` | 1 ms | 2 ms | 2.00× | — | 2 ms | 1 ms | 0.50× | — |
| `lsp-hover-p95` | 12 ms | 2 ms | 0.17× | — | 15 ms | 5 ms | 0.33× | — |
| `lsp-references-p50` | 698 ms | 852 ms | 1.22× | — | 594 ms | 688 ms | 1.16× | — |
| `lsp-references-p95` | 734 ms | 873 ms | 1.19× | — | 1,191 ms | 799 ms | 0.67× | — |
| `lsp-first-diagnostics` | 1,206 ms | 907 ms | 0.75× | — | 1,137 ms | 1,470 ms | 1.29× | — |

Where the port is still not "no slower, no bigger" off Windows: the peak
memory of `check-Sable.Net.Http` (1.3 times on both, as on Windows) and
`check-Sable.Serialize` (1.04 and 1.03 times), `lsp-references` at p50
(1.2 times on both), and on macOS `hello-cold`, `hello-warm`,
`incremental-body` (1.10 to 1.32 times), `lsp-first-diagnostics` (1.29
times) and `lsp-all` at p95 (38 ms against 12 ms). The LSP rows of a few
milliseconds are within a runner's noise. The others are #703's.

### `check-Sable.Net.Http` and references after an edit (#703)

The two measures above the C#'s, and what each was (Windows, 24 cores,
shared with other agents; master's release build and this one's, run one
after the other with the same tool):

| Measure | master | after | C# (CI) |
|---|---:|---:|---:|
| `check-Sable.Net.Http` (baseline.py, best of 3) | 977 MB | 769 MB | 826 MB |
| the same, the library not yet known to check | 979 MB | 888 MB | |
| `check-Sable.Serialize` | 567 MB | 513 MB | |
| references just after an edit, p50 (lsp-bench, 60 files) | 668 ms | 74 ms | 333 ms |
| the same, p95 | 779 ms | 78 ms | 432 ms |

- **References waited for a compilation.** An analysis answers references
  and rename after an edit inside a body (BodyEdits) unless generators ran
  for its package, and `Analysis.generated` said they had wherever a
  generator could have run: the loose files always have the library's to
  run, so every such request waited for a new compilation and bound every
  file again. It now says whether they ran (`GeneratedTrees.ran`): the
  loose files' only when one imports a module with generators
  (`LibraryGenerators.runsFor`). The search then walked every token of
  every file of the workspace (about 4.6 ms a file); a whole file's is now
  walked only around the places its text has the name
  (`SemanticModel.findReferences`), about 1 ms a file.
- **Memory**, phase by phase for Net.Http (the process's resident set,
  `MemoryStatistics`): parsing the 19 modules' 9.2 MB of source made 350 MB
  of green tree, 1.5 million GreenNodes; declaring them 240 MB more, most
  of it the red tree of every body, which `checkAttributes` made by walking
  every node of each file for its attributes (1.3 million RedNodes, 0.75
  million `OnceSlots`), kept by the tree; binding the bodies 100 MB; and
  lowering the whole library for the SIL checks 210 MB more at the peak
  (2 million SIL objects, which the roots' fixed points need all at once).
  Three changes: the lexer makes one green token of each that recurs in a
  file, of a kind, text, flag and shared trivia, without a value
  (`Lexer.shareTokens`, as Roslyn does; 90 MB); the attributes are found on
  the green tree, only the way to each made red
  (`Compilation.attributeNodes`; 160 MB, until the bodies are bound); and
  a `sable check` that bound and lowered the library whole with nothing to
  say records it as a build does (`LibraryCheck.passed`), so the next binds
  none of its bodies and lowers only what the program reaches (888 MB down
  to 769 MB, and faster). baseline.py's best of three is such a next run.
- What is left: the first check of a module with the library (888 MB), the
  green tree's children arrays (1 million), and SIL's operand arrays (half
  a million) at the peak.

The *Benchmarks* `compiler` job now holds the port to the C#
(`baseline.py --hold`, after both are measured): the newest `port-release`
row of each measure, made of the commit checked out, against the newest
`csharp-r2r` row of the same platform; a measure of the C#'s that the commit
has no row of, slower by more than 20% and 10 ms, or bigger by more than 10% and
16 MB, fails the job (`--tolerance`, `--memory-tolerance`); a platform with
no C# rows passes, saying so. The table is in the job's summary.

A `check-<Module>` is held for each line it reads (#6510): the C#'s
rows are of v0.9.3's, and Sable.Core has half as many lines again since. Each
row says how many lines its module, those it imports, one through another, and
Sable.Core had, and the C#'s time is taken as many times over as there are
more now. A module's own lines alone do not say what its check costs:
Sable.Serialize has a fifth of those it had, as its formats are modules of
their own now, and reads 174,617 where it read 127,961; held for its own, it was
over the bar four times on every platform with a check that had become faster. It is so that the time goes: this compiler
checked v0.9.3's Sable.Core, 29,529 lines, in 853 ms on the Windows runner and
c014b5544's, 42,287, in 1,212. The slack is what it was, so a compiler that
takes longer over a line still fails. Memory is not held by the line, as most
of it does not grow with the module.

Not measured: Linux and macOS; the CI runners (the numbers above are this
machine's, about 5% below the runner's for this measure before).

### A first build of one file, and `check-Sable.Core` (#703)

What the *Benchmarks* job held above the C#'s on Windows (24 Dec 2026).
`hello-cold` was measured on the compiler alone, and is what a user's
first `sable build hello.sb` takes with a release, which carries a cache
beside the compiler; but the release's cache was of no use to it:

- a file built by itself is linked with the runtime compiled for it
  (`-O2`, joined whole), which `sable cache warm` did not make, so clang
  compiled the runtime (over 4 s);
- the record that the library checks cleanly, and its symbols, were looked
  for in `$SABLE_HOME/cache` only, so every body of the library was bound
  and lowered (about 1 s).

`sable cache warm --output` makes all three now (`IncrementalBuild.warmChecked`),
and they are read from the release's cache too (`LibraryCheck.kept`). The
job measures the compiler packaged as a release is, as the C#'s rows were.
Three rounds in turn of `baseline.py --runs 3`, both compilers packaged as a
release is, medians and the greatest peak; this machine was loaded by other
agents' builds, and the C#'s rows are the CI runner's, so a difference from
those of a few tenths says nothing:

| | before, ms | after, ms | the C#'s, ms | before, MB | after, MB | the C#'s, MB |
|---|---:|---:|---:|---:|---:|---:|
| hello-cold | 5,396 | 1,131 | 4,293 | 186 | 141 | 263 |
| hello-warm | 1,007 | 947 | 1,354 | 141 | 141 | 222 |
| check-Sable.Core | 1,473 | 1,316 | 1,161 | 172 | 175 | 205 |
| check-Sable.Collections | 728 | 712 | 1,748 | 157 | 157 | 289 |
| check-Sable.Text | 2,151 | 2,261 | 2,090 | 247 | 248 | 288 |
| check-Sable.Net.Http | 6,737 | 6,835 | 11,716 | 773 | 772 | 826 |
| sil-O0 | 1,525 | 1,460 | 2,431 | 168 | 168 | 353 |
| ir-O2 | 2,178 | 2,105 | 2,945 | 177 | 173 | 347 |

Memory is below the C#'s in every measure. In time `check-Sable.Core` is
not, nor `check-Sable.Text` on this machine. `sable check` of a directory
reads and parses its files several at a time now, and a file's header is read
a line at a time, not after splitting the whole file into lines. The C#'s row
is of v0.9.3's Sable.Core, which has 1.13 MB of source; today's has 1.50 MB,
a third more. Its profile is flat: no function takes more than a few percent.

Not measured: Linux and macOS, where the job passes; the CI runners.

### Where a release build of `compiler/` spends its time (#703)

`sable build --timings` breaks a build into phases, each in wall and
processor time (this process's; on Windows not its clangs', which the
system does not report to it), every SIL pass a phase of its own
(`pass: <name>`, summed over the units; `pass: verify` is the verifier the
passes end with), then the most memory the build held. `passes` is the sum
of the `pass:` rows; `bind` holds `bind: declare` and `bind: signatures`.

Measured on Windows (24 cores, shared with seven other agents' builds and
tests, so the wall times move by 10–30% between runs) on 9 Dec 2026:
`sable -j 2 build --release --timings` in a copy of `compiler/` at 0391f861
with this change, each cold build with an empty `SABLE_HOME` and no
`target/`, the warm one the same command just after it. "Tree" is the
processor time of the build and every process it started, clang and lld
among them, and "peak commit" the most memory the whole tree had committed
(both from a Windows job object); "own" is the compiler's process alone.

| Builder | cold: wall | own CPU | tree CPU | own peak | peak commit | warm: wall | own CPU | peak |
|---|---:|---:|---:|---:|---:|---:|---:|---:|
| 0.10.0 (released) | 911 s | 403 s | 1,249 s | 3,515 MB | 7,305 MB | 47 s | 4.3 s | 752 MB |
| 0391f861 (baseline) | 685 s | 369 s | 1,130 s | 3,734 MB | 7,280 MB | 28 s | 4.0 s | 762 MB |
| 0391f861 + `--timings` phases, run 1 | 885 s | 425 s | 1,292 s | 2,885 MB | 7,257 MB | 38 s | 4.4 s | 733 MB |
| the same, run 2 | 772 s | 411 s | 1,215 s | 3,201 MB | 7,337 MB | 28 s | 3.3 s | 733 MB |

The builders do the same work (8 units compiled, 567 MB of IR); the
spread between them is the machine's load, not the compiler: the own CPU
of every cold build is 370–425 s, and the rest of the tree's 760–870 s is
clang's and lld's. A build of `compiler/` is a third the compiler's work
and two thirds LLVM's.

The cold build by phase (the instrumented build; seconds of wall time, run
1 / run 2, and the share of run 2's 771 s):

| Phase | Time | Share | What it is |
|---|---:|---:|---|
| generate | 16.6 / 21.6 s | 2.8% | the package's generators, run on its 386 files (PackageGenerators) |
| fingerprint, parse, interface, unit graph | 3.5 / 3.1 s | 0.4% | reading and hashing the files, parsing them, writing each unit's `.sbi` |
| bind | 15.1 / 18.6 s | 2.4% | declaring (0.9–1.1 s), signatures (0.5 s), checking every unit's bodies |
| sil | 38.5 / 36.5 s | 4.7% | lowering each unit to SIL (SilGen.lowerUnit) |
| verify | 12.1 / 12.3 s | 1.6% | the verifier on each unit as lowered, before the passes |
| passes | 295.3 / 289.4 s | 37.6% | the `-O3` SIL passes on the 8 units, on one thread (below) |
| emit | 66.8 / 65.3 s | 8.5% | LLVM IR as text, 567 MB of it (LlvmEmitter) |
| clang (units, summed) | 238.0 / 202.6 s | 26.3% | clang on each unit's IR to ThinLTO bitcode, two at a time (`-j 2`) |
| clang (wait) | 4.8 / 2.9 s | 0.4% | the runtime's archive |
| link | 160.8 / 109.9 s | 14.3% | lld-link: the ThinLTO backend over every unit, and the link |

The phases add up to 99% of the build; in-process phases took as much
processor time as wall time (one thread), but for `sil`, `bind` and the
generators, which waited a little on the machine.

The SIL passes, the heaviest 15 (both runs; a pass the list runs twice is
summed):

| Pass | Time | Pass | Time |
|---|---:|---|---:|
| simplify (twice) | 53.8 / 50.7 s | promote-to-stack | 17.8 / 16.5 s |
| forward-copies (twice) | 25.5 / 29.4 s | verify (after the passes) | 16.8 / 16.7 s |
| version-loops | 26.5 / 29.1 s | inline | 10.3 / 9.9 s |
| promote-slots | 27.6 / 27.3 s | take-payloads | 8.3 / 9.3 s |
| specialize-closures | 27.6 / 24.9 s | borrow-lets | 8.2 / 7.7 s |
| borrow-loads (twice) | 21.3 / 21.1 s | borrow-held | 6.5 / 7.6 s |
| | | borrow-walks, canonical-loops, borrow-fields | 5–8 s each |

The other seventeen took under 5 s each, 22 s together. The verifier, before
and after the passes, is 29 s (3.8%) of a release build.

A warm build with nothing changed (`fresh, 0 unit(s) compiled, 8 reused`)
took 3.3–4.4 s of processor time: the generators 1.2–1.9 s of it (run again
though their files are kept), hashing the files 0.3–0.6 s. Its wall time
was 28–47 s with the machine loaded and 3.7–7.2 s when it was not, and it
peaked at 733–762 MB, which a build that compiles nothing should not need.

One file (`examples/09-todo-api.sb`, the same binary): at `-O2`, compiled
whole, 145 s: compile 48 s (`bind: check` 6.6, `sil` 12.7, passes 25.5 of
which simplify 6.5), emit 11 s, clang 85 s (one clang, the whole program
and the library). At `-O0` the standard library's unit (`-Os`, 200 MB of
IR) is built once into the cache: its passes took 73 s, simplify 33 s of
them (45%), emit 29 s and clang 139 s.

#### The three hot spots

1. **The SIL passes, 34–38% of the build, on one thread.** Every unit is
   lowered, verified, optimized and emitted in turn in one loop
   (compiler/src/Driver/Build/IncrementalBuild.sb:1218, `lower` at :1230):
   sil + verify + passes + emit are 404–413 s on one core while 23 more wait.
   Within them Simplify is the heaviest pass, and in an `-Os` library unit
   nearly half: its loop (compiler/src/SIL/Simplify.sb:55–68) runs all
   thirteen of its rewrites over a function again after any one of them
   changed it, and `directCalls` and `directWitnesses` build the
   function's uses and dominators again on each run (Simplify.sb:84, 95,
   147, 157). *Ideas:* lower and optimize the units on `-j` threads, as
   their bodies are independent once bound (the library units first, whose
   interfaces the rest read); and make Simplify a worklist that runs again
   only the rewrites the last change can enable, and skips a function no
   pass has changed since its last run.
2. **clang on the units, 26–27%, never overlapping the compiler.** The
   standard library's unit was compiled to its archive inside the lowering
   loop, before the next unit started, and the workspace's units only after
   all of them were lowered, in lock-step batches of `-j` that waited for
   the slowest of each. *Done:* each unit's IR goes to clang as soon as it
   is emitted, on a thread of its own, at most `-j` at once (`CodegenPool`,
   compiler/src/Driver/Build/CodegenPool.sb), while the next unit is lowered;
   the build waits only for the clangs still running when the last unit is
   emitted, and each unit's IR is freed once its clang is done. What each
   gave is read in the order the units were handed over, and the link's
   inputs are in the units' order, so the program is the same bytes (a
   build of `compiler/` by the builder before and after the change, in two
   places, gave the same `sable.exe` and PDB). `clang (units, summed)` is
   now the time the clangs took on their threads, beside the other phases,
   and `clang (units, waited for)` the time the build stood waiting for
   them. With no pool of workers (`SABLE_WORKERS=0`) a library unit's
   clang and archive are run in turn on the build's thread, since the
   archiver is run in a task that only that thread could run.

   Measured as above (`-j 2`, cold, an empty `SABLE_HOME`), the build
   before and after the change run at once, each in a copy of the
   repository, twice; the second pair ran with the machine at 100%:

   | Builder | wall | own CPU | tree CPU | own peak | peak commit |
   |---|---:|---:|---:|---:|---:|
   | before, run 1 | 695 s | 357 s | 1,144 s | 2,627 MB | 7,272 MB |
   | after, run 1 | 499 s | 353 s | 1,072 s | 3,664 MB | 7,358 MB |
   | before, run 2 | 1,389 s | 476 s | 1,301 s | 2,851 MB | 7,232 MB |
   | after, run 2 | 1,134 s | 461 s | 1,303 s | 2,853 MB | 7,012 MB |

   The build waited 15 s (run 1) and 21 s (run 2) for the units' clangs,
   where it waited 199 s and 293 s before. The compiler's own peak moves
   by a gigabyte between runs of the same build (the table above); a clang
   running while the next unit is lowered holds up to three copies of its
   unit's IR (as given, for the target, as written), which the build did
   not hold beside a unit's lowering before.
3. **The ThinLTO link, 14–19%.** lld-link runs the LTO backend over every
   unit's bitcode, `-O3` again, in one process
   (compiler/src/CodeGen/NativeObjects.sb:178, its cache at :192 helps only
   a later build). Its input is 567 MB of IR, which each of the units
   inflates by specializing again the generics it uses that another unit
   has specialized too (about 14% more IR than one unit, #703's lead; the
   units were cut at 2 MB of source, and are at 1 MB since #927).
   *Idea:* emit each specialization in one unit, `linkonce_odr`, and
   declare it in the others, so that neither clang nor the link compiles it
   twice; and check how many threads the backend takes (lld-link's
   `/opt:lldltojobs`; the tree's processor time suggests about four on
   average, from what clang's two at a time leave).

Smaller: the pre-pass verifier (IncrementalBuild.sb:1648) is 12 s of a
release build, which the verifier after the passes would also catch,
naming no pass; and the generators take 17–22 s of a cold build and 1–2 s
of a warm one that keeps their files.

#### The passes' own hot spots (11 Dec 2026)

A sampling profile of a release build of `compiler/` at ffbb5d5e (a
sampler suspending the main thread every 20 ms and walking its stack with
dbghelp, on a `release(debug: true)` build, symbolized with
`llvm-symbolizer`) put 18% of the compiler's own samples under
`Uses.init`, the table of each value's users that forward-copies,
specialize-closures, borrow-fields, take-payloads and others make again
and again, half of it in making a set for every instruction; 7% in
`SilBlock.successors`, an array made each time a pass asked whether one
block branches to another; and 6% in borrow-fields' summary, which went
over every function of a unit until a turn changed nothing. Four fixes:
`Uses` finds an operand used twice among the few before it; specialize-
closures makes a function's tracers (each one a `Uses`) once for all its
calls, not twice for each call; `SilBlock.branchesTo(_:)` reads the
terminator; and the summary is a worklist.

`sable -j 4 build --release --timings` of a copy of `compiler/` at
ffbb5d5e, cold, by the release build of ffbb5d5e and by that of these
changes, run at the same time on a machine at full load, two rounds;
processor time, round 1 / round 2:

| | before | after |
|---|---:|---:|
| pass: specialize-closures | 32.7 / 27.6 s | 4.1 / 3.6 s |
| pass: forward-copies | 34.3 / 26.2 s | 21.5 / 19.9 s |
| pass: reuse-memory | 16.8 / 15.8 s | 8.1 / 6.8 s |
| pass: take-payloads | 13.2 / 10.0 s | 7.8 / 6.6 s |
| pass: borrow-fields | 6.2 / 5.3 s | 4.0 / 3.3 s |
| passes | 336 / 281 s | 247 / 209 s |
| the build (wall) | 895 / 617 s | 760 / 500 s |

The four builds gave the same `sable.exe` and PDB, byte for byte. Peak
memory moved between runs of the same builder by more than between the
builders (2.6–3.4 GB before, 2.8–3.8 GB after) and is not compared. What
is left at the top: simplify, version-loops, promote-slots (25–30 s each),
forward-copies (it makes `Uses` again after every change), emit (60–70 s),
and the dominators the passes work out afresh (`SilVerifier.dominators`,
3% of the samples, from twenty places).

Not measured: Linux and macOS; peak memory phase by phase (only the
build's peak); clang's and lld's processor time phase by phase (Windows
does not report a child's time to its parent; the tree's total is from the
job object); the time before the build's clock starts (loading the
workspace) and after it stops, which the warm builds' wall time, 2–3 times
their `Finished` time, suggests is not nothing on a loaded machine.

### Where `sable check` of `compiler/` spends its time (#706)

`sable check --timings` writes the table `sable build --timings` does, for
each target the check reads (PackageCheck.sb, PipelineCheck.sb): `generate`
(the package's generators), `read` (its files), `library source`, `parse`,
`bind: declare`, `library checked` (whether the library's bodies need
binding, LibraryCheck), `bind: signatures`, `bind: bodies`, `sil checks`
(SilGen.check: lowering for the moves, accesses and roots), `constants`,
`warnings`, `lints` (and each lint as `lint: <name>`), `result cache` and
`output`. The checks each body is given are timed apart from binding it,
through Compilation.phaseSink: `bind: flow` (the control-flow graph and
unreachable code), `bind: definite assignment`, `bind: escapes` (the
escape, scope and cycle checks) and `bind: exits` (the reachability that
binding an `if`, a `guard`, a `match` and a closure asks);
`bind: bodies` is what is left of binding.

Measured on Windows (24 cores, 32 GB, at 86% load from other agents' builds
and tests, 4 GB free), 9 Dec 2026: the release port of 0391f861 + 39 with
`--timings` added ("before") and with the fixes below ("after"), `sable
check --timings` in a copy of `compiler/` at 9158273b (385 files, 9.6 MB)
with `SABLE_LIBRARY_SOURCE` its copy of the repository, `target/check`
removed before each run (else the result cache answers). "Cold" is an
empty `SABLE_HOME`, "warm" the same `SABLE_HOME` just after. Each was run
twice, interleaved; seconds of processor time, run 1 / run 2:

| Phase | before, cold | after, cold | before, warm | after, warm |
|---|---:|---:|---:|---:|
| generate | 31.1 / 20.7 | 23.0 / 19.8 | 1.3 / 1.3 | 1.4 / 1.4 |
| read | 2.7 / 2.7 | 2.8 / 2.8 | 2.7 / 2.5 | 3.0 / 2.5 |
| parse | 0.0 / 0.0 | 0.0 / 0.0 | 3.0 / 1.3 | 2.9 / 3.0 |
| bind: declare | 3.8 / 2.9 | 3.2 / 2.9 | 3.5 / 2.8 | 3.5 / 2.6 |
| library checked | 0.8 / 0.8 | 1.1 / 1.0 | 0.7 / 0.8 | 0.8 / 0.7 |
| bind: signatures | 1.2 / 1.1 | 1.2 / 1.1 | 1.1 / 1.1 | 1.0 / 1.0 |
| bind: flow, definite assignment, escapes, exits | 2.6 / 2.8 | 2.2 / 2.5 | 2.6 / 2.5 | 2.5 / 2.3 |
| bind: bodies | 29.1 / 29.3 | 25.0 / 24.1 | 27.8 / 28.9 | 25.3 / 21.3 |
| sil checks | 62.3 / 65.1 | 51.1 / 51.1 | 62.0 / 64.6 | 53.0 / 41.6 |
| lints | 33.1 / 36.7 | 5.7 / 5.9 | 33.7 / 35.7 | 6.7 / 5.4 |
| constants, warnings, output, resolve, cache | < 0.1 | < 0.1 | < 0.1 | < 0.1 |
| **the process** (wall) | 172 / 166 (194 / 205) | 120 / 115 (124 / 134) | 143 / 145 (163 / 162) | 104 / 84 (138 / 83) |

The diagnostics of every run, and of `sable check lib`, were byte for byte
those of the release port without `--timings` (47 warnings in `compiler/`,
none in `lib`). A cold check differs from a warm one in `generate` alone:
it compiles the generators the package can see, which a warm one finds in
`SABLE_HOME`; `parse` is the library's files, parsed in parallel (its
processor time is more than its wall time), which in a cold check the
generators have already parsed.

Threads: but for `parse`, every phase took as much processor time as wall
time, less where the machine made it wait: a check binds and lowers on one
thread, as the C#'s did (its GetAllDiagnosticsByFile was serial too).

Where the time went before, by a sampling profile of a warm check (the
Visual Studio collector, `VSDiagnostics start /attach`, 1 kHz, no
elevation needed, on a `release(debug: true)` build of the same source,
symbolized with `llvm-symbolizer` against its PDB; 153,000 samples):

1. **The `unused_import` lint, 20%.** `UnusedImportLint.namesFrom` walked
   every member of every type of every module, asking each for the file
   scope of its declaration (a walk to the root of its tree,
   Compilation.treeOf), once for each import of each file. The names a
   module gives are now worked out once per run of the lints
   (`ImportNames`): the lints went from 33–37 s to 5–7 s.
2. **Walking every node of every file, 8%.** `SilGen.declarations`, with
   no unit's gathered declarations, walked a file's nodes each time it was
   asked: twice in `lowerAll`, once each for the builtins and the globals,
   and as often again in the constants' generator. A file is now walked
   once, its declarations kept and shared with the constants' generator
   (`DeclarationWalks`).
3. **`Conversions.supertypes`, 3%.** It compared each type it reached with
   every type visited (`NamedTypeSymbol.equals`); it now compares it only
   with those of its definition.

What is left is the work itself, spread thin: lowering and its checks
(the root checker 8% of the samples, the move checker, `FunctionLowering`),
binding (overload resolution, member lookup), deallocation
(`sable_release_last`, 7%), and smaller walks of every node
(`checkAttributes` in declaring, the declaration statements and test
functions each file's model looks for, `reachesIntoLibrary`), each 1–2%.
`FunctionLowering.locate` finds a node's file by walking to its root for
each statement and call (Compilation.treeOf, 1%); `Generators.yields` walks
each body twice, once for its own binding and once for the calls to it
(1%).

A second profile (10 Dec 2026; a sampler suspending the main thread every
20 ms and walking its stack with dbghelp, on a `release(debug: true)` build)
had `sil checks` at about half of a warm check, the root checker a quarter
of that. Three more fixes, each small: the root checker's four fixed points
work a function out again only once an entry it reads (one of a function
it names) has changed, not every function on every turn
(`FixedPointTurns`); `templateTables` works out the protocols asked about
once for all the runtime instances, not once for each; and `locate` takes
where a node starts without where it ends (a walk to its last token). A
walk of the nodes alone also no longer makes each token it passes over
(SyntaxWalk). Six interleaved pairs of warm checks, at the same time, on a
loaded machine: `sil checks` 55.7–66.9 s before, 52.4–59.3 s after, 2.2 to
7.6 s less in each pair, about 5%; the diagnostics the same.

The lints `unused_internal` and `redundant_types` (S3315, S3340), added
since, took the lints back up: a warm check of `compiler/` at ffbb5d5e
spent 59.5 s of processor time in the lints, 41.4 s of it in
`unused_internal` (medians of three runs, 11 Dec 2026, a machine at full
load). Two quadratic walks were most of it: each place a name is written
was appended as `places[name]!.append(…)`, which copies the list each
time (a dictionary's optional subscript reads the value out and sets it
back), and `localDeclaredBy` went through every bound node of a file for
each token it was asked about. The places are now appended with
`[name, default: []]`, in the table, and the locals indexed by their name
token once per file. After: `unused_internal` 26.3 s, the lints 44.8 s,
the diagnostics the same bytes. `redundant_types` is 10–11 s of it.

A third profile (12 Dec 2026, the sampler again, on a debug build of
8257184d) still had `unused_internal` at 17% of the samples, most of it
in `NameUses.of`. `index.places[name, default: []].append(NamePlace(…))`
copies the list each time as well: an argument with a call in it may reach
the table, so the subscript's `modify` is not used and the list is read out
and set back (FunctionLowering.modifies). With the place made first and
passed as a local, the list is appended where it is. `sil checks` now also
times its parts: `sil: moves` (the move checker, each function as it is
lowered), `sil: root summaries` (the root checker's four fixed points) and
`sil: roots` (its checks of each function). The last reads only the module
and the summaries, so it runs on `-j` threads, each function's diagnostics
into a bag of its own, added in the module's order: the same diagnostics, in
the same order, for any `-j` (`tests/compiler/packages/check-jobs-tests.sb`).
Warm checks of `compiler/` at 8257184d, the machine at full load, release
builds of 8257184d ("before") and of the change ("after"), interleaved;
seconds:

| Phase | before (2 runs) | after (3 runs) | after, `-j 1` |
|---|---:|---:|---:|
| bind: bodies | 32.2 / 33.7 | 35.9 / 26.6 / 24.1 | 26.8 |
| sil: moves | | 2.4 / 1.8 / 1.7 | 2.0 |
| sil: root summaries | | 3.8 / 2.7 / 2.5 | 2.7 |
| sil: roots (wall) | | 4.7 / 4.1 / 3.9 | 16.4 |
| sil: roots (processor) | | 47.1 / 47.5 / 49.0 | 16.3 |
| sil checks (wall) | 66.4 / 61.1 | 55.9 / 41.1 / 38.2 | 55.6 |
| lint: unused_internal | 39.2 / 17.5 | 2.7 / 2.0 / 1.7 | 1.9 |
| lints | 68.3 / 31.5 | 20.0 / 13.6 / 12.1 | 13.1 |
| peak memory (MB) | 3594 / 3986 | 3973 / 3995 / 3994 | 3986 |
| **the process** (wall) | 191 / 142 | 131 / 96 / 89 | 110 |

The diagnostics (85 warnings) were the same bytes in every run. The roots'
threads take three times the processor time one thread does: once the
module is shared, every count of its objects is atomic, and the types the
threads all reach are counted from all of them at once. Their wall time is a
quarter of one thread's.

So a check of `compiler/` takes about two thirds of the processor time it
did cold, and three fifths warm. Against the C#'s 56 s (#666's table, the
C# now deleted, so not measured again here): at the 0.69 of the cold
runs, #666's 82 s would be about 57 s, which is an estimate, from a machine
under a different load, not a measurement.

What would make it faster still, and was not done:

- **Binding files' bodies on `-j` threads.** The binder's state is not
  safe to share: the compilation's tables (`semanticModels`,
  `symbolsBySyntax`, the derived and inherited bodies, the generators'
  tables, `equivalences`) are plain dictionaries filled as bodies bind;
  binding writes into the symbols it reads (`isGeneratorKnown`,
  `hiddenResultType`, a function's thrown type, a type's members by name)
  and binds signatures lazily (TypeBinder); and lowering asks the semantic
  models for bodies it has not bound. It would need those made eager before
  the bodies (signatures, members, derived and inherited bodies), the rest
  locked or kept per thread, and each file's diagnostics gathered in the
  files' order, as now. Lowering for the checks has the same obstacle in
  SilGen's tables; only the root checks that follow it run on threads.
- **The generators of a cold check** (20–31 s): compiled anew in each
  `SABLE_HOME`, as a build's are.

Not measured: Linux and macOS; a quiet machine (the runs moved by 20–40%
between one another); the C# compiler, deleted.

### Against the C#'s figure (#861)

What #706 left, timed in more parts (12 Dec 2026, warm checks of a copy of
`compiler/` at b88e52f0 with its own copy of the repository, the machine at
94–100% load from other agents' builds; processor seconds unless said):
`bind: bodies` 38–46; `sil checks` 93–106, of which `sil: roots` 41–45
(5.5 wall on `-j` threads, 23 on one: the shared module's counts are
atomic), computing the constants 11–16, lowering the functions 23, lowering
the instances and what they reach 13; `lints` 19–22, of which
`redundant_types` 9–11. A sampling profile of a release build names only
the PDB's public functions, too few to say more; these parts were timed by
`phaseStart`/`phaseEnd` put in for the purpose and taken out.

Three things were cheap:

- **`redundant_types` parsed the whole file for each attempt** (721 in a
  check of `compiler/`, 3.3 s): the deletions are now one change of the
  text, from the first to the end of the last, parsed from the file's own
  parse (`ParsedFile.withChange`), which gives the tree a full parse does;
  1.8 s. A speculative model no longer checks the file's `@test` functions
  and binds their arguments again for each attempt.
- **`unused_import` walked up from each token of the file** to see whether
  it was in an import line; those lines are the unit's own, before its
  members, and their tokens are now skipped by place: 2.5–2.9 s to 1.6–1.8.
- **Computing the constants went through every instruction of every lowered
  function for each constant** (`lowerDemanded`), to find what they call:
  each function is gone through once now (`Evaluation.scanned`), 5 s less.

Three interleaved pairs of warm checks, the machine at full load (seconds;
processor seconds for the phases; "after, `-j 1`" one run):

| Phase | before | after | after, `-j 1` |
|---|---:|---:|---:|
| bind: bodies | 38.6 / 38.5 / 37.7 | 36.6 / 38.2 / 39.8 | 38.2 |
| sil checks | 97.5 / 101.0 / 100.1 | 92.9 / 96.1 / 97.0 | 73.3 |
| lint: unused_import | 2.8 / 2.4 / 2.5 | 1.6 / 1.7 / 1.8 | 1.8 |
| lint: redundant_types | 10.3 / 9.5 / 9.2 | 7.6 / 8.5 / 8.6 | 8.4 |
| lints | 21.6 / 19.3 / 18.7 | 15.8 / 17.5 / 18.0 | 17.6 |
| peak memory (MB) | 3603 / 3933 / 3991 | 3730 / 3266 / 3716 | 3586 |
| **the process** (wall) | 170 / 145 / 139 | 143 / 136 / 140 | 150 |

The diagnostics (85 warnings) were the same bytes in every run, `-j 1`'s
too.

What is left is binding the bodies (about 38 s) and lowering for the
checks (about 35 s, the roots aside), each on one thread, and the
constants:

- **The constants are computed three times** in a check of `compiler/`,
  once for each target's compilation, and each time the first constant
  computed lowers every method of every class lowering has met (388 of
  them, through the globals' types): about 11,000 functions, 4–5 s, for
  `bTreeMostKeys = 2 * bTreeDegree - 1` in Sable.Collections. That every
  method of a class is lowered with it is by design (#512: its vtable may
  call any); lowering only the methods of the classes the lowered code
  makes, and their superclasses, would make it a fraction, but changes
  what compile-time evaluation can reach, and is left to an issue of its
  own.
- **Binding in parallel and lowering in parallel** need the binder's and
  SilGen's shared state made safe first, as #706 found: the compilation's
  tables, the symbols' lazily worked-out state (members by name, a
  function's return and thrown types, `isGeneratorKnown`, associated types,
  constraints and default types, attributes: some forty fields that a body
  being bound fills in, each read by every other) and, in lowering, the
  153 members of SilGen that FunctionLowering reaches (names, lowered
  types, the instances asked for, thunks, closures, the module). Not one of
  them may be written from two threads, and the runtime has no check that
  would say so; filling them all before the bodies, or keeping them per
  thread and merging them in the files' order, is a change to most of the
  binder and of SilGen, not done here. Until then the check stays above
  the C#'s 56 s on this machine.

**The constants since #880.** Evaluation now lowers a method reached only
through a vtable once the code it lowered both makes the class and calls
the slot, and the deinit with the class; and `sable check` of a package
keeps what each compilation computes for the next where the files the
constant's module sees, their text and options, and the extensions of their
types from elsewhere are the same (docs/04, "Compile-time evaluation, as
implemented"). `--timings` times it as `sil: constants`, a part of `sil
checks`. Counted in a check of `compiler/`: the compilations that compute
constants lower 25, 311, 278 and 334 functions, against about 11,000 each
before; the binary's compilation takes 30 of its 40 constants from the
library target's, the tests' none (Sable.Testing extends Sable.Core's
types, which keeps them apart).

Three interleaved pairs of warm checks (12 Dec 2026, a copy of the
repository at a69096b0, `target/check` removed before each, the machine
loaded by other agents' builds and tests; processor seconds but the
process's wall):

| Phase | before | after |
|---|---:|---:|
| sil: constants | 9.2 / 8.0 / 11.1 | 3.8 / 3.8 / 5.7 |
| sil checks | 88.6 / 85.3 / 93.6 | 84.3 / 81.1 / 91.8 |
| bind: bodies | 32.1 / 30.1 / 33.7 | 31.3 / 29.6 / 45.7 |
| peak memory (MB) | 3075 / 3310 / 3206 | 3307 / 3138 / 3249 |
| **the process** (wall) | 111 / 121 / 117 | 100 / 97 / 152 |

The constants went from 8–11 s to 4–6 s of processor time; the third
"after" ran while the machine was busiest (its binding, which this does not
touch, took 46 s against 30–34). The diagnostics (64 warnings) were the
same bytes in every run. What is left of the constants was not timed
apart: with some 300 functions lowered, it is likely the setup each
evaluation does before its first constant, once per compilation (naming
every function of the program in `lowerAll`, the globals' types).

Not measured: Linux and macOS; a quiet machine.

**One check of the library (15 Dec 2026).** Three more things a check did
twice:

- **The standard library was bound and lowered whole in each program**:
  `extension GreenNode` and three others made `compiler/` a program that
  "reaches into" it. A check now asks whether any of the library's bodies
  can see what it is given (`Compilation.leavesAsTheyAre`,
  `LibraryCheck.checkFor(closely:)`).
- **The package's library was checked once for itself, once with the binary
  and once with the tests.** The binary's check now gives the library's
  answer (`Compilation.standAlone`), and the tests' goes by what it found
  (`CheckedProgram`, `CheckedFunctions`); where that may not hold, a
  program is checked whole as before (docs/05 §5.1).
- **Lowering on demand went through every lowered function again for each
  round of what they reach** (`lowerReached`); now through each once.

Three interleaved pairs of warm checks (a copy of the repository at
007541e73, `target/check` removed before each, Windows, `-j 2`, other
agents' builds running; processor seconds but the process's wall):

| Phase | before | after | after, `-j 1` | after, `-j 8` |
|---|---:|---:|---:|---:|
| bind: bodies | 41.7 / 38.7 / 35.2 | 7.5 / 7.6 / 6.4 | 6.8 | 6.6 |
| sil: constants | 4.5 / 4.4 / 4.1 | 2.8 / 3.4 / 3.0 | 3.2 | 2.9 |
| sil: roots | 24.9 / 25.5 / 21.7 | 7.0 / 7.5 / 6.1 | 6.3 | 8.1 |
| sil checks | 69.9 / 71.1 / 61.8 | 29.4 / 32.3 / 27.3 | 26.8 | 27.7 |
| library checked | 0.4 / 0.4 / 0.4 | 1.5 / 1.8 / 1.5 | 1.7 | 1.5 |
| lints | 12.3 / 15.1 / 12.9 | 12.4 / 15.4 / 14.2 | 11.8 | 12.9 |
| peak memory (MB) | 3359 / 3360 / 3359 | 3062 / 3061 / 3059 | 3062 | 3064 |
| **the process** (wall) | 131 / 132 / 117 | 60 / 68 / 59 | 60 | 55 |

The diagnostics (75 warnings) were the same bytes in every run. The C#'s
56 s was measured when this compiler took 82 on the same machine, of a
smaller `compiler/`; it cannot be run again.

What is left, each on one thread: lowering (about 17 s of `sil checks`),
the lints (12-15 s, of which `redundant_types` 4-6, `unused_internal` 2-3
and `unused_import` 1.5-2) and binding (7 s). Binding and lowering in
parallel need what is said above. A check whose library's answer was kept
from before (`target/check`), with no binary to check again, checks the
tests whole: what it found of the functions is not written down.

Not measured: Linux and macOS; a quiet machine.

**The lints beside the check (17 Dec 2026).** Five warm checks of
`compiler/` each (`target/check` removed before each, `-j 4`, Windows, the
machine shared with other agents' builds and tests, its load sampled
between 5 and 100%), release builds of the batch's tip before and after,
interleaved; wall seconds of the phases, the check's the sum of its phases
from `library source` to `lints`, its processor time likewise:

| | before | after |
|---|---:|---:|
| bind: bodies | 10.0 (6.7–16.3) | 7.1 (6.1–16.9) |
| sil checks | 32.7 (19.0–81.8) | 23.6 (15.8–30.7) |
| lints (waited for) | 16.8 (11.1–172.8) | 0.0 |
| aside: lints (on their thread) | | 18.3 (11.5–20.5) |
| **the check** (wall) | 81.5 (43.0–211.0) | 43.7 (27.4–45.4) |
| the check (processor) | 59.1 (49.4–65.1) | 69.3 (51.8–73.1) |
| peak memory (MB) | 4233 (3303–4241) | 5230 (5134–5251) |
| **the process** (wall) | 107.7 (50.9–231.6) | 76.8 (42.8–85.5) |

The lints were the longest phase left on the check's one thread, and ran
after binding and lowering. They need the bodies bound, not lowered, so a
second compilation of the same files, on a thread of its own, binds the
program's bodies in its order and lints them while the check's binds and
lowers (`LintsAside`, PipelineCheck.sb). The two share only the parsed
files, which neither changes, as the language server's lowering beside its
analysis does; a check that finds an error stops them. It costs that
compilation: about 1 GB more at the peak and 10 s more processor time,
the program's bodies bound twice. `-j 1` lints after the check, as before,
and says the same bytes (`tools/check-jobs.py compiler`; the cases
`lints-on-*` of `tests/compiler/packages/check-jobs-tests.sb`).

What is left on one thread is binding (7–10 s) and lowering (about 15 s of
`sil checks`, the roots and the constants aside), so the check of
`compiler/` cannot go below about 25–30 s wall without them. A second
compilation makes the lints safe to move because nothing is shared;
binding and lowering share their tables by design, and the plan for them
is #861's.

Not measured: Linux and macOS; a quiet machine.

**A module at a time, each against its imports' interfaces (24 Dec 2026).**
Binding and lowering share their tables by design, so neither was made to
run on several threads: `sable check` gives each module of a large program
a compilation of its own instead, against the symbols of what it imports,
and checks several at once (`ModuleChecks`, docs/05 §5.4, "A check's
modules"). They share the parsed files, and nothing that changes. Before
that, a profile of the check found:

- **Every object the check made was shared between threads.** A weak
  reference shares its object and all that it reaches, so the weak ones
  from an instruction to its block and a block to its module gave the whole
  SIL atomic reference counts, and a symbol's to its container the whole
  compilation. They are unowned now: a block's and a module's through an
  object that says when it is gone (`BlockPlace`, `ModulePlace`), a
  symbol's trapping if it is (`SymbolContainer`).
- **The standard library was declared from its source** in a check whose
  library was known to check only from a build's record: its symbols are
  made then (`Library.symbolsFor`).
- **Whether the package's files leave the library as it is** was asked by
  way of every conformance of every type, and the package's files were read
  and parsed once for its lints and again for its check (`PackageReads`).

Warm checks of `compiler/` (its generators cached, `target/check` removed),
in turn on Windows, 24 cores, with other agents' builds running all the
while (24 Dec 2026). "Phases" are the bodies and the SIL, or the plan and the
modules; "base" is the compiler before this. All three were built by 0.25.0
in units. Every run said the same, byte for byte:

| `-j 8`, median (least to most) | process, s | phases, s | processor, 10⁹ cycles | peak, MB |
|---|---:|---:|---:|---:|
| 0.25.0 (5 runs) | 249 (189–326) | 211 (161–278) | 999 (878–1,062) | 5,128 (4,421–5,139) |
| base (5) | 248 (207–302) | 206 (171–250) | 1,001 (900–1,056) | 5,088 (4,427–5,145) |
| a module at a time (5) | 47 (37–55) | 37 (30–38) | 360 (304–367) | 4,398 (3,337–4,420) |
| the whole at once (`SABLE_CHECK_MODULES=0`, 2) | 53, 57 | 42, 45 | 333, 348 | 3,110, 3,095 |

Two runs each with fewer jobs; `-j 2` checks the whole at once either way:

| | process, s | processor, 10⁹ cycles | peak, MB |
|---|---:|---:|---:|
| base, `-j 1` | 304, 291 | 936, 936 | 3,966, 4,495 |
| a module at a time, `-j 1` | 114, 104 | 351, 339 | 2,434, 2,436 |
| the whole at once, `-j 1` | 89, 81 | 283, 270 | 2,805, 2,809 |
| base, `-j 2` | 317, 310 | 1,036, 1,010 | 5,031, 5,203 |
| after, `-j 2` | 59 to 89 (4 runs) | 319 to 329 | 3,061 to 3,146 |

A release build of `compiler/` (`-j 2`, the standard library cached, three
pairs, in turn both ways) is as it was: 341 s (249 to 389) before and 323 (295
to 360) after, 4,418 (3,945 to 4,836) and 4,555 (4,106 to 4,575) billion
cycles, and 10,534 and 10,273 MB committed at the peak, which is LLVM's, as it
links. A build checks and lowers a unit at a time already (#1228).

- A module at a time costs more processor time than the whole at once, for
  the declarations each compilation makes again. It is the faster with
  `-j 8`, and with `-j 1` the smaller and the slower.
- #861's targets of 1.5 times the processor time and 1.3 times the memory of
  the release before are met; 45 s for the process was met in two runs of
  the five, and 25 s for the phases in none. What is in the way is one
  module, Compiler.SIL, of 5.1 MB of source, whose bodies, SIL and lints are
  one thread's work and take nearly all of the phases. Its lints on a thread
  of their own took a tenth off it, and cost half as much again and 0.7 GB,
  so that is not done. It would take two modules made of it, the lowering
  and the passes.

### A check that grew faster than its program (#6544)

A check of a package of 1,261 modules and 825,000 lines, its generated ones
among them, took 902 s with `-j 2`, 733 of them in `sil checks` and 695 of
those in no line of `--timings`. `sil checks` is now the sum of its lines:
`sil: declarations` (what a module takes of the program's, or gathers),
`sil: lowering`, `sil: moves`, `sil: globals` (their order, set up and
ended), `sil: tables` (the classes' and what lowering puts right after),
`sil: root summaries`, `sil: roots`, `sil: constants`, `sil: bodies bound`
(those bound on the way) and `sil: modules` (the rest: sorting the modules
and letting go of each one's SIL). Each is without what is timed inside it
(`Compilation.phaseEnd`, `apart`).

A profile then found, the largest first:

- **The order of the globals' ends looked at every type of the program for
  each expression of it.** The last module follows all that a value may run
  as it goes, is written out or is asked by the library, and for a value of
  an `any P`, or of a class with subclasses, searched the whole program for
  the types it may be: 86% of the phase. What a type may run is a code of its
  own now, as a function's body is (`TypeLook`, SilGenGlobalOrderRuns.sb),
  worked out once and led to by every value of the type, so the walk of what
  is reached is as long as the program (`SilModule.lookedForOrder`).
- **Every module asked of every global of the program whether it is a
  constant as it is written.** It is asked once for all of them.
- **Every module gathered the program's types and their members** to end its
  own globals, for one table that has nothing of them.
- **A cast, a box or an opened call had the tables and describers of every
  type that conforms made in each module** (`SilGenServed.sb`, docs/05 §5.4,
  "A check's SIL, a module at a time").

Measured on Windows (24 cores, 32 GB, the machine shared), release builds,
`sable -j 2 check --timings` with nothing kept; the diagnostics were the same
bytes before and after. The package of `n` modules is generated: in each a
protocol, a class with a `deinit` that calls a closure, one that derives from
it, two globals and eight functions with values of these. Seconds:

| | `sil checks` before | after | the check before | after |
|---|---:|---:|---:|---:|
| 1,261 modules, 130,882 bodies | 733.0 | 141.5 | 901.6 | 273.3 |
| `compiler/`, 58,125 bodies | 136.8 | 61.4 | 215.1 | 138.5 |
| generated, 200 modules | 5.5 | 1.1 | | |
| generated, 400 modules | 20.0 | 2.3 | | |
| generated, 800 modules | 74.4 | 5.6 | | |

That is 1.08 ms of `sil checks` a body for the package and 1.06 for
`compiler/`, and 0.33 and 0.31 ms of the check a line. The peak memory is as
it was (6,776 MB and 4,264 MB). `compiler/tests/SIL/GlobalOrderTests.sb` and
`CheckWorkTests.sb` hold what is looked at and made for a generated program
of 10, 20 and 40 modules to so much a module.

### What the commands cost (#6586)

`tools/bench/commands.py` runs the commands of `sable` in the situations they
are run in all day, each made anew before each run: nothing changed, a comment
more, a statement more in one body, a new function, an error, nothing kept. It
says the wall time, the processor time and the peak memory, the processor time
that of the processes a command starts too, and compares two compilers in turn.
Its names are `<command>/<program>/<situation>`, and `--help` says what they
are. The programs are generated: a package of 3,600 lines with tests, and a
workspace of 16 packages of 1,100 lines each; and modules of `lib/`.

The table is of the compiler before its first findings were mended and after:
the least of three runs, the two in turn, of release builds, on Windows (an
i7-13700K, 24 threads, 32 GB), on 29 December 2026. The machine was shared and
busy with other builds all the while, so the processor time says more than the
wall time. It has not been run on Linux or macOS.

| | wall before | after | processor before | after | peak MB before | after |
|---|---:|---:|---:|---:|---:|---:|
| `version/-/start` | 27 ms | 27 ms | 22 ms | 22 ms | 14 | 14 |
| `check/file/nothing` | 172 ms | 99 ms | 166 ms | 94 ms | 85 | 62 |
| `build/file/nothing` | 1.17 s | 888 ms | 1.12 s | 884 ms | 151 | 128 |
| `run/file/nothing` | 1.22 s | 892 ms | 1.16 s | 871 ms | 153 | 130 |
| `check/file/import` | 19.61 s | 3.97 s | 30.71 s | 5.13 s | 1407 | 942 |
| `check/file/unknown` | 8.13 s | 1.12 s | 8.32 s | 2.04 s | 807 | 470 |
| `check/package/cold` | 1.85 s | 1.50 s | 2.10 s | 1.78 s | 328 | 220 |
| `check/package/nothing` | 130 ms | 61 ms | 125 ms | 58 ms | 54 | 32 |
| `check/package/comment` | 1.86 s | 1.51 s | 2.11 s | 1.75 s | 327 | 219 |
| `check/package/body` | 1.64 s | 1.35 s | 1.86 s | 1.55 s | 313 | 207 |
| `check/package/error` | 475 ms | 510 ms | 476 ms | 384 ms | 160 | 138 |
| `build/package/cold` | 1.48 s | 1.47 s | 1.52 s | 1.38 s | 273 | 248 |
| `build/package/nothing` | 180 ms | 59 ms | 157 ms | 62 ms | 63 | 39 |
| `build/package/body` | 633 ms | 474 ms | 697 ms | 550 ms | 223 | 200 |
| `build/package/signature` | 667 ms | 485 ms | 737 ms | 572 ms | 222 | 201 |
| `build-release/package/body` | 1.45 s | 1.32 s | 1.47 s | 1.34 s | 229 | 206 |
| `run/package/nothing` | 199 ms | 80 ms | 192 ms | 79 ms | 63 | 39 |
| `test/package/cold` | 6.37 s | 4.28 s | 6.17 s | 4.02 s | 584 | 366 |
| `test/package/nothing` | 487 ms | 295 ms | 467 ms | 252 ms | 64 | 42 |
| `test/package/body` | 4.99 s | 3.69 s | 7.41 s | 5.15 s | 564 | 377 |
| `lint/package/body` | 1.67 s | 1.34 s | 1.87 s | 1.42 s | 313 | 206 |
| `fmt/package/nothing` | 74 ms | 72 ms | 69 ms | 67 ms | 17 | 17 |
| `check/workspace/body` | 4.18 s | 3.55 s | 4.73 s | 4.13 s | 456 | 332 |
| `build/workspace/body` | 3.32 s | 2.72 s | 3.98 s | 3.44 s | 295 | 269 |
| `build-app/workspace/body` | 882 ms | 713 ms | 1.02 s | 858 ms | 269 | 249 |
| `check/Sable.Core/nothing` | 2.05 s | 2.02 s | 2.70 s | 2.60 s | 221 | 198 |
| `check/Sable.Text/nothing` | 2.57 s | 1.82 s | 3.39 s | 2.43 s | 287 | 225 |
| `check/Sable.Net.Http/nothing` | 8.44 s | 8.67 s | 15.60 s | 15.88 s | 791 | 769 |
| `test/Sable.RateLimiting/cold` | 6.24 s | 4.48 s | 9.76 s | 7.42 s | 625 | 437 |
| `test/Sable.RateLimiting/nothing` | 5.97 s | 3.60 s | 9.46 s | 4.29 s | 602 | 320 |

What the stages of `--timings` claim, and what none does (a stage that holds
others is named beside them):

| after | processor | in no stage | the largest stages |
|---|---:|---:|---|
| `check/package/nothing` | 60 ms | 39 ms | generate 11 ms, result cache 4 ms, read 4 ms, generate: read 3 ms, resolve 2 ms, output 1 ms |
| `check/package/body` | 1.68 s | 120 ms | sil checks 1.13 s, sil: lowering 668 ms, sil: roots 285 ms, bind: bodies 176 ms, bind: declare 87 ms, sil: declarations 69 ms |
| `build/package/nothing` | 60 ms | 52 ms | toolchain 3 ms, generate 2 ms, resolve 2 ms, fingerprint 1 ms |
| `build/package/body` | 561 ms | 103 ms | link 163 ms, codegen (units, waited for) 81 ms, bind 65 ms, bind: declare 50 ms, interface 36 ms, sil 25 ms |
| `build-release/package/body` | 1.36 s | 114 ms | codegen (units, waited for) 592 ms, passes 209 ms, link 148 ms, emit 91 ms, bind 60 ms, bind: declare 47 ms |
| `check/workspace/body` | 4.31 s | 850 ms | sil checks 1.20 s, parse 471 ms, sil: lowering 411 ms, bind: bodies 396 ms, bind: declare 366 ms, lints 351 ms |
| `build/workspace/body` | 3.67 s | 2.10 s | sil checks 829 ms, bind: bodies 387 ms, bind: declare 358 ms, sil: lowering 309 ms, sil: roots 305 ms, sil: declarations 217 ms |

(Of the workspace's two, most of what is in no stage was in one after all:
`commands.py` left out those of the members checked apart. It counts them now.)

What none claims was found with a profiler, `tools/bench/sample.py`: it stops
each thread that ran every 2 ms and counts the cycles it used for the stack it
is in. (The `profiling` profile of `compiler/package.sb` builds a compiler with
the names it needs.) What it found, by the share of the processor cycles of the
command it was found in:

- 73 % of a check with nothing to do, 61 % of such a build: all the library's
  source generators were parsed, to ask whether the program imports a module
  that has some (`LibraryGenerators.modules`).
- Most of the rest of such a build on Windows: clang, started twice to say what
  it is (`NativeBuild.askCompiler`).
- 12.5 % of a check after an edit: Sable.Testing and all it imports were parsed
  to see that they change nothing of the package beside them
  (`Compilation.standAlone`).
- 29 % of a `sable test` after an edit: the library was declared from its
  source for the program and again for its harness, and the tests looked for in
  every node of it (`TestHarness.lower`, `Compilation.getTestFunctions`).
- 7.4 % of a check of the workspace: each package asked anew of every file
  whether it extends the library's types (`SourceFile.extending`).
- 6.9 % of a `sable test`: what ended compilers left was looked for in each `sable-*`
  of a temporary directory that has thousands (`Scratch.removeAbandoned`).

And by the table alone: a program that imports two modules never imported
together had the whole library checked again, and one with an error had it each
time (docs/05 §5.4, `LibraryCheck.isCovered`).

What was left then, of a check of the package after an edit (6.6 billion
cycles), was the lowering of the library's functions that the program reaches,
31 %, and the lints, 15 %, more than half of it `redundant_types`. Both were
mended after, and what a check finds of a package is kept for those above it
(#6615; docs/05 §5.2, "A dependency checked once"). The second round against
the end of the first, measured as above:

| | wall before | after | processor before | after | peak MB before | after |
|---|---:|---:|---:|---:|---:|---:|
| `check/file/nothing` | 56 ms | 49 ms | 56 ms | 48 ms | 47 | 44 |
| `check/file/import` | 2.43 s | 1.91 s | 3.59 s | 3.00 s | 830 | 812 |
| `check/package/cold` | 1.07 s | 1.06 s | 1.26 s | 1.09 s | 167 | 162 |
| `check/package/nothing` | 54 ms | 45 ms | 50 ms | 43 ms | 33 | 33 |
| `check/package/comment` | 992 ms | 429 ms | 1.20 s | 498 ms | 165 | 123 |
| `check/package/body` | 916 ms | 344 ms | 1.14 s | 418 ms | 153 | 112 |
| `check/package/error` | 266 ms | 272 ms | 274 ms | 263 ms | 85 | 86 |
| `build/package/body` | 338 ms | 369 ms | 408 ms | 427 ms | 161 | 161 |
| `test/package/body` | 1.98 s | 1.72 s | 1.86 s | 1.74 s | 225 | 224 |
| `lint/package/body` | 837 ms | 320 ms | 1.07 s | 376 ms | 153 | 111 |
| `check/workspace/body` | 2.57 s | 1.95 s | 3.10 s | 1.99 s | 292 | 146 |
| `build/workspace/body` | 2.36 s | 2.16 s | 2.73 s | 2.25 s | 229 | 218 |
| `check/Sable.Core/nothing` | 1.40 s | 1.37 s | 1.88 s | 1.82 s | 201 | 203 |
| `check/Sable.Text/nothing` | 1.36 s | 1.16 s | 1.84 s | 1.58 s | 226 | 215 |
| `test/Sable.RateLimiting/nothing` | 2.53 s | 2.66 s | 3.26 s | 3.50 s | 266 | 267 |

And `sable check` of the Engine's workspace, 59 members over 106 packages,
where each package's check went through all those below it. 0.29.0 was stopped
after 49 minutes and 49 members. (One member had an error, which 0.29.0 does
not say.) Of the compiler after the second round:

| | wall | processor | peak | bodies checked | functions lowered |
|---|---:|---:|---:|---:|---:|
| nothing kept | 494 s | 465 s | 3.5 GB | 63,382 | 271,715 |
| a statement more in a body of `ecs`, which 44 members are above | 142 s | 152 s | 2.8 GB | 14,794 | 94,566 |
| nothing changed | 64 s | 16 s | 0.3 GB | 0 | 0 |

What is left there, the largest first, with nothing kept: the packages described
to the source generators (`generate: describe`), 66 s; lowering, 63 s; the
symbols of the library's modules made for each new set of them
(`library source`), 63 s; root inference, 34 s; the lints, 29 s. And of `sable
test`: the harness of a package of one test has 1,192 functions, the runner's and
the runtime's, lowered and compiled with it each time.

`compiler/` itself (`commands.py --full`), once each, the machine at full load,
so its wall times say little. "Body" is a statement more in a body of
`src/Symbols/BinderOverloads.sb`; `test-one` is
`sable test src tests --filter <one test>`:

| | processor before | after | peak MB before | after |
|---|---:|---:|---:|---:|
| `check/compiler/cold` | 227 s | 188 s | 3,720 | 3,765 |
| `check/compiler/body` | 212 s | 179 s | 3,585 | 3,292 |
| `build/compiler/cold` | 477 s | 416 s | 4,210 | 4,190 |
| `build/compiler/body` | 106 s | 93 s | 4,414 | 4,467 |
| `test-one/compiler/cold` | 227 s | 268 s | 4,915 | 5,076 |
| `test-one/compiler/nothing` | 137 s | 146 s | 4,393 | 4,218 |
| `test-one/compiler/body` | 116 s | 121 s | 4,391 | 4,258 |

The largest part of each after an edit to a body:

- `check`: the package's bodies again, bound (132 s of the threads' time),
  lowered (91 s) and followed for its roots. It cost nearly what one from
  nothing does, until what was found of the bodies not edited was kept (below).
- `build`: `sil: globals`, 18.6 s of the 51 s. To know in what order the globals
  end (docs/02 §2.2) every body of the program was bound, for the closures it
  makes (`SilGen.runnable`, 97 % of the stage in samples), though three units
  alone are compiled. Many of the compiler's globals may run a closure as they
  go, a `ThreadLocal` or a `Mutex` of an object, so the way around of #6589 is
  not open to it. What each function reads, calls and makes is now kept with
  its files (#6670): of 20,693, 909 are followed again after such an edit, 117
  of them of the file edited; the rest are those nothing is kept of, as a
  function whose name does not tell it from another. The stage took 21 to 22 s of processor time before and 6 s after, the build 45 to
  49 s and 26 s (24 threads, loaded, `-j 8`, two edits each).
- `test`: the whole harness is checked (17 s wall), lowered (76,038 functions,
  24 s) and emitted (1,233 parts, 21 s) for one test. With nothing changed,
  `sable test --filter <one>` runs the harness kept and took 18 s; with
  `src tests` named, as files, none is kept, and the same took 121 to 129 s.

A cold release build of `compiler/` took 1,890 s of processor time there, 960 of
them the linker's link-time optimization.

What that link could be instead (24 threads, the link alone, with nothing in its
cache but in "all kept"; `check compiler/src` by the compiler each makes, four
runs in turn, the median, 40 to 52 s from run to run):

| | link, wall | processor | peak | executable | the compiler's check |
|---|---:|---:|---:|---:|---:|
| ThinLTO as it is, two runs | 91–104 s | 1,120–1,165 s | 8.2–8.4 GB | 103.6 MB | 40.9 s |
| 8 jobs (`/opt:lldltojobs=8`) | 160 s | 1,130 s | 3.8 GB | 103.6 MB | the same size |
| `-import-instr-limit=30` | 66 s | 964 s | 7.7 GB | 99.3 MB | 44.0 s |
| `-import-instr-limit=10` | 66 s | 899 s | 7.5 GB | 97.4 MB | 44.6 s |
| all kept in its cache | 4–7 s | 5 s | 1.1 GB | 103.6 MB | |
| `lto: .off` | 1 s | 1 s | | 98.6 MB | 42.8 s |

Fewer jobs save memory and no processor time; an import limit saves 14 to 20 % of
the link for a compiler some 8 % slower. Without it the units are compiled to
machine code before the link instead, so `lto: .off` is no cheaper as a whole by
as much as its link is, for a compiler some 5 % slower.

The cache does not help after an edit. One statement more in one body of
`src/Symbols/BinderOverloads.sb` compiled the 14 units above it again and linked
for 1,072 s of processor time of 2,652 s in all; with `lto: .off` the same 14
units, 3,906 s on a machine more loaded. What cost there was that a release build
compiled every unit above a changed body, not the kind of link: the unit edited
was lowered again with what the units after it had said, which a build from
nothing does not know yet, so it said more of its own functions, and each unit
that calls them was compiled for that. It is told no more than from nothing now
(#6671). The same edit, `-j 2`, one build each: 21 units compiled, 485 s and
1,844 s of processor time before; 2 units, 120 s and 790 s after, 750 of them
the link's.

A third round kept what `sable check` finds of each body (#4300; docs/05 §5.4,
"The bodies of a program, kept"). Nothing had been: after an edit every body of
the package was bound, lowered and followed, for the order in which its globals
end once more (43 s of the threads' time, which a check now leaves to the
build), and the lints that read other files, `unused_internal` first, ran over
all of them (38 s). And all of it twice, once with the tests and once with
`main.sb`, whose module is theirs. A copy of `compiler/`, one statement more in
a body of `BinderOverloads.sb`, on Windows, the machine shared; the check before
it had the same `target/`:

| `check/compiler/body` | wall | processor | peak MB | bodies checked | known |
|---|---:|---:|---:|---:|---:|
| before | 130.6 s | 192.4 s | 3,361 | all | none |
| after | 15.9 s | 17.8 s | 1,603 | 260 | 39,476 |

One from nothing took 189 s (230 s of processor) before and 144 s (203 s)
after. What is left is reading the files and their keys, the declarations of
the program, bound twice, and the lints' index of the names written.

The compiler's `src/main.sb` is a module of its own now (`Command`), which
starts what the module `Main` does (`src/Driver/CommandLine.sb`). While it was
of `Main`, as the tests are, it could name what they declare, so the program
without them was checked by itself. With it, a check from nothing costs 133 s
of processor (50 s), and one after the edit above 14.2 s (12.4 s).

It was checked by itself all the same once the tests had a function called as
one of the library's is (`type`), or as a type parameter or a local of the
compiler's (`item`, `count`). What such a word is in a file of the binary is
asked now. With that, with the text of each file hashed on several threads and
what it embeds read once, and with the memory of the last package left to the
end of the process, on Windows with `-j 4`, the machine shared, the lowest of
three edits and more each:

| `compiler/`, the edit above | wall | processor | peak MB | bodies checked |
|---|---:|---:|---:|---:|
| the first after a check from nothing, before | 36.0 s | 68.9 s | 3,149 | 20,076 |
| after | 5.6 s | 7.8 s | 1,367 | 132 |
| the ones after it, before | 13.6 s | 15.3 s | 1,651 | 264 |
| after | 5.1 s | 7.4 s | 1,367 | 132 |
| a function more, before | 13.9 s | 15.6 s | 1,737 | 264 |
| after | 9.0 s | 12.7 s | 2,058 | 132 |

A fourth round looked at what has no `target/` to keep anything in, and at a
library read from a checkout (`SABLE_LIBRARY_SOURCE`), as every session on the
library has it. `sable check lib` and `sable lint lib` kept nothing; an edit to
any module of the checkout left all others unknown, for programs that import
none of it too; and a first check of `compiler/`, with the library not known,
kept nothing of the bodies, so the next began again. What is kept now is in
docs/05 §5.4 ("A folder checked or linted again", `Pipeline.learn`). On Windows
with `-j 4`, the machine shared, one run each, processor time:

| | before | after | peak MB |
|---|---:|---:|---:|
| `check lib`, from nothing | 45.2 s | 46 to 49 s | 2,676 |
| nothing edited | 47.6 s | 0.7 s | 64 |
| a statement in a body of `Sable.Drawing` | 45 s | 8.3 s | 1,166 |
| a function more | 44.7 s | 8.2 s | 1,174 |
| a statement in a body of `Sable.Core`, `OnceSlots.sb` | 46 s | 8.5 s | 1,177 |
| the same in `Array.sb`, which is checked whole | 46.2 s | 66.2 s | 3,255 |
| `lint lib`, nothing edited | 47.2 s | 0.7 s | 61 |
| a statement in a body | 45.8 s | 7.2 s | 1,145 |
| `check` of `compiler/`, the library not known | 148 to 160 s | 159 to 170 s | 3,941 |
| the first edit to a body after it | 97 to 105 s | 10 to 11 s | 1,443 |
| after an edit to a module it does not import | 160 to 163 s | 20 to 25 s | 1,991 |
| `test --list` of a module, after an edit to another | 17.1 s | 5.8 s | 337 |

An edit the record cannot answer is checked whole after it was tried, and costs
more than before by what the trial did: one to a generic body of `Sable.Core`
that the witnesses of other types' conformances call, which nothing of a file
asks for, and a static member more in some types, after which a generic function
is left without an instance. Looking into such a function by itself, with a type
standing in, only found the next one. A check from nothing has no one place to
win: 38 % of it is binding, 34 % lowering, and no function of either has above
4 %.

## What the C# compiler uses from .NET

From reading `src/` (bin/ and obj/ left out), not from running it; counts
are approximate. The compiler has no package dependencies, no `unsafe`
code, two `stackalloc`s, and calls native code only in the SIL interpreter.
LLVM is used as text: IR is written and `clang`/`lld` run as processes.

### Reflection and the assembly

| .NET | Where | For | Sable |
|---|---|---|---|
| `GetManifestResourceNames/Stream`, `<EmbeddedResource>` | 7 files: `Driver/Library.cs`, `CodeGen/NativeBuild.cs`, `Symbols/CoreLibrary.cs`, `Symbols/LibraryTiers.cs`, `Driver/DiagnosticDocs.cs`, `CodeGen/BuildCache.cs` | the standard library's source, its generators and `package.sb`; the runtime's C, `runtime/browser/*.mjs`, `sable_lldb.py`; `docs/diagnostics/*.md`; all hashed into the compiler's identity | `#embed` (above; was gap 1) |
| `AssemblyInformationalVersion`, `ModuleVersionId` | 7 files: `CodeGen/BuildCache.cs`, `Driver/Toolchains.cs`, `Driver/Packages/*`, `SIL/LibraryInterface.cs` | the compiler's version and build identity, keying every cache | A hash of the version and the executable's bytes (`CompilerIdentity`), worked out once per executable and kept under `$SABLE_HOME/cache/compiler-identity/` by its path, size and time (was gap 2) |
| `Assembly.GetTypes`, `Activator.CreateInstance` | `Driver/Commands/Command.cs` | finding the commands | Sable.Core `Type.callableSubtypes()` with `@reflectable(callable)`, or a list |
| `GetProperty().GetValue`, `Enum.GetValues/Parse` | `Driver/Repl/ReplSession.cs`, `SIL/SilParser.cs`, `Syntax/SyntaxFacts.cs` | a node's identifier; an enum's cases by name | Sable.Core `Reflect`, `Mirror`; listing an enum's cases is a small gap (6) |
| `JsonSerializer` (reflection) | `Driver/Build/ResultCache.cs`, `Driver/Generators/GeneratorRuns.cs`, `LanguageServer/JsonRpc.cs` | cache entries, LSP responses | Sable.Serialize.Json `Json` with `@derive(Serializable)` |

### Text

| .NET | Where | For | Sable |
|---|---|---|---|
| System.Text.Json (`JsonNode`, `JsonDocument`, `Utf8JsonWriter`) | 31 files: all of LanguageServer, Driver's bindgen, test events, registry | JSON-RPC, clang's JSON AST, tool output | Sable.Serialize.Json `JsonValue`, `JsonReader` (`maxDepth`), `JsonWriter`, `JsonEncoder`/`JsonDecoder`; the port's bindgen reads clang's AST with `JsonValue` |
| Regex: 70 `[GeneratedRegex]`, ~18 run-time | 32 files: Driver 17, CodeGen 9 | scanning IR text, clang remarks, C macros in bindgen, TOML, globs | Sable.Text `Regex` (lookaround with `.Backtracking`); compiled at build time is a small gap (6) |
| `XmlWriter`; `XDocument` (the syntax generator) | `Driver/TestReport.cs`, `Driver/CoberturaReport.cs`; `tools/Sable.Syntax.Generator` | JUnit and Cobertura reports; reading `Syntax.xml` | Sable.Serialize.Xml `XmlWriter`, `XmlDocument` |
| `StringBuilder` | 74 files | IR, C, messages | Sable.Text `TextBuilder`; Sable.Core `StringWriter` |
| `CultureInfo.InvariantCulture`, ordinal comparison, `ToString("x16")` | everywhere | culture-free text | Sable's formatting has no culture; `FormatSpec`, Sable.Text `Hex` |
| `Encoding.UTF8`, `Rune`, `char.Is*` | 52 files | bytes to text, scalars of literals, the lexer's classes | `String` is UTF-8; Sable.Text `Utf8`/`Utf16`; Sable.Core `Char`, `Unicode` |
| `Convert.ToHexStringLower`, `Guid.NewGuid`, `HashCode` | 15 files | hashes as text, temporary names | Sable.Text `Hex`, Sable.Core `UUID.random()`, `Hasher` |

### Collections

| .NET | Where | For | Sable |
|---|---|---|---|
| `ImmutableArray<T>` (~500 uses) | 57 files | the symbol model's, syntax's and SIL's lists | arrays are copy-on-write values: `T[]` |
| `ImmutableDictionary`/`ImmutableHashSet`, `FrozenDictionary`/`FrozenSet` | `LanguageServer/Workspace.cs`, `Syntax/SyntaxFacts.cs` | LSP snapshots; the keyword table | Sable.Core `Dictionary` and Sable.Collections `Set`, copy-on-write values; Sable.Collections `FrozenDictionary`, `FrozenSet` |
| `Dictionary`, `HashSet`, `List`, `Stack`, `Queue`, `Sorted*`, `PriorityQueue`, `LinkedList`, `BitArray` | everywhere | | Sable.Core `Dictionary`, arrays; Sable.Collections `Set`, `Stack`, `Deque`, `SortedDictionary`, `SortedSet`, `PriorityQueue`, `BitSet`, `OrderedDictionary` |
| `ReferenceEqualityComparer` (~170), `ReferenceEquals`, `RuntimeHelpers.GetHashCode` | 124 files: SIL 65, Symbols 38 | sets and maps keyed by object identity (SIL values, instructions, bound nodes) | `===` tests identity; **gap 3**: nothing hashes a class reference by identity |
| `ConditionalWeakTable` | 15 files: SIL 10, `CodeGen/LlvmEmitter.Layout.cs`, `LanguageServer/LineIndex.cs` | caches attached to objects, dying with them | **Gap 4**: no weak table; keep the cache on the owner, or key by an id |

### Concurrency

| .NET | Where | For | Sable |
|---|---|---|---|
| `Parallel.For/ForEach` | `Driver/Build/IncrementalBuild.cs`, `Syntax/SyntaxTree.cs` | parsing, binding, lowering units at once | Sable.Concurrency `parallelFor`, `parallelForEach`, `WorkerPool` |
| `Task`, `async`/`await`, `TaskCompletionSource` | 20 files: LanguageServer 15 | clang jobs; the LSP's loops | Sable.Core `Task`, `TaskGroup`; Sable.Concurrency `Promise`, `Channel` |
| `lock` (80), `SemaphoreSlim`, `Interlocked`, `Volatile` | 24 + 15 files | console and LSP writes, clang throttling, counters | Sable.Concurrency `Mutex`, `Semaphore`, `AsyncSemaphore`; Sable.Core `Atomic` |
| `[ThreadStatic]`, `ThreadLocal`, `Thread` | 12 files | per-thread scratch in passes; a big-stack thread | Sable.Concurrency `ThreadLocal`, `Thread` |
| `ConcurrentDictionary`, `ConcurrentQueue` | 17 files: `CodeGen/SymbolNames.cs`, `Symbols/Compilation.cs` | memo caches shared by parallel builds | Sable.Concurrency `ConcurrentDictionary`, `ConcurrentQueue` (`Sendable` keys and values) |
| `CancellationToken`, `Lazy<T>` | 15 + 18 files | LSP cancellation; probing the toolchain once | Sable.Concurrency `CancellationToken`, `Lazy`, `Once`; Sable.Core `OnceCell` |

### Processes, files, the system

| .NET | Where | For | Sable |
|---|---|---|---|
| `Process` | 19 files | clang, linkers, llvm-ar, xcrun, git, adb, node, wasmtime, lldb, the program under test | Sable.Process `Command`, `Child`, `Process.run` |
| `File`, `Directory`, `Path`, `FileInfo`, times | ~80 files | sources, caches, atomic directory swaps, sysroots, packages | Sable.IO `File`, `Directory`, `FilePath`, `Glob`, `TempDirectory`, `MappedFile` |
| streams, `BinaryReader/Writer`, `BinaryPrimitives`, `BitConverter` | 37 files | `.sbi` and cache files, archives, LSP stdio | Sable.IO `FileHandle`, `Streams`; Sable.Core `ByteReader`, `Array+Binary`, `F64.bits` |
| `FileSystemWatcher` | `SIL/SilInterpreter.FileSystem.cs` | an interpreted program's watches | Sable.IO `FileWatcher` |
| `Environment`, `OperatingSystem.Is*`, `RuntimeInformation` | 44 + 21 files | SABLE_* variables, the host, home and cache folders | Sable.IO `Environment`; Sable.Core `Platform` |
| `Console` (`SetOut`, `ReadKey`, `CancelKeyPress`) | 39 files | CLI output, the REPL, Ctrl-C | Sable.IO `Console`; Sable.Process `Console.onInterrupt`; redirecting the process's console is a small gap (6) |
| `Stopwatch`, `DateTime.UtcNow` | 13 + 28 files | timings, cache ages, timeouts | Sable.Time `Stopwatch`, `MonotonicClock`, `SystemClock` |
| `HttpClient`, `HttpListener` | 3 files | the package registry, toolchain downloads | Sable.Net.Http `HttpClient`; Sable.Web.Server |
| named pipes, Unix sockets | `Driver/DiagnosticsClient.cs` | `sable diag` | Sable.IO.Ipc `LocalStream` |
| tar, gzip, zstd, Brotli | 5 files | package archives, .deb sysroots, compressed interfaces | Sable.IO.Archives `TarReader`/`TarWriter`; Sable.IO.Compression `Gzip`, `Zstd`, `Brotli` |
| `SHA256`, `IncrementalHash` | 26 files | cache keys, fingerprints | Sable.Crypto `Sha256` |
| `ECDsa`, `RandomNumberGenerator` | 4 files | registry signatures, tokens | Sable.Crypto `P256`; Sable.Core `SystemRandomNumberGenerator` |
| `BigInteger`, `Int128`/`UInt128`, `Half`, `BitOperations` | 12 + 9 files | literals and folding past 64 bits | Sable.Math `BigInt`; Sable.Core `I128`, `U128`, `F16`, `FixedWidthInteger` |
| `Span`, `stackalloc`, `u8` literals | 15 files | allocation-free lexing and headers | slices `T[:]`, inline arrays |

### The SIL interpreter's native calls

The interpreter never touches real memory: raw pointers are simulated blocks
(`SilInterpreter.Raw.cs`), and it cannot call C (`SilInterpreter.cs`). Its
native calls are libm through `NativeLibrary` (`Libm.cs`, so interpreted
`sin` gives native bits: Sable.Core's `F64` functions are native already);
`library_open`/`symbol` (Sable.Interop `DynamicLibrary`); `dup`/`close` and
`DuplicateHandle` (Sable.Interop `OwnedFd`, `OwnedHandle`); the POSIX and
Win32 file system calls behind `runtime/fs.c` (Sable.IO `File`, `Directory`,
or the runtime's own C called directly); `kill` and signals (Sable.Process);
the user's locale (Sable.Globalization `Locale.current`); and sockets with
`Socket.Select` (Sable.Net; no public readiness API, so the port polls the
runtime's sockets, above). Its values are boxed `object?` read back with
casts: in Sable a `union` of value kinds.

### Gaps

1. **Embedding files in a program**: the library's source, the runtime's C,
   the diagnostics' docs. Closed by `#embed`, above.
2. **A build identity** for cache keys: closed. The port's identity hashes
   its version and its executable's bytes, as the C#'s hashes its
   assemblies' (the executable holds `lib/` and the runtime by `#embed`), so
   copies of one compiler share a cache and a release's prebuilt `cache/`
   matches wherever it is unpacked. Hashing a dev build (~165 MB) takes
   ~0.2 s, so it is done once per executable and kept in
   `$SABLE_HOME/cache/compiler-identity/<hash of its path, size and time>`.
3. **Hashing by identity**: ~170 `ReferenceEqualityComparer` uses key maps
   and sets by object. Closed by Sable.Core's `ObjectIdentity` (#578): an
   object's identity as a `Hashable` key, equal exactly when `===` is. Bound
   nodes, SIL values and the resolver's incompatibilities are keyed by it; a
   symbol by a number of its own, which also orders it.
4. **Weak-keyed caches** (`ConditionalWeakTable`, 15 files): closed by
   Sable.Collections' `WeakKeyDictionary` (#578).
5. **Surviving a crash**: 88 `catch (Exception)`, 16 in the language server,
   keep it alive after a bug in analysis. `Task.catchingPanic`
   (Sable.Diagnostics, #579) catches a panic on the calling thread; the
   port's language server uses it where the C# catches.
6. **A collector**: the C#'s symbol graph is cyclic (a type its members,
   each member the types that name it again, signatures bound by closures
   that capture what they bind). Under ARC the compilation owns its symbols:
   nothing in the graph holds it (`unowned` containers and captured
   `self`), and as it goes it empties each symbol it reaches
   (`CompilationRelease.sb`); a control-flow graph, a SIL function and the
   interpreter unlink their own cycles the same way, and the constants'
   table holds its compilation `weak`. A symbol is not used once its
   compilation is gone. `sable dump symbols` of 20 files peaks at 0.65 GB,
   as one does (8.5 GB before), and leaves nothing behind
   (`SABLE_CHECK_LEAKS`).
7. Smaller: regexes compiled at build time, an enum's cases listed,
   redirecting the console, socket readiness (the interpreter polls).

### What the C# leans on in the language

To be checked as the port reaches it: LINQ chains (~5,750 calls; Sable.Core's
`map`, `filter`, `sorted`, `grouped`, lazy sequences), lambdas (~8,600),
property patterns and `switch` expressions (~5,700 `is` patterns; `match` with
record patterns), records with `with` (~190; no `with` expression in Sable),
`partial` classes whose parts declare fields (156, SilInterpreter in 16
parts), `yield return` (177; generators), class hierarchies (~1,900
`override`s), exceptions (849 `throw`, 98 filtered `catch`; typed `throws`),
`out var` and deconstruction (~1,800), `?.`/`??` (~3,400), unchecked
arithmetic that wraps (35 places; Sable traps, `&+`), and `string` as UTF-16
with O(1) indexing (the lexer, `SourceText`, LSP positions: Sable's `String`
is UTF-8, so offsets are bytes and the LSP's UTF-16 positions are converted).

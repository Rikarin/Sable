# Contributing to Sable

This is the guide to working on the compiler, runtime, standard library and
tools. For using Sable, start with the [README](README.md).

## Building and testing

The compiler is written in Sable, in [compiler/](compiler/) (#496), and is
built by a released `sable`. You need Python 3.12 or later, and `clang` (`$CC`
if set) once `runtime/` differs from the release's and for the tests with C
sources; the debugger tests need `lldb`. No .NET.

```bash
python -I tools/bootstrap/bootstrap.py fetch             # the release tools/bootstrap/release.txt pins, into target/bootstrap/
python -I tools/bootstrap/bootstrap.py fetch-llvm        # once: the LLVM library tools/llvm/release.txt pins, into ~/.sable/llvm/
python -I tools/bootstrap/bootstrap.py stages --stages 1 # compiler/ built by it: target/stages/stage1/sable
```

A compiler built from compiler/ emits code through that library
(`sable-llvm`, #926), loaded as it runs: it looks for it in
`$SABLE_LLVM_LIBRARY`, then beside itself, then in
`$SABLE_HOME/llvm/<version>/` (`~/.sable`), where `fetch-llvm` puts it.

With a released `sable` of your own, `cd compiler &&
SABLE_LIBRARY_SOURCE=$PWD/.. sable build --release` builds it too, as `stages`
does: without the variable it is built against the library the release
carries, not the checkout's.

Stage 1 is built against this checkout's `lib/` and `runtime/`, and embeds
them, so it compiles what the checkout says. From then on the compiler
builds itself:

```bash
cd compiler
../target/stages/stage1/sable build             # compiler/target/dev/sable
../target/stages/stage1/sable build --release   # compiler/target/release/sable (-O3, ThinLTO)
```

A change to `lib/` or `runtime/` needs the compiler built again before it
is seen, as they are embedded. `bootstrap.py stages` with no `--stages`
builds stages 2 and 3 too and fails unless they are the same program: what
the release checks.

The repository's scripts find the compiler through
[tools/sable_executable.py](tools/sable_executable.py) (and
`tools/sable-executable.sh`): `$SABLE` if set, else
`compiler/target/release/sable` or `compiler/target/dev/sable` (the dev
build first for what tests, the release one for what measures):

```bash
export SABLE=$PWD/compiler/target/release/sable           # or leave it to the scripts
python -I tools/compiler-tests.py                       # tests/compiler: the compiler's tests
python -I tools/compiler-tests.py --filter generics     # some of them
python -I tools/compiler-tests.py --bless <path>        # write a case's expected output again
python -I tools/library-tests.py Sable.Text             # a module's tests and its doc examples
$SABLE test compiler/fuzz compiler/src compiler/tests   # the compiler's unit tests
python -I tools/tools_tests.py                          # the tests of these scripts themselves, with no sable
python -I -X utf8 tools/spelling/us.py --check          # words not in US spelling
$SABLE run examples/01-hello.sb
```

The compiler's unit tests, under `compiler/tests/<Layer>/` (`Syntax`,
`Symbols`, `SIL`, `CodeGen`, `Driver`, `LanguageServer`), check what no
`sable` command prints: a function of the compiler called on values, such
as the SIL verifier on SIL written as text. Each is a `@test` function in a
file of the module it tests (`module Compiler.SIL`), which sees that
module's internals: `sable test compiler/fuzz compiler/src compiler/tests`,
run from the repository's root, builds the compiler and the tests as one
program, unoptimized (a few minutes), and runs the compiler's `@fuzz`
targets on their seeds as well (compiler/fuzz comes first: its directory
has them). Not as the package's tests, `sable test` in compiler/: those are of
`src/` and `tests/` without `fuzz/`, and run where the command does, while many
read files by their paths from the repository's root.

[tests/compiler/README.md](tests/compiler/README.md) says how a case is
written. `--emit sil` and `--emit llvm-ir` print a stage's output instead of
building, and `-g` builds with DWARF debug information for lldb.

The first compiler was in C# (`src/`, released last as 0.9.3).
[docs/selfhost.md](docs/selfhost.md) says how it was replaced, and where each of
its tests went.

## Spelling

US spelling, in code and in text (#5039): `initializer`, `color`, `canceled`,
`optimize`, `behavior`, `center`, `license`; one `l` in `labeled` and
`signaled`, two in `cancellation`. It holds for names, messages, comments,
documents, tests and the names of files.
[tools/spelling/us.py](tools/spelling/us.py) knows the words: `--check` lists
those that are not, `--write` respells and renames. Names from outside (CSS's
colors, GitHub Actions' functions, protocols' codes), quoted text and data
from elsewhere stay as they are: `EXCEPTIONS` in that file is the one list of
them, each with its reason.
A branch begun before the repository was respelled goes onto it with
[tools/spelling/respell.py](tools/spelling/respell.py), which makes its
commits as they would have been after.

## Repository layout

```
docs/        design documents; docs/diagnostics/ is what `sable explain` prints
spec/        the language specification
examples/    sample programs, and a static site generator (examples/ssg)
compiler/    the compiler, written in Sable (#496), built as above
               src/Syntax          lexer, parser, trees, formatter
               src/Symbols         symbols, binding, type checking, lints
               src/SIL             the mid-level IR: lowering, memory-model checks, passes, interpreter
               src/CodeGen         LLVM IR and DWARF
               src/Driver          the `sable` command, packages, the build
               src/LanguageServer  `sable lsp`
lib/         the standard library, in Sable
runtime/     the C runtime native programs link
editors/     the VS Code extension and setups for other editors
benchmarks/  the benchmark suite and its history
tools/       syntax/generate.sb  generates the compiler's syntax
               bootstrap/          the pinned release and the stages built from it
               and the scripts for tests, benchmarks, fuzzing, Linux tests, the debugger
               and releasing (release/: package.sh, install.sh, install.ps1, the Dockerfile)
tests/       the test suite: compiler/ the compiler's, lib/ the library's
action.yml   the GitHub Action that installs a released toolchain
```

## Releasing

A release is a version tag. Set the version in
[compiler/src/CodeGen/BuildCache.sb](compiler/src/CodeGen/BuildCache.sb)
(`version`, what `sable --version` prints), merge it, then tag that commit:
either make a release on GitHub with a new tag `v<version>`, writing its title
and notes there, or push the tag, and the release is made with notes
generated from the commits:

```bash
git tag v<version> && git push origin v<version>
```

Before the tag, look at each issue the documents for users link to. What is said
of one that is closed goes; a closed issue is not a gap:

```bash
git grep -noE 'Rikarin/Sable/issues/[0-9]+' -- README.md docs spec ':!docs/04-*' ':!docs/selfhost.md'
gh issue view <number>
```

Measure the table of docs/10 §10.10 again where the release changes what loops,
closures or allocations cost.

[release.yml](.github/workflows/release.yml) then builds the compiler on
Linux x64, Linux arm64, macOS arm64 and Windows x64, each stage with
`--release`: stage 1 by the pinned release, as above, and the shipped
compiler by stage 1 (stage 2). Stage 2 builds compiler/ again with `--release` (stage 3), which
must be the same program (`bootstrap.py stages --release`), and a slice of
`tests/compiler` and of the library's tests runs on stage 2; either failing
fails the release. It packages it (`tools/release/package.sh`, with the standard library's
build cache prewarmed and the LLVM library `tools/llvm/release.txt` pins
beside `sable`), installs each package with `tools/release/install.sh`
(`install.ps1` on Windows) and builds a program with it, and puts the
archives, `SHA256SUMS`, `install.sh` and `install.ps1` on the GitHub release
and the Linux archives as `ghcr.io/rikarin/sable:<version>`,
and as `:latest` where no higher version is released.
The tag must match the version, or nothing is published. Dispatched on a
branch (`gh workflow run release.yml --ref <branch>`), it does everything but
publish.

Moving the pin to the release is the release's last step (#705): compiler/
can use what a release adds to the language and the compiler only once
`tools/bootstrap/release.txt` pins it. Once the release is published,
release.yml's `pin` job opens a pull request `The bootstrap pin is
<version>` that writes it (`bootstrap.py pin <version>`, from the
release's `SHA256SUMS`). A pull request opened by the workflow's token
starts no workflow: close and reopen it so that CI builds compiler/ with
the new release, then merge it. The job can open it only while the
repository allows it (Settings, Actions, General: "Allow GitHub Actions to
create and approve pull requests"); without that, as for 0.11.0, it pushes
the branch `release/pin-<version>` and fails, and the pull request is opened
from that branch by hand. ci.yml's `bootstrap` job fails a push to
master whose pin is not the latest release (a pull request only warns). By
hand, should the job not have run:

```bash
python -I tools/bootstrap/bootstrap.py pin <version>   # writes tools/bootstrap/release.txt
```

A new build of the LLVM library (a release of SableLang/LLVM) is pinned
the same way, by hand:

```bash
python -I tools/bootstrap/bootstrap.py pin-llvm <version>   # writes tools/llvm/release.txt
```

## The tests

The compiler's tests are files that run a `sable` binary, in
[tests/compiler/](tests/compiler/), a directory for each layer of
`compiler/src/`: `syntax/`, `symbols/`, `sil/`, `codegen/` (native code and
the runtime), `packages/`, `cli/` and `lsp/`. `tools/compiler-tests.py` runs
them, side by side on the processors, and
[tests/compiler/README.md](tests/compiler/README.md) says how a case is
written. Some properties are tested over whole directories, not single files:

- Every file in [examples/](examples/) parses as a complete compilation unit
  with no diagnostics and an exact round-trip.
- [tests/corpus/](tests/corpus/) and [tests/programs/](tests/programs/) hold
  programs that must compile with nothing to say.
- [tests/negative/](tests/negative/) holds programs that must fail. Each line
  that should fail says, in a comment, the exact diagnostic it produces.
- `lib/`, `examples/` and the test corpora must be formatted (`sable fmt`).
- Every diagnostic code must have a page in [docs/diagnostics/](docs/diagnostics/).
- Native programs are also run in the SIL interpreter, and the two must agree.

The whole of `tests/compiler` takes hours on one machine; what a change
reaches is far less. `tools/affected-tests.py` maps a branch's changed files
(since its merge base with `origin/master`, edits and new files included) to
the test files of `tests/compiler`, the compiler's unit tests
(`compiler/tests`), library modules, doc examples and coverage they can
affect, with the reason for each, and `--run` runs that
plan under `nice`:

```bash
tools/affected-tests.py
tools/affected-tests.py --run
tools/affected-tests.py --files runtime/tasks.c
```

It tests the checkout's `lib/` and `runtime/`, whatever library the `sable`
it runs was built with: it sets `SABLE_LIBRARY_SOURCE` to the checkout,
unless you have set it.

It maps by layer, by name and by use, so it is a floor: tests whose expected
text a change alters still need a grep, and CI runs everything.

Most of `tests/compiler/codegen` compiles a program and runs it, natively,
and with `agree: interpret` in the interpreter too. What keeps it quicker:

- **The standard library checked once.** Once a build (or a `sable check`)
  has checked the library's every body, and lowered and verified its every
  function, with a program that could not change any of that, the next such
  build checks only
  its own bodies and lowers only the library functions it reaches
  (`LibraryCheck`, `compiler/src/Driver/LibraryCheck.sb`): a small program
  binds a few of the library's files, not all of them. It is remembered for
  the process and in
  `$SABLE_HOME/cache/library-checked`, under a hash of the compiler, and of a
  checkout's library by the contents of each module and those it imports. A
  program that extends a library type, subclasses a library class or brings
  its own file of a library module has the whole library checked with it,
  as before; `SABLE_CHECK_LIBRARY=1` does that for every program, to compare
  against.
- **Both ways of checking a package.** `sable check` checks a large package's
  modules each by itself, against the interfaces of what it imports
  (`ModuleChecks`, docs/05 §5.4), and any other whole; `SABLE_CHECK_MODULES=1`
  checks any package of two modules the first way, and `=0` none, to compare.
- **A check after an edit.** `sable check` of a package of 200 KB or more goes
  by what the check before found of the bodies not edited (`BodiesRecord`,
  docs/05 §5.4); `SABLE_CHECK_BODIES=1` does so for any package, and `=0` for
  none. `tools/fuzz/checks.py` holds the two to the same answer over random
  edits.
- **Both ways of declaring the library.** A build against the cache takes the
  standard library's declarations from its entry rather than its source
  (docs/05 §5.4, "Declarations from the interface").
  `SABLE_LIBRARY_SYMBOLS=interface` makes every compilation that can take
  them from symbols made in the process — CI runs `tests/compiler/symbols`
  both ways — and `SABLE_LIBRARY_SYMBOLS=source` makes builds declare the
  source, to compare against.
- **Native builds where they matter.** A case that holds native code and the
  interpreter to the same answer runs the program natively (`run: run`) and
  in the interpreter (`agree: interpret`); the rest run in one of them.
- **Generic code compiled once.** Every build specializes generic
  functions for their type arguments; one is compiled once only where a
  call opens a `Type` or recurses polymorphically (docs/06 §6.2). A test of
  compiled-once code reaches it one of those two ways.
  `SABLE_GENERICS_TRACE=1` prints, for each generic function such a call
  reaches, whether it was compiled once and, if not, the expression that
  kept it specialized.
- **Shards in CI.** CI runs `tests/compiler` in shards on each OS
  (`tools/compiler-tests.py --shard <i>/<n>`), each test file in one of
  them, balanced by the seconds each file took
  ([tools/ci/compiler-test-weights.txt](tools/ci/compiler-test-weights.txt),
  which `--weigh` writes again from the times the shards upload), and the
  library's tests the same way (`tools/library-tests.py --shard`,
  [tools/ci/library-test-weights.txt](tools/ci/library-test-weights.txt)).
  What has no weight counts as the median; a shard says how many that is,
  and CI shows a warning where it is more than a tenth, or a line is of
  what is gone.

New diagnostics get a code in `compiler/src/Syntax/ErrorCodes.txt` and a page
under `docs/diagnostics/`.

## Standard library

The library is Sable, in [lib/](lib/), one directory per module, embedded in
the compiler (with `#embed`, by `compiler/src/Library.sb`: every `.sb` file
of the directory). Its layout ([docs/06 §6.4](docs/06-runtime-and-stdlib.md)):

- **One public type per file**, named after it: `lib/Sable.Collections/Deque.sb`.
  A small helper type private to one type lives in its file; a family that is
  one concept (`Iterator` with `Sequence`, `Channel` with `ChannelIterator`)
  may share one; free functions go in a file named for what they do
  (`Sort.sb`, `Math.sb`). A large extension of a type for one feature may
  have its own file, `<Type>+<Feature>.sb` (`String+Sequence.sb`). Never
  several unrelated public types in one file. `lib/Sable.Core/` is flat.
- **Tests** are Sable, with `@test`: `tests/lib/<Module>/<Type>Tests.sb`, one
  file per type, one behavior per test, named as a sentence. Each module's
  tests are built as one program; `tools/library-tests.py` runs every module's.
- **`@discardable`** on a function called for what it does, whose result
  is extra information: a collection's `insert` (whether it was new),
  `remove`/`removeLast` (what went), a writer's `write`/`flush` (a count),
  a builder returning itself. Callers then write the call alone, not
  `_ = f()`. Not on a function whose result is the point: a query, a parse
  or decode, or something to keep or release (a handle, a task, a process,
  a file, a subscription), whose result dropped is likely a bug the
  unused-result lint (S3308) should keep catching. A method name means the
  same in every type that has it, so it gets the same answer in each.
- **Doc comments** on every public declaration, with a ```` ```sable ````
  example where useful. `sable test --doc lib/<Module>` runs a module's
  examples as tests, as CI does for every module, and `sable test --doc
  lib/<Module>/<File>.sb` one file's: the files read from disk stand in
  for the embedded ones of their names. An example is compiled as a part of
  the module, so it passes with an internal name, or with a `match` of a
  public union that is not `@frozen` and has no `default`, which a
  program's own module may not write.

Every file of the library is held to a coverage threshold by its own tests:

```bash
tools/stdlib-coverage.sh                     # every module
tools/stdlib-coverage.sh Sable.Collections   # some
```

For each module it runs `sable test --cover lib/<Module> tests/lib/<Module>/`,
which counts lines and branches in the library's code rather than the
tests', and prints each file's share of both. A file under its threshold in
[tools/stdlib-coverage.thresholds](tools/stdlib-coverage.thresholds) fails
it, as CI does: 85% of lines and 70% of branches by default, which every new
file must meet. An override is a line naming the file with its own minimums
and a `#` reason; those marked "raise me" are files that were under the
default when the check began — raise them as their tests grow, never lower
them; the script lists, at its end, those whose file is 10 points or more over
its line. A module with no tests yet is measured as run by nothing. `SABLE=...`
picks the `sable` to use (by default the compiler built in `compiler/`), and each
module's LCOV is left in `target/stdlib-coverage/`, with a `report.tsv` that
`tools/ci/coverage-report.py` prints as tables: the summary of CI's *Standard
library coverage* runs. To see one file's lines
not run, run the command above yourself: `sable test --cover
lib/Sable.Collections/Deque.sb tests/lib/Sable.Collections/`.

## Benchmarks

```bash
tools/bench/compare.py                  # against .NET, Rust and C
tools/bench/compare.py map-int words    # some
tools/bench/compare.py --base <sable>   # this branch over another compiler's build, counts gated
```

It prints a table of each benchmark's time in each language, measured the same
way in all of them (Sable's by `sable bench`), and CI's
*Benchmarks* runs have the same tables as their summary. Each benchmark is a
folder with its ports in it, under `benchmarks/library` (the standard library)
or `benchmarks/programs`; [benchmarks/README.md](benchmarks/README.md) says how
to add one. CI fails on a port that does not build or computes something else,
never on a time.

```bash
# Before and after, with a sable of before, built elsewhere:
sable bench benchmarks/library/map-int --job "before=sable=$BEFORE/sable" --job after=
sable bench benchmarks/library sha --job O2=-O2 --job O3=-O3
```

What the compiler's own commands cost, in the situations they are run in all
day (`check` after an edit, a build with nothing to do, a test), is

```bash
tools/bench/commands.py --compiler "$SABLE" --against "$BASE" --stages   # two compilers, in turn
tools/bench/commands.py --full --program ../Engine                       # the rest, and a program of your own
```

wall time, processor time and memory; [docs/selfhost.md](docs/selfhost.md)
has a table of them. `tools/bench/sample.py` is a profiler for Windows, for
what `--timings` has no line for.

## The syntax tree

Node classes are generated from [compiler/src/Syntax/Syntax.xml](compiler/src/Syntax/Syntax.xml).
After changing the schema:

```bash
sable run tools/syntax/generate.sb
```

That writes the compiler's syntax (`compiler/src/Syntax/*.g.sb`) from the
schema and from `SyntaxKinds.txt` and `ErrorCodes.txt` beside it. After
changing a file of `compiler/src/Syntax/` that is not Sable (`Syntax.xml`,
`SyntaxKinds.txt`, `ErrorCodes.txt`), run it: a new kind or diagnostic code
is a line in its list, its number the next free one of its range, and a
number is never used again (a retired one stays a comment).

The generated files are committed, and CI fails if they drift from their
sources (`sable run tools/syntax/generate.sb -- --check`).

The tree follows a red/green design (`Sable.Syntax`'s `GreenNode` and the
views over it, as Roslyn's): immutable, position-independent green nodes
shared between tree versions, with thin red facades created on demand. The parser is hand-written recursive descent with error recovery that
never drops text. Tokens it can't use become skipped-token trivia, and absent
ones are inserted as zero-width missing tokens.

That gives the full-fidelity round-trip invariant: concatenating every token's
full text reproduces the source byte for byte. It is enforced over the
repository's Sable files, hand-written cases, malformed input and random token
soup. Inputs the fuzzers have found losing or duplicating text are kept,
minimized, as regression tests.

An edit is applied to a tree (`compiler/src/Syntax/Incremental.sb`) reusing
everything the edit didn't touch. A one-character edit in a 10,000-line file reparses in about 1 ms. The
result must be exactly the tree a full parse would produce, token flags and
diagnostics included, and every incremental test asserts it.

The formatter (`compiler/src/Syntax/SyntaxFormatter.sb`, `sable fmt`)
renders a tree as canonical source, with no options.
Over every Sable file in the repository, formatting is tested to be idempotent
and never to change the tree.

## Seeing what the compiler made of a file

`sable dump tree <file.sb>` prints the syntax tree, every node, token and
trivia, including the missing tokens and skipped text error recovery
produces; `sable dump tokens` the tokens. `--emit sil` and `--emit llvm-ir`
print what a file lowers to (`sable build <file.sb> --emit sil`), and
`--function <name>` one function of it: of a file or a package, `sable dump
sil -p <member> --function <name>`; of the tests, `sable test --emit sil
--function <name>`.

## Fuzzing

`sable fuzz` is the toolchain's own fuzzer, for any package's `@fuzz`
functions (docs/05 §5.1). The repository's targets are the library's
readers, in [tools/fuzz/targets](tools/fuzz/targets) with their seeds and
dictionaries (`fuzz/<Module.target>/`, `.dict`), `fromBytes` in
[tools/fuzz/inline_layout.sb](tools/fuzz/inline_layout.sb), and the
compiler's own in [compiler/fuzz](compiler/fuzz) (#692): token soups and any
source through the parser (`Compiler.Syntax.`), any source through the whole
front end and the passes (`Main.frontEnd`), both mutated by the
grammar-aware `SyntaxMutator`, generated programs run several ways that must
agree (`Main.differential`), and the package resolver (`Main.resolver`).
The compiler's targets call checks its unit tests share
(`compiler/tests/<Layer>/`, which run each a fixed few times), so they are
built with them: `sable fuzz compiler/fuzz compiler/src compiler/tests
Main.frontEnd`. Each is fuzzed nightly; a new reader in the library wants a
target and a seed or two. Locally, as with the other fuzzers, keep runs
short:

```bash
export CC=$(brew --prefix llvm)/bin/clang                     # macOS: a clang with libFuzzer
# Windows: LLVM's clang (winget install LLVM.LLVM) has libFuzzer and ASan
sable fuzz tools/fuzz/targets --list
sable fuzz tools/fuzz/targets FuzzText.utf8 --runs 10000      # one process, to the first failure
sable fuzz tools/fuzz/targets FuzzText.utf8 --duration 5m
sable fuzz tools/fuzz/targets --replay                        # the saved inputs, with any clang
sable test tools/fuzz/targets                                 # the same, as tests
```

[tools/fuzz/edits.sb](tools/fuzz/edits.sb) looks for builds that reuse what
they must not: it edits a small package at random and compares each build
with a clean one (docs/05 §5.4). Run it for longer after a change to what a
build keeps, or to a key:

```bash
sable run tools/fuzz/edits.sb -- --compiler $SABLE --home target/edits/home --runs 20 --minutes 15
```

`gh workflow run "Nightly fuzz" --ref <branch> -f sable_fuzz_duration=30s`
runs the nightly targets shortly on a branch.

## Design documents

[docs/05-toolchain.md](docs/05-toolchain.md) and
[docs/06-runtime-and-stdlib.md](docs/06-runtime-and-stdlib.md) say what the
toolchain, the runtime and the library are.
[docs/04-implementation-plan.md](docs/04-implementation-plan.md) is the plan
that the first compiler, in C#, was built by: history, not kept up.
[docs/07-references.md](docs/07-references.md) is the annotated reading
list behind the design.
[docs/11-shared-libraries.md](docs/11-shared-libraries.md) says how a
distribution builds and installs the standard library and packages as shared
libraries.

## Commits

Write commit subjects as short plain-English sentences saying what is now true
(`git log --format=%s` shows the style), with a body that explains why. Reference
issues with `Fixes #N` or `Part of #N`. History below a release tag is never
rewritten: a fix to an older commit is a new commit on top.

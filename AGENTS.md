# Working on Sable: notes for coding agents

Sable is a Swift-like language. The compiler is Sable (`compiler/`, built by
the released compiler `tools/bootstrap/release.txt` pins) emitting LLVM IR;
the runtime is C (`runtime/`); the standard library is Sable (`lib/`).
[CONTRIBUTING.md](CONTRIBUTING.md) has the layout and the commands; this file
is what to hold to while changing things.

## Ground rules

- **Everything is the standard library.** No third-party libraries, no
  packages, even where an issue suggests binding one. C in `runtime/` only
  where an instruction or a system call needs it.
- **A compiler gap is fixed in the compiler.** Where the fix is too big for
  the change at hand, a workaround may stay only with an issue that shows the
  gap and names every place the workaround is used (file, line, what to undo),
  so it can be taken out when the compiler is fixed (#351, #352 are examples).
- **Breaking changes are fine:** there are no users. No deprecation shims.
- **One spelling for each thing.** Before adding API, look for what exists
  (and in other modules); extend it rather than add a rival.
- **Every library module is core or an extension,** listed in
  `lib/package.sb` (docs/06 §6.4). A core module never imports an extension,
  even through another (S3239, `tests/compiler/cli/library-tiers.sb`,
  `compiler/tests/Driver/LibraryTierTests.sb`); a new module gets a tier.
- **Every build specializes generics;** a generic function is compiled
  once only where a call opens a `Type` or recurses polymorphically
  (docs/06 §6.2). There is no switch to compile all of them once (#651).
- **US spelling,** in code and in text: names, messages, comments, documents,
  tests and file names (`initializer`, `color`, `canceled`, `optimize`,
  `behavior`, `center`). `python -I -X utf8 tools/spelling/us.py --check`
  lists what is not, and `--write` respells it. What stays (names and data
  from outside) is in its `EXCEPTIONS`, each with the reason; a new one is
  added there and nowhere else.
- Data from official sources (test vectors, RFCs, specs) may be downloaded
  into a scratch directory, treated as untrusted and never executed. Bulk
  data is not committed: a repeatable script goes under
  `tools/conformance/<area>/` and small tests under `tests/lib/`.

## Building and testing

```bash
# The released compiler: on PATH where it is installed (~/.sable/bin, sable.cmd
# on Windows, whose exe is ~/.sable/toolchains/<version>/sable.exe), else the
# pinned one, fetched: python -I tools/bootstrap/bootstrap.py fetch
BOOT=$(python -I tools/bootstrap/bootstrap.py fetch)
# Once: the LLVM library a compiler built from compiler/ emits code through
# (#926), into ~/.sable/llvm/<version>/, where it finds it.
python -I tools/bootstrap/bootstrap.py fetch-llvm
(cd compiler && SABLE_LIBRARY_SOURCE=$PWD/.. nice "$BOOT" -j 2 build --release)
export SABLE=$PWD/compiler/target/release/sable
python -I tools/compiler-tests.py tests/compiler/codegen/arc-tests.sb
$SABLE test tests/lib/Sable.Core
$SABLE test --doc lib/Sable.Core
$SABLE fmt --check lib tests/lib examples tools/fuzz compiler/src
tools/stdlib-coverage.sh Sable.Core
```

- Run from the repository root: tests find their data from there.
- `sable test` runs every test with the shared check on
  (`SABLE_CHECK_SHARED=1`, docs/02 §2.7), so a library test module is run
  once, with no mode of its own for it.
- After changing a file of `compiler/src/Syntax/` that is not Sable
  (`Syntax.xml`, `SyntaxKinds.txt`, `ErrorCodes.txt`), run `sable run
  tools/syntax/generate.sb`. A new kind or code is a line in
  `SyntaxKinds.txt` or `ErrorCodes.txt`, its number the next free one of its
  range, never reused.
- Build compiler/ with a released compiler (the installed one, or the
  pinned one `bootstrap.py fetch` gives, which is the same release), always
  with `SABLE_LIBRARY_SOURCE` set to the checkout: without it the release
  builds compiler/ against its own embedded lib/ and runtime/. Never with a
  compiler/target/ binary of another worktree, which may be stale or a stub.
  A change to compiler/ is tested with the compiler built from it.
- A change to `lib/` or `runtime/` alone needs no compiler built: run the
  released compiler with `SABLE_LIBRARY_SOURCE` set to the checkout, which
  reads them from there instead of the copies it embeds. A compiler built
  from compiler/ embeds them, and sees a change only once built again.
- Before calling a change done, run unfiltered the `tests/compiler` files it
  can touch and every test whose expected text or messages it changed (grep
  `tests/` for the old text). Selected tests alone have let red changes in.
  `tools/affected-tests.py` prints which `tests/compiler` files, unit tests
  of the compiler, library modules, doc examples and coverage a branch's change
  reaches, and `--run` runs them: start there rather than with a whole
  directory, and add what it cannot know (the old text's tests).
- Before a batch's pull request (once, by whoever opens it, not for each
  issue's commit), lint `lib` and `compiler/src` for every target, not only
  the host: code under `#if os(...)` or `#if arch(...)` is linted only
  for a target it is compiled for, and `repository-lint-tests` runs on each
  CI platform. For each of `x86_64-unknown-linux-gnu`,
  `aarch64-unknown-linux-gnu`, `x86_64-apple-macos`, `aarch64-apple-macos`,
  `x86_64-pc-windows-msvc` and `aarch64-pc-windows-msvc`, `sable lint lib
  --target <t>`, and in `compiler/` `sable lint --target <t>` (its tests too,
  as the package), must report nothing that test looks for (a redundant type in macOS's ARM-only AES code
  once cost a two-hour CI run).
- A case with `agree: interpret` builds the program natively and runs it in
  the SIL interpreter too; both must agree.
- The machine may be shared: `nice`, `sable -j 2`, one test run at a time,
  never the fuzzers except short bounded smoke runs.

## Tests

- New style (#107): `expect`, `require`, `expectThrows`, cases with
  `@test(arguments:)`, fixtures, `forAll`. `tests/lib/Sable.Text` is a good
  model.
- **No test may depend on the clock, the network or scheduling.** Use a
  `TestClock` for time; open gates (channels) in the order wanted instead of
  sleeping for an order; retry a bounded number of times where an external
  process must catch up. Loopback only, never the Internet.
- What a runner may lack (root, a pty, multicast, a time zone database,
  `sh`) is a `skip(if:)` with the reason, not a silent pass.
- Each library type has tests, doc comments with ```sable examples, and
  coverage of at least 85% of lines and 70% of branches
  (`tools/stdlib-coverage.thresholds` lists the exceptions, each with a
  reason).

## Benchmarks

- `benchmarks/library/<name>/` has the `@bench` program and its ports:
  `.cs` (.NET), and `.rs`/`.c` where those languages have an equal.
  `benchmarks/README.md` says how.
- The target is .NET at least, ideally Rust, in time **and memory**
  (`tools/bench/compare.py` prints both tables). Library code should not
  allocate more than .NET's without a reason.
- Judge by instruction and allocation counts (`sable bench --counters`) on a
  loaded machine, and by the Benchmarks CI table; no change may make a
  benchmark slower, bigger or allocate more.
- A Benchmarks run dispatched on a branch holds it to its base on the same
  runners (*Branch over base*, benchmarks/README.md): a rise in a
  benchmark's allocations, bytes, retains or releases, or in its
  instructions beyond the tolerance, fails it, unless
  `benchmarks/allowed-increases.tsv` lists it with a reason (a line for the
  change that needs it, removed by the next). So does a part of a program
  the compiler makes (code, data, debug information) that grew by more than
  1% (*Size of programs*, `tools/bench/compare.py --base <sable> size/hello`
  in seconds). A time there is flagged when
  it is outside the spread, never failed: read it, don't wave it off.
  `tools/bench/compare.py --base <base's sable>` runs the same locally.

## The library's interface

New library code must stay usable from the library's interface
(docs/05 §5.4): a generator, `lazy`, `comptime`, inline layout, hidden `some`
or an attribute of its own in `lib/` makes the whole library fall back to
source. `compiler/tests/Driver/LibrarySymbolsTests.sb` and
`compiler/tests/Symbols/LibrarySourceTests.sb` (`sable test compiler/src
compiler/tests`), `tests/compiler/cli/library-interface.sb` and the case
`a-warm-build-parses-no-file-of-the-standard-library` of
`tests/compiler/packages/build-cache-tests.sb` catch it.

## Platforms

Runtime C must build and behave on macOS, Linux and Windows, and report
unsupported on WASI, even if only macOS is at hand; CI is the first to run the
others. Mistakes that have broken CI before:

- Windows headers define macros (`small`, `hyper`, `near`, `far`,
  `interface`, `ERROR`, `min`, `max`…): include them where nothing else follows
  or `#undef` after.
- `fopen` with `"w"`/`"r"` is text mode on Windows: use `"wb"`/`"rb"`. Read
  a child's output as UTF-8 explicitly.
- Paths join with `\` on Windows: build keys and compare through `FilePath`,
  not by re-parsing text as POSIX.
- WASI is wasm32: pointers are 4 bytes, so layout assertions are per pointer
  width.
- Every function a C file calls is declared in `platform.h` or before use:
  the runtime is compiled as one unit, in a fixed order.

## Language habits

- `_ = expr` discards a value; `let _ = expr` is a lint warning.
- A function called for what it does, whose result is extra information
  (a collection's `insert`/`remove`/`removeLast`, a writer's `write`/`flush`,
  a builder returning itself), is `@discardable`, and its calls write no
  `_ =`. A function whose result is the point (a query, a parse, a handle,
  task, process or file to keep or close) is not, so dropping it is still
  caught (S3308). One method name gets one answer across types (#791).
- An `if let`/`while let` binding ends with the statement or the loop turn.

## Commits and issues

- No `Co-Authored-By` lines in commit messages.
- An attribute (`@flags`, `@test`) is written in backticks wherever GitHub
  shows the text: commits, pull requests, issues, releases. Bare, or in single
  quotes, it mentions the person of that name.
- `Fixes #N` only when every "Done when" item of the issue is truly met;
  otherwise `Part of #N`.
- A report or issue says what was not run or not verified, plainly.
- The open issues are the roadmap: by their labels `compiler`, `stdlib` and
  `runtime`, an `area: ...` and a `priority: ...`.

## Several issues at once

CI runners are the bottleneck: a pull request per issue costs an hour or two
of CI each. Several issues go to master through one pull request:

- One commit per issue (small, related issues may share one), each from its
  own session or branch.
- The commits are cherry-picked onto one integration branch. Conflicts and
  the tests they break are fixed there, each fix folded into the commit of
  the issue it belongs to (`fixup!` and `rebase --autosquash`), not left as
  a commit of its own.
- Locally, run what the batch can reach (`tools/affected-tests.py`), not
  every project; CI runs the rest once, for the whole batch.
- The pull request lists each commit with its issue and says what was run,
  what was not, and where conflicts were resolved.
- It merges with a merge commit, never squashed, so each issue keeps its
  commit.
- A job that found no runner or hit its time limit is re-run, not "fixed".

## CI

`ci.yml` (the compiler built on every platform by the pinned release, its
sharded `tests/compiler`, the library's tests and doc examples on it on Linux, macOS and Windows (`tools/library-tests.py`,
sharded), the bootstrap, WASI, iOS, Android, the VS Code extension, the
NumPy conformance job) runs on every push to master and every pull request.
A pull request runs what its change reaches (docs/05 §5.2.17, #629): the
`select` job (`tools/ci/select.py`) builds the shards and platform jobs from
`sable test --affected`, skipping what nothing reaches, and runs macOS and
Windows only for platform-sensitive changes (`PLATFORM_PATHS` there, a file
with `#if os(...)` or named for a system; #773). Label it `ci:full` (or
dispatch) to run everything; master runs everything after the merge.
`coverage.yml` (the thresholds), `benchmarks.yml` (the comparison tables),
`compiler-tests.yml` (the `tests/compiler` cases marked `nightly`) and
`fuzz.yml` run nightly at 03:42 UTC on master. All can be
dispatched on a pushed branch (`gh workflow run <file> --ref <branch>`)
before merging to master: dispatch coverage for library changes and
benchmarks for changes that can move them, rather than waiting for the night.
`quic-interop.yml` (Sable.Net.Quic in the QUIC interop runner against
quiche and quinn, tools/conformance/quic/README.md) runs only when
dispatched: dispatch it for changes to Sable.Net.Quic or its TLS.

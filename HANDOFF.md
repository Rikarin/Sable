# Handoff: the compiler in Sable (#496), temporary

Delete this file in the first commit of the next session. It is not meant
for master.

## Where things are

- Branch `claude/selfhost-179625`, worktree
  `.claude/worktrees/b7-android-90b285`. Nine commits are not pushed. The
  last pushed commit is the one before `bda42218`.
- **Push rule:** no push while a CI run on the branch is in progress. CI
  run 47646874773 was still in progress when this was written. Check it
  with `gh run view 47646874773 --repo Rikarin/Sable`. Push the batch only
  once it ends.
- All agent worktrees and branches are removed. The worktrees left are
  master, this one, and two temporary detached ones (`v07`, `v08`, under a
  scratchpad).

## Unpushed commits (oldest first)

| Commit | What |
|---|---|
| bda42218 | The port's build errors are written as the C# writes them (`Pipeline.formatted`, CRLF on Windows). Fixes the macOS and Windows selfhost CI red. |
| 232641e7 | C#: `sable check` of a package finds its files' `#embed` (PackageBuilder sets `SourceText.Directory`), with a CliTests test. |
| 6420b5e3 | The tuple workaround in Pipeline marked `TODO(#644)`. |
| 49c1d181 | `tools/selfhost/compare.py --jobs N`. |
| f37810c2 | Debug information ported (`LlvmEmitterDebug.sb`), and a `compare.py ir-debug` layer. |
| 0e9875bb | CI: 16 GB more swap for the Linux selfhost job. The runner was killed mid-build; the port's build peaks at about 13.3 GB. |
| bf6c644e | The SIL interpreter is whole (tasks, threads, files, processes, net, sandbox), plus `sable interpret`. The workaround in `SilSandbox.sb` is marked `TODO(#647)`. |
| 064df98a | The optimising SIL passes; `dump sil` and `dump ir` take `-O1` and above. |
| 945facb3 | `docs/selfhost.md`: -O1 and above. |

The merge of 064df98a with this branch conflicted in `Pipeline.sb`. The
resolution keeps `Pipeline.formatted` and uses the library's
`Platform.newline` for line ends (a compiler-only `lineEnd()` was removed).

## Verified

- On the merge with the interpreter (before the passes):
  - `dump sil` at -O0: 37 of 37 identical.
  - `dump ir` at -O0: 37 of 37 identical.
  - specialised mode, `tests/corpus`, `tests/programs` and `examples`.
- The interpreter agent ran every program with an entry point through
  `sable interpret`. All gave the same output and exit status as the C#
  interpreter, except `08-traceroute`, which neither compiler compiles.
- The passes agent, on its own branch (without bda42218):
  - -O1 and -O2: SIL 68 of 70 and IR 72 of 74 identical.
  - Both differences were `08-traceroute`'s error text.
- 232641e7: CliTests 26 of 26, and the 24 other CodeGen classes using
  PackageBuilder, 1,243 of 1,243.

## Not verified yet: do first

1. **The comparisons of the final merge (945facb3).** The build had
   finished; the comparisons were still running when this was written. Run:

   ```
   python -I tools/selfhost/compare.py sil --candidate compiler/target/dev/sable.exe --keep-going -O 0,1,2 --generics specialised --jobs 12 <files>
   python -I tools/selfhost/compare.py ir --candidate compiler/target/dev/sable.exe --keep-going -O 0,1,2 --generics specialised --jobs 12 tests/corpus/*.sb tests/programs/*.sb examples/*.sb
   ```

   - For `sil` at -O1 and -O2, leave out `examples/10-chat.sb` and
     `examples/10-orders-controllers.sb`. The C# runs out of memory on
     their `--each-pass` dump.
   - Expect everything identical, `08-traceroute` included (bda42218
     fixed its error text).
   - If so, correct the two sentences in `docs/selfhost.md` that still say
     `08-traceroute`'s error differs. One is in the interpreter paragraph,
     the other in the -O1 paragraph.
2. **Then push** (after the CI run ends), and dispatch CI with
   `gh workflow run ci.yml --ref claude/selfhost-179625`. Check:
   - the Linux selfhost job gets through the build with the extra swap;
   - macOS and Windows selfhost are green.

## Known red not caused by this branch

- CodeGen tests 1 on Windows: `TaskStatisticsTests.aSleepingTaskIsCounted`
  (Sable.Concurrency) is a scheduling flake.

## What is left of #496 (see docs/selfhost.md and `TODO(#496)` in compiler/)

- `sable build` and `sable run` still compile at -O0 only
  (`BuildCommand.sb`, `PackageBuilder.sb`). The passes exist; wire
  `-O<level>` through.
- The unspecialised generics mode is not compared over the whole corpus.
  For `examples/02-shapes.sb`, the globals come out in a different order,
  -O0 included.
- `-Os` and `-Oz` are not compared. `CallProfile.cs` is not ported.
- The library's own bodies are not checked (`Library.CheckFor`).
- Not ported: a package's generators and their caches; `PluginImports`;
  the rest of `Coverage.cs`; `--deny-reflection`; ARC checks; a library's
  build (no entry point).
- Without `--each-pass`, the C#'s SIL for 10-chat carries 1,876 more
  library functions than the port's. Not looked into.
- Interpreter differences from the C#:
  - sockets, pipes, watches and signals are polled every millisecond
    (there is no readiness API);
  - `library_symbol` has no address to give;
  - `net_send_file` and `net_adopt` are unsupported.
- Workarounds for C# compiler gaps: #644 (tuple conversion, in
  `Pipeline.sb`) and #647 (abstract member called directly, in
  `SilSandbox.sb`). Fix them in the C# compiler, then undo the workarounds.
- Incremental builds and package dependencies in the port's driver.
- The port's build peaks at about 13 GB of memory.
- Not run on this branch:
  - the full CodeGen tests;
  - library tests in the three modes;
  - Linux and macOS runs of the interpreter.

## Handy

- Environment (Git Bash):

  ```
  export PATH="/c/Program Files/LLVM/bin:/c/Program Files/dotnet:$PATH" DOTNET_ROOT="C:/Program Files/dotnet"
  ```

- Build the port, in `compiler/`:

  ```
  ../src/Sable.Driver/bin/Debug/net11.0/sable build
  ```

  It takes 2 to 5 minutes and gives `compiler/target/dev/sable.exe`.
- Parallel builds and tests are fine on this Windows machine.
- Commits say `Part of #496` and carry no Co-Authored-By line.

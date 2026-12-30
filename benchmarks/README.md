# Benchmarks

A folder for each benchmark, with the Sable program and its ports side by side:

    library/map-int/map-int.sb    Sable
    library/map-int/map-int.cs    .NET
    library/map-int/map-int.rs    Rust
    library/map-int/map-int.c     C, where there is one
    library/channel-bounded/channel-bounded.go   Go, where there is one

- `library/` — the standard library, a benchmark for each type or function
  worth timing: `@bench` functions (docs/05 §5.1). A port exists where the
  language's own standard library has an equal; where none has, the Sable
  program is alone, so that a slowdown is seen.
- `programs/` — whole programs, for the language itself: each has a `main`,
  and a `@bench` function that measures what that does. `startup` is a program
  that does nothing, measured whole and not by the harness. The C ports follow
  [rules of their own](programs/README.md).
- `concurrency/` — tasks, as jobs of no worker, one and one a core
  (`tools/bench/concurrency.sh`); `sleepers`, whose point is what a process
  holds, is a program. `compare/` is the same in .NET, Swift and Go, which
  the script runs after, each where its compiler is on the PATH; the
  *Benchmarks* workflow's `concurrency` job runs it all, its output the
  run's summary and its artifact `concurrency.txt`.
- `support/` — the .NET ports' project and runner, and the Rust, C and Go
  ports' shared sources.
- `history.tsv` — the programs' times and ARC counts by commit, of the whole
  process (`tools/bench/run.py --record`): the date, the commit, with `+` for
  uncommitted changes, the program, milliseconds, allocations, retains and
  releases. `sable bench --history` adds rows of the same columns, of an
  operation.

`tools/bench/compare.py` runs `library/` and `programs/` in every language and
prints the tables; CI's *Benchmarks* runs have them as their summary and their
artifact, `benchmarks.md`. CI splits them over four runners (`--shard 1/4` to
`4/4`, every fourth benchmark each), so a row's times are of one runner:
compare within a row, not between shards. Sable's side alone is `sable bench`:

```bash
tools/bench/compare.py
tools/bench/compare.py map-int programs/sort
sable bench benchmarks/library/map-int --job "master=sable=$MASTER/sable" --job this=
sable bench benchmarks/library regex --counters
```

The first of the last two compares this library and compiler with another's,
built elsewhere; `--compare master` would build the benchmarks as they are at
`master` with this compiler, whose library is its own.

## How it is measured

The same way in each language: Sable's by the harness, and the ports by
`support/dotnet/Program.cs`, `support/rust/bench.rs`, `support/c/bench.h` and
`support/go/bench.go`,
which do what the harness does and print their samples for `compare.py`.

- Each benchmark runs in a process of its own. Its input is made once, and is
  not measured.
- It is run until that takes an eighth of a sample's 20 ms, the iterations
  doubling, to learn how many make a sample; then for a second of warm-up, and
  on until it has stopped getting faster, for three at most. .NET's JIT needs
  the most of that; the others are given it too.
- Then 15 samples, or as many as a second allows once there are five.
- A sample's time is **processor time**, of every thread — .NET's collector's
  and JIT's among them — and of the processes it waited for. It is less at the
  mercy of what else the machine does; and what only waits costs nothing.
- The table has the median, of an operation: what the body does, once.
- What an operation allocates is counted of every thread, apart from the
  samples: for Sable, objects and buffers as the allocator rounds them, and
  apart from them raw memory's blocks (`NativeMemory`, `RawPtr`) and their
  bytes as malloc is asked for them, which `sable bench` shows as `native`
  and `compare.py` adds to Sable's bytes and count; for
  .NET, `GC.GetTotalAllocatedBytes`; for Rust, by a global allocator, and for C,
  by `malloc` and its like as the port calls them, of the sizes asked for, in a
  build of the port that is not timed; for Go, by `runtime.ReadMemStats`, in a
  run that is not timed. What a block grows to counts whole.
- Every port computes something that depends on all its work, and it must be
  what the Sable benchmark's `check` is.
- *Whole processes* is another thing: the processor time of a process from its
  start to its end, cold, the median of seven. There a .NET program starts its
  runtime and is compiled as it runs, and a Sable one is what it is.

## The tables

`### Standard library` and `### Programs`, a row a benchmark, or a case of one
(`aes-gcm(64, 100000)`):

| column | |
|:--|:--|
| benchmark | the folder's name, and the case's arguments |
| Sable, .NET, Rust, C, Go | processor time an operation, with its unit, three digits; the fastest in bold; `—` without a port, or where the system has not what the port measures (a line under the tables says so); what went wrong, where it did |
| vs .NET, vs Rust, vs C, vs Go | Sable's time over the other's |

`### Memory: Standard library` and `### Memory: Programs` have the bytes an operation
allocates, in the same columns, and how many allocations Sable's, Rust's, Go's and
C's are (.NET does not say; Sable's are objects, without their buffers, and raw
memory's blocks). A dash under *vs* is where the other allocates
nothing; the means are of those where both allocate more than 1 KB, as less is
mostly the line the benchmark returns.

`### Elapsed` has the time by the clock, in the same columns, of the benchmarks
tagged `wall` (`@bench(tags: ["wall"])`): the parallel ones, whose processor time
is much the same however many threads share it.

The last row is the geometric mean of each ratio, and of how many. `### Whole
processes` has the same columns in milliseconds; and
`### Failures`, when there are any, says what did not build, run or agree,
which the script exits with 1 for.

## Branch over base

The tables above compare languages within one run; between runs they move
with the runner (20–70% at once, every language alike, has been seen). So a
Benchmarks run dispatched on a branch also holds it to its base, on the same
runners (#789):

```bash
gh workflow run benchmarks.yml --ref <branch>               # base: the merge base with master
gh workflow run benchmarks.yml --ref <branch> -f base=v0.12.0 -f full-ab=true
tools/bench/compare.py --base "$BASE/sable"                 # the same here, SABLE the branch's
tools/bench/compare.py --base "$SABLE" --base-env SABLE_LIBRARY_SOURCE=$MASTER_CHECKOUT  # a lib/ change
```

The base's compiler is a release where the base is the tag of one, else
`ci.yml`'s artifact of that commit where it is still kept, else built beside
the branch's. Each of four shards (`against-base`, beside `compare`) builds
its benchmarks with both compilers, each folder a program of its own on each
side, as the tables' are, and runs them. (In one program, what a benchmark is
compiled to depends on the others: the inliner takes a function's only call,
and weighs one of several, so a benchmark more, or one changed, moved others'
instructions, #1157. `sable bench --apart` does the same for each benchmark
of a package.)

- **Counts, every benchmark**: one brief run of each side, an iteration
  counted. Allocations, bytes, retains and releases are exact, so any rise
  fails the run, unless `benchmarks/allowed-increases.tsv` lists it (the
  benchmark, the counter or `*`, and why, tab-separated; a line is for the
  change that needs it: one the file has at the base too allows nothing, the
  report names it under *Lines of the base*, as it does one that nothing rose
  by under *Lines not needed*, and the next change removes it). Instructions, where
  the runner gives them to `sable bench --counters`, fail above 1%
  (`--instructions-tolerance`). Counts that differ are taken twice more on
  each side; one a side's own runs disagree on is *unsteady* (threads),
  shown and not held to.
- **Instructions under cachegrind** (`-f cachegrind=base64,map-int`, or
  `all`; off by default, as it is slow): the brief run's whole process under
  valgrind, from the runner's apt, the same on any machine; the same
  tolerance.
- **Time** of the benchmarks the change can reach (`tools/affected-tests.py
  --benchmarks`: every one for a compiler change, or one to Sable.Core,
  Sable.Testing or the runtime's core; else those importing a changed module,
  or one that imports it, and those whose `.sb` changed), of those whose
  counts moved, and of all with `-f full-ab=true`: the two sides alternated,
  three launches of each, five samples a launch, after 200 ms of warm-up —
  fifteen samples a side, as the tables have, taken in turns.
- **Size of programs** (#6556, `tools/bench/sizes.py`): what each side's
  compiler makes of the same few programs, below.

`### Branch over base` has a row a benchmark:

| column | |
|:--|:--|
| time | the branch's median over the base's, and in brackets the lower quartiles' ratio to the upper's (the spread); `—` where not timed |
| (flag) | `slower` or `faster` where the two middle halves do not overlap; `placement (slower)` or `placement (faster)` where they do not and yet both sides count the same and execute the same instructions, within 0.1% (below); nothing else is a change |
| allocations, bytes, retains, releases | the branch's, an operation; `base → branch` where they differ, **bold** where that fails, `(allowed)` where listed, `(unsteady)` where not held to |
| instructions | the branch's, and its ratio to the base's; `—` where the machine gives none |
| instructions (cachegrind) | the same, under cachegrind, when asked for |

`placement` is the same code at another address, not a change of it (#1153).
Functions start on multiples of 16 bytes and loops' headers on multiples of
32 (docs/06 §6.2, *Code alignment*), while a processor caches instructions by
64: what lies before a function, a longer `crypto.c` or another benchmark,
decides whether its loops start at 0 or 32 in a line. Linked alone and beside
another benchmark, each of these is the same length, with its loops at the
same offsets in it, 32 bytes further along a line (Windows x86-64):

| | the hot function at, mod 64 | loops of it | 64-byte lines each takes |
|:--|--:|--:|--:|
| `frozen-int`, `look` | 0 → 32 | 37 bytes | 1 → 2 |
| `locale-of`, the timed closure | 0 → 32 | 34 and 26 bytes | 2 → 1, 2 → 1 |
| `snappy-decompress`, the timed closure | 0 → 32 | 124 and 49 bytes | 2 → 3, 1 → 2 |

What that costs depends on the processor: CI's gave 1.07–1.17× on these
three, a Core i7-13700K nothing that could be told from its noise on
`frozen-int`. Aligning every function that has a loop to 64 bytes would hold
it still, and add 1.25% to the code of every program (3% where all functions
are), so the comparison says what it is instead: do not look for its cause in
the change, nor take a `placement (faster)` for a gain. Where the machine
counts no instructions the two cannot be told apart, and the flag is `slower`
or `faster`.

and then *Counts that rose*, *Increases allowed* and *Not compared*: a
benchmark or a program the base does not build. That fails the run unless the
change wrote or changed it, and so does a run that compared nothing: a base
whose compiler does not work holds nobody to anything.

### Size of programs

`### Size of programs` has a row for each build of a program: the bytes of its
code, its data, its debug information and the rest (symbols, relocations and
headers), `base → branch` where they differ. A size is the same on every
machine and every run, so there is one build of each side. A part that grew by
more than 1% (`--size-tolerance`), or by more than 256 bytes where that is
more, fails the run, unless `benchmarks/allowed-increases.tsv` lists it; every
smaller change is shown.

| program | what it is | builds |
|:--|:--|:--|
| `hello` | `examples/01-hello.sb` | all, and linked with the runtime for Linux |
| `memory-tiers` | `examples/03-memory-tiers.sb` | all |
| `many-types` | made by the script: 120 types, each as an optional, in an array and in a generic type, cast to a protocol every optional is one of | all |
| `shop` | `examples/06-shop.sb`, with dependency injection | Linux's three, and `-O2` for Windows and wasm32 |
| `shared` | `hello` on shared libraries, and the standard library as one | Linux, `-O0 -g` |

*All* is `-O0 -g`, `-O2` and `-Os` for Linux, and `-O0 -g` and `-O2` for
Windows and wasm32, each an object (`--emit obj`), so that any machine makes
every one with no C compiler, linker or C library of the target. The linked
ones need an x86-64 Linux, or its sysroot, and are left out elsewhere; an
object of `shared` cannot be had without them, as what a program compiles
itself is what the library, linked, does not export.

*Programs that grew* says of each part that fails which of its sections grew,
and which kinds of symbol, with their number where it changed:

    - memory-tiers, wasm32 -O0 -g: code +11,317 bytes, 322,910 → 334,227 (+3.50%)
      - sections: `code` +11,317
      - kinds of symbol: `functions of Sable.IO` +6,455; `functions of Examples` +3,646; `destroy` +711

A symbol's kind is how its name starts (docs/05 §5.4, *Symbols*): a table or a
function the compiler makes for a type (`$boxer`, `witnesses`, `type`,
`deinit`), or `functions of` a module.

```bash
tools/bench/compare.py --base "$BASE/sable" size                    # these alone
tools/bench/compare.py --base "$BASE/sable" size/hello size/shop    # without `shared`, in a minute or two
```

A rise that is meant is a line of `benchmarks/allowed-increases.tsv`:
`size/shop(linux -O2)`, `size/shop` for its every build or `size` for every
program; then `code`, `data`, `debug`, `other` or `*`; and why. The programs
are the branch's sources on both sides, but the library is each compiler's
own, so a program grows by what a change adds to the library, too.

The programs are dealt to the shards as the benchmarks are. `shared` is the
one that costs: it compiles the whole standard library with each compiler, one
after the other. That is some five minutes each on a runner, by what `ci.yml`
takes for the same library for ARM, and is the fourth shard's; the others
together took two minutes for both sides on an i7-13700K with other work
beside it.

### Where and what it costs

The nightly run on master has no base and none of this. What it costs, estimated (not yet measured on CI): the base's
compiler, built beside the branch's (12 minutes of a runner, none of the
run's time) unless reused; and on each of four runners beside `compare`'s
(whose shards took 14–19 minutes in the batch-5 run), the shard's
programs (some 65 folders, two of each, four built at a time), the counts (one to two
seconds a benchmark, some 70 a shard) and the times of what the change
reaches (two to three seconds each): 12–20 minutes, so the run ends about
when it did.

## Locks

`tools/bench/locks.py` is for how long a thread looks at a held `Mutex`
before it sleeps (`runtime/locks.c`), which `sable bench` can't settle: the
best numbers are the processor's, and `pipe` jumps between two times by
itself (#1023). Its reader and writer either hand over at every write, some
20,000 reads a turn, or the reader finds several writes at once, some 10,000
or fewer; a turn of the second takes about twice as long. On the two threads
of one core they mostly hand over, on two cores seldom, and where they run is
the scheduler's doing, so that one program measured twice may differ by as
much. The script gives `pipe` the two threads of one core, then one of each
of two cores, runs a fixed number of turns of each side in turns, and prints
each round's ratio to the first side with its quartiles, and how often a lock
was found held and slept for. `again` is the checkout's side once more: a
difference no greater than between those two is none. Other work on the same
processors undoes it: `pipe`'s quartiles were 0.98–1.03 on a quiet pair and
0.57–1.29 on a busy one.

```bash
SABLE=$PINNED tools/bench/locks.py --base "$SABLE_0_16_0" --side 14-128-16
gh workflow run benchmarks.yml --ref <branch> -f only=locks     # on CI's processors
```

x86's numbers (14 looks, pauses doubling to 256, letting others run from 16
on) were chosen by run 50147258308, on every processor it met, and on an
i7-13700K. Processor time over 0.16.0's (on the i7, over that of 0.16.0's lock
in today's library), 128 pauses beside them in brackets:

| processor | 2 threads at a `Mutex` | 8 | 100 | `pipe`, one core | two cores | all |
|:--|--:|--:|--:|--:|--:|--:|
| Xeon 6973P-C | 0.75 (0.83) | 0.51 | 0.47 | 0.91 (0.92) | 0.75 (0.78) | 0.73 (0.73) |
| Xeon 8573C | 0.74 (0.80) | 0.44 | 0.50 | 0.96 (0.96) | 0.77 (0.85) | 0.85 (0.88) |
| EPYC 9V74, twice | 0.86 (0.89), 0.79 (0.81) | 0.49–0.52 | 0.71–0.74 | 0.98 (0.98) | 1.03 (1.01) | 1.03–1.08 (1.01–1.02) |
| AMD family 25 (Windows) | 0.58 (0.61) | 0.52 | 0.57 | 1.10 (1.01) | 1.00 (0.96) | 1.04 (0.97) |
| i7-13700K (Windows) | 0.85 (0.88) | 0.76 | 0.32 | 1.00 (1.00) | 0.82 (0.84) | 0.98 (0.97) |

`channel` was 0.96–1.01 and `channel-bounded` 0.82–0.99 there; `rw-lock`,
`os-pipe` and `process-pipe`, whose waits are not these, were the same within
their spreads, as everything was with ARM's own numbers on Linux (`pipe` 0.84,
`Mutex` 0.92 with 8 threads) and on an M1, where `pipe` was 1.09, its
quartiles 1.02–1.12, and 1.05 with 0.16.0's lock itself. What is slower is
`pipe` on AMD's, by 3 to 10%, and it is the price of the longest pause: two
threads that only hand over to each other find a lock let go no sooner than
their pause ends. Eight threads at one lock pay half as much for it, so it
stays.

With more threads than processors a lock's waiters must not spend what the
holder needs (#931). Held to four processors of an i7-13700K (Windows, other
work beside it), `sable dump sil -O2` of `examples/09-todo-api.sb`, whose
passes run across the jobs, took 124–138 thousand million cycles with 24 jobs
and 127–136 with four, and two of them at once, 48 threads on the four, 135
each. `mutex-threads` took 0.28 with one thread, 0.32 with 8 and 0.55 with
100, their making and ending included; `alloc-threads` 0.47, 0.90 and 1.12,
where before a thread owned the slabs it takes blocks from (#1250) it took
0.54, 0.97 and 1.20.

Nor may a thread call the system with a size class's lock held (#1850):
`alloc-live`'s eight threads, each building up 32 MB of objects of one size,
took 125 ms on Windows where those of eight sizes took 76, and take 70 as
those do. On Linux they wait in the system, for its lock of the address
space, so slabs are mapped up to sixteen at a time there: eight threads of
128 MB each, of one size, went from 970 ms to 340.

Other numbers change when a thread sleeps, and so which of a lock's sleeps
and wakes meet: `tools/bench/rw-lock-churn.sb` makes RwLocks one after
another with readers sleeping for writers, and fails a run that hangs. Run it
a few hundred times after such a change (#1249 hung once in some 75 runs).
`tools/bench/rw-lock-model.py` goes through every order in which a few
threads can take the `RwLock`'s steps, and fails where one sleeps with nothing
left to wake it: change it with the lock, and run it (`--fault all` too, which
breaks a step at a time to see that it is found).

## Adding one

Make `library/<name>/<name>.sb`, a module with a `@bench` function that takes a
`Bencher`, makes its input, and gives `iterate` a body that takes some tens of
milliseconds and returns a line that depends on all its work, which `check` is
given. Sizes are `@bench(arguments:)`, not copies. A body that does the same to
the same input many times over puts a `blackBox` in its loop, or the optimizer
may do it once. Each folder is built as a program of its own: what the optimizer
inlines depends on what else there is. So that several can be built as one all
the same (`sable bench benchmarks/library`), a module has a name of its own.

Then its ports, named the same. They compute the same line, keep the checks
(integer overflow and bounds), and use nothing outside their language's
standard library, where .NET's includes `System.Numerics.Tensors` and `System.IO.Hashing`. What they
write, they write in the directory they are run in, and remove.

- .NET: a static class named after the folder (`LibraryMapInt`) with
  `[Benchmark("library/map-int")]`, or one such for each case with its
  arguments, and `public static string Run()` — or `Setup(...)`, which makes
  the input and returns the `Func<string>` to measure, and perhaps `Cleanup()`.
- Rust: `bench::run(|| ...)` in `main`, after what makes the input. A port of
  every case of one with arguments reads the case it is run for from
  `bench::case()`: `compare.py` passes it as `--case ("random")`, and it is
  given without its parentheses and quotes.
- C: `BENCH_MAIN(run)`, or `BENCH_MAIN_WITH(run, setup)`; the line is said
  with `bench_printf`.
- Go: `package main`, built with `support/go/bench.go` beside it (Go
  builds named files of one directory only: `compare.py` copies the two into
  one), and
  `benchRun(func() string { ... })` in `main`, after what makes the input. A
  task is a goroutine, and its awaited value a channel of room for one. Go
  checks bounds but does not trap on overflow.

A port run without arguments does its work once and prints the line.

### From the old format

A library benchmark used to be a program: `@main`, and a line printed. `compare.py`
leaves such a folder out and says so. To convert one:

1. `import Sable.Testing`; rename `main` to `fn run() -> String`, and return the
   line in place of printing it. (`async`, `throws` stay.)
2. Add, below it,

   ```sable
   @bench
   fn measure(_ b: Bencher) {
       b.check(b.iterate { run() })
   }
   ```

   or, for an async one, `async fn measure` and
   `b.check(await b.iterateAsync { await run() })`; `try!` for one that throws.
3. Where making the input takes a share worth speaking of, move that into
   `measure` and give it to `run`; in .NET, `Run()` becomes `Setup()`, which
   makes it and returns `() => Run(input)`.
4. The .NET class is named after the folder, `LibraryMapInt`. A `Run()` of the
   whole needs no other change.
5. Rust: the module of `support/rust/bench.rs`, and `bench::run(|| { ... })`
   whose last expression is `format!(...)`. C: `main` becomes `static void run(void)`,
   `printf` becomes `bench_printf`, and `BENCH_MAIN(run)` ends the file.

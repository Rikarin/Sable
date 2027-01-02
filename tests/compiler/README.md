# The compiler's tests

Each test here runs a `sable` binary and compares what it prints with what is
expected. The tests are the compiler's specification: they held the C#
compiler (up to 0.9.3) and the compiler written in Sable (`compiler/`) to
the same text, and hold the latter now (#496).

```bash
python -I tools/compiler-tests.py                         # all, with compiler/target/dev/sable (or $SABLE)
python -I tools/compiler-tests.py --sable compiler/target/dev/sable.exe tests/compiler/syntax
python -I tools/compiler-tests.py --filter expressions    # cases whose name holds the text
python -I tools/compiler-tests.py --bless tests/compiler/syntax/lexer.sb   # write the .out
python -I tools/compiler-tests.py --deny-skips tests/compiler/codegen/wasi-tests.sb   # a skip fails the run
```

`--jobs N` runs N cases at once (default: the processor count), `-v` names
each case, `--keep` keeps each case's directory, `--times` says how long each
test file's runs took, the slowest first, `--list` names the cases it would
run. Run from the repository root. The directory names the compiler's layer: `syntax/`, `symbols/`,
`sil/`, `codegen/`, `lsp/`. Command-line behavior is under `cli/`, packages
(cases of several files with a `package.sb`) under `packages/`.

A program's test builds it natively and runs it (`sable run`, an optimized
build, as a user's is), with `env: SABLE_CHECK_LEAKS=1` so that it must free
what it allocates, and with `agree: interpret` runs it in the SIL interpreter
too (`sable interpret`, an unoptimized debug build), which must print the
same and end the same way: a trap is its report on standard error and exit
status 134 from both.

## In CI

CI runs these tests on the compiler. `ci.yml`'s selfhost job builds it
with the pinned release (`--release`) on Linux, macOS and Windows and
uploads it; its selfhost-tests job runs the tests on it in shards, a job
each, on each OS:

```bash
python -I tools/compiler-tests.py --sable compiler/target/release/sable --shard 2/3 --nightly skip
```

`--shard i/n` runs the test files of the i-th of n shards. Each file is in
exactly one, and the split depends only on the files and their weights, so
it is the same on every machine: the heaviest file goes first, each to the
shard weighing least so far. A file weighs the seconds its cases took in CI
(`tools/ci/compiler-test-weights.txt`; one not listed weighs its
cases by what one takes in the median file of its directory).
Each shard uploads its files' times (`--record <file>`, the artifacts
`compiler-test-times-<os>-<shard>`); to weigh the files again, each by its
most on any OS:

```bash
gh run download <run> --pattern 'compiler-test-times-*' --dir <dir>
python -I tools/compiler-tests.py --weigh <dir>/*/*.txt
```

The number of shards is the selfhost-tests job's matrix (`shard:` and
`SHARDS`), sized so that a shard takes about half an hour; add one when they
grow past 40 minutes.

A case too long for every push, such as one that builds a package and runs
it in the interpreter, or one run on every page of `docs/diagnostics`, says
so with `//@ nightly: <reason>` (or a file's header, for all its cases).
The shards leave it out (`--nightly skip`); `compiler-tests.yml` runs those
cases alone (`--nightly only`) every night on each OS. Locally, without the
option, every case runs. The browser case, which needs wasi-sdk and Node
(`requires: node env:SABLE_WASI_TESTS`), runs in a job of its own,
selfhost-browser.

## A test file

A test file is a `.sb` file: Sable source, with `//@` directives at the top
that say how it is run.

```sable
//@ run: dump tree
//@ view: shape EqualsValueClause/*
//@ check: clean
let x = 1 + 2 * 3
let x = a ?? b ?? c
```

Its expected output is the sibling `.out` file (`expressions.sb`,
`expressions.out`): what the command printed, through the view.
`--bless` writes it; read the diff before committing it, since it is what
the compiler is held to from then on. A case that fails as it is blessed
(it timed out, a step failed, `check: clean` found an error) keeps the
section it had, and the run says so: what a failing run printed is not
written.

### Cases

A file's directives are its first lines, before anything else, a comment
included. A file of one case is run as it is (its comments too), named after
the file. A file of several has a `//=== <name>` line before each; the directives above the first apply
to every case, and directives just after a case's line apply to it alone
(they replace the file's, except `check`, `env` and `requires`, which add to
them); a `//@` line after a case's comment is refused, not read. The
file's `agree:` is for the cases that keep its `run:`: a case
with a `run:` of its own has the `agree:` it gives, if any, and `//@ agree:`
with nothing after it takes the file's away.

```sable
//@ run: dump tree
//@ view: shape
//=== unclosed-paren
fn f( {
//=== missing-name
//@ view: diagnostics
let = 1
```

The `.out` of such a file has the same `//=== <name>` lines, each followed by
that case's output. A case's text is what follows its line and its
directives up to the next case's line, blank lines included (so a blank line
between cases is the first case's last line; `//@ no-final-newline` takes the
case's last newline off), written to `<name>.sb` in a directory of its own, the command's
working directory: the line and the offset an output gives are within the
case, and paths are `<name>.sb`. A case of several files has a
`//--- <path>` line before each file after the first (`//--- package.sb`,
`//--- src/other.sb`); the first file stays `<name>.sb`.

Names are letters, digits and `_ . + -`. A case's name is what `--filter`
matches, with its file: `tests/compiler/syntax/expressions.sb::precedence`.
A `--filter` that no case matches is an error (exit 2), but with `--shard` or
`--nightly`, which may rightly leave none.

### Directives

| Directive | Meaning |
| --- | --- |
| `//@ run: <arguments>` | the `sable` command line (required, but for `steps`). `{file}` is the case's main file, appended when not written, the case has no `package.sb` or `workspace.sb` (a package's command runs on the package in its directory), no argument names a directory (`run: check .` checks a case's files as one program, `run: check {root}/tests/corpus` a directory of the repository) and there is no `no-file`; `{case}` the case's directory, `{root}` the repository's, `{sable}` the `sable` under test (also in `env:`: a program that runs a command of it). Split as a POSIX shell splits it. |
| `//@ no-file` | nothing is appended to the command line: `run: --version`, `run: completions bash`, a package's `run: build` in the case's directory. The main file is still written |
| `//@ agree: <arguments>` | a second command line, run on its own copy of the case, that must give the same output, standard error and exit status as `run:` (the interpreter beside the native program: `run: run`, `agree: interpret`); what the view keeps of it, or with `view: none` all of it |
| `//@ agree-env: NAME=value...` | variables for the `agree:` command alone, after `env:`'s (the standard library's declarations from its source beside its symbols: `env: SABLE_LIBRARY_SYMBOLS=interface`, `agree-env: SABLE_LIBRARY_SYMBOLS=source`) |
| `//@ steps [<path>]` | the case is a script of commands run in turn on one directory (below), rather than one `run:`; the script is that file of the case, or the main text, which is then no file of the case's |
| `//@ view: <view>` | what of standard output is compared (below; default `stdout`) |
| `//@ stderr: none` or `grep [-o] <regex>` | what of standard error is compared: nothing, or what the `grep` or `grep -o` view keeps of it (timings, a list that grows with the library, what a debugger says of itself); in a case of `steps`, of each command |
| `//@ check: <check>...` | properties checked besides the output (below) |
| `//@ stdin` | the main file is given on standard input rather than as an argument (`run: fmt -`) |
| `//@ stdin: <path>` | that file of the case is given on standard input |
| `//@ stdin: lsp [<path>]` | the case is an editor's session with a language server (`run: lsp`): the runner plays the client, a line of the session at a time (below). The session is that file of the case, or the main text, which is then no file of the case's |
| `//@ env: NAME=value...` | variables for the command |
| `//@ files: <glob>...` | the case runs on each repository file the globs match (from the root, `**` for any depth; `.git`, `bin`, `obj`, `target` left out), a case each named by its path (after `<case>/` in a file of several cases, so two cases may run on the same files), rather than on its own text; the command's directory is the root, the file named by its path. A Markdown file gives each of its ```` ```sable ```` blocks, a case each named `<path>#<n>`, written as `<path>#<n>.sb` in a directory of its own, the command's |
| `//@ blocks: <word>` | with `files:`, of a Markdown file only the blocks whose info string has the word (```` ```sable whole ````), a case each named `<path>#<heading>` (`-2` and on for more of one heading), so that a block added elsewhere renames none; one that has no `module` line is given `module Example` |
| `//@ files: ... !<glob>` | leaves out the files the glob matches. A glob of the others that matches no file is an error, as is a case left with none |
| `//@ cuts: <n>` | with `files:`, each file also cut short at 1/n .. (n-1)/n of its length (in characters), a case each named `<path>@k/n`, as an editor sees a file being typed, written as `<path>@k-n.sb` in a directory of its own |
| `//@ batch: <n>` | n cases to one run of the command, which must head each file's output with `=== <file>` as `sable dump` does, or write each file in place (`view: file`); the checks and the output are still each case's. With `files:`, n files to a run (fewer where their paths would not fit on a command line); otherwise the cases of the test file with one file, no `stdin` and the same directives, whose command line names neither `{file}` nor a directory (`run: check .` is run for each case alone). Each file is written in the run's directory at the path it has when run alone (`<name>.sb`, a repository file's path), so a case's output is the same whatever the batch's size or `--filter`. Standard error and the exit status are the whole run's, so a batch suits cases whose command does not fail. |
| `//@ no-final-newline` | the case's main file without its last newline |
| `//@ timeout: <seconds>` | default 300; past it the command is ended, and what it started with it |
| `//@ source: <case>` | the case runs on that earlier case's files, its own text being empty but for comments: a second command on one program (`dump sil` and `interpret`); the main file is still `<name>.sb` |
| `//@ requires: <need>...` | skipped, with the need named, on a machine that lacks one: a program on `PATH` (`gdb`, `wasmtime`), `os:linux\|macos\|windows`, `arch:x64\|arm64`, `env:NAME` (a variable set), `target:<triple>` (that compiler writes objects for the triple: Apple's has no WebAssembly), `links:<triple>` (it links a program for it too), `libfuzzer` (that compiler links `-fsanitize=fuzzer`, as `sable fuzz` needs: Apple's cannot), `ipv6` (the machine has the address `::1`), `pseudoterminal` (it makes one: Windows from 10 1809 on), `unprivileged` (the user is not root, who may write a read-only file), `unelevated` (nor an administrator on Windows, who lists a folder it is denied), `sanitizers` (a program it links with `-fsanitize=address,undefined` runs, as `sable fuzz --replay` needs), or `llvm:<symbol>` (the `sable-llvm` that compiler loads exports the function of tools/llvm/shim.cpp). `lldb` must start, and `lldb:python` run Python too (the plugin's); `clang++` (`CXX` or `clang++`) must read the C++ library's `<string>`. A need no machine can meet (`os:window`, an unknown `<kind>:`) is a bad test. The end of a run says how many cases were skipped for each reason |
| `//@ skip: <reason>` | not run, and counted as skipped with the reason. What a runner may lack is a skip that says so, not a silent pass. |
| `//@ nightly: <reason>` | too long for every push: left out with `--nightly skip` (CI's shards), run alone with `--nightly only` (the nightly workflow); run like any other case by default (below) |

The command runs with `NO_COLOR=1` and the environment the runner was
given (`sable run` and `build` find clang on `PATH`, as they do for a user),
and `SABLE_VERIFY_PASSES=once` unless that sets it: the SIL of what a case
builds is verified at every level, where a user's optimized build is not
(docs/05 §5.4, "When the SIL is verified"). `env: SABLE_VERIFY_PASSES=` takes
it away, and `=1` verifies after every pass.

A case that declares a module `Sable.*` sets `env: SABLE_LIBRARY_MODULES=any`:
the names are the standard library's, and refused in a file outside its `lib/`
(S2012).

`sable test` runs tests at once and says each as it ends, so a case whose
output keeps more than one `test ... ok` line sets `env: SABLE_TEST_STABLE=1`
(each test said in the order listed, with no times) or runs them one after
another (`-- --in-process`); otherwise the lines come in whichever order
the tests end (#682).

### The output compared

The output is standard output through the view; then, if the command wrote
to standard error, a line `//--- stderr` and what it wrote; then, if it did
not exit 0, `//--- exit <status>`. Output not ending in a newline is followed
by `//--- no newline at end`. Newlines are compared as `\n`; the case's
directory is written `{case}` and the repository `{root}`, and a path under
either with `/` on every system.

Views:

- `stdout`: all of it.
- `shape [<Kind> | <Kind>/*]`: for `dump tree`, the tree as S-expressions,
  then its diagnostics. A node is `(<Kind> <child>...)`, with `Expression`
  dropped from the end of an expression's kind; a token is its text, or
  `<missing>`; a list's elements stand in its place; parentheses, brackets,
  braces, commas, colons and the end of the file are left out. With no
  argument, the whole tree on one line (a token's text is written as it is,
  so a multi-line string takes several lines); with a kind, each outermost node of
  that kind, a line each; with `<Kind>/*`, the nodes inside each outermost
  node of that kind, a line each. So `let x = <expression>` lines with
  `shape EqualsValueClause/*` give an expression a line,
  `fn f() { <statements> }` with `shape Block/*` a statement a line, and
  `let x: <type>` with `shape TypeAnnotation/*` a type a line.
- `diagnostics`: for `dump tree`, `dump tokens`, `dump bound` and `dump symbols`, only the diagnostics.
- `last <Kind>...`: for `dump bound`, the line of the first child of the last
  node of a kind, without its indentation; the kinds are tried in order, and
  the first whose last node has a child gives it. `last LocalDeclaration
  ExpressionStatement` is the last local's initializer, or else the last
  expression statement's expression: its kind, span, type and what it settled
  (`BinaryOperator 38..43 : U8 Add`).
- `lsp`: with `stdin: lsp`, what the session showed (below), a line each.
- `file`: the case's main file as the command left it, for a command that
  writes it in place (`run: fmt`).
- `sil <glob>...`: of `dump sil`, the items whose names a glob matches, in
  the dump's order: a function (`sil @<name>`, to its closing brace), a
  global, a type (`sil_class <name>`, `sil_struct`, `sil_enum`), a witness
  table and the rest, each named by the word after its keyword.
  `<keyword>:<glob>` matches that kind of item only (`sil:M.*`, the
  functions of module `M`). With `--each-pass`, each `// after <pass>` line
  is kept, the items following it; `after=<pass>` keeps that pass's
  section alone (`after=lowering`: the SIL as lowered, before any pass).
  Lowering keeps what the entry point reaches, so a function to look at is
  one `main` calls.
- `grep <regex>`: the lines of standard output, then those of standard
  error, that the regular expression (Python's, searched for in each line,
  the rest of the line after `grep`) matches; standard error is not shown
  apart. For a part of a long output: `view: grep ^define|call @sable_retain`
  over `dump ir`, `view: grep allocations` over a program run with
  `SABLE_STATS=1`. Lines are kept in order, a line once. Of LLVM IR, the
  numbers of the metadata shown (`!99`) are counted from 0 in the order they
  first show, here and in `grep -o`, so that they say which nodes are one and
  do not move with what else the module has.
- `grep -o <regex>`: each distinct text the regular expression matches in
  standard output, a line each, in the order first found (the expression's
  words joined by single spaces: write ` {2}` for two): for `--emit
  llvm-ir` or `dump sil`, whether the instruction a case is about is there,
  without the registers around it. Standard error is shown apart, as
  `stderr:` says.
- `grep -c <regex>`: how many lines of standard output and standard error
  the regular expression matches, a number: for a check that a thing is
  there once (`view: grep -c atomicrmw` over `dump ir --after-llvm`), or
  that lines whose order is not the program's are all there.
- `file <path>...`: the text of files a command wrote, from the case's
  directory (`{case}` and `{root}` substituted), each headed `=== <path>`
  when there are several; `<path>: no such file` for one that is not there.
  The command's own output is not shown. (`file` alone is the case's main
  file, above.)
- `files <dir> [<glob>...]`: the files under a directory, a line each, their
  paths from it with `/`, sorted; only those a glob matches when globs are
  given; `<dir>: no such directory` when it is not there (a directory a
  command removed, or never made).
- `none`: nothing is compared; the checks are the test.
- `claims`: the `//!` claims of the case's files are compared with the
  diagnostics it reported (below).

`sable dump sil`, `dump ir` and `dump asm` take `--function <name>`
(repeatable): only that function of the program, `sil @<name>` or its
`define`, to its closing brace, with `--each-pass` under each pass's line, or
for `'<prefix>*'` each whose name starts so; a name of no function exits 1. It is `view: sil <name>` done by the compiler, and the IR's only
such filter.

Checks:

- `clean`: exit status 0 and no error, rendered (`error[S1234]`) or dumped
  (`error S1234 …`).
- `roundtrip`: for `dump tree` (or `dump tokens`), the tokens and trivia,
  in order, are the file's text exactly.
- `tiles`: for `dump tree`, each node's children, and each token's trivia
  and text, cover it from end to end with no gap or overlap. An output with
  no tree fails it, and `roundtrip`.
- `fixpoint`: the command given its own output gives it back (`fmt` of
  formatted text changes nothing): with `stdin`, its standard output; with
  `view: file`, the file, run again in place.
- `same-tree`: the output (with `stdin`) or the file (with `view: file`)
  parses (`dump tree`) with no error to the input's tree: the same shape,
  tokens and comments (what `fmt` must keep), but for a `;` and an empty
  statement (which it takes out).
- `empty`: the command printed nothing and exited 0. With
  `run: dump roundtrip`, which prints nothing for a file whose tree gives
  back its text and tiles, this is `roundtrip` and `tiles` checked by the
  compiler itself, without writing the tree out (`roundtrip-corpus.sb`).

### A language server's session

With `stdin: lsp`, the runner is the editor: it starts the command, sends
the session's lines in turn, and waits where the session says, so that
what is shown does not depend on how fast the server is. Each line is one
of these (a line starting `//` is a comment):

| Line | Meaning |
| --- | --- |
| `{...}` | a message, sent (`"jsonrpc"` is added). A request (`id` and `method`) is answered before the next line is sent, and its answer shown |
| `{...} until <pattern>` | a request asked again, a tenth of a second apart, until its answer matches (at most 300 times): for what the server does in the background, such as indexing the library |
| `send {...}` | a message sent, and its answer, if it is a request, not waited for: a later `wait` takes it |
| `hold <method>` | the server's requests of that method are not answered from here on, but by a message of the session's: `{"id":"sable-1","result":{...}}` |
| `... \| <selector>` | after a request or a `wait`: only that part of the message is shown, as `<selector> = <json>`; `\| -` shows nothing |
| `wait <pattern>` | the first message from the server, not taken by an earlier `wait`, that matches; shown |
| `none <pattern>` | no message from the server so far, not taken, matches |
| `log "<text>"` | the server logs (on standard error) a line with the text, not taken by an earlier `log`; shown from the text on, with `<n> ms` as `{n} ms` |
| `open <path>` | `textDocument/didOpen` of that file of the case, version 1, with its text |
| `write <path> "<text>"`, `delete <path>`, `copy <from> <to>` | a file of the case's directory written, deleted, or copied there (a directory with what is in it) |
| `refactor <path> <line>:<character>[-<line>:<character>] <id> [<options>]` | `sable/refactor` of that place of a file of the case's, lines and characters from 0 as the protocol has them, `<options>` its JSON: the reason, where it is refused; else its edit is made, as `apply` makes one |
| `apply <id>` | the workspace edit that request `<id>` was answered with (its `result`, or that one's `edit`), made in a copy of the case's directory: how each file it changes, makes or moves differs, how many of its lines end with CRLF where any does, then what `sable check` says of the program there. The files a `workspace/willRenameFiles` asked about are moved in the copy after its edit |
| `run` | `sable run` of the case's package and of the copy: whether they print the same |
| `check <target>` | what `sable check --target <target>` says of the program as the last edit left it |
| `raw "<text>"` | the text written to the server as it is, unframed |
| `ended` | the server ends by itself, its input still open: with what status. The session's last line |

A pattern is JSON that a message matches when it has what the pattern has:
an object, each of its keys (`null` for a key absent or null); an array,
an element matching each of its elements (`[]`, only an empty array);
anything else, itself. A selector names part of a message: `a.b` a key's
value (`"a.b"` quoted), `[]` each element's, `[n]` the n-th element,
`[key=v1,v2]` the elements whose key is one of the values, `(a,b)` an
object of those keys alone: `result.items[label=x,sum][].label`. A string
`"{{<id>:<selector>}}"` in a message sent is that part of the answer to
request `<id>` (a completion item to resolve, a hierarchy's item).

`{case-uri}` and `{root-uri}` in the session are the file URIs of the
case's directory and the repository, and `{ended-process}` is the id of a
process that has ended. A request of the server's (to watch
files, to apply an edit) is answered with a null result, as an editor
would, but one that is held (`hold`). A session that sends no `exit` ends with `shutdown` and `exit`,
whose answers are not shown. A request not answered, or a `wait` or `log`
not met, within a minute fails the case.

What is shown is masked one way: in every string of a message (keys too),
the case's directory, the repository and the temporary directory are
written `{case}`, `{root}`, `{temp}`, and their URIs `{case-uri}`,
`{root-uri}`, `{temp-uri}`; on Windows, a string that named one has its
`\` written `/`. The server's log, with its timings and its count of
compilations, is not compared, but for what `log` takes.

### Steps

With `steps`, a case is several commands on one directory: a build, a file
changed, a second build; `git init` and a commit before a build that reads
them; `sable cache warm` before a build. The case's files are written, then
the script's lines run in turn, each one of these (a line starting `//` is
a comment):

| Line | Meaning |
| --- | --- |
| `sable <arguments>` | the `sable` under test, as `run:` gives it (no file appended) |
| `$ <program> <arguments>` | another program: one on `PATH` (`git`), or with a `/` in its name, one in the current directory (a binary a build made, `target/dev/app`, with `.exe` on Windows) |
| `... \| <view>` | after a command: its output through that view (`\| grep unit\(s\) compiled`); without it, through the case's `view:`. `\| -` shows nothing of it but an exit status not 0 |
| `cd <path>` | the following commands run in that directory of the case's |
| `env NAME=value...` | variables for the following commands, besides the case's `env:` |
| `write <path> "<text>"` | a file of the case's directory written (the text as JSON writes a string, `{case}` and `{root}` substituted in it) |
| `copy <from> <to>` | a file (or a directory, with what is in it) copied in the case's directory: a second version of a file, kept as a file of the case (`//--- edits/main.sb`), or one of the repository's (`{root}/...`) |
| `delete <path>` | a file or a directory of the case's deleted |
| `file <path>... [\| <view>]` | files as the `file` view shows them, from the current directory, then through the view if one is given (`file sable.lock \| grep name`) |
| `files <dir> [<glob>...] [\| <view>]` | the files under a directory, as the `files` view shows them |
| `start <name> sable\|$ ... [\| <view>]` | a program started in the background, named for the steps that drive it; nothing is shown. Its output is read as it comes, a line at a time |
| `send <name> "<text>"` | text written to its standard input (as JSON writes a string: `"quit\n"`) |
| `signal <name> <SIG>` | a signal sent to it: `HUP`, `INT`, `QUIT`, `KILL`, `USR1`, `USR2` or `TERM` (below, for Windows) |
| `wait <name> <regex>` | waits for a line of its output (standard output, then standard error) that the regular expression matches, then shows that line, which no later `wait` or `end` shows again; the lines it passed over stay for them. A named group (`(?P<url>http://\S+)`) is shown as `{url}`, and `{url}` in the following lines is its text. It waits 60 seconds at most, or half the `timeout:` the case states if that is more, and the case fails with the output so far if the line does not come |
| `wait <name> file <path>` | waits for a file to be there, for a program that prints nothing when it is ready (an entry of the REPL that writes it, then runs on); looked for a tenth of a second apart, for as long as a line is, and the case fails if the program ends first |
| `until <regex> -- sable\|$ ... [\| <view>]` | a command run again, a tenth of a second apart and 300 times at most, until the regular expression matches in its output (standard output, then error; `^` and `$` match at each line, `(?s)` lets `.` cross lines): for what another process does in its own time (a running program's tasks reaching their awaits); then shown as a command is |
| `end <name>` | its standard input closed, then waits for it to end and shows what it printed that no `wait` took, through the start's view, and its exit status |
| `ended <name>` | as `end`, but its standard input left open: for a program that is to end of itself while it could still read |
| `kill <name>` | it ends at once, and what it started with it, also where it has ended by itself already; nothing is shown |

`{case}`, `{root}`, `{sable}`, `{python}` (the Python running the tests, for
a step the commands lack: `$ {python} -I -c "..."`, `$ {python} -I check.py`),
`{<name>.pid}` (a started program's process id, also once it has ended), what a `wait` named, and
(when the script is a file of the case) `{file}` are substituted in each
line. A path of `write` with a space in it is quoted (`write "My Lib/x" ""`). A command's standard input is empty. The output compared is each command's: a line
`//--- <the step's line>`, then its output through its view, then its
standard error and exit status as a case's are written. The commands share
the case's `timeout:`. A case of `steps` has no `run:`, `agree:`, `check:`,
`batch:`, `stdin` or `files:`. With `source: <case>`, its text is its
own script, run on that case's files (without that case's script, if it
is one): other steps on a scenario written once. What a `wait` named is written as `{name}`
wherever the output says it (a port the system chose, a token): it is the
run's own.

The runner's own behavior, each of these steps and the `file` and `files`
views among it, is held by the cases of `tests/compiler/cli/runner-tests.sb`,
whose programs are Python's: a change to the runner runs them.

Nothing waits for a time: a step that needs a program to be ready waits for
the line it prints when it is. A program still running when the steps end
fails the case (each is ended or killed, and killed anyway). On Windows a
program is started in a console of its own, hidden, so that it can be sent
Ctrl+C (`INT`) and Ctrl+Break (`QUIT`, which the runtime takes as SIGQUIT);
a case that sends any other signal is skipped there, as the signal means
nothing to a Windows program (`requires:` says nothing of it: the runner
sees the steps).

```sable
//=== a-hangup-reloads-it
//@ steps
sable build worker.sb -o worker | -
start worker $ ./worker
wait worker ^started$
signal worker HUP
wait worker ^reloaded$
signal worker TERM
end worker
//--- worker.sb
...
```

```sable
//=== an-edit-recompiles-one-unit
//@ steps
//@ env: SABLE_HOME={case}/home
sable build --timings | grep unit\(s\) compiled
$ target/dev/app
copy edits/lib.sb lib/src/lib.sb
sable build --timings | grep unit\(s\) compiled
$ target/dev/app
//--- package.sb
...
```

### Claims

With `view: claims`, a case says what it reports beside the lines that
report it, as `tests/negative` does:

```sable
//@ run: check
//@ view: claims
module M
let x: Int = "s"   //! S3004 expected 'Int'
```

`//! <code> [fragment]` claims a diagnostic of that code on that line, whose
message holds the fragment. Rendered diagnostics (`check`, `build`) and
dumped ones (`dump tree`, `dump tokens`) are both read. The match is exact
both ways: a diagnostic no claim names fails the case as a claim nothing
reported does. The command must end as one that reports does: with 0 or 1, not
0 beside a rendered error (a dump, whose text says its errors, exits 0), and
with no error that has no place in the source. A case of `view: claims` has no
`.out` section.

A case's text may hold `{{repeat N "text"}}`, which is the text N times
(`\n`, `\"` and `\\` escaped in it): a nesting 20,000 deep is a line, not
megabytes.

## Writing tests

- One case a behavior, named for it; cases of one table (an `[InlineData]`
  theory) are lines of one case where the command's output keeps them apart
  (one `let` a line under `shape EqualsValueClause/*`, one token a line under
  `dump tokens`), and separate cases where one could change another (error
  recovery).
- A comment says what the case holds the compiler to, when the name does
  not; the output says the rest. Add `check: clean` when a case must have no
  error, so a bless cannot accept one.
- Prefer the narrowest output that shows the behavior: a `shape` over the
  whole tree's dump, `diagnostics` over the tree when only those matter. A
  full dump also holds the offsets and trivia; use it where they are the
  point.
- No test depends on the clock, the network or the machine. A case runs in a
  directory of its own; a command that writes files writes there.

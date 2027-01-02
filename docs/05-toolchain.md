# 5. Toolchain and Package Manager

One binary: `sable`. It builds, tests, formats, documents, resolves, publishes,
and serves the IDE. Cargo is the model, with Go's "no configuration options for
the formatter" discipline and .NET's workspace/solution ergonomics.

---

## 5.1 The CLI

```
sable new <name> [--lib|--bin|--template <dir|git url>]  scaffold a package, or copy a template (§5.2.3)
sable init                         scaffold in the current directory
sable build [--release] [-O<level>] [-g] [--target] compile
sable run [-- args...]             build and execute
sable debug [-- args...]           build with debug information and run in a debugger
sable interpret <file.sb>          run a program without machine code (below)
sable test [filter] [--filter expr] [--doc] [-j n] [--timeout 5s] [--coverage]  run @test functions and doc examples
sable test --affected <base> [--list [--json]]  run only the tests a change since <base> reaches (§5.2.17)
sable bench [filter] [--filter expr] [--compare ref] [--job how] [--json]  run @bench functions; compare with a baseline, a commit or another build
sable fuzz [target] [--duration 8h] fuzz a @fuzz function with libFuzzer; --replay, --minimize, --status, --clean, --output
sable check [--deny-warnings] [--json] [path...]  type-check and lint, no codegen (fast)
sable lint [path...] [--list]      the lints' findings alone; --list: the lints and their levels
sable fix [--check | --dry-run]    apply the fixes the lints suggest
sable fmt [--check]                format; no options, ever
sable doc [-p pkg] [--deps] [--open] [--json]
                                   generate documentation + symbol graph, a dependency's too
sable add <pkg>[@<ver>] [--dev|--build|--tool] [--path|--git]  add a dependency, update the lock
sable remove <pkg>
sable update [pkg] [--dry-run]     re-resolve within semver bounds
sable outdated                     each dependency: locked, newest allowed, newest there is
sable tree [--json] [--locked]     print the resolved dependency graph; with --json, for an editor
sable vendor                       copy the dependencies from git and registries into vendor/
sable publish [--dry-run]          publish to the registry
sable yank <pkg>@<ver> [--undo]    keep new builds from choosing a version of a package
sable search <query> [--json]      search the registry; --versions: a package's every version
sable login / logout               keep or forget a network registry's token
sable owner [<pkg>] [--add|--remove <key>]  who may publish a package
sable install <pkg>[@<ver>]|--path <dir>  build a package's binaries into ~/.sable/bin, or with --libraries <dir> its shared libraries there (§5.4)
sable uninstall <pkg>              remove what sable install put in ~/.sable/bin
sable libraries <program>          the shared libraries of Sable's a program needs, and where each is (§5.4)
sable workspace <init|add|remove>  make a workspace, add a member, take one out (§5.2.3)
sable tool <run|list>              run or list the package's tools, built at their locked versions
sable cache <list|prune|clean|warm> the package and build cache: list, collect, fill
sable registry <serve|token>       run a network registry, issue its tokens
sable clean                        remove the target directory
sable bindgen <header.h>           write Sable declarations from C, C++ (--cpp) or Objective-C (--objc) headers
sable query <what> <place>         where a name is declared, used, called; what is there (below)
sable refactor <what> <place>      rename, or refactor, across the workspace; a diff, or --apply (below)
sable repl                         interactive: each entry compiled and run at once
sable lsp                          language server (stdio)
sable explain <S1234>              print the full documentation for a diagnostic
sable diag <counters|trace|heap|tasks|dump> <pid>  a running program's counters, events, heap and tasks, or a dump of it (§6.4, "Runtime diagnostics")
sable diag list                    the running programs it can ask
sable diag analyze <file>          what a dump of a program holds
sable dump <layer> <file>          a layer's output as text — tree, diagnostics, interface, SIL, IR — for comparing compilers (#496)
sable toolchain <install|list|default|pin|uninstall>  manage toolchain versions
sable target <add|list|remove>     the targets there are, and another machine's C library (§5.2.14)
sable completions <bash|zsh|fish|powershell>  print a shell completion script
sable help <command> [subcommand]  a command's arguments, as <command> [subcommand] --help
sable <name> [args...]             a package's command: runs sable-<name> (below)
```

**A program's entry file.** `sable run file.sb` and `sable build file.sb`
take one file as the program's entry file; in a package it is `src/main.sb`,
an `.executable`'s `path:`, or one under `src/bin/`, and the program may have
other files with it (§5.2.2). The entry file may start with statements
rather than a `main` (docs/01 §1.7, #845): its top-level statements, in
order, are the program's `main`, and with no `module` line it is in the
module `Main`. A file holding only `print("hello")` is a program `sable run`
runs. Statements at the top level of any other file, or of a library, are
refused (S2008), and so is a `fn main` or `@main` beside them (S2009).

**`sable interpret file.sb`** runs a program without making machine code of
it, in the interpreter that computes constants and runs manifests and build
scripts. It has files with their locks and mappings, drives, sockets, other
programs and the list of the machine's processes, and gives what the native
program gives. What it has not (`LackedCalls`,
compiler/src/SIL/SilInterpreterAlone.sb, #4304), the library's functions
throw as they do on a system without it: `OsPipe` and `Fifo`,
`Console.redirectOutput`, `TerminalRestoration`, `Sable.IO.Ipc`,
`Sable.IO.Ports`, `Sable.Audio`, raw sockets, `Ping`, a host's name by its
address, `NetworkChange`, `NetworkStatistics`, a signal to a process that is no
child of the program's or to a group, `Process.open`, `SecretStore` and
plugins. A program that lends C an array's memory or is lent it
(`withForeignArray`, DLPack), or starts another in a terminal of its own, ends
with a message that says to build it.

Every command also takes, before or after its name: `-q` (no status lines),
`-v` (also what a build is doing, step by step, the commands run, and why a
build fell back to the whole program: "What a build is doing" below; `-vv`,
each file and each body too),
`--color auto|always|never` (`auto` honors `NO_COLOR`), `--message-format
human|json` (json: every line on standard output one JSON object — each
diagnostic, status line and line of the command's own output — for editors
and CI; "JSON messages" below), `-j <n>` and `--offline`; and `sable -V` prints the version.
None of them changes what a build produces. What the command line does not
say is taken from `SABLE_VERBOSITY`, `SABLE_COLOR`, `SABLE_MESSAGE_FORMAT`,
`SABLE_JOBS` and `SABLE_OFFLINE` ("Commands of packages" below has their
values), where they are set and not empty; a value that is none of theirs is
an error that names the variable (#2928).

A command line that a command cannot take is answered with what is wrong with
it and where its options are, "see 'sable build --help'", on standard error,
and exit status 2; not with the help itself, which is longer than a screen
(#2895). So are options that do not go together, rather than one of them being
dropped (#2892): one that gives a list or a key (`lint --list`, `explain
--list`, `install --list`, `owner --key`) goes with nothing else of its
command's, `--lib` not with `--bin`, `--limit` not with `--versions`
(#6186). Each command declares which (`compiler/src/Driver/Commands.sb`,
with `alone`, `excluding` and `requiring` of an `ArgumentParser`), and the
refusal names the two: `'--list' does not go with '--target'`.

**A file and its name**. A command that takes a file says of it the path from
the current directory, with `/` on every system and no `./` before it
(`src/a.sb`), or for a file elsewhere the path given (#6199). `sable check`,
`lint`, `run`, `interpret` and `fmt` take `-` for one, a program on standard
input, which they call `<stdin>`; what it `#embed`s is found from the current
directory (#6189). A command that works on a package and is run in none says
that there is no `package.sb`, and exits 1; loose files are taken where they
or their folder are named (`sable lint .`, `sable doc .`), by `sable fmt`,
and by `query` and `refactor` (#6198). A line ends with LF on every system
(#6200).

A folder named stands for every `.sb` file under it, but in `target/` and in
hidden folders, whichever the command (#2900); for `check`, `test`, `bench` and
`fuzz`, which make one program of them, without a package's manifest and its
`generators/`. A file named twice, or beside a folder it is in, is taken once
(#2851).

**An empty answer** (#6197). A command that finds nothing to list, or nothing
to do, says so in a line on standard error (`note: nothing is installed`,
`Nothing to format`) and exits 0. `-q` leaves it out; with `--message-format
json` it is an object of type `message`.

**Exit codes** (#4270). Every command ends with one of three:

- **0**: it is done, also where there was nothing to do: a package without
  tests, benchmarks or fuzz targets, a query nothing answers.
- **1**: it was understood and failed: errors in the program, a file, folder,
  member, binary, feature, baseline or version that is not there, a folder
  named that holds no `.sb` file, a finding of `--check`, `--deny-warnings`.
- **2**: the command line cannot be read, whatever is on the disk: an unknown
  option, command or word of a fixed list (a refactoring, a module of the
  library), a value that is none (a number, a target triple, a version, a
  package's name), an argument missing, options that do not go together. So is
  an environment variable of `sable`'s own that cannot be read.

`sable run`, `sable tool run`, `sable debug` and a package's command end with
the program's own code; `sable run` ends with 1 too for a program that does not
compile, which `sable build` before it tells apart.

**What a program is built at** (#6185). `build`, `run`, `test` and `bench`
take the same four, and they mean the same with a file as in a package:
`--release` and `--profile <name>` choose the profile, one of the two, and
`-O<level>` and `-g` are over what it says. `RELEASE` or `DEBUG` is defined
for the level this comes to (`RELEASE` for any but `-O0`), unless a
manifest's profile has `debug-assertions` of its own. A file has no manifest,
and so the two profiles every package has: `--release` is `-O3`, `--profile
dev` `-O0` with debug information; it goes where it would without them, as a
file has no `target/`.

What is built without any of them differs, by what it is for:

| | Default |
|---|---|
| `build`, `run` in a package | the dev profile: built again and again as it is changed, and debugged, so what matters is the time a build takes |
| `build`, `run` of a file | `-O2`: a program run or handed on as it is, as a script is, and with no `target/` to keep a build of its parts; with `-g` alone, `-O0`, where every variable is where the debugger looks |
| `test` | the dev profile's level, of a file `-O0` |
| `bench` | `-O2`, of a package too: a dev build's times say nothing of the program's; with `-g` alone, `-O0` |

**An option that takes one value is given once** (#4264). A second value is
refused, whichever the command, with both named: `'--bin' takes one value, and
was given 'a' and 'b'`. Neither the first nor the last of them is taken in
silence. Those a later value is meant to override are few, so that an alias or
a script can be added to: `--color`, `--message-format`, `-j` and `-O`. An
option that adds up (`-p` where a command goes over members, `--features`,
`--filter`, `--allow`) is given as often as wanted, as each command's help
says.

**One name for each thing** (#6187, #6191). An option that several commands
have is of one name and means one thing in all of them, a letter is short for
one name whichever the command, and a command's help names both forms:

| Option | In every command that has it |
|---|---|
| `-o`, `--output <path>` | where what the command makes is written: a program, a harness (`test`, `bench`, `fuzz`), documentation, a trace, the entries of `cache warm` |
| `-p`, `--package <member>` | a member of the workspace |
| `-F`, `--features <a,b>` | features turned on, beside `--no-default-features` and `--all-features` |
| `-g`, `--debug` | with debug information |
| `-c`, `--command <command>` | of `debug`, a command of the debugger's |
| `--dry-run` | says what would change, and changes nothing: exit status 0 |
| `--check` | the same, and exit status 1 where anything would |
| `--locked` | fails rather than changes the lock file |
| `--json` | the answer as JSON ("`--json` and files" below) |

**A time** (#6188), of `test --timeout`, `fuzz --duration`, `bench --sample`,
`--warm-up` and `--budget`, `diag`'s `--refresh`, `--duration`, `--interval`
and `--sample-every`, and `cache prune --max-age`, is numbers with a unit
each, `ms`, `s`, `m`, `h` or `d`, a fraction if wanted: `500ms`, `1.5s`,
`1h30m`. A number alone is in the option's own unit: seconds, but
milliseconds of `bench`'s and `--sample-every`, and days of `--max-age`,
which counts a part of a day as one. A negative one, one past 10,000 days,
and 0 where it means nothing are refused.

What a command does not declare it refuses, and each option it declares is in
its help (`compiler/tests/Driver/CliTests.sb` holds both).

**A program run for an editor** (#1175). With `--message-format json`,
`sable run` writes the object `{"type":"run","executable":<path>,
"arguments":[...]}` on standard output as the program starts: every line
after it there is the program's, its first one too, whatever it looks like,
and every line before it the toolchain's. Its standard error is the
program's alone throughout, as the toolchain's messages are on standard
output. The program is run with `SABLE_LINE_BUFFERED=1`, which has the
runtime write standard output as each line ends, as it does to a terminal,
rather than when its buffer fills or the program ends (on Windows, whose C
library has no line buffering, not buffered at all): an editor's console on
a pipe shows each line as it is made, with no pseudoterminal and no change
to the program. Any program may be run so: `SABLE_LINE_BUFFERED` (set to
anything but `0`) is the runtime's, and `Console.flush()` writes what is
held back where it is not set.

**An interactive session** (#1185). `sable repl` compiles each entry — a
declaration, a statement or an expression — as a build compiles a file,
unoptimized, and loads it into a process that runs, where what it made stays
for the entries after it: nothing is run or compiled again. In a package the
process has the package's library and its dependencies, built once, by the
build's own steps and into its cache (§5.2.17), as the session starts;
`--no-package` is a session without. A module of the standard library that is
imported later is built then, and given to the same process.

- *An expression's* value is bound to `res0`, `res1`…, and shown with its
  type. A binding at an entry's top level, `let x = …`, is the session's. One
  with no value where it is declared, `let x: Int`, is the entry's alone, as are
  a name bound in a `guard` and what needs one for its value; the session says
  which names it does not keep, and why (#4560).
- *An import* is a file's, in any of its forms (`import Sable.IO as IO`,
  `import Sable.IO.{ File }`), and adds to those before it. One that gives a
  name by itself is the name's last meaning, until it is declared again. An
  entry may have imports before its statements; where these fail, nothing is
  imported (#4608).
- *A name declared again* means the new declaration in the entries after it.
  What was compiled before goes on using the old one: a function that called
  it still calls the old. An `extension`, which has no name, stays.
- *A type declared again is another type* of the same name. A value made
  before keeps the type it was made with, whose members and conformances it
  still has, and is of no use where the new one is wanted (S3004): make it
  again. Nothing converts one to the other.
- *An entry that fails to compile or traps* declares nothing; the values made
  before stay. What it had already changed in one of them stays changed, and
  what it held as it trapped is not freed (as with `Task.catchingPanic`).
- *An entry may throw*, as a script's top level may (#3185): an error that
  nothing in it catches is shown, `error: nothing is at 'nope.txt'`, and the
  entry has failed as one that traps has.
- *Async code* is waited for where an entry's own statements `await`; a task
  that an entry starts and does not wait for runs on beside the entries after
  it. A trap in a task ends the entry that started it, as the entry's own
  would, or, where that has ended, is said and ends the task alone.
- *Standard input* is the terminal, for an entry of a session on one. Where the
  session reads its entries from a pipe or a file, or is an editor's
  (`--json`), what is left there is the session's: an entry has an empty input,
  `Console.readLine()` gives `none`, and the first entry that reads is told so
  on standard error (#4561).
- *Ctrl-C* stops the entry that runs, where its own code next calls one of
  its functions or goes round a loop, or where it waits for async code; its
  tasks are canceled. What cannot be stopped so is a call into code that was
  not entered: a loop in the standard library or the package, a system call,
  C. After two seconds the process is ended instead.
- *Where the process ends* — that, `Runtime.exit`, an error C makes — the
  values are gone, which the session says, and it goes on in a new process
  with its imports and its declarations, but for those that used a value.
  Recursion without end in an entry's functions is a trap, and does not end it.

The parts are docs/04's "`sable repl`".

**Asking about code** (#1236). `sable query` and `sable refactor` are the
language server's answers (docs/04) from a command line, for scripts and
coding agents: each loads the package, or the whole workspace, that the
current directory is in, asks the handlers an editor's requests reach, and
ends. Nothing need be built, nothing is left running, and the same code gives
the same answer.

```
sable query definition src/main.sb:7:17     where what is named there is declared
sable query usages Shapes.Shape.area        every use, in dependent members too
sable query symbols [pattern] [--file f]    declarations, by the letters of their names, the best first
sable query type src/main.sb:7:17           its type or signature, and its documentation
sable query callers total                   each call, and the function it is in
sable query implementations Shape           what conforms to it, or derives from it
sable query overrides Shape.area            what overrides it, or meets it
sable refactor rename Shape.area surface    a diff of every edit; --apply makes them
sable refactor rename Shop.Stock Shop.Store a module, wherever it is named, and its folder
sable refactor list src/main.sb:7:17        the refactorings there, and why one cannot be
sable refactor extract-local src/main.sb:7:11-7:30 --apply
sable check --json                          diagnostics, with the edits that fix them
```

Outside a package they read the loose `.sb` files in the current directory
and below it, which a note says.

A place is `file:line:column` as a diagnostic gives it (from 1, columns in
UTF-16 units), a selection `file:line:column-line:column`, or a declaration's
name with as much before it as tells it apart. A query of a name that
overloads share is of all of them; a refactoring's has to be of one, and says
the places there are. An answer is a line `file:line:column: <source line>`,
the file from the current directory, in the order of files and lines; with
`--json` (or `--message-format json`) an object to a line. A question with no
answer says so (*An empty answer*, below) and exits 0; one that cannot be
asked (no such name, file or place) exits 1. The uses and callers of a method are also
those of what it is bound to by name: a protocol's requirement, what meets
it, an override.

`sable refactor` changes nothing without `--apply`: it shows a unified diff,
as `git apply` takes it. The edits are checked before they are shown, as the
server's are (the diff names files from the workspace's directory), and one that would leave the program wrong, or meaning something
else, is refused with the reason. Files that changed on disk meanwhile are not
written over. The files are changed all or none: each new text is written
beside its file first, and where one cannot be written, or replaced, the
others are as they were.

*A module is renamed* (#6645) by its name here, and in an editor at its
`module` line, at an import of it or at a name written with it in front: in
the `module` line of each of its files, every import, every name with it in
front, in strings and doc examples too, and in the manifest's `modules:`, in
each package of the workspace that compiles it. Found by their text, and
offered apart by an editor that can ask, are the names in the prose of
documentation, in `//` and `/* */` comments, and in the Markdown files of these
packages and of their workspace, its blocks of code too. A module of one word
is found there in a code span, before a member and in an import, not as a word;
none is in a path (`src/Shop.Stock/`).
A longer module's name (`Shop.Stock.Deep`) is another's and stays. A folder
that holds its files alone and is named after it, whole (`Shop.Stock/`) or by
its last names (`Shop/Stock/`, `Stock/`), goes with it; one that stays is told
of, with why. A module of the library or of a package outside the workspace is
not renamed, nor one to a name there is already.

*Statements that are not checked* (#4307), those at the top level of a file
that is not its program's entry file (S2008), may use anything. `query usages`
and `callers` say where such have the name, and a refactoring of what they name,
or in their file, is refused.

*What is derived* from a type's stored properties by their names (#3203) is no
reason to change it without a word. `encapsulate-field` stores the property
under another name: where the type derives `Serializable`, with
`@serialize(rename:)`, so that its key in files and messages is what it was;
where it derives `Debug` or `Validatable`, is `@reflectable`, or has a
generator's attribute, a package's own among them, it is refused, as the names
would be other ones there. The text `"\(value)"` gives of a type that derives
no `Debug` has the new name. A struct that is made with its properties gets
the initializer it had of its own written, so that the labels stay, and
`Point { x: 1 }` becomes `Point(x: 1)` (#4455).

*For a coding agent*, in place of what it would do with text:

| To | Instead of | Call |
|---|---|---|
| find where a name is declared | `grep "fn area"` | `sable query definition <file:line:column>`, or `sable query symbols area` |
| find what uses it | `grep area`, which finds other `area`s and comments | `sable query usages Shape.area` |
| see what a file or a package has | reading the file | `sable query symbols --file src/shapes.sb` |
| know an expression's type | guessing, or a build with an error in it | `sable query type <file:line:column>` |
| see what a change reaches | `grep "area("` | `sable query callers`, `implementations`, `overrides` |
| rename, move, change a signature | an edit of each file, then a build | `sable refactor <what> … --apply` |
| find and fix errors | reading a build's text | `sable check --json`, whose `fixes` are edits |

The snippet for a project's `AGENTS.md`:

```markdown
## Finding and changing Sable code

- `sable query usages Type.member` lists every use of a declaration, and
  `definition`, `type`, `callers`, `implementations` and `overrides` answer
  the same way, by a name or by `file:line:column`. Use them rather than
  grep: they tell apart things of one name, and see through imports.
- `sable query symbols --file <file>` outlines a file; `sable query symbols
  <letters>` finds a declaration.
- Rename with `sable refactor rename <name> <new name>` (a diff), then the
  same with `--apply`. `sable refactor list <file:line:column>` says what
  else there is at a place. A refusal says why: do not make the edit by hand.
- After a change, `sable check --json`: each diagnostic has its range and,
  under `fixes`, the edits that answer it.
```

**`--json` and files** (#4266). `--json` is a flag: the command's answer, on
standard output, as JSON. It never takes the word after it: `sable test --json
alpha` runs the test `alpha`. A report written to a file besides what is
printed names it after `=`, `--json=<path>`, of `sable test`, `bench` and
`doc`, the three that write one. `-` is no file: `--json=-`, `--csv -`,
`--markdown -`, `--junit -` and the like are refused, as only `--json` alone
writes to standard output.

**JSON messages** (#1176). With `--message-format json`, every line a
command writes on standard output is one JSON object (an answer that is one
document, `tree`'s, `doc --json`'s and `test --affected --list`'s, is on one
line, which `--json` alone writes over several), and every line it would write to standard error is one too, on
standard output: an editor reads one stream. `sable run`'s program is the
exception after `{"type":"run",...}` (above); `sable test` writes its run's
events, as `--json` does (below), and so do `sable bench` (#4267) and `fuzz`; `dump`, `interpret`, `lsp` and
`debug` write what is theirs, as their help says, and `repl` as "A session for
an editor" below. A command line that is refused is a `diagnostic` of
severity `error`, and a `message` of where the options are, whatever is wrong
with it, a global option among them; `--help` and `--version` are `output`
objects, one a line. Each line is there for its reader as it is written, on a pipe
too. The tool of a package run by its name (`sable <name>`) is built as any
command builds, and what it writes then is its own. Each object has a `type`; a
reader passes over a type, and a member, it does not know. What is added —
a type, a member — is not a breaking change; what is renamed, removed or
given another meaning is, and is said in the release's notes. The types:

| `type` | from | members |
|---|---|---|
| `diagnostic` | any command | `severity` (`error`, `warning`, `info`, `note`), `code` (`S1234`, or null for one of the toolchain's own), `message`, `file`, `line`, `column`, and for the compiler's, `endLine`, `endColumn`, `related` (`[{file, line, column, endLine, endColumn, message}]`, the other places it is about, each in its file) and `fixes` (`[{title, edits: [{line, column, endLine, endColumn, text}]}]`, the changes that answer it, in its file); `rendered`, the text a person reads. Lines and columns from 1, columns in UTF-16 units, the end past the last character |
| `message` | any command | `text`: a status line (`Compiling`, `Finished`) or a note |
| `output` | any command | `text`: a line of a command's own output that has no shape of its own |
| `progress` | `build`, `run`, `test`, `bench`, `check`, `toolchain install` | `what` (`build`, `check`, `download <file>`), `done`, `total` (null where not known yet), of the whole: a build's steps, members checked, bytes downloaded; but for a download, what it is on: `unit` (or the package), `phase` (a step's name; both null between steps), and where the phase counts something, `phaseDone`, `phaseTotal` (null where not known) and `counts` (`files`, `bodies`, `functions`, `objects`) |
| `step` | as `progress` | `step`, `id` (the same in each object of the one step), `state` (`start`, `running`, `end`, `stopped`; `on` with `-vv`), `package`, `unit` (or null), what it counts: `counts`, `done`, `total` (or null); for `codegen`, `threads` of `jobs`; `on`, `milliseconds`, `bytes` |
| `cache` | as `progress` | `package`, `unit` (or null), `hit`, `key`, and for a miss `against` (the key of the entry it is compared with, or null), `changed` (`[{field, name, was, now}]`, each null where there is none) and `reason` (or null) |
| `timings` | `build --timings`, `check --timings` | `phases` (`[{name, milliseconds, processorMilliseconds, peakBytes}]`), `counts` (`[{name, count}]`), `units` (`[{package, unit, milliseconds, steps}]`, `steps` an object of each step's milliseconds), `peakBytes` |
| `artifact` | `build`, `run` | `kind` (`executable`, `library`; of a file, `object`, `plugin` and `patch` too), `package` (null for a file's), `name`, `path` (whole), `app` (an iOS program's `.app`), `profile` (a file's: `release` where it is optimized, else `dev`): what a build made, for an editor to run or debug |
| `run` | `run` | `executable`, `arguments`: the program starts; what follows is its |
| `toolchain` | `toolchain list` | `version`, `directory` (null where not installed), `installed`, `running`, `default`, `pinned` |
| `release` | `toolchain list --available` | `version`, `date` (ISO 8601, or null), `build` (whether there is one for `platform`), `platform`, `notes` (an address, or null), `installed` |
| `target` | `target list` | `triple`; `host` (whether it is this machine's), `buildable`, and `missing` (`[{name, message}]`), what a build for it needs that is not here: `windowsSdk`, `linuxSysroot`, `macosSdk`, `msvcTools`, `wasiLibc`, `xcode`, `androidNdk`, `cCompiler`, `wasmLd`, `wasmBuiltins`; its sysroot: `release` (null where Sable makes none), `state` (`installed`, `another sysroot`, `provided`, `found`, `not installed`), `directory` (or null) |
| `tool` | `tool list` | `name`, `package`, `version`, `path` |
| `cachedPackage`, `buildEntry`, `cacheSummary` | `cache list` | a package fetched: `name`, `directory`, `bytes`, `lastUsed`; a build entry: `key`, `directory`, `package`, `kind`, `target`, `profile` (or null), `detail` (what tells it from another that is otherwise the same, or null), `bytes`, `lastUsed`, `current` (this compiler's); then `packages`, `packageBytes`, `buildEntries`, `buildBytes`, `unfinishedEntries`, `unfinishedBytes`, `brokenEntries`, `brokenBytes`, `compilerRecords`, `compilerRecordBytes`, `sources`, `sourceBytes`, `directory` |
| `location` | `query` | `caller` (of `callers`: the function's qualified name), `file`, `line`, `column`, `endLine`, `endColumn`, `text` (the source line) |
| `symbol` | `query symbols` | `kind` (`function`, `struct`…), `name` (qualified), the place as `location`'s, `text` (the declaration's head) |
| `description` | `query type` | `file`, `line`, `column` (what was asked), `signature`, `in` (the type or module that has it), `documentation` |
| `refactoring` | `refactor list` | `id` (what `sable refactor` takes), `title`, `kind` (the protocol's), `refused` (why it cannot be done here, or null) |
| `edit` | `refactor` | `file` (null for one made), `newFile` (null for one deleted), `diff` (its hunks) |
| `lint` | `lint --list` | `name`, `level` (the default), `code`, `description` |
| `summary` | `lint` | `lints`, `errors`: how many it found, and how many of them are errors |
| `explanation` | `explain` | `code`, `title`, and for `explain <code>`, `markdown`, the page |
| `unformatted` | `fmt --check` | `file` |
| `fix` | `fix --check`, `fix --dry-run` | `file`, `line`, `lint` (its name), `title`, `edits` (`[{line, column, endLine, endColumn, text}]`, as in a diagnostic's `fixes`): a fix to make |
| `benchmarkRun` | `bench` | `count` (of benchmarks), `baseline` (its name, or null): the run starts |
| `benchmarkFinished` | `bench` | `name`, `job` (empty where there is one), `file`, `line`, `outcome`: `measured`, with what `--json=<path>` writes for one (`mean`, `median`, `wall`, `allocations`, `retains`, `ratio`, null from 0 ns, and `verdict` where it is compared…); or `failed`, or `notMeasured` where the benchmark measures nothing or a job has none of that name, with `message` |
| `benchmarkRunEnded` | `bench` | `measured`, `failed`, `regressed` (slower than what they are compared with), `tooFewSamples` (to tell) |
| `benchmark` | `bench --list` | `name`, `file`, `line`, `tags` |
| `benchmarkList` | `bench --list` | the last line: `benchmarks`, `filteredOut` |
| `testRun` | `test` | `count` (of tests): the run starts |
| `testStarted` | `test` | `name` |
| `testSlow` | `test` | `name`, `milliseconds`: a test with no time limit has run for so long (a minute), and still does; said once |
| `testFinished` | `test` | `package` (in a workspace's run, the member), `name`, `file`, `line`, `outcome` (`passed`, `failed`, `skipped`, `unfinished`), `milliseconds`, and where there is any, `message`, `output`, `errors`, `reason`, `attempts`, `attachments` |
| `testRunEnded` | `test` | `passed`, `failed`, `skipped`, `filteredOut`, `milliseconds`, and where there is any, `notBuilt`, `unfinished`, `notRun`, `stopped` |
| `test` | `test --list` | §5.1, "Only what a filter can select is built" and after: `name`, `file`, `line`, `suite`, `tags`… |
| `testList` | `test --list` | the last line: `tests`, `filteredOut`, `seed`, `casesScale`, `notBuilt` |
| `affectedTests` | `test --affected --list` | §5.2.17 |
| `fuzzRun`, `fuzzStarted`, `fuzzProgress`, `fuzzFailure`, `fuzzRan`, `fuzzFinished`, `fuzzRunEnded` | `fuzz` | "For a program to read" below |
| `fuzzFunction` | `fuzz --list` | `name`, `file`, `line` |
| `fuzzTarget` | `fuzz --status` | "For a program to read" below |
| `packageTree` | `tree` | below |
| `sharedLibrary` | `libraries` | `library` (its file's name), `package`, `key`, `version` and `path` (null where not known, and not found), `others` (those of the package there are, of one not found) |
| `searchResult` | `search` | `name`, `version`, `description` (or null) |
| `packageVersion` | `search --versions` | `name`, `version`, `yanked` |
| `registryToken` | `registry token --list` | `id`, `user`, `organizations`, `reserved`, `issued` (`yyyy-MM-dd`, or null where the file does not say) |
| `symbolGraph` | `doc --json` | `formatVersion`, `modules`, `symbols`, `relationships` |
| `dependency` | `outdated` | §5.2.7 |
| `dump` | `diag analyze` | first: `pid`, `time` (ISO 8601) of the program dumped (each null where the file does not say), `heap` (whether it kept its objects); then what the dump holds, as `counters`, `thread`, `task`, `heap` and `retainer` |
| `program` | `diag list` | a program that listens for `sable diag`: `pid`, `name`, `path` and `started` (ISO 8601), these two null where the system does not say |
| `counters` | `diag counters`, `diag analyze` | `pid`, `counters` (an object of each counter's value by name; with `--uncounted`, only of those that need no counting, without `memory.bytes_allocated`, `memory.retains`, `memory.releases`, `memory.native_allocations`, `memory.native_bytes`, `tasks.most_alive`, `tasks.stolen` and `reactor.wakes`); a line each `--refresh` |
| `thread` | `diag analyze` | a thread's stack: `number`, `waiting` (blocked in the system, or the runtime's own for `sable diag`), `frames` (the innermost first, `[{name, function, offset, file, line, column}]`): `name` as a backtrace writes it, whole; the `function`, and the `offset` in bytes into it, null where only an image or an address is known; `file` (whole), `line` and `column` from 1, null where there is no debug information, and on Windows no column |
| `task` | `diag tasks`, `diag analyze` | `number` (-1 is `main`), `parent` and `waitsFor` (or null), `state`, `canceled`, `calls` (`[{function, await}]`) |
| `heap`, `retainer` | `diag heap`, `diag analyze` | a type's `typeName`, `objects`, `bytes`; with `--retained`, and from a dump, an object that keeps the most alive: `retained`, `own`, `path` (`[{typeName, field}]`) |

The speedscope file of `sable diag trace` is no message, but a file of
[speedscope's format](https://www.speedscope.app/file-format-schema.json). Each of
its `shared.frames` has `name`, the function's alone (on macOS and Linux as its
symbol, `sable.Main.work`), and, where the program has debug information, `file`
(whole), `line` and `col` (from 1, none on Windows); without them, `offset`, how
many bytes into the function the frame is, which the format does not have. A frame
in no function that is known has a `name` alone, `libc.so.6 + 0x9cb64` (#6475).
On macOS the debug information is read from the `.dSYM` beside the program: a
package's build makes one only with `strip = "local"` (§5.2.11).

**A session for an editor** (#1179). `sable repl --json` (or
`--message-format json`) is the session above with a request in place of an
entry: a JSON object on a line of standard input, answered by objects in the
style of the messages above, one to a line, each with the request's `id`. The
editor chooses the ids, strings or whole numbers. Requests are answered one at
a time, in the order they came, so more may be sent before the first is done;
the input's end is a `quit` after them.

| Request's `type` | members | does |
|---|---|---|
| `eval` | `text`, and `file`, `line`, `column`, where the text is from (`repl`, 1, 1) | evaluates one entry |
| `file` | the same | evaluates a file's text, or a selection of it: each import, each statement and each run of declarations is an entry, up to the first that fails; its `module` line is passed over |
| `type` | the same | an expression's type, without running it |
| `complete` | `text`, `offset` (UTF-16 units; the text's end where left out) | what may be written there |
| `reset` | | forgets everything entered |
| `stop` | none, or the `id` of a request | stops what runs, or that request, which is not begun where it still waits; seen to at once, and not answered itself: the request is |
| `quit` | no `id` needed | ends the session, once what came before is done |

| Answer's `type` | members |
|---|---|
| `session` | the first line: `version` of this protocol (1, raised by a breaking change), `modules` of the package |
| `printed` | `stream` (`stdout`, `stderr`), `text`: a line the entry wrote, with its line end; what ends without one comes when the entry does, or as it grows past 64 KiB. With no `id`, what a task an earlier entry left running wrote. The two streams are each in order, not one with the other |
| `diagnostic` | as every command's: its place is in `file`, counted from the request's `line` and `column` |
| `trap` | `message`, `file`, `line`, `column` (left out where it has none), `frames` (the functions it was in, the innermost first, without the entry itself) |
| `result` | once for `eval`, once for each entry of `file` that was begun: `status`, `file`, `line`, `endLine` (where the entry begins and ends), `names` it declared, and for an expression with a value `name` (`res0`), `valueType`, `value` |
| `type` | `valueType` |
| `completions` | `start` (where the name being written begins, in UTF-16 units), `items` (`[{name, kind, detail}]`) |
| `message` | `text`: what was imported, which names an entry bound are not kept, that the process ended and its values are gone, or what is wrong with a request |
| `done` | `status`: the last line about a request, and there is one for each |

A `status` is `ok`; `error`, it did not compile, or threw an error, which a
`message` says; `trap`; `stopped`; or `lost`,
the session's process ended, and the values made so far with it. After any of
them the session goes on.

```
→ {"id":1,"type":"eval","text":"let rows = load()"}
← {"type":"result","id":1,"status":"ok","file":"repl","line":1,"endLine":1,"names":["rows"]}
← {"type":"done","id":1,"status":"ok"}
→ {"id":2,"type":"eval","text":"while true { }"}
→ {"type":"stop"}
← {"type":"result","id":2,"status":"stopped","file":"repl","line":1,"endLine":1,"names":[]}
← {"type":"done","id":2,"status":"stopped"}
→ {"id":3,"type":"eval","text":"rows.count","file":"notes.sb","line":12}
← {"type":"result","id":3,"status":"ok","file":"notes.sb","line":12,"endLine":12,"names":["res0"],"name":"res0","valueType":"Int","value":"1000000"}
← {"type":"done","id":3,"status":"ok"}
```

`sable tree --json` adds `profiles` (`[{name, optLevel, debug}]`: `dev`,
`release`, then the workspace's own) and, for each package,
`declaredFeatures` (`[{name, enables}]`, each feature it declares) beside
`features`, those turned on. A member and a package have `modules`
(`[{name, imports}]`, #1420; up to 0.24 a member's were names alone): each
module of the library, and the modules its files import, as a build with
those features resolves them for this machine, those that one it imports
hands on with `public import` among them, by name. A binary among a
member's `targets` has the `files` of its program (#1423, §5.2.2), the entry
first, that file's `module`, and as `imports` the modules they import but
their own. What a
source generator writes is not read. A member's `dependencies` have a `kind`:
`normal`, `dev`, `build` or `tool`, each of which `sable tree` lists under a
heading (`[dev-dependencies]`, `[build-dependencies]`, `[tools]`) but the first
(#4409).

At a workspace's root, a member that no command can work on (§5.2.3) is
listed in its place with an `error`, and the command exits 0 (#1204, #1205):
`{file, line, column, code, message}`, the first error of its manifest, of
the manifest of a package on disk it depends on, or, for one that is not
there, of its entry in `workspace.sb`; `line` and `column` null where the
error is of the file as a whole, `code` null where it is not one of the
compiler's (`S1234`). Its `dependencies` are empty. Where its own manifest
cannot be read, `version` is null, `targets` and `modules` are empty, and
`name` is what the manifest writes, or else the folder's name.

A diagnostic a build or a check kept from an earlier run (a unit's warnings,
said again) says all it said then, whatever form that run's messages had.

**A command that is stopped.** What a command writes to the temporary
directory is all in one directory of its own there, `sable-<command>-…`,
which goes as it ends. Ctrl-C, or a signal to end, has `sable build`, `run`,
`test`, `bench`, `fuzz`, `debug` and `tool` end what they started, remove it, and end as the signal
ends a program, so that a shell is told so (on Windows with
`STATUS_CONTROL_C_EXIT`; #1035). While `sable run` runs the program, the
signal is the program's, which may catch it: `sable run` waits for it, and
ends by the signal if the program did, else with the program's exit code, also
where the program was quicker to end than `sable run` to hear the signal
(#1662); so it is with a tool, a package's command, on Windows a command
handed to a pinned toolchain (#3023; elsewhere this process becomes that
`sable`, and a signal, whoever sends it, is that one's, #6616), and the debugger of `sable debug`, which stops the
program for it (#3042). `sable diag trace` ends its trace and writes both files
(#3045). A
command that is killed can end nothing itself: what it had started does so
(#1691). A harness of `sable test` or `sable bench`, and a program of `sable
run` or `sable tool run`, a package's command (`sable <name>`) and, on Windows, the
`sable` of a pinned toolchain that a command is handed to, is started with `SABLE_ENDS_WITH` set to the command's process, which
the runtime takes out of its environment as it starts, and watches: once
that process has ended, however it did, within a quarter of a second (at
once on Windows), it is killed too. So is all a harness has started, on
Windows by a job object, on Linux and macOS as its children and theirs; one
whose own parent had ended before is not found there. What the program of
`sable run` started runs on, as where it is run, and killed, without
`sable`. wasmtime and Node, which run a WebAssembly module, look for no such
variable: a second `sable`, which does, runs them for the command and takes
them with it. On Windows a process is made suspended, but in its job from the
first, so that a program killed meanwhile leaves none that never runs. A
command that is killed leaves its directory to a later one, which removes it
when it makes its own: the process that made a directory holds a lock on the
file `in-use` in it, which the system lets go with the process, and the
directory stays while any process still runs a program in it
(compiler/src/CodeGen/Scratch.sb).

**Commands of packages.** A name that is no built-in command runs the
executable `sable-<name>`, as git and cargo run theirs (#786): `sable db
migrate` is `sable-db migrate`. It is looked for, in order, among the
`tools:` of the workspace's member this directory is in (§5.2.2), built for
this machine at the version the lock file holds on first use, as `sable tool
run` builds it, and found up to date after; then in `$SABLE_HOME/bin`, where
`sable install` puts a published package's binaries (`sable-<name>.exe` on
Windows). A built-in always wins: a `sable-build` is never run. A workspace
that pins another toolchain hands the call to that one first, as it does
every command. The command is given the arguments after its name as they
are, options among them; sable's own options, written before the name,
through the environment: `SABLE_COLOR` (`auto`, `always`, `never`; `never`
sets `NO_COLOR` too), `SABLE_VERBOSITY` (`quiet`, `normal`, `verbose`),
`SABLE_MESSAGE_FORMAT`, `SABLE_JOBS` and `SABLE_OFFLINE=1` when given; `SABLE`,
the path of the compiler running, to call back into the same toolchain, which
takes the options from there: `sable --offline db migrate` is offline
throughout; and
`SABLE_WORKSPACE_ROOT`, in a workspace. Its exit status is sable's. `sable
--help` lists the commands found from where it is run, `sable help <name>`
runs `sable-<name> --help`, and `sable completions` writes their names into
the script. Listing resolves, builds and fetches nothing, so that it is
instant and works offline: it reads the manifests on disk alone, so a tool's
command is listed when its `executables` names it or the tool is a `.path`
package. A registry or git tool that names none is left out, though `sable
<name>` still runs it. Where the workspace or its tools cannot be read, a
command of `$SABLE_HOME/bin` is not run in the place of one the workspace may
have: that error is said, and the exit status is 1. A name found nowhere is `error: no command '<name>'`, as for any
unknown command, followed by where it was looked for.

`PATH` is not looked in. Build scripts refuse `PATH` on purpose (§5.6,
`allowExec`), and for the same reason here: what `sable <name>` runs is what
the workspace locked or what `sable install` put in place, the same on every
machine the workspace is built on, never whatever executable of that name a
`PATH` happens to reach first. A command meant for every workspace is
installed with `sable install`; one a workspace needs is one of its tools.

**What a build is doing** (#1416, #1418). `sable build`, `run`, `test`,
`bench` and `check` keep one record of what they do
(compiler/src/Driver/Build/BuildSteps.sb): the steps begun and ended, what
was looked for in a cache, and how many of the build's steps are done. The
progress line, `-v`, `--timings` and JSON messages are what it is shown as.

A step is one of `resolve` (packages and their versions), `generate`
(source generators), `parse`, `bind` (declarations and signatures), `check`
(bodies), `lint`, `sil` (lowering), `passes`, `emit` (LLVM IR), `codegen`
(LLVM IR to objects, by the LLVM in the compiler, or for an optimized
program compiled whole, its link too), `archive`, `runtime` and `link`, of
a package or of one unit of it. With `-v` each says as it begins and as it
ends, on standard error, with what it counts, for `codegen` on how many
threads of those `-j` allows, and how long it took; a step still running
says so every 30 seconds, with how far it is and what it is on:

```
       cache lib app-0.1.0 dev: miss (source src/scene.sb 258e545a → 05d0691a; against 3494ec9b)
       check app: 884 bodies …
       check app: 884 bodies, 1.20 s
     codegen lib app-0.1.0: 12 objects on 10 of 10 threads …
             … still going after 30 s: codegen lib app-0.1.0, 3 of 12 objects, on lib app-0.1.0 src/scene.sb
     codegen lib app-0.1.0: 12 objects on 10 of 10 threads, 41.0 s
        link bin app/app: 1604 objects, 206.0 MB, 0.90 s
```

Each unit, the program, a member checked, a library of the shared build
cache and the runtime is looked for before it is made: a hit, or a miss
with what of its key changed since the entry it is compared with was made.
That is the last one of the same name in the workspace, or in the shared
cache the entry of the same package that differs in the least. The fields
are the key's: `source` of a file, `compiler`, `profile`, `target`, a
`setting`, `dependency`, `conformances` (which types conform to what in the
other units), `declarations` (those of other units it sees), an option of a
library. Where the key is the same, the reason it was made again is said.
`-vv` says each file as it is parsed and each function as it is checked and
lowered. What the compiler runs besides (the system's clang, an archiver, a
linker) is written with its command line (`Running`).

With `--message-format json` the same are objects, whatever the verbosity
(`-vv`'s only with it). A `progress` is written as each step begins, as each
step of the whole is done, and every half second while one runs, where it
says something new; `done`
never passes `total`, which grows where a second program turns out to need
more. A step's, from its start to its end, and a progress:

```
{"type":"step","step":"codegen","id":1,"state":"start","package":"app","unit":"lib app-0.1.0","counts":"objects","total":12,"threads":10,"jobs":10}
{"type":"step","step":"codegen","id":1,"state":"running","package":"app","unit":"lib app-0.1.0","counts":"objects","done":3,"total":12,"threads":10,"jobs":10,"on":"lib app-0.1.0 src/scene.sb","milliseconds":30000}
{"type":"step","step":"codegen","id":1,"state":"end","package":"app","unit":"lib app-0.1.0","counts":"objects","done":12,"total":12,"threads":10,"jobs":10,"milliseconds":41000}
{"type":"progress","what":"build","done":0,"total":4,"unit":"app","phase":"check","phaseDone":312,"phaseTotal":884,"counts":"bodies"}
```

a look into a cache:

```
{"type":"cache","package":"app","unit":"lib app-0.1.0","hit":true,"key":"05d0691a"}
{"type":"cache","package":"app","unit":"bin app/app","hit":false,"key":"05d0691a","against":"3494ec9b","changed":[{"field":"source","name":"src/main.sb","was":"258e545a","now":"582c18d3"}],"reason":null}
```

The keys and hashes are shortened here: each is written whole, 64 hexadecimal
digits, or 32 for a unit of the cache every package shares. `-v` prints the
first eight.

And `--timings`, whose table is one object (#1354):

```
{"type":"timings","phases":[{"name":"parse","milliseconds":41.2,"processorMilliseconds":156.3,"peakBytes":104857600}],"counts":[{"name":"units compiled","count":2}],"units":[{"package":"app","unit":"lib app-0.1.0","milliseconds":9.1,"steps":{"sil":3.0,"codegen":6.1}}],"peakBytes":209715200}
```

A unit's time is the sum of its steps', and of `codegen` that of its
objects, each on its thread: more than what passed, where they ran at once.

Where standard error is a terminal, `sable build` draws a progress line
while it works (`Building [====>   ] 14/31 lib app-0.1.0, codegen 4`: the
program's checking, each unit compiled, however many objects it is, and the
link a step; `codegen 4`, how many objects are compiled at once beside what
is named) and `sable test` one while
tests run (`Testing [====>   ] 812/1203 806 passed, 2 failed`), with
Sable.CommandLine's `ProgressBar` (#711). What is written meanwhile goes
above it, a failed test's report as soon as it fails, and a test run's
summary is followed by its five slowest tests. It is erased before the
`Finished` line. With `-q`, `--color never`, `NO_COLOR`, `TERM=dumb`, `CI`
set, `--message-format json` or `--json`, or standard error not a
terminal, none is drawn and the output is what it is without it.

`sable check`, `sable build` and `sable test` also take `--deny-warnings`
(#580), as `rustc -D warnings` and `dotnet build -warnaserror` do: any
warning the command reports — a lint's at the `warn` level, the compiler's
(`#warning`, unreachable code), a manifest's, a generator's — makes it exit
with status 1, after `error: N warnings, and --deny-warnings makes any
warning an error`. The warnings are still written as warnings, and nothing
else about the build changes; `sable test` runs no test then. Only `sable
check` runs the lints, so a lint alone fails `check`, not `build`; the
manifest's `lints:` makes a lint an error everywhere it runs (§5.2.2). A build that
reuses what it compiled says that unit's warnings again — kept beside its
object, and with the build's record — so a second build is denied as the
first was. All but one: that classes hold one another in a circle (S3460) is
said of the program, not of a unit. Another package may make or break the
circle through a class the unit does not name, so no unit keeps it (#6656):
each build that binds the program finds them again
(`IncrementalBuild.cyclesOf`), and writes them down for one that finds every
unit made (`cache/interfaces/<hash>.cycles`). What a package from a registry or from git warns of in its own code
is neither shown nor counted, by `build`, `check` and `test` alike: who uses it
cannot change it. A path dependency's warnings are, as a member's.

`sable test` of a package builds its executables first, as `sable build`
does and incrementally (`target/dev/`, or `target/release/` with
`--release`, at the level the tests are built at), so that a test that runs one, to see what a user sees, runs
what the sources are now: `TestContext.executable("name")` is its path (none
for a name the package has no executable of, or for files named rather than
a package). A package without executables builds nothing more.

A package with no library and no `tests/` or `benches/` files (one of
executables alone) has nothing to test: `sable test` says so, naming the
package and its directory, and exits 0, as `cargo test` and `dotnet test`
do with no tests (#915); only `--output`, which asks for a harness
there is none of, fails then. A library with no tests, `--doc` with no doc
examples, and a filter that matches no test run a harness of none and
pass as well: `test result: ok. 0 passed`.

`sable test` runs tests in processes of their own, as many at once as there
are processors (`-j`): a process for each, but one for
those that share a fixture (docs/06 §6.4) and for the cases of a suite's
functions, up to 64 of them, one after another. A test that traps ends its process; those after it
in the process are run in another. A process one of whose tests failed ends with its last,
whatever tasks they left; one whose tests passed waits for theirs for 30 s, and is then ended,
the last failed for it, with where the tasks were. On Windows it ends once it has done its own
(output, coverage, the leak check), with no destructor run of a library a test loaded, which may
wait there for a thread the system has ended already (#6618). A test that was to run passes only by having
begun and come to its end: one whose process ended before it began, or in it with status 0
(`Process.exit(0)`), fails. What `@test` may say of one:

```sable
@test(arguments: [("1", 1), ("-7", -7)], tags: ["fast"], timeout: .seconds(5))
fn parses(_ text: String, _ value: Int) throws { expect(try Int.parse(text) == value) }
```

- `arguments:` runs the test for each element of an array of what it takes —
  tuples, for several parameters — or, given an array for each parameter, for
  each pair. What it takes last that are fixtures (docs/06 §6.4) are made for each.
  Each case is a test: reported, timed, stopped and selected on its
  own, as `Module.parses("1", 1)`. (The arrays are worked out as the tests are
  listed; a case is named for its arguments as Debug writes them, a second one
  of the same name, of this function or an overload, with `#2` after it.
  They are worked out again in the process that runs the case, so they are to
  be the same each time: one that is not there then fails.)
- `tags:` are what `--filter` may ask for it by, and what the reports carry.
- `timeout:` ends it when it runs longer, and fails it, whatever `--timeout`
  says of the rest: `.milliseconds`, `.seconds` or `.minutes` of a literal. Its
  report shows where every thread and task was. The test's task is canceled
  first, so that one that heeds that has its fixtures torn down as usual; its
  process is ended a little later if it does not. The limit is the test
  process's own (`Runtime.watchdog`), so it holds when the harness is run by
  itself too — and not while a debugger is attached.
- `traps`, or `traps: "text"`: it passes by trapping, with the text in what the
  trap said, not only in something else the test wrote; what a panic hook of
  the test's own wrote counts too. `expectPanic("text")` looks the same way.
- `leaks: "why"`: it leaks by design (what a panic `Task.catchingPanic`
  caught held). Under `SABLE_CHECK_LEAKS` what it leaves alive is reported
  and does not fail it; leaking nothing does, so that the mark comes off
  when it is no longer true.
- `retry: 3`: tried again while it fails, so many times more, in a process of
  its own each time; what is said is how the last went.
- `skip: "why"`, or `skip(if: condition, "why")`, an expression of where the
  test is: it is not run, and said not to be. What is only found as a test
  runs, `skip("why")` and `skip(if:)` of Sable.Testing say, which throw.
- `explicit`: run only when it is asked for, by its name with `--exact` or
  with `--explicit`.
- `serialized`: not run at the same time as another so marked of its suite (its
  type, or its module). `collection: "database"`: not at the same time as
  another of the collection, whatever its suite.

`@suite`, with the same but for `arguments`, `traps` and `leaks`, marks a struct or a
class whose instance methods are tests: it is made anew for each, by the
initializer whose parameters are all fixtures. What it says is its tests', and
its tags are added to theirs; what a test says itself wins. (The options are
arguments of the two attributes rather than attributes of their own: `@test`
took `tags:` and `timeout:` already, and one spelling is enough.)
A name, or part of one, selects tests (`--exact` all of it; a function's name
is then all its cases). `--filter` takes an expression: `tag:`, `name:` and
`file:` terms — a bare word is a name's — put together with `&`, `|`, `!` and
parentheses, `*` standing for any text: `--filter 'tag:fast & !name:*Slow*'`.
Given more than once, `--filter` selects the tests any of its expressions
selects, as `|` between them would (`--filter tag:fast --filter parse` is
`--filter '(tag:fast) | (parse)'`), as several names do; a test the
expressions select must still have one of the names given, if any.

*Only what a filter can select is built* (#5896). A run with names or
`--filter` writes a harness of the tests they can select, and of the other
test files checks the bodies of, and compiles, only what those tests reach: a
helper, a fixture or an extension comes along from whichever file it is in.
The result says so: `test result: ok. 164 passed; 0 failed; 52636 filtered
out, 52636 of them not built` (`notBuilt` in the JSON `testRunEnded` and the
last line of `--list --json`). What a filter selects is what it would of the
whole harness:

- A test whose name, tags or file rule it out is left. One that a filter may
  select by an argument of its cases is built, unless its arguments are
  written as numbers, strings and truth values that rule it out too; whoever
  computes them (`@test(arguments: cases())`) has it built for any name.
- A test not built counts once among those filtered out, however many cases
  it has: they are not worked out, as `--exact` does not work them out.
- Every file is still parsed and its declarations checked, so an error there
  fails a filtered run. An error in a body of a test file is said where the
  file has a test the filter can select or something in it is reached; else
  the run passes, saying how many tests it did not build. A run with no
  filter, and `sable check`, check them all.
- The package's `src/` and the files no test is in are built as before.
- With `--coverage`, `--output` or `--emit`, everything is built. Where
  the whole harness is up to date already, it is run, and nothing is built.

`--junit <path>` and `--trx <path>` write the results as JUnit's XML and as
Visual Studio's TRX, for a CI to show; `--json=<path>` as JSON, an object a line
(`testRun`, `testStarted`, `testFinished` and `testRunEnded` in the table of
"JSON messages" above). `--json` alone prints
that as the run goes, in place of its text, and with `--list` the tests there
are, a JSON object each: `type` (`test`), `name`, `file`, `line`, `suite` and `tags`, and
`collection`, `traps`, `timeoutMilliseconds`, `retries`, `explicit`, `skip`,
`group` (what it shares a process with) and `serial` (what it is not run at
the same time as) where it has them. That is what an editor runs tests by; a
reader passes over what it does not know. What a test attaches
(`TestContext.attach`) is kept in `target/test-attachments`, or in
`--attachments <dir>`, and named in every report. In a workspace's run a test is
its member's: JUnit's suite and class are `<member>/<module>`, and TRX's id is
of the member and the name. A report that cannot be written is said with the
reason, and the exit status is 1, whatever the tests came to.

A harness that was not built has run no test, and each report and the events
say so in place of its tests: one named `<package>.(build)` (or for files,
`<file>.(build)`) that failed, an `error` in JUnit's, with what the build said.

A run that is stopped, by Ctrl+C or a signal to end, says so and how far it
came: `test result: STOPPED. 12 passed; 0 failed; 2 not finished; 40 not run`,
with the tests that were running named as not finished rather than failed. It
writes no report, and ends as the signal ends a program. Windows has no signal
for one process to end another: a `sable test` that is itself terminated (Task
Manager, `Stop-Process`, `taskkill /F`) says nothing more. A test whose process
was ended from outside, as its status shows after Git Bash's `kill` or
`timeout`, is not finished too; one that ends in any other way without saying
how its test did has failed, with its exit status.

A process that a test leaves running, a server or a daemon, has the test
program's output and errors still. The run does not wait for it: it goes on as
the test program ends, with all that it had written (#6819). So do `sable
bench`, `sable fuzz` and the REPL.

`--in-process` runs all of them in one process, one after another, up to the
first that fails, with the same events, reports and `--timeout`: that a test is
over its time ends the process, and with it the run. A harness for WASI, the
browser or a phone runs there by itself, and an option that needs `sable test`
to follow it (`--junit`, `--trx`, `--json`, `--timeout`, `--coverage`,
`--attachments`, `--bless`) is refused for such a target. It runs with the
shared check on (`SABLE_CHECK_SHARED`), as every test does, and a snapshot is
compared where the target sees this machine's files: on the iOS simulator, and
under WASI those in the directory `sable test` runs in; on Android and in the
browser a test that compares one fails, saying so.

A run's property tests have the same cases each time, so that it fails for what
was changed and not by chance. `--seed <n>`, or SABLE_TEST_SEED, makes them of
another seed, as a failure gives it; `random` chooses one. `--cases-scale <f>`,
or SABLE_TEST_CASES_SCALE, multiplies every property test's cases by f,
rounded up and at least one: a nightly run's many more, from the same tests.
The run's header says both (`running 12 tests (seed 1, cases scale 15)`), and
a failure gives both to make its case again. SABLE_TEST_TRACE_CASES=1 says
each case on standard error before it runs, for one that hangs or ends the
process. `--bless`,
or SABLE_UPDATE_SNAPSHOTS=1, writes the snapshots the tests compare with. A
run of every test, with no filter, none skipped and none failed, says which
snapshots beside the tests' files none of them came to, as one of a test that
was renamed; with `--bless` it removes them. It leaves, and says so, those of a
file or module with an `#if`, which may have a test for another system or
build; one that a test compares only where something holds as it runs is taken
for unused, so read what is removed before committing it. The
editor's Test Explorer shows each suite, its tests, and each case under its
function, with their tags and why one is skipped. What a test is
written with is Sable.Testing's (docs/06 §6.4).

`sable test --coverage` counts what of the package's own code (not
`tests/`, `benches/`, dependencies or the library) the tests run: each line, and each
outcome of every decision — both ways of an `if`, `guard`, `while` (but a
literal `while true`, which decides nothing), the `where` of a `for` and `?:`; each arm of a `match` and case of a `switch` (and none, without a
`default`); which `catch` of a `do` took an error (or none, where one may leave
it; a single `catch` that takes every error decides nothing); the right side of `&&` and `||` run or skipped; an `if let`
holding a value or not; `??` and `try?` giving the value or the fallback. How
often a `for` turns, if ever, is no decision: a body that never ran is lines
not run.
It prints the share of lines and of branches run per file, the lines never
run, and each decision some of whose outcomes never happened
(`12:5 'if' never: true`; code run while compiling, for a constant or a
call computed there, counts as run once), and writes `target/coverage/lcov.info` — `DA`
records for lines, `BRDA`/`BRF`/`BRH` for branches, numbered by decision
within a line — which genhtml and editors read. The counters go into the
code before the optimizer, so `--release` counts the same, and the SIL
interpreter counts as native code does. Code that was never lowered — a
generic function no test instantiates — has no code to count in, so its
statements are reported as lines not run (their branches are not counted).

`--cover <module>` counts in a standard library module instead of the
package: `Sable.Collections`, `lib/Sable.Collections` or one file,
`lib/Sable.Collections/BitSet.sb`, named in the report and the LCOV as the
library embeds them (`lib/<Module>/<File>.sb`). `--lcov <path>` writes the
LCOV elsewhere, `--cobertura <path>` writes Cobertura's XML too (each of these
measures without `--coverage`), and a directory given in place of a file is every `.sb`
file under it, built as one program — so the library's tests are run as
`sable test --cover lib/Sable.Collections tests/lib/Sable.Collections/`
(what `tools/stdlib-coverage.sh` does, CONTRIBUTING.md).

`sable bench` builds the `@bench` functions, at `-O2`, of a file and of a
package (`-O0` to `-Oz` for another level, `--release` or `--profile` for a
profile's), and runs each in a process of its own.
They are selected and discovered as tests are: names, `--filter` with
`TestFilter`'s expressions, `@bench(tags:)`, `--list`, and `-- --describe`'s
lines for a tool. How a benchmark is measured (`Sable.Testing.BenchSchedule`; docs/06
has the API):

1. *Pilot.* The body is run once, then twice, four times ..., until that takes
   an eighth of a sample's time (`--sample`, 10 ms): how many iterations
   make a sample.
2. *Warm-up*, for `--warm-up` (100 ms), and on until two runs have been no
   faster than the one before, for at most three times that.
3. *Overhead.* An empty body is run as often, five times, when an iteration
   takes under a microsecond; the least of the five, as an interruption only
   ever adds to one, is taken from every sample.
4. *Samples.* 15 at least and 100 at most, until half the mean's 99.9 %
   confidence interval is within 2 % of it, or `--budget` (3 s) is up,
   which it may be from the eighth on; `--samples n` asks for a number. Where a
   setup before each iteration (`iterate(setup:)`) takes longer than the body,
   its time is part of the budget: a sample has fewer iterations than its time
   asks for, so that the benchmark ends within two budgets and three warm-ups,
   and its line says how long the samples are (#4178).
5. *Memory.* A run with allocations, bytes, retains and releases counted.
6. *Counters* (`--counters`): a run with the processor's instructions and
   cycles read either side, of every thread of the process, a pool's too. macOS gives them to any process, of itself; Linux
   through `perf_event_open`, where `perf_event_paranoid` is 2 or less and the
   machine has them — a container or a CI's virtual machine seldom has;
   Windows gives cycles alone without privileges; WASI none, nor processor
   time.

The report is the mean and half its confidence interval (Student's t), the
median, the samples that count and their iterations, and what an operation
allocates. Samples above Tukey's upper fence (the third quartile and one and a
half interquartile ranges; quartiles interpolated, R's type 7) are left out;
`--outliers` says otherwise. `--metric processor` is processor time, of every
thread and of the processes waited for, in place of the clock's; Windows keeps
no time of the processes waited for, so there theirs is left out. A sample is
then twenty times as long as the least step that time moves in, where that is
more than `--sample`: Windows's own moves in ticks of 15.6 ms, and is
worked out from the processor's cycles on x64, a few microseconds fine (#4179).

`--save-baseline <name>` keeps the samples, in `target/bench/<name>.txt`
(`--baseline-dir` for another directory; `feature/x` is in one of its own
there), and `--baseline` compares with them. What ends in `.txt`, or is a path
from a root, a drive, `./` or `../`, is a file itself, to both (#5983). `--compare <git ref>` builds the benchmarks as they were at a commit
(`git archive`, so nothing of the working tree is touched) with this compiler,
and `--job <name>=<words>` builds or runs them another way: a level,
`--exclusivity=...`, `--profile-use=<file>` (the guesses a profile makes,
below), `SABLE_WORKERS=1`, `ref=...`, or `sable=<path>` for another compiler.
`-p` is each build's; `--emit` and `--vectorize-report` show one build, so
they are refused with either (#2891);
`--profile-use <file>` alone builds them all so. Jobs are run in turn, launch by launch
(three of each), so that what the machine does is done to all of them, and
each is compared with the first. The test is **Mann-Whitney's**, on all the
samples, rather than Welch's t: a benchmark's samples have a floor and a tail
of interruptions, so they are not normal, and one far sample moves a mean and
hardly a rank. A benchmark *regressed* when p < 0.001 — exactly for up to 20
samples each without ties, else by the normal approximation — and its median
is slower by more than `--threshold` (5 %): where the linker puts code moves a
time by a few percent, and samples of one process share that, so a small
difference may be certain and mean nothing. From a median of 0 ns, which a body
no slower than an empty loop has, any certain rise is a regression, written
`from 0 ns to 1.00 ms`; its `ratio` in JSON is null and its `change` in CSV
empty. Of fewer than seven samples each no
difference has so small a p, so what is said of them, `--quick`'s or
`--samples 3`'s, is *too few samples*, never *within noise* (#4174). Only
`--fail-on-regression` makes the command exit 1 for a regression, and where
there were too few samples to tell of one or nothing was compared: no baseline
is kept, or none of the benchmarks run is in it. A file that is no baseline of
this format, or has no benchmark in it, is an error (exit 1) that names it, and
a baseline beside several jobs, which are compared with the first of them, is
refused (exit 2), as `--save-baseline` is: a baseline is of one job, `--job
fast=-O3 --save-baseline fast`, and a later run of that job is held against
it. What a benchmark computed (`Bencher.check`) must be
the same in every process and job; if not, the run fails.

`--apart` builds each benchmark chosen as a program that has no other
(#1157). In one program they move each other: LLVM's inliner takes the only
call of a function whatever its size, and weighs each of several, so one
benchmark more that calls `Dictionary.grow` changes what every other is
compiled to, and its instructions with it. Apart, a benchmark's instructions
change only with its own code and what it calls: a `--history` or a baseline of
a package's benchmarks is best kept so. It costs one more build for each
benchmark; the harness that lists and runs them is built as before, its
programs beside it (`<harness>.apart/<name>`, with `--output` too), and a
job or a commit compared with is built the same way. `--emit`, which prints
what is in one program, is not given with it.

`--markdown <path>`, `--csv <path>` and `--json=<path>` write the results, and
`--json` alone the run as it goes ("JSON messages" in §5.1); `--history <path>` adds
a row for each to a tab-separated file: the date and time of the run (UTC,
ISO 8601: `2026-12-18T09:05:03Z`), the commit (with `+` for uncommitted
changes), the benchmark, its median in nanoseconds an operation with every
digit `--json` gives, and its allocations, retains and releases. `--emit sil` and `--emit asm` print what the
benchmarks were compiled to, each and its closures as functions of their own
(what is inlined into them with them), in place of a run. The assembly is the
program's as its link made it, where the link is lld's and optimizes the
whole program (Linux, Windows): the module split into parts as the build
splits it, and the link's inlining, with it. Elsewhere it is the IR compiled
whole. `--function <name>` prints a library's function too, by its SIL name
(`Anbu.Element.invalidate`, with its closures and specializations; `Anbu.Layout.*`
for each whose name starts so), so that a program can see what a library's
code became and compare it between compilers (#783); a name of no function
is an error, and in the assembly may be one inlined into each of its callers.
Names with no filter are printed alone, without the benchmarks. `sable test`
takes the same `--emit sil|asm` and `--function` for its tests (`sable test
--emit sil --function Shapes.squares`), as its options build them, and
`--emit llvm-ir`, which with `--output` writes the whole harness's IR
there instead. A function
of a package that no test or benchmark calls is printed by `sable dump
sil|ir|asm [-p <member>] --function <name>`, with no file: the package's
library is compiled at the opt-level given and the functions named kept in it,
whether or not anything calls them; with `--bin <name>`, that binary's program,
where only what its entry point reaches is (#1221).

*Profile-guided builds.* `sable build --profile-generate <file.sb>` builds a program that
counts, before each call through a vtable, a witness table or a closure, the
function the call is about to reach: at each such site, the first four and
how often each, and how often anything else. As it ends, by a panic too, it writes them to
`<output>.sableprof` (`--profile-generate=<path>` names another file; the
variable `SABLE_PROFILE_FILE`, where set, wins), anew each run. `sable build
--profile-use <path> <file.sb>` then has each site of at least 64 calls whose
most reached function, or two most reached together, took at least six calls
in ten test for each and call it directly — where the inliner can take its
body — and leave the call as it was for anything else; the test is of the
function itself, so a wrong guess costs one comparison, and one guess covers
every class that inherits the function, however many overrides there are.
A call the profile guessed at is not guessed at again from the class shape
(docs/04's speculative devirtualization), which is left the calls the
profile does not know or knows no function dominant at. A site is known by its function, its place among the
function's indirect calls and a fingerprint of the function's SIL as it is
counted: a function changed since the profile was made, or built with other
options (another level, `-g`, `--exclusivity`), has no sites the profile
names, and is built as without one, so a stale profile is ignored, never
wrong. Both need an optimized build of a file; a package's build takes
neither yet. `sable bench --profile-use` builds the benchmarks with a
profile's guesses, made by a run of the program's `main`. (`compiler/src/SIL/CallProfile.sb`, and the runtime's
`profile.c`.)

`sable fuzz` fuzzes a `@fuzz` function — one that takes the fuzzer's bytes,
`U8[:]`, or up to four values made of them, and fails by trapping or throwing
(S3104 says what else it may not be) — of the package (its library, `tests/`
and `benches/`) or of the files named (a directory is every file under it, as
for `sable test`; the first file's directory has the seeds and `target/`). The
program is built as a library: the compiler writes a harness whose `@export` functions
take an input a byte at a time and run the target on it, and a C shim is
libFuzzer's entry point. The build is of the targets named, and only what they
reach of the program and of the standard library is lowered and compiled
(#1129): the program is checked whole, but what lowering alone finds wrong
with a function no target reaches is `sable check`'s to say. Its SIL is
optimized as a release build's, for the inputs run in the time (#934), but
for `--output -g`. The compiler instruments the harness itself, as clang's `-fsanitize=fuzzer,address` would
(§5.8), and clang compiles the runtime and the shim with
`-fsanitize=address,undefined`: SanitizerCoverage counts every edge of
the Sable code with no rewriting, and none of the runtime's C, whose edges
said more of an input's length than of what the target made of it (#1234). The
harness is compiled in parts, one a source file, as a test build's is (§5.4,
"A test harness in parts"), each kept in `target/fuzz/build/fuzzer-parts/` (or
`replay-parts/`): several at once, and after a change only those it reached.
Whole, LLVM took 14 GB for the compiler's own (`compiler/fuzz`), more than a
runner has; and what the compiler made of the program is let go of before LLVM
compiles it, so that it is not held while the harness is fuzzed. libFuzzer runs in fork mode (`-j n`
processes), so a failure does not end the run: until `--duration` is up or
Ctrl-C, it keeps the inputs that reach new code in
`target/fuzz/<Module.function>/corpus/` (seeded from the package's
`fuzz/<Module.function>/`, if there is one, and each `--seeds` directory) and
those that fail in `crashes/`. Then each failure is replayed, minimized
(`.min`), its report kept (`.txt`), and the failures grouped by what they say —
a trap's message and place, a sanitizer's summary, a hang — into
`summary.txt`, which for a run of a time says too how many new inputs it
tried, in how long, and how long it read the seeds and the corpus before the
first; the command exits 1 while a saved input still fails. A
`timeout-*` is replayed by itself, with the run's `-timeout`, and fails only
if it hangs again there: in fork mode, on a loaded machine, an input times
out without hanging. libFuzzer's `slow-unit-*` (an input slower than its
`-report_slow_units`) is no failure: the summary says how many there are,
and where, and neither `--replay` of the saved inputs nor `sable test`
runs them. Several targets are fuzzed one after another, each for the
whole duration; `--runs n` tries so many inputs in one process that stops at the first failure.
`--replay [input...]` runs the saved inputs (or those given, a directory for
the files in it) once each, stops one that runs longer than `-timeout` (20 s) and
goes on with the next, and
`--minimize <input>` shrinks one that fails into `<input>.min`; `--list` lists the targets. A word that is
a target's whole name chooses it alone, for each form of the command, and
any other those whose names contain it (#2919). What follows
`--` goes to libFuzzer, and what of it holds for running one input
(`-rss_limit_mb`, `-malloc_limit_mb`, `-timeout`, `-max_len`, `-detect_leaks`,
`-handle_*`) to each replay and minimizing too. A shell starts the fuzzer each
time, not `sable`: libFuzzer holds `-rss_limit_mb` to the peak `getrusage`
gives, which on Linux a program inherits from the process that started it,
here `sable` after compiling the harness (#853). libFuzzer starts itself
through a shell too where it fuzzes for a time, with nothing quoted, so it is
given its paths from the current directory: a program whose own path has a
space is fuzzed from its directory, and refused from elsewhere (#2921). Unless `ASAN_OPTIONS` is
set, the target runs with `detect_leaks=0:quarantine_size_mb=64:malloc_context_size=8`:
the runtime checks leaks itself (so libFuzzer is told `-detect_leaks=0` too:
it runs an input again to look for one, each input of a target that keeps
anything between them), and ASan's own memory — the blocks it holds
back after they are freed, and every distinct stack a block was made or freed
from, which it never lets go of — otherwise grows with every input a process
runs, to past libFuzzer's 2 GB within 60 of the compiler's (#939). What that
gives up: a use after free is caught while the block is among the last 64 MB
freed rather than 256, and a report shows 8 frames of where a block was made
and freed rather than 30. While it looks for a failing input it keeps one
frame (`malloc_context_size=1`), as walking eight at every allocation is, on
Windows, over half of the time of an input of the compiler's (#934); what it
finds is replayed with eight, and it is that report that is told. libFuzzer's runtime comes with LLVM's clang; Apple's
has none, so on macOS fuzzing says so (and how to get an LLVM clang) before it
builds anything, and `--replay` — built with its own `main` and the
sanitizers — is what runs there. On Windows LLVM's clang has libFuzzer and
ASan too (#909): the build is `fuzzer.exe` (or `replay.exe`), linked with the
static C runtime, which LLVM's libFuzzer and UBSan for Windows are built for
(a Sable program otherwise links the DLL), and ASan's runtime,
`clang_rt.asan_dynamic-<arch>.dll`, is copied beside it from clang's, where
Windows finds it first. The fuzzer is started directly there, not by a
shell (there is no `getrusage` peak to inherit). A trap there calls the
handler of SIGABRT libFuzzer installed, as the abort a trap is on POSIX
reaches it, so that the input is kept. Under ASan the runtime takes aligned
blocks through the platform's `alloc_aligned` (`_aligned_malloc` on Windows,
which has no `posix_memalign`), and its vectored exception handler, which
runs before ASan's own, is not instrumented, so that ASan's faults on the
shadow memory it maps as it goes pass through it.

*What is kept.* `sable fuzz --status [target]` reads `target/fuzz/` and says
what is there, building and running nothing, so it does so on every system: a
row for each target with its last run and how long it took, how many inputs
that tried and how many edges of the program they reached, the corpus's
inputs, the inputs that fail and in brackets how many different failures they
are, the slow ones, and the size. Each run is a line of `runs.tsv`, beside
`summary.txt`: when it began, its seconds, the inputs tried and the edges,
taken from libFuzzer's own progress, and how it ended (`whole`, `stopped`,
`cut short`). An input's `.txt` begins with `passes
now` once a run has found that it fails no more, and it is not counted as
failing. A target that has something kept and no function any more is said to
have none. For one target each failure follows: what it says, its smallest
input (the minimized copy, if that is smaller) and the command that replays it.

*A run under way.* Every two seconds a run writes how far it is to
`running.json`, whole or not at all: when it began, how long it is for, its
process, and so far its seconds, inputs, edges, inputs a second and new
failing inputs. `--status` in another terminal, or another day, shows it as
`running, 3 h of 8 h` with those numbers (#1189). As the fuzzer ends, and
before anything is replayed, the run becomes a line of `runs.tsv` and the file
goes. A fuzzer killed before its time leaves a run that was `cut short`. Where
the process is gone and the file is not (it was killed, or the
machine went down), it was too: `--status` says so with the
numbers it had last, and the next run of the target makes it a line of
`runs.tsv` and replays, minimizes and groups its failures with its own. A
process that is another's now, by the time it started, is not the run's.
Ctrl-C, SIGTERM and SIGHUP all end a run well: libFuzzer is ended, the run is
recorded, its failures are replayed, what each says is written down, and then
one of each is minimized; no other target is started. A second signal ends
the command there. A `sable fuzz` that is killed takes its fuzzer with it.

*For a program to read.* `--status --json` is all of it, an object a line for
each target: `type` (`fuzzTarget`), `name`, `function` (whether the program has
it still), `directory`, `running` (the members of `running.json`: `began`,
`durationMilliseconds` or null, `process`, `milliseconds`, `inputs`, `edges`,
`inputsPerSecond`, `failures`; null where none is under way), `runs` (`[{began,
milliseconds, inputs, edges, ended}]`, the last one last), `corpus` (how many
inputs), `failures`, `passing` (the inputs that failed once and pass now),
`slow` (the slow ones) and `bytes`. A failure is `message` and `report` (both
null for one not run since it was kept), `file`, `line` and `column` where the
report names a place, `inputs` (their paths), `smallest`, `bytes` (its size)
and `replay` (the words of the command that runs it again). `--list --json` is
`type` (`fuzzFunction`), `name`, `file` and `line` of each target. `--json` on a run prints its events
in place of its text, as `sable test`'s does (libFuzzer's own lines go to
standard error still): `fuzzRun` (`count` targets); then for each, `fuzzStarted`
(the members of `running` and `directory`), `fuzzProgress` every two seconds,
`fuzzFailure` as each new failing input is found (`input`, `kind`: `crash`,
`timeout`, `oom`, `leak`; `bytes`), `fuzzRan` as the fuzzer ends (a run's
members) and `fuzzFinished` once the failures are replayed and minimized
(`failures`, `passing`, `slow`); and `fuzzRunEnded` (`failed`, how many targets have a
failure, and `stopped`, whether a signal ended it). `--message-format json`
asks for the same of each.

*Under a debugger.* `sable fuzz <target> --output <path>` builds a program
of that one target and runs nothing (#1222): `<path> <input>...` runs those
inputs once each, in this process, saying `Running: <input>` before each, and
ends where one fails. With `-g` it is not optimized and has debug information,
so that `lldb <path> -- crash-1.min`, then `run`, stops in the target where the
input fails; on Windows, where a trap ends the process, the runtime stops the
debugger there first. It has AddressSanitizer and UBSan as a replay does, with the same
options, needs nothing in its environment, and any clang with the sanitizers
builds it, Apple's too.

`--status --coverage` replays one target's corpus and seeds, all of them and
not what fails, in the counting build of `sable test --coverage`, and gives
its report: the lines and branches reached, file by file, with `--cover`,
`--cobertura` and `--lcov` (by default `target/fuzz/<target>/lcov.info`, so
that the tests' own report stays).

`--clean [target]` deletes the corpus and the slow inputs and, when no target
is named, the builds, which serve them all; it says how many and how much.
Failing inputs stay, as one may be the only copy of a bug: `--clean --crashes`
deletes them too. The seeds in the package's `fuzz/` are never touched.
`--clean --fixed` runs each failing input again, by itself and within the
run's `-timeout`, and deletes those that pass now with their `.min` and
`.txt`; an input whose minimized copy still fails stays. The corpus keeps
every input it has and gains the smallest of each failure fixed, so that it
goes on being tried. It needs only what `--replay` does.

*Values.* A target may take parameters of any types that conform to
`Sable.Testing.Arbitrary`, `@derive(Arbitrary)`'s among them. They are made of
the input by `Choices(bytes:)`, the choices property tests make values of:
each choice reads as many bytes as its limit needs, so that an input is still
bytes, as is every entry of the corpus, and a change of a byte is a change of
a choice. A trap says what the target was called with.

*Dictionaries and mutators.* `fuzz/<Module.function>.dict`, or `--dict`, is a
libFuzzer dictionary of tokens put into inputs whole; `--dict sable` is the
language's own, from the lexer's tables (`TokenDictionary`), for a target that
reads its source. `@fuzz(mutator: f)` names a function of the module,
`f(_ input: U8[:], _ seed: U64) -> U8[]`, that makes another input of one:
three inputs in four are its, the others libFuzzer's own. The mutator for Sable
source edits whole nodes of the syntax tree — replaces one by another that can
stand there, deletes, copies, trades, wraps or unwraps it — is the
compiler's `SyntaxMutator` (`compiler/src/Syntax/SyntaxMutator.sb`): a
function of an input and a seed and nothing else, which the compiler's own
targets (`compiler/fuzz`, #692) have as their `@fuzz(mutator:)`.

*Sanitizers.* AddressSanitizer instruments the Sable code as well as the C:
each function of the program's IR is marked `sanitize_address`, and the
runtime takes every block from malloc, not from its slabs, where ASan would
see neither a read past a block's end nor one after it was freed. UBSan is
made by clang's C front end, from C's types, and has nothing to add to IR: it
covers the runtime and the shim, and Sable's own checks trap on what it would
look for. Nothing is suppressed: no function is left out and no report
ignored. (The leak check is the runtime's, not ASan's.)

*Saved inputs are tests.* `sable test` runs every input `sable fuzz` kept, and
the seeds, once: each failure of a target is a test, `Module.target(crash-…)`,
whatever its size, and its corpus one more, `Module.target(corpus)`, the
smallest first and no longer than 20 seconds (2,000 inputs, 4 MB). What of a
corpus is more than that is left out, which `sable test` says, with the command
that runs it all (`sable fuzz <target> --replay`). A target with none has no test.
They are tagged `fuzz`, and `--coverage` counts what they run.

*One instrumentation or two.* `sable test --coverage` counts in SIL, before
any pass: lines and the outcomes of decisions, by the names the source has for
them, in the interpreter as in native code, on every platform, for generics
once however often they are specialized. libFuzzer's edges are counted in LLVM
IR, after passes have merged and split blocks, by a pass and a runtime only
clang has; no edge says which outcome of which `if` it is. Each is the wrong
counter for the other's job, so they stay two, and what is shared is the
corpus: `sable test --coverage` reports the lines and branches that the inputs
fuzzing found reach.

`sable bindgen` writes Sable source, not `.sbi` (which waits on the
interface file format of §5.4): a module of `@extern("c")` functions,
structs and integer constants, read from the header by clang itself. C's types
are `Sable.Interop`'s (`CInt`, `CLong`, `CSize`), so the module is the same on
every platform (but for what a system's own header has its own way, a bit-field
or `struct timespec`); a pointer is a `RawPtr` — of an empty enum, where C only names
the struct — a function pointer a `CFunction`, `...` is `CVarArg...`, and a
function given a pointer is `unsafe` (docs/06, "Calling C", has an example). An
array in a struct is an inline array (`CFloat[4]`, of a `typedef float
vec4[4]` too), a union its storage with a
property for each member, and bit-fields the units C packs them in, each by
value: where the target clang reads the header for has them (`-- --target=`, or
the host's), so a module with bit-fields is one for Windows, or one for the
other systems. A union's storage is as large and as aligned as C's, `@align(16)`
where a member is, and of what C passes the union in by value: a float for
eight bytes where every member has floats alone (x86-64's System V), but an
integer on 64-bit Arm where they are of two types, by `#if arch(arm64)`. A
module for WebAssembly is made with `-- --target=wasm32-wasi`: its C passes a
union of two members through memory, and a struct or union that holds an
address, which has 32 bits there, is not bound. An enum is a struct of its integer, the type it is fixed to (`enum Heat :
long`, `NS_ENUM`) or as wide as clang says it is: C's `int`, or a `long` where
its constants do not fit in one (`{ A = -1, B = 0xFFFFFFFFu }`, but on Windows,
#2879). One of a header only included is that
integer. A struct under `#pragma pack`, or aligned its own way, is laid out as
clang lays it out, which a probe asks: as any struct (SDL 3's `pack(8)` on
Windows), or by `@packed(n)` (Core Media's `pack(4)`) and `@align(n)`, on the
struct or on the field as the header has it, or left out where none of those
make it. A bit-field of an enum is of the enum's type, with the sign its
integer has in C for the target. Flags are `@flags` enums (Vulkan's `…FlagBits`, and WebGPU's
`static const` values of a `…Flags` typedef), a typedef of a pointer to a
struct C never defines a handle type of its own (and a typedef of one an
alias), a typedef of a number an alias of it (`typedef uint32_t VkBool32` is
`alias VkBool32 = U32`), structs chained by `sType`/`pNext`, OpenXR's `type`/`next` or
WebGPU's `nextInChain` `Chainable`, and each `…Get<Handle>ProcAddr` loads a
table of that handle's functions, whether it returns the function or gives
it through a pointer (OpenXR's `xrGetInstanceProcAddr`). An interface table, JNI's — a typedef `T` of a pointer to a struct
of functions each given `T *` first — makes `T *` a type `T` with a method of
each function (`env.FindClass(name)`). Several headers are bound together as
one module, their types shared (`jni.h` with the NDK's
`android/native_window_jni.h`); `--objc` reads Objective-C (Metal, AppKit,
UIKit): each class and protocol is a struct of an object's pointer with a
method of each message it takes, its superclasses', protocols' and
categories' too, labeled by the selector (`add:to:` is `add(_:to:)`) and sent
through `objc_msgSend` of the message's C type (`objc_msgSend_stret`
on x86-64 for a struct returned in memory), as Sable.Interop's `ObjCRuntime`
finds it in libobjc opened as the program runs: nothing is linked with it, so
a program that sends nothing builds and runs where there is none. The
runtime is loaded, each selector registered and each message's typed
`objc_msgSend` made once, as it is first reached, so a message is a call
through it, as through a sender kept by hand. With
`--objc`, `--bind <name,...>` binds only the classes and protocols named, of
any header read (an umbrella's), or only some messages of a class:
`NSColor.colorWithRed` (by the method's name or the selector),
`-[NSColor colorUsingColorSpace:]`, `+[NSColor controlAccentColor]`; a name no
class, protocol or message has is an error, a message named that cannot be
bound (one of variable arguments) a warning that says why, and a class
not bound is a `RawPtr<Opaque>` where a message takes or returns one. An
object that may be null (`_Nullable`, `nullable`, `__nullable`) is optional,
`NSColor?`, sent as null where it is `none` and `none` where null comes back;
one that may not (`_Nonnull`, and every pointer under `NS_ASSUME_NONNULL` or
`#pragma clang assume_nonnull` that says nothing else) is the object, and so is
one of no qualifier or `_Null_unspecified`, which Swift unwraps implicitly
(its `isNull` asks). A pointer that is no bound object (`id`, `const char *`, a
pointer to one, `NSError **`) is a `RawPtr`, null or not whatever it says. A
generic class's type parameter (`NSArray`'s `ObjectType`) is what it stands
for: `id` where it has no bound, its bound's class where it has one. A `#define` is a constant: of an
integer literal (an `Int`, or of its C type where that is unsigned:
`0xFFFFFFFF` is a `CUnsignedInt`), of a string, of another constant's name, or of what clang
works out of an expression (`SDL_UINT64_C(0x20)`, `(1 << 4)`, `(2.0f * 3.14f)`); a cast is of
the type cast to (`EGL_CAST(EGLDisplay, 0)` a null `RawPtr<Opaque>`), a
limit of a type Sable's own (`UINT32_MAX` is `U32.max`, `SIZE_MAX`
`CSize.max`, `NAN` `CFloat.nan`), and a `static const` value that is no flag
a constant of its type (a `static const char []` or `const char *const` of a
literal a `String`). A constant at a limit of a type whose width each
platform gives is that limit, not the value it has where bindgen runs
(`ULONG_MAX` as an `unsigned long` is `CUnsignedLong.max`, `LONG_MAX` as one
`CUnsignedLong.max >> 1`), so the binding holds for every target. A struct or union declared in a field
(`union { ... } data`) is a type of its own, `<Struct>_<field>`; one that C
gives no field for (`union { int x; };`) is in a field `anonymous`, and its
members are properties of the outer struct as they are C's, `s.x` (#3246). A name
that Sable has for something else has a `_` after it: a keyword's, one of the
types a binding is written with (`typedef int Bool` is `Bool_`), and a
function's or a constant's that is a type's too (`int stat(…, struct stat *)`
is `stat_`), linked by its own. Each
of those is where a probe says C has it, or the struct is left out. An enum
declared in a field is bound as one outside is, its constants with it.
`--bind-from <dir or header>` binds too what the headers include from a
directory, so that an umbrella of nothing but includes (SDL's `SDL.h`) binds
its library, or one header, where it lies among other libraries'
(`/usr/include/wayland-util.h`); one that nothing included is in, a
misspelled folder, is an error (#6505). A struct or union of a header that is
bound by neither option is bound where the binding cannot do without it: where a
bound struct holds one, a function takes or returns one, or takes a `const`
pointer to one, which its caller has to make (`struct timespec` of `<time.h>`),
and so are the structs it holds in turn. It has the layout it has where bindgen
runs, or in the target clang is given. Any other is pointed at as an empty enum
of its name.
`--import <Module>=<dir or header>` says that what they include from there is
another module's, which binds it: a type of it is that module's, by the name
its binding gives it, and the binding imports the module and declares none
of it again (`openxr_platform.h`, with `--import Vulkan=<include>/vulkan`,
takes `Vulkan.VkInstance`; without it, `RawPtr<VkInstance_T>` of its own);
`--dynamic <Table>`, for a library opened as the program runs, writes no
`@extern` function but a struct `Table` of every function, looked up in a
`DynamicLibrary` as it is made, or by a context's loader of a name alone
(`Table(loader:)`, for GL's `eglGetProcAddress`), and none where the headers
declare no C function (an Objective-C header's messages are sent through
`ObjCRuntime` already); `--internal` makes the declarations the
module's own. A header two modules both include (`khrplatform.h`) is
bound by the one that binds from its directory, the other mapping its
typedefs to what they name. A function C gives a symbol of its own
(`__asm__("open64")`) is linked, or looked up, by that. A function of a calling convention that is
not the target's for C (`vectorcall`, `ms_abi` but on Windows) is not bound,
and a pointer to one is a `RawPtr`. What cannot cross (`va_list`, a block, a variable, a `static` function, a macro
of a type Sable has no constant of, or whose text is not UTF-8) is listed in a
comment.

A class AppKit or Foundation calls back — an `NSView` that is an
`NSTextInputClient`, an accessibility element — is defined at run time,
from Sable, through `Sable.Interop`'s `ObjCRuntime`: libobjc loaded as the
program runs (so a program that never asks links nothing more, and the code
compiles everywhere), `defineClass` (`objc_allocateClassPair`), then
`addMethod` (`class_addMethod`), `addClassMethod`, `addProtocol`, `addIvar`
and `register`. A method's implementation is `cFunction` of a Sable function
given the receiver and the selector first, of C's types, structs by value as
the ABI has them (`NSRect` in four float registers on arm64, in memory on
x86-64); its `types` are `ObjCType.method`'s encoding. Each object of a class
Sable defines has a place for a Sable value (`attach`, `attached`), which is
how a method reaches the Sable object it stands for, and which the class's own
`dealloc` releases before the superclass's runs. Elsewhere than on Apple's
systems `ObjCRuntime.load()` throws, saying so, and the library's tests of it
are skipped with the reason:

```sable
import Sable.Interop

final class Field {
    var text: String = ""
}

// - (void)insertText:(id)string replacementRange:(NSRange)range, as
// NSTextInputClient's: the Field the view stands for is attached to it.
fn insertText(_ me: ObjCObject, _ command: ObjCSelector, _ string: ObjCObject, _ range: Range) {
    unsafe {
        let objc = try! ObjCRuntime.load()
        let field = objc.attached(to: me, as: Field.self)!
        let utf8: (ObjCObject, ObjCSelector) -> RawPtr<CChar> = objc.messageSender()
        field.text += CStr.viewing(utf8(string, objc.selector("UTF8String"))).string
    }
}

struct Range {
    var location: U64
    var length: U64
}

fn makeTextView() throws -> ObjCClass {
    unsafe {
        let objc = try ObjCRuntime.load()
        _ = try DynamicLibrary.open("/System/Library/Frameworks/AppKit.framework/AppKit")
        let definition = try objc.defineClass("SableTextView", superclass: objc.classNamed("NSView")!)
        let range = ObjCType.Structure(name: "_NSRange", fields: [.U64, .U64])
        try definition.addMethod(objc.selector("insertText:replacementRange:"), cFunction(insertText),
            types: ObjCType.method(returning: .Void, .Object, range))
        try definition.addProtocol(objc.protocolNamed("NSTextInputClient")!)
        return definition.register()
    }
}
```

Its objects are made by `alloc` and `init…` sent as any other's, a `Field`
attached to each. `sable bindgen --cpp` binds C++ headers
the same way, through a C++ shim it writes beside the module (docs/06,
"Calling C++"). The library that has the functions of either is the package's to
name (§5.2.18). `sable toolchain` installs
toolchains side by side in `$SABLE_HOME/toolchains/<version>`, downloaded
from the GitHub release of that version for this platform and checked
against its `SHA256SUMS` (or from `$SABLE_RELEASES`, a URL or a directory
laid out the same way), or from a build (`--from <directory or archive>`; of a
directory's `cache/` only the entries a release carries prebuilt are copied,
not the objects of the build that made it). The `sable` it installs is asked
its `--version` first, and where that fails nothing is installed; one from a
build that finds no LLVM library is, with a warning (#6249).
`tools/release/install.sh` does the same from a shell, and
`tools/release/install.ps1` from PowerShell on Windows, which has the
installed `sable` write its default. `default <version>`
makes an installed toolchain the one `$SABLE_HOME/bin/sable` runs (with no
version it prints it, and `list` marks it): on macOS and Linux that is a link
to `../toolchains/<version>/sable`, written beside the old one and moved over
it as `install.sh` writes it, so an interrupted switch leaves the old one. On
Windows, where a link needs developer mode or an administrator, it is
`bin\sable.cmd`, a script that never changes and runs the toolchain
`$SABLE_HOME\default-toolchain` names, a file replaced the same way;
`bin/sable` beside it does the same in `sh`, for Git Bash, MSYS2 and
Cygwin, which run no `.cmd` by its bare name.
`uninstall` refuses the default, which would leave `bin/sable` running
nothing, and on Windows one that is in use, whose program cannot be deleted;
it renames the toolchain before it deletes it, so that one is there whole or
not at all. `list --available` (#1178) lists, after what is installed, each
toolchain released where `install` downloads from, the newest first: its
date, whether it has a build for this platform, and its notes' address, so
that an editor can offer them. Where `$SABLE_RELEASES` is GitHub's (the
default) they are read from GitHub's API for the repository's releases;
from another server, its `releases.json`; from a directory, its
`releases.json` or else its `v<version>` directories (with neither date
nor notes). `releases.json` is a list in the shape GitHub's API writes
(`tag_name`, `published_at`, `html_url`, `draft`, `assets` with each one's
`name`; drafts are left out). Where they cannot be listed — no network,
`--offline`, no such directory — a warning says why and what is installed
is listed still, with exit status 0. With `--message-format json`, `list`
writes an object for each toolchain and `install` one for each step of
its download (§5.1, "JSON messages").
`pin` writes `sable-toolchain` at the workspace root, after which
the `sable` on the path hands every command there to the pinned toolchain —
or stops, naming how to install it. A version that is not installed is an
error naming `sable toolchain install <version>`, for `default` as for a
pin. The toolchain handed a command has `SABLE_TOOLCHAIN_ACTIVE` set to the version
pinned, which stops it from handing the command on for that pin again; a
`sable` that one starts where another version is pinned is handed on as any
other (#4337). The file is UTF-8 text that holds the version on a line of its own: the
first that is neither empty nor a comment, which begins with `#`. `pin` puts
another version in its place, and leaves the other lines as they are;
one that cannot be read, or holds none, or something else, stops every command
there with an error (#4336), but for `sable toolchain` and `sable --version`,
which warn of it. `sable --version` there says both (#1750): the pinned toolchain, which
commands run with, by the pin it found and whether it is installed, and then
the one started, `default: 0.25.0 (89a9a608efd7)`, or `this one:` where it is
not the default.

Design rules:
- **No global state that changes the result of a build.** An artifact is
  determined by the package's sources, its manifest, its lock file (with it the
  dependencies' sources), the options given, the toolchain's version, and
  what of the machine is linked with it: the C compiler (`$CC`, or the
  clang on `PATH`) that compiles the runtime and a package's C, and the target's SDK or
  sysroot. The variables that choose one of those, or where it is, are `CC`,
  `CXX`, `PATH`, `SABLE_HOME`, `SDKROOT`, `VCToolsInstallDir`,
  `ANDROID_NDK_HOME`, `ANDROID_NDK_ROOT`, `WASI_SDK_PATH` and
  `WASI_SYSROOT`; and those for work on Sable itself, which no package's
  build sets: `SABLE_LIBRARY_SOURCE`, `SABLE_LLVM_LIBRARY`,
  `SABLE_SHARE_LAYOUTS`, `SABLE_OPTIMIZED_PART_SIZE` and
  `SABLE_FIRST_PART_SIZE`. No other may alter the output, but in what a
  build script or a generator of the package reads. What `target/` holds may, in a large package
  built again after an edit, unless the build is `--from-scratch` (§5.4,
  "The same bytes"; #4297).
- **`sable check` is the fast path** and must stay fast: it is what the editor
  and pre-commit hooks run. It checks the whole package: its library, its
  binaries, and the files under `tests/` and `benches/` as `sable test`
  builds them, with the dev-dependencies; a package whose tests do not
  compile is not clean.
  The library, each binary and the tests are programs of their own with the
  library's files in each, and those are checked once (#861): the first
  binary's check gives the library's answer too where the library names
  nothing of the binary's entry file, and the next programs go by what it
  found of the library's functions where nothing their own files declare can
  change how the library's bind (an overload in one of its modules, a member
  given to one of its types, a class derived from one of its;
  `Compilation.leavesAsTheyAre`). Otherwise the program is checked whole.
  What is said, and its order, is the same either way.
- **Every command works offline** once the lock file is satisfied by the cache.

---

## 5.2 The manifest: `package.sb`

> **Status.** Built: `sable` reads `package.sb` and `workspace.sb`, and `sable
> new`, `init`, `add` and `remove` write them. §5.2.10 lists what is not built
> yet.

A package is described in Sable, in a file named `package.sb` at its root, as
Swift describes one in `Package.swift` and Gradle in `build.gradle.kts`, and
not in a second language. The file is a program, but a restricted one: it is
**evaluated at compile time**, it may not touch the machine it runs on, and
its result is plain data that the toolchain caches and every other tool
reads. So it has a language's reach — `if`, loops, functions, shared values,
completion and type errors in the editor — and a data file's guarantees:
the same manifest means the same package on every machine, and reading it
never runs anything that could fail differently tomorrow.

### 5.2.1 Why not TOML, XML, or a build script

| | Data file (Cargo's TOML) | MSBuild (`.csproj`, `.sln`) | Build script (Gradle `.kts`, `build.zig`) | `package.sb` |
|---|---|---|---|---|
| Conditions, reuse, computed values | No: every repetition is written out | Yes, as string-typed conditions and properties evaluated in phases | Yes, the whole language | Yes, the whole language at compile time |
| Editor help | A JSON schema at best | Some | The language's own | The language server's: completion, hover, go-to-definition, type errors |
| Same result on every machine | Yes | Only by discipline | Only by discipline | Yes: no I/O, no clock, no environment, no host conditions (§5.2.4) |
| Readable without running code | Yes | No: evaluation is MSBuild | No: configuration time is a build step | Yes: the registry's index says what a published package depends on (§5.2.6) |
| Edited by `sable add` | Yes | Yes | No, in general | Yes, where the list is literal (§5.2.7) |

The flexibility of a `.csproj` is MSBuild's, a full build language written in
XML, and that is its hard part: properties and targets evaluated in phases,
conditions as strings, imports changing behavior at a distance. `.sln` was
replaced by `.slnx` for being unreadable. A build-script manifest (Gradle,
Zig) gives the reach but must be *run* to be read: configuration time is the
cost Gradle is known for, and every tool that wants a dependency list needs
the compiler. `package.sb` takes the language and leaves the running.

### 5.2.2 The file

```sable
// package.sb
import Sable.Build

/// A renderer with optional GPU back ends.
let manifest = Package {
    name: "render-engine",
    version: "0.4.2",
    edition: 2027,
    authors: ["..."],
    license: "MIT OR Apache-2.0",
    repository: "https://example.com/render-engine",

    targets: [
        .library(path: "src/lib.sb"),
        .executable("render", path: "src/main.sb"),
    ],

    dependencies: [
        .registry("sable-math", "1.2"),
        .registry("image", "0.6", features: ["png", "jpeg"], defaultFeatures: false),
        .path("platform", "../platform"),
        .git("shader-tool", "https://example.com/st", tag: "v2.1.0"),
        .registry("vulkan-sys", "1.3", optional: true),
        .registry("metal-sys", "0.9", optional: true, when: .os(.MacOS)),
    ],
    devDependencies: [.registry("bench-harness", "0.3")],
    tools: [.package(.registry("raven", "1.2"), executables: ["ravenc"])],

    features: [
        "default": ["vulkan"],
        "vulkan": ["dep:vulkan-sys"],
        "metal": ["dep:metal-sys"],
        "debug-gpu": ["vulkan-sys?/validation"],
    ],

    profiles: [
        .release(optLevel: 3, lto: .fat, codegenUnits: 1, panic: .abort,
                 arcChecks: false, exclusivity: .off, overflowChecks: false),
        .dev(arcChecks: true, exclusivity: .checked, leakCheck: true),
    ],

    lints: ["unused_import": "deny", "force_unwrap": "error", "shadowed_local": "allow"],

    build: .script("build.sb",
                   allowExec: ["pkg-config", "ravenc"],
                   allowRead: ["$OUT_DIR", "shaders/"],
                   allowWrite: ["$OUT_DIR"]),
}
```

- `name:` is lower-case letters, digits, `-` and `_`, starting with a letter,
  optionally `org/name`. No part is a name Windows keeps for a device (`con`,
  `prn`, `aux`, `nul`, `com1`-`com9`, `lpt1`-`lpt9`), which no directory can
  have there, nor is it `self`, whose module would be the keyword `Self`.
- `targets:` are the library and the executables. With none, `src/lib.sb` is
  the library's root, `src/main.sb` an executable with the package's name,
  and each `src/bin/<name>.sb` and `src/bin/<name>/main.sb` one called
  `<name>`. A file or folder whose name starts with `.` is no source and no
  executable, in `src/` and wherever else a package's files are found
  (#4572): an editor's `.#lib.sb` and macOS's `._lib.sb` are not compiled.
  One that `targets:` names is what it says. An executable's name is one
  file's name on every system: no `/`, `\` or `:`, not `..`, no dot or space
  at its end, and no device's name (#3082).
- An executable's program is its entry file and every other `.sb` file of
  the entry's folder and below (#1423): `.executable("app", path:
  "cli/main.sb")` is `cli/**/*.sb`, and `src/bin/app/main.sb` is
  `src/bin/app/**/*.sb`. They are the executable's alone, not the library's,
  which cannot use them, and every command takes them so: `build`, `check`,
  `lint`, `fix`, `doc`, `test --affected`, `tree --json` and the language
  server. The folder counts where it is one of the executable's own: an
  entry directly in `src/`, in `src/bin/`, in the package's directory or
  another that holds these, or anywhere under `tests/` or `benches/` or
  outside the package, is a program of that one file. A folder inside it
  with a `package.sb` or a `workspace.sb` is another package's.
- Executables may share a folder: with `tools/one.sb` and `tools/two.sb`
  both entries, each program is its entry and the folder's files that are no
  executable's entry, so what they share is compiled into each. Where one's
  folder is inside another's (`cli/main.sb` and `cli/admin/main.sb`), the
  files in it are the inner one's.
- There is no `module` line: each manifest is a module of its own, so the
  manifests of a workspace's members never clash, and no package's code can
  see one.
- The file declares exactly one top-level `let manifest: Package`
  (a name that is not the workspace access level's word). Other
  top-level `let`s and functions are allowed and are the point: a list of
  backends mapped to features, a version shared between targets.
- Everything comes from `Sable.Build`, a library module shipped with the
  toolchain (§5.2.8), and from the pure parts of `Sable.Core`. Nothing else
  can be imported: not the package's own code, not its dependencies — they
  are what the manifest decides.
- `.git(name, url)` takes one of `tag:`, `branch:` or `rev:` (a commit),
  else the repository's default branch (what its `HEAD` names; one whose
  `HEAD` names no branch there needs one of the three), and optionally `version:` for when
  the package is published. Any URL git fetches from works (`https://`,
  `ssh://`, `file://`, `git@host:path`); credentials are git's own. The
  repository is fetched into `$SABLE_HOME/cache/git/`, and the package is
  looked for at the top of the repository, then in directories below it,
  so one repository can hold several. `sable.lock` pins the commit
  (`source = "git+<url>?tag=v2.1.0#<commit>"`); a moving branch stays at
  that commit until `sable update <name>`, or until the manifest names
  another reference. A pinned commit already checked out builds offline.
  One `sable` at a time fetches a repository and checks it out: a second
  says that it waits, by the lock file beside the clone in the cache.
  Each package of the lock file is held to what sable writes there: a git
  source ends in a commit's id (40 or 64 hex digits, not a branch, a short
  commit or a path), a checksum is `sha256:` and 64 hex digits, a name is a
  package's. Anything else is an error that names the package and the line,
  before a path is made of it or git is run.
  With `--offline` nothing is fetched, submodules neither: what the cache has
  is used, and what it has not is an error that names the repository. A
  submodule's relative URL (`../data.git`) is taken from the dependency's.
  Packages from one commit of a repository that a `workspace.sb` there has as
  members are of that workspace, and see each other's `package` declarations,
  as they do where it is built itself; any other package from git is, like a
  registry package, a workspace of its own. A published package cannot depend
  on git alone.
- `.path(name, directory)` takes a package on this disk, from the manifest's
  directory. One that is a member of the program's workspace sees the
  `package` declarations of its other members; any other is of the workspace
  that has it as a member, or, like a registry package, one of its own.
- `isPublic: true` on one of the `dependencies:` hands it on: whoever depends on
  the package has its source generators, as if it had named it itself, as a
  `public import` hands on a module (docs/08 §8.2). On one of the
  `devDependencies:`, `buildDependencies:` or `tools:`, which only the package
  has, it is an error.
- `tools:` are packages whose executables the build runs, as .NET's local
  tools and SwiftPM's build-tool plugins are: `.package(dependency,
  executables: [...])`, where the dependency is written as any other
  (`.registry`, `.path` or `.git`) and `executables` names those of the
  package's `.executable(...)` targets that may be run (with none, every
  one), each of letters, digits, `-`, `_` and `.` alone (`sable completions`
  writes them into a script a shell runs, and leaves out a command of any
  other name). They are resolved and locked with the other
  dependencies (the lock file lists a tool among its package's
  `dependencies`, at an exact version and checksum), `sable tree` shows them
  under `[tools]`, and they are not part of the package's program. A tool is
  built for the machine building — with `--target`, still for this machine,
  from the workspace resolved again for it — with the release profile, into
  `target/tools/<package>-<version>/`, incrementally and cached as any
  binary is. It is built when it is first needed, by `sable tool run <name>
  [args...]`, `sable tool list` or a build script that runs it (§5.6), and
  found up to date after; there is no separate restore step. The warnings of
  a `.path` tool, whose source is the user's own, are printed when it is
  built and not when it is found up to date; those of a git or registry tool,
  and of what it depends on, never are. Its errors always are. `sable install`
  (the global tools in `$SABLE_HOME/bin`) is apart from this. A tool's
  executable called `sable-<name>`, like one `sable install` put in
  `$SABLE_HOME/bin`, is also run as `sable <name>` (§5.1, "Commands of
  packages"), the tool first.
- `.library(path:, native: .staticLibrary)` (or `.dynamicLibrary`) also
  builds the library as one C links: `sable build` writes `libname.a` or `libname.so`/`.dylib`
  (`name.lib`, `name.dll` on Windows) to `target/<profile>/`, named for the
  package with `-` made `_`. A DLL's debug information is in `name.dll.pdb`,
  as a program of the same name beside it has `name.pdb`. It holds the library, its dependencies and the
  runtime, compiled whole with no entry point; C calls its `@export`
  functions. As it is loaded, a constructor starts the runtime, takes the
  process's arguments (where the C library passes them to constructors:
  Apple's and glibc) and gives its globals their initial values; the runtime
  destroys them as the process exits, before its leak check. A dynamic
  library cannot be unloaded: it stays loaded once opened, and `dlclose` or
  `FreeLibrary` of it does nothing, as its handler of faults and the threads
  that run its tasks are the process's until that ends (#4269). Opened again,
  it is the same one, its globals as they were. On Windows it
  is compiled for the DLL C runtime, as `/MD` is, and a static library also
  holds compiler-rt's builtins, which Microsoft's toolchain lacks. A single file
  is built so by `sable build file.sb --emit staticlib` (or `dylib`). A
  plugin (docs/06 §6.3, "Plugins") is a shared library too, built by
  `sable build plugin.sb --emit plugin --shared api.sb`: its units and the
  standard library's, compiled to run on the runtime of the program that
  loads it, with none of its own; `--shared` names the files of the modules
  it shares with that program, which is built with the same `--shared` and
  `--plugin-host`. A
  package's library is built as a binary is (§5.4, "As built"): each package
  a unit, cached, the package's own unit setting up every global as the
  library loads. A shared library is the units' objects linked `-shared`; a
  static one is them joined by a relocatable link (`-r`, with ThinLTO where
  they are bitcode) into one object, archived with the runtime, so that a C
  program taking any of it takes all of it. Where the profile compiles whole
  (`lto = "fat"`), and for a static library on Windows, whose linker makes
  no relocatable object, the library is compiled whole.
- Field names are the canonical TOML's keys (§5.2.6) in Sable's spelling
  (`defaultFeatures`, `optLevel`); every table of it has a field. Enumerated
  settings are enum cases (`.fat`, `.abort`), so a misspelling is a type
  error, not a silently ignored string.
- `lints:` sets each lint's level by its name, as `sable lint --list` names
  them: `"allow"`, `"warn"`, `"error"` or `"deny"` (the same as `"error"`),
  over the lint's default and the workspace's shared levels (§5.2.3), with
  the comments `// sable:allow`, `// sable:warn` and `// sable:deny` over it
  in the code, for a line, a statement or declaration, or a file (§5.7).
  `sable check`,
  `lint`, `fix`, `build` and the language server read them. A name the
  compiler has no lint by, or a level there is not, is an error at its line,
  as S3399 is for `// sable:allow`; the editor completes the names and the
  levels.
- `buildDependencies:` are the packages the build script imports (§5.6), written
  as `dependencies:` are, and no part of the program.
- `registry:` is a registry of the package's own, as a directory relative to
  it: its `.registry` dependencies are looked for there and `sable publish`
  publishes there, where neither `--registry` nor `$SABLE_REGISTRY` names
  another (§5.5).
- `modules:` lists the package's modules, each with its tier:
  `modules: [.core("Shapes"), .extension("Shapes.Svg")]`. A core module that
  imports an extension, even through another module, is an error (S3239), and
  so is a module listed that no file of the package declares.
- `generatorInputs:` are the files its generators are given (docs/08 §8.3), and
  `generatorStepLimit:` the steps a run of them may take (docs/08 §8.5).
- `linkedLibraries:` are the C libraries the package's `@extern("c")`
  functions are in, with their folders (§5.2.18).
- The files a package is built of are its own (#4565): the `path:` of its
  library and of each executable, and its build script's, are relative to the
  package and stay in it. One that is absolute or leaves it by `..` is an error
  of the manifest, at the path. In a package from git a source file that is a
  link out of the package is an error too, and so is a path dependency that
  leads out of the repository.
- What a dependency's files embed with `#embed` is in its own directory
  (#4562): a path that leads out of it is an error at the path, whether it
  does so by `..`, is absolute or, in a package from a registry or git, is
  or goes through a link. So no dependency puts a file of the user's into the
  program. A package of the user's own, the one built or another member of the
  workspace, may embed any file, and needs to say nothing for it; `sable
  publish` checks it as a dependency, its tests aside, since that is what it
  becomes.
- What `sable publish` does with the package is said in it too:
  `readme: "README.md"` (a file inside the package, always published, an
  error at publish if it is missing); `keywords:` (at most five, lower-case,
  recorded in the registry's index and matched by `sable search` as the
  description is); `include:` and `exclude:`, globs of the files published
  (as `Glob` of Sable.IO reads them: `*` and `?` within a name, `[a-z]`,
  `[!a-z]`, `{png,jpg}`, and `**`, as a whole part, any number of directories;
  a pattern with no `/` is of a name at any depth, and a directory stands for
  what is under it; one with a `\` or a `..`, or a `[` or `{` not closed, is an
  error of the manifest; with no
  `include`, every file but those git ignores, in a repository: an ignored
  file, a key or what a build wrote, is in no commit, and is published only
  where `include:` names it (#3090); the manifest and the readme whatever they
  say; what has a name with a `.` first only where a part of an `include:`
  pattern that begins with one names it, as `.config` and `src/.*` do and
  `src/**` does not, #4411; a pattern that matches no file is warned about, but
  for an `exclude:` of what is left out anyway, #2448). Always left out are
  `target/`, `sable.lock`, `.git`, a package inside the package, what `sable
  vendor` copied into `vendor/` (its other files are published), and the
  `.sable-checksum`, `.sable-files` and `.sable-used` of a package that was
  fetched: an `include:` pattern that names nothing else is an error. An
  archive holds no links: one to a file or folder in the package is published
  as a copy of it, and one to a place outside, or to a folder the link is in,
  is an error, unless `exclude:` leaves it out (#4412);
  and `publish: false`, which `sable publish` refuses.

### 5.2.3 Workspaces: `workspace.sb`

The workspace root — .NET's solution, Cargo's `[workspace]` — is
`workspace.sb`, declaring `let workspace: Workspace`:

```sable
// workspace.sb
import Sable.Build

let sableMath: Dependency = .registry("sable-math", "1.2")

let workspace = Workspace {
    members: ["crates/*", "tools/shader-tool"],
    exclude: ["experiments"],
    shared: Shared {
        version: "0.4.2",
        edition: 2027,
        dependencies: [sableMath, .registry("image", "0.6")],
        profiles: [.release(optLevel: 3, lto: .thin)],
        lints: ["unused_import": "deny"],
    },
}
```

A member takes a shared setting with `.workspace`: `version: .workspace`,
`dependencies: [.workspace("image")]`. A `package.sb` cannot import its
workspace's file. Inheritance goes through these named references, so a
member stays readable on its own.

The shared `lints:` are each member's without a reference: every member is
linted at them, its own `lints:` over them, as the workspace's policy. They
are the one part of `Shared` built; the rest, and `.workspace`, are not in
`Sable.Build` yet (§5.2.10). The canonical TOML's reader has Cargo's
inheritance, which they will evaluate to: `[workspace.package]` and
`[workspace.dependencies]` in the root, and `version.workspace = true` or
`image = { workspace = true, features = [...] }` in a member, which may add
features, `optional` and `when`; a shared path dependency is relative to the
workspace. A member that inherits cannot be published until it writes its
settings out, since a consumer has no workspace to take them from.

An entry of `members:` or `exclude:` is the path of a folder from the
workspace's, `/` between its parts, or a pattern of them, as `Glob` of
Sable.IO reads one (§5.2.2): `*` and `?` within a name, `[a-z]`, `[!a-z]`,
`{lib,tool}`, and `**`, as a whole part, any number of folders
(#4570). A name that starts with `.` is matched only by a part that starts
with one (#4572). A folder with no `package.sb` that a pattern matches is
passed over, and so is what is in `target/` and `vendor/` at the root, which
sable writes, unless the entry starts with the folder's name. `exclude:`
takes out the folders it names or matches and all in them. A member is in the
workspace's folder (#4569): a command run in the member looks for the
workspace only above it. So an absolute path, one with a `..` or a `\`, and
a pattern whose `[` or `{` is not closed are errors at the entry.

A package that is also its workspace's root has both files in one directory.

A command works on the nearest directory, from where it is run up, with a
manifest. Above that, it looks for a workspace that lists it: each
directory with a `workspace.sb`, nearest first, evaluated alone, until one
of them lists it among its `members` (and does not `exclude` it); that one's
root is the workspace's. A `package.sb` declares a `Package`, which has no
members, so a package above another is never read, whatever is in it: the
one inside builds on its own and takes nothing from it (#912). A
`workspace.sb` above that does not evaluate is a warning that says it was
read while looking for a workspace above the package, and is taken not to
list it, unless the `members` it writes as string literals do: then its
errors fail the build, as an error in a workspace that lists the package
(in its `workspace.sb` or the `package.sb` beside it) does,
each followed by a note of why that file was read; one of the package's own
`package.sb` has no such note. `sable build`, `check`, `run`, `test`, `fmt`,
`lint`, `bench` and the rest, the language server's packages and `sable new`'s
search for a workspace to join all look this one way.

Where the file system takes one letter case of a name for another, as on
Windows and by default on macOS, `members`, `exclude` and the paths of
dependencies do too: a folder is the one it is listed as, however it is
written. A folder of a package's sources that cannot be listed is an error
that names it.

An error in one member's manifest is that member's (#1204). A command on
another member goes on where that one's own manifest, and those of the
packages on disk it depends on, are well; the lock file keeps what it holds
for the members left out. A command on the member with the error, or on one
that depends on it, fails with the error, and a command over the whole
workspace says the errors of every manifest that has one, and fails. The
`package.sb` beside `workspace.sb` is the exception: the profiles, the
targets' settings and the registry of every build are read from it, so its
errors are every command's. A member in `members` that has no `package.sb`,
or a pattern that takes no folder with one, is a warning of every command
that reads the workspace (#1205), and is otherwise left out.
`sable tree --json` at the root lists every member, those that cannot be
worked on in their places (§5.1).

A command run in a member's directory works on that member. At the root
(when the root is not itself a package), and with `-p <member>` to name one
instead:

- `sable build` and `sable check` take every member; `sable fmt` and
  `sable lint` every member's files.
- `sable run` runs the one binary there is among the members, or the one
  `--bin` names.
- `sable test` tests every member in turn, each with its own harness, and
  ends with a line per member: what passed and failed, or that it has
  nothing to test (no library and no `tests/`), which is no failure. It exits 1 if any member's
  tests failed. `--doc` runs each member's own doc examples, not its
  dependencies'; `--coverage` counts each member's own files, says each member's share as it goes, and
  writes one LCOV (and Cobertura) file of the whole, as `--junit`, `--trx`
  and `--json=<path>` write one file of every member's tests.
- `sable bench` and `sable fuzz` are of one package: at the root of several
  they say which there are. `sable bench -p <member>` names one; `sable fuzz`
  is run in the member's directory.

`-p` may be given more than once to the commands that go over members:
`sable build`, `check`, `fix`, `lint`, `test` (`--affected` too) and `tree`
take each member named, in the order named, as they take every member at
the root (`sable test -p core -p cli` tests both, in turn). The commands of
one member (`run`, `debug`, `repl`, `bench`, `doc`, `add`, `remove`,
`publish`, `tool`) take `-p` once, as any option of one value (§5.1).

`--locked` goes with every command that resolves a package's dependencies
(#4265): one whose `sable.lock` would change fails and leaves the file as it
is. So `sable test --locked`, `bench`, `fuzz`, `doc`, `lint`, `publish`,
`vendor`, `outdated`, `tool run`, `tool list` and `install --path` as `build`,
in a CI or where the lock file is under review. `add`, `remove` and `update`,
which are there to change it, take none, and neither do files named by
themselves, which have no lock file.

`--features`, `--no-default-features` and `--all-features` (§5.1) go with every
command that compiles a package (#3079): `test`, `bench`, `fuzz`, `doc`, `lint`
and `fix` as `build`, `run` and `check`. `sable test` builds the package's
executables with them too, and `--affected` hands them to each package it
tests. With files named to `test`, `bench`, `fuzz` or `doc` they are refused, as
those are of no package, and so they are where nothing is compiled
(`sable doc --std`, `sable fuzz --status` without `--coverage`, `--clean`
without `--fixed`).

`sable new` and `init` inside a workspace add the new package to its
`members`, unless a glob already covers it or `exclude` names it; where
`members` is computed rather than a literal list, they say what to add
instead of editing it.

`sable new my-app --template <directory>` makes the package from another
(#6582); `--template <git url>` from one in a repository, at the tip of its
default branch or at `--tag`, `--branch` or `--rev`, as `sable add --git` has
them, fetched into the same cache. `-p, --package <name>` says which package
of the directory or the repository, where it is below the top. A template is
a package like any other, so that it can be built and tested where it is;
nothing says it is one. The new package's name is put where the template's
own is written, in the text of its files and in their names, in each form of
it: the package's (`hello-kit` becomes `my-app`), the module's, which a type's
is too (`HelloKit` and `HelloKitView` become `MyApp` and `MyAppView`), a
function's (`helloKit` becomes `myApp`), and with `_` (`hello_kit` becomes
`my_app`); not where it is a part of another word
(`hello-kitten`). A template's name therefore has two words or more: `hello`
alone would be written where the package is not meant. Everything else is as
the template has it, its version and dependencies among it, so a path
dependency of a template leads nowhere, but one inside it. The lock file is
not copied, nor what git and a build keep (`.git`, `target/`).

A template is somebody else's code. Nothing of it is run, its manifest not
evaluated either, so its name is to be written there as text; what it
declares, a build script among it, runs once the new package is built, as any
package's does. Only files and directories are copied, each below the new
package's directory; one with a link in it is refused. What is wrong is said
before anything is written.

`sable workspace` does it by hand (#1206). `sable workspace init` writes a
`workspace.sb` here, with `members: ["."]` where the directory has a package
and none yet where it has not; it refuses where there is one, or where the
package here is another workspace's member. `sable workspace add <path>`
makes the package in that directory, a path from where the command is run,
a member of the nearest workspace from here up; one a member already, by a
pattern too, is left as it is. It refuses a directory with no `package.sb`,
one `exclude` takes out, one outside the workspace's folder, a workspace,
and a package with another member's name. `sable workspace remove <path>`
takes the member's entry out and leaves its files; the directory may be gone
already. One a pattern takes is
refused, with the `exclude` to write. Both edit the `members` list as
`sable add` edits a dependency list (§5.2.7): the entry's own text, so the
comments, the layout and the line ends stay; a list that is computed is not
edited, and the error says what to write.

### 5.2.4 What the manifest may do

The manifest is checked as ordinary Sable, then evaluated by the SIL
interpreter (the same one the compile-time evaluator uses)
under these rules. Each is an error at the line that breaks it, not a
surprise later:

- **No effects.** No file, network, process, clock, random or environment
  call: not `Sable.Core`'s `Runtime`, `Task`, `Region`, `print`,
  `StandardOutput`, `StandardError` and `MemoryStatistics`, nor what answers
  differently from one run or machine to another, which is a random number
  that is not drawn from a generator with a seed, `hashValue`, a `Hasher()`
  without a seed, and `Platform`. `Sable.IO`, `Sable.Process`, `Sable.Time`,
  `Sable.Net` cannot be imported. The interpreter refuses the runtime calls
  themselves too. A source generator is held to the same list (docs/08 §8.5).
- **No host conditions.** `#if os()` and `#if arch()` are rejected in a
  manifest, because a manifest that branched on the machine evaluating it
  would give a different lock file on each one. Platform-specific choices are
  data that the build applies per target: `when: .os(.MacOS)`,
  `when: .arch(.Wasm32)`, and of such `.any(.os(.Linux), .os(.MacOS))`,
  `.all(.os(.MacOS), .arch(.Arm64))` and `.not(.os(.Wasi))`: one dependency
  is written once, with one condition. A choice by feature is an optional dependency that
  the feature turns on (`dep:`, §5.2.2).
- **Bounded.** 20,000,000 steps, and 64 MB for what its strings, arrays and
  objects hold together; a manifest past either is an error of the manifest.
  A build script and a generator are held to 1 GB so.
  A manifest that loops forever stops with an error naming the line it was
  on.
- **Total.** A trap — an index out of range, a failed `!` — is a manifest
  error with its location; there is no partial package.

Everything else is allowed: `let`, `var`, `if`, `match`, `for`, local and
top-level functions, closures, string interpolation, the collections.

### 5.2.5 Errors

A manifest's errors are compiler diagnostics with the file, line and column,
shown by every command and by the editor as it is typed:

```
error: package.sb:2:1: import: a manifest cannot import 'Sable.IO': it imports
       only Sable.Build, and may not read or write anything (docs/05 §5.2.4)
error: package.sb:3:1: #if: a manifest has no conditional compilation: what
       depends on the platform is data the build applies, such as
       `when: .os(.Linux)` on a dependency (docs/05 §5.2.4)
error: package.sb:2:5: effect: a manifest cannot use 'Runtime': it may not read,
       write or wait, so that it means the same on every machine
error: package.sb:6:9: manifest: evaluating it took more than 20,000,000 steps:
       a manifest is data, and should be quick to compute
```

Type errors are the compiler's own, at their place; a value the package
model refuses (a version that is not semver, a feature naming nothing, a
setting no target has) is reported with the setting's path
(`package.version`) at the expression that wrote it: the field
(`version: "1.x"`), the argument (`branch: "main"` of a `.git(...)`), the
element of a list (`.path("utils", "util")`). A dependency, profile, platform
or library written twice is an error at the second. A value the manifest computes
is placed at the nearest expression it writes: the field that holds it, else
`let manifest`. What stops the evaluation, a trap or a limit, is placed at the
manifest's line it was on, or that called the library's function it was in. An
error of the file as a whole has no line:
`error: package.sb: manifest: ...`.

### 5.2.6 Evaluation, caching and what other tools read

1. `sable` parses `package.sb`, checks the rules above, compiles it with
   `Sable.Build` and a `main` that prints `renderManifest(manifest)`, and runs
   that in the SIL interpreter. What it prints is the **canonical TOML**,
   which the package model reads and validates (`Manifest.sb`); it is never
   a file of the package, and no `sable.toml` is read as a manifest. The
   result is cached by content in
   `$SABLE_HOME/manifests/<hash>.toml` (default `~/.sable`), keyed by the
   manifest's text, `Sable.Build`'s, and the toolchain build: evaluated once,
   then read. The file ends in a line with its checksum: one that is not all
   there is evaluated again. `Sable.Build` imports no module, so that a manifest compiles
   nothing else: how TOML's strings and keys are written it has from
   `Sable.Core` (`TomlText`), as `Sable.Serialize.Toml` does.
2. The resolution cache hashes every manifest file of every local package, so
   a changed `package.sb` or `workspace.sb` re-resolves.
3. **Published packages carry their `package.sb`.** `sable publish` puts it in
   the archive as it is written, and the client that unpacks it evaluates it
   as any other; the registry server evaluates it too, to check that it is
   the package and version the entry claims. What a package depends on is
   in the registry's index entry (its dependencies and features), so the
   resolver and any third-party tool learn it without running Sable.
4. A dependency's `when:` is kept as data (`when = "os(macos)"`,
   `when = "any(os(linux), os(macos))"`), at most 16 conditions deep: the
   resolver and the lock file keep the dependency on every machine, as if it
   had none, and only the build, which reads the condition from the manifest,
   leaves out what does not apply to the target. A registry's index entry
   names the dependency without its condition.
5. The language server compiles each manifest in a module of its own, so the
   editor has completion, hover and type errors in `package.sb`. It reads the
   packages through the toolchain, evaluating their manifests, and compiles
   each package as `sable check` does: with its default features and its
   dependencies. The effect rules' errors are not shown in the editor; a
   manifest that breaks one leaves its package's files loose, and says why in
   the server's log.

### 5.2.7 `sable add`, `remove` and `update` edit the source

The syntax tree is lossless, so editing a manifest preserves its comments and
layout. `sable add image@0.6` finds the `dependencies:` field of the
`Package { }` record and appends `.registry("image", "0.6")` to its array
literal, laid out as the list is: on its own line, indented like the others,
in a list of lines; after a comma in a list on one line. An entry for the same
package is replaced where it is, and keeps what it says besides the version, the
path or the git reference (`features`, `optional`, `when`); a missing field is
added at the end of the record. A comment on the line of the last entry stays
there. `--dev`, `--build` and `--tool` (one of them) edit `devDependencies:`,
`buildDependencies:` and `tools:` instead, where a tool is
`.package(.registry("gen", "1.0"))` (#4418). `sable remove` takes the entry out
of the first of the four lists that has it, with its line. When the
list is not a literal (computed by a function, or concatenated), `sable add`
does not guess: it prints the entry to add and the line of the expression that
builds the list.

`sable add util --git <url>` (#1177) writes `.git("util", "<url>")`, at the
tip of the repository's default branch, or with `--tag`, `--branch` or
`--rev` (one of them) `.git("util", "<url>", tag: "v1.2")`; `@<requirement>`
adds `version:`. The lock file pins the commit, as for any git dependency
(§5.2.2); `sable update util` moves a branch's (or the default branch's) to
its tip now, saying `Updating util v0.1.0 (0ad5dffb -> ac3423e6)` where the
version stays, and `sable add` again with another `--rev` or `--tag`
replaces the entry; `sable remove util` takes it out. `sable update
--dry-run` resolves as `update` does and says what would change, but writes
no lock file.

`sable search <package> --versions` lists every version the registry has of
a package, the newest first, each yanked one marked; with `--json`, an array
of `{"name", "version", "yanked"}`. `sable outdated` says, of each
dependency of the package (or of every member, in a workspace at its root;
`-p` names one), what its requirement asks for, what is locked, the newest
version the requirement allows (`compatible`) and the newest there is
(`latest`), yanked versions left out and a pre-release counted only where
there is nothing else; of a git dependency, the commit locked and the one
its branch or tag names now (both `compatible` and `latest`); of a path
dependency, the version locked. The lock file is brought up to date first,
as a build would. Where the registry cannot be reached, a warning says so
and what is not known is `?`. With `--message-format json`, each dependency
is an object (§5.1, "JSON messages"):

```json
{"type":"dependency","member":"app","name":"mathy","kind":"normal","source":"registry","requirement":"0.1","locked":"0.1.0","compatible":"0.1.5","latest":"0.2.0"}
{"type":"dependency","member":"app","name":"util","kind":"normal","source":"git","git":"https://example.invalid/util","reference":"branch=main","locked":"0ad5dffb…","compatible":"ac3423e6…","latest":"ac3423e6…"}
```

`kind` is `normal`, `dev`, `build` or `tool`; `source` is `registry`, `git` or
`path`; `locked`, `compatible` and `latest` are null where they are not
known (not locked, not reached, a path's), and `reference` (`tag=…`,
`branch=…`, `rev=…`) where the manifest names none.

### 5.2.8 `Sable.Build` and editions

`Sable.Build` is part of the toolchain, not a dependency, and is versioned
with it. Its API only grows: a field or case is added with a default, never
removed or changed, except at an edition boundary, where the old spelling
keeps working for manifests of the old edition. This is what Swift needs
`// swift-tools-version:` for; here `edition:` serves. A field the running
toolchain does not have is an error at its place, `'Package' has no field named
'…'`, whether it is misspelled or newer than the toolchain, so a note after it
says which toolchain this is: `this is sable 0.25.0; a later version may have
it`.

### 5.2.9 The canonical TOML

The canonical TOML is what a manifest evaluates to, read by the package
model and cached; it is not a manifest. A package has one spelling of its
manifest, `package.sb` (and a workspace's root `workspace.sb`): a
`sable.toml` is not read, the editor extension neither activates on one nor
validates one, and nothing is migrated (#801).

The driver reads it, and `sable.lock`, with a TOML reader of its own
(`compiler/src/Driver/Packages/Toml.sb`) and not with the library's
(Sable.Serialize.Toml). The plan to use the library's is dropped, for what
it was to bring has gone and what it would cost has not:

- No manifest is edited as TOML. `sable add` and `remove` edit `package.sb`,
  through the syntax tree (§5.2.7), and what a manifest evaluates to is written
  anew; that was what a parser that keeps comments was for.
- The driver's reader is small and does what a manifest and a lock file
  need; the compiler, written in Sable, could link the library's instead,
  and may, when what it reads grows.

What matters is that the two never read one file differently:
`TomlAgreementTests` (`compiler/tests/Driver/`) holds them to the same texts
being TOML and to the same values.

### 5.2.10 Not built yet

- Workspace inheritance in `package.sb` and `workspace.sb`: `shared` (but
  its `lints:`) and `.workspace` (§5.2.3); the canonical TOML's reader has
  what they will evaluate to.
- `when:` covers `os()` and `arch()`, and `any()`, `all()` and `not()` of
  them, only. `sable build --target <triple>`
  builds for another machine, into `target/<triple>/<profile>/`, and `when:` is
  tested against that target.
  The per-target settings are built: `reflection = false` builds for that
  target as `--deny-reflection` does, and `runtime = "minimal"` (or
  `"standard"`, `"full"`) links that runtime profile (docs/06 §6.1), as
  `--runtime` asks — `targetSettings: [.target("wasm32-wasi", reflection:
  false, runtime: .minimal)]` in package.sb — the triple matched by its
  operating system and architecture. `--runtime` on the command line wins
  over the manifest; without either, the full runtime. `min-os = "14"`
  (`minimumOs:`) is the oldest version of the system to build for (§5.2.12).
- The language server showing a manifest's evaluation errors (the effect
  rules, a trap) in the editor; it type-checks manifests, and logs the rest.
- A manifest's `const`s and `comptime` blocks follow the manifest's rules
  rather than ordinary code's: the manifest evaluator runs the interpreter
  directly, under its own rules (§5.2.4).

### 5.2.11 Build profiles

`.dev(...)` is every build but `--release`, `.release(...)` that one
(`[profile.dev]` and `[profile.release]` in the canonical TOML, whose keys
the table below names). A value
the compiler cannot use is an error naming the key; a setting it cannot
act on is a warning the build prints, never taken silently.

A package may have profiles of its own, as Cargo's custom profiles:
`.named("profiling", inherits: .release, debug: true)` (or `.dev`) starts
from that profile's settings as the manifest has them and changes what it
writes. `sable build --profile profiling` (and `run`, `check`, `test`,
`bench`) uses it, and the build goes to `target/profiling/`; `-O` and `-g`
are over what it says, and leave the build where the profile's goes. A name is
lower-case, not one Windows keeps for a device (`nul`), and not one of
target/'s own directories (`check`, `doc`, `harness`, `test-parts`,
`test-attachments`, `coverage`, `bench`, `fuzz`, `generated`,
`generated-for-build-scripts`, `tools`); a profile of the package's
own that inherits nothing, or `--profile` naming one there is not, is an
error.

| Setting | Default (dev / release) | What the build does |
|---|---|---|
| `opt-level` | `0` / `3` | clang's `-O0`…`-O3`, `-Os`, `-Oz`, and the SIL passes below |
| `debug` | `true` / `false` | DWARF (`-g`) at any level; optimized, the SIL passes still run |
| `lto` | `"thin"` | `-flto=thin` or `-flto` in an optimized build: `"thin"` compiles each package apart, cached, and inlines across them as they link; `"fat"` compiles the program whole; the runtime compiled to bitcode with it so that its small functions inline; on Linux and Windows through lld, and without, where clang cannot link with lld (a warning when the profile wrote `lto`) |
| `codegen-units` | — | `1` compiles the program whole even in a dev build; the units are otherwise the packages (a workspace package's cut into units of about 1 MB of source, §5.4), so another count is warned about |
| `incremental` | `true` | `false` compiles the program whole each time, keeping no unit's object; an unchanged build is still skipped |
| `panic` | `"abort"` | a trap always aborts; `"unwind"` is warned about |
| `strip` | `"none"` | `"none"` (`.off` in `package.sb`) strips nothing, as a profile says whose inherited one strips; `"debuginfo"` or `"symbols"`: the link's `--strip-debug`/`--strip-all` on Linux, `-S`/`-S -x` on macOS; `"local"`, the symbols nothing needs by name — every one of the program's own, which are hidden (§5.4, "Symbols") — and not the debug information, `--discard-all` (and `objcopy --discard-all` after it, as GNU ld keeps the symbols it made local itself) and `-x`, which a backtrace and the debugger name functions by; a warning on Windows |
| `rpath` | `false` | the executable looks for shared libraries beside itself (`$ORIGIN`, `@executable_path`); a warning on Windows, which does already |
| `shared-libraries` | `false` | the standard library with the runtime, and every package the program depends on, are linked as shared libraries, put beside the executable (§5.4, "Shared libraries"); Linux only |
| `exclusivity` | `"checked"` / `"unchecked"` | keeps or drops the dynamic exclusivity checks (docs/02 §2.3) |
| `overflow-checks` | `true` | `false`: integer `+ - *`, negation, `abs` and `as` wrap rather than trap, in the standard library's code too, but for the `Int` arithmetic its memory safety rests on (below) |
| `arc-checks` | `true` / `false` | compiled code's retain and release trap on an object whose count is already zero — whose deinit has run — rather than count freed memory |
| `debug-assertions` | unoptimized | `DEBUG` rather than `RELEASE` for `#if` (SYNTAX.md §21) in every package's files |
| `leak-check` | `false` | `sable run` reports what the program leaves alive, on a device too |

With `overflow-checks = false` safe code is memory safe all the same. A size
or an index that wraps would have the standard library read and write memory
that is not its own, so in those of its files that handle memory (the ones
with `unsafe` code) arithmetic on `Int`, and a conversion to or from it, traps
on overflow whatever the profile says. The rest of the library, other integer
types there, and every package's own code wrap: a package that does `unsafe`
work on sizes it computed has to check them itself (`checkedMul`).

The SIL passes each opt-level runs (`SilPassManager.forLevel`):

| Level | SIL passes |
|---|---|
| `0` | the ARC passes (slot promotion, copy forwarding, borrowing, stack promotion); none at all with debug information, so every local stays in its slot |
| `1` | devirtualization and block merging, then the ARC passes: nothing inlined or duplicated, every call a frame |
| `2`, `3` | all of them: devirtualization, speculative devirtualization (a vtable call that can reach one or two small overrides, or a call of a generic requirement through an existential that one or two types conform for, tests for each and inlines it; one of an existential the function made, of a type known there, needs no test), inlining, the ARC passes, iterator loops brought to a counted shape (an array a loop appends to every turn given its count first), loop versioning; `3` differs in LLVM's passes only |
| `s` | devirtualization, inlining, the ARC passes and overflow proofs; generic code is specialized only where it is small or called in a loop, and copies that differ only in the classes they hold share one body. Unlike `2`, nothing that copies code (loop versioning, loops brought to a counted shape for it, speculative devirtualization, guesses at an existential's type, a function for a closure) or takes a value apart (splitting of slots, arguments taken apart), and no parameters borrowed or dropped, which gains nothing here |
| `z` | devirtualization, block merging, small views made where they are called, shared bodies and the ARC passes. Unlike `s`, no specialization, inlining (of closures too), early borrowing of loads, overflow proofs or lending of choices |

**Very large functions** (#1408), such as those a generator writes, are kept
from taking a time that grows with the square of their size, or worse:

- The ways out of a function of 1,000 SIL instructions or more share what
  they end alike (`ShareCleanups`, the first of the ARC passes). Each `try`
  has an error path that ends every local live there: a function of 200
  lines `let a = try f()` had 20,000 releases on them, and now has 200.
  Lowering writes them so already once a function's ways out have ended
  1,000 slots (`SilGenExits.sb`): each after ends what none before it did,
  and joins the rest, so that no pass sees the square either.
- A function whose values are live across more than 6,000,000 of its blocks,
  added up (`LlvmCompile.mostWork`), is compiled as at `-O0` whatever the
  level: LLVM's time grows with that sum. A call counts as two blocks, for
  what LLVM inlines there: 2,000 objects made one after another and all held
  to the end are such a function too (#5413). A thousand lines that each make a
  node and a closure and add one to the other took LLVM more than 80
  seconds; they take 5. The build says which function it is (`note: 'M.f'
  is too large to optimize, …`; not with `-q`). No function of the compiler
  or the standard library is one.
- An array literal of 64 elements or more that make no constant, objects say,
  puts each in the array as it is made, in room made for them all, and does
  not hold them until the last is (#5126).
- A struct, a tuple or an enum of more than 128 words (`SilType.mostWords`),
  as a C library's table of a thousand optional functions is, is held in
  memory natively, as an inline array is: passed, returned and borrowed by
  its address, and copied and destroyed by a function its users share. As one
  value it was a load, a store, a count and a piece of debug information for
  each field at each use, and LLVM's time grew with the square of them. A
  `let` of an object that is one is lent to a method where it stands, at `-O0`
  too, so `library.api.call(x)` copies nothing.

An optimized program compiled package by package (`lto = "thin"`, the
default, or off) runs the opt-level's passes on each unit: the inliner
copies in what the unit has the body of — its own functions, and the
instances of generic ones it uses — and ThinLTO inlines across units as
they link. Devirtualization needs every class an object may be of: a unit
makes direct, or guesses at, the calls through a class whose subclasses are
all its own (#2066) — one that is not `open`, nor has an `open` class or a
generic one below it, of a module compiled whole in the unit — and leaves
those through any other to the vtable. A program built with `--plugin-host`
leaves to it every call through a class that is `open`, or has an `open` one
below it, which a plugin may derive from. The types a generic function's body
declares are made by each unit that makes an instance of the function, with
all their members (#6305). A dev build with debug information, compiled so, runs
none. A single file's `sable build` takes the same levels as `-O0` to
`-O3`, `-Os` and `-Oz` (§5.1, "What a program is built at").

A single file's optimized build compiles its module whole, to one object.
The split of #742, which dealt such a module's functions into parts
compiled side by side and merged by the link, was in the IR text the
compiler once handed to clang, and did not come back with LLVM in process;
a unit's parts (§5.4, "Parts") are the dev build's, and an optimized one is
not split (#1227).

The opt-level is the program's own units'. The libraries it links — the
standard library's unit and each registry or git dependency's — are
compiled optimized whatever it says: an unoptimized build compiles them at
`s` (the SIL passes and clang's `-Os`), with the build's debug information
and every check its profile asks for (§5.4, "Libraries compiled
optimized").

### 5.2.12 Platforms and the minimum OS

A build is for the oldest version of its target's system it names — the
*minimum* — and for that and every later one. It is SwiftPM's deployment
target:

```sable
import Sable.Build

let manifest = Package {
    name: "viewer",
    version: "1.0.0",
    platforms: [.macos("14"), .windows("10.0.19041")],
    targetSettings: [.target("aarch64-apple-darwin", minimumOs: "15")],
}
```

renders as

```toml
[platforms]
macos = "14"
windows = "10.0.19041"

[targets."aarch64-apple-darwin"]
reflection = true
min-os = "15"
```

The minimum of a build is the first of: `--min-os <version>` (`sable build`,
`run`, `check`, a single file's too); a version the `--target` triple
names, `arm64-apple-macosx14.0` (one that cannot be read, `macosx15.x`, is an
error); the root manifest's `[targets."<triple>"]
min-os`; its `[platforms]` entry for the system; and the system's default,
macOS 13, Windows 10, iOS 17 and Android's API level 28 (§5.2.13). The
default is also the oldest the standard library
is for, so an older one is refused, and so is a minimum older than any
package of the graph declares in its own `platforms` (the package could call
what the older system lacks). Linux and WASI have no versions, and a
minimum for them is an error.

Every command that compiles a package, `check`, `lint`, `fix`, `test`,
`bench`, `fuzz`, `doc`, `repl`, `dump`, `publish` and the language server
among them, compiles it for that minimum: what it is compiled for is the
resolved graph's to say (`PackageGraph.builds`, which
`PackageBuilder.resolve` sets), not each command's (#1775).

The minimum reaches the compiler as part of the target. On macOS it is the
triple's version — the program's IR says `target triple =
"arm64-apple-macosx13.0.0"`, clang is given `--target=arm64-apple-macosx13.0`
for the runtime and the link, as `-mmacosx-version-min=13.0` would — so each
object's and the executable's `LC_BUILD_VERSION` says `minos 13.0`. Windows's
triple has no version: the minimum is the compiler's alone. The front end
reads it from `ParseOptions.minimumOs` and checks `@available` versions
against it, folding `#available` where it settles the answer (SYNTAX.md
§22.1, S3668). It is part of every key a cached result is kept under — the
build cache's, the library interfaces' settings and the standard library's
checked symbols (`ResultCache.targetKey`, `macos13-arm64`) — so a build for
another minimum compiles anew.

### 5.2.13 Phones: iOS and Android

Four targets are phones' (#316): `aarch64-apple-ios` (a device),
`arm64-apple-ios-simulator` (the simulator on an Apple-silicon Mac),
`aarch64-linux-android` (a device) and `x86_64-linux-android` (the
emulator on an x86-64 host, whose hardware virtualization runs an x86_64
system image at its own speed; iOS's simulator is arm64 alone).
`#if os(ios)` and `#if os(android)` are their
own, as Swift has them: Android is not `os(linux)` nor iOS `os(macos)`,
and the library's tests of those that hold for both say so
(`#if os(linux) || os(android)`). `NativeTarget.family` is what each builds
and links as — macOS for iOS (Mach-O, Apple's linker, frame pointers),
Linux for Android (ELF, lld, unwind tables, a section per function).

*Versions.* Both have them: iOS's, and Android's API level, which the
triple carries as clang and the NDK write it — `arm64-apple-ios17.0-simulator`,
`aarch64-linux-android28` — and `--min-os`, `platforms: [.ios("17"),
.android("28")]` and `@available(ios: "17", android: "30", *)` name.
The defaults, and the oldest the library is for, are iOS 17 and API 28
(Android 9): the first whose Bionic has `posix_spawn`, `getrandom` and
`aligned_alloc`, which the runtime calls.

*The C library.* iOS's is Xcode's SDK, found with `xcrun --sdk
iphonesimulator` (`iphoneos` for a device) and given as `-isysroot`.
Android's is the NDK's `toolchains/llvm/prebuilt/<host>/sysroot`, found
through `ANDROID_NDK_HOME`, `ANDROID_NDK_ROOT` or the newest under an SDK's
`ndk/`. An SDK is looked for in `ANDROID_HOME`, `ANDROID_SDK_ROOT` and where
Android Studio puts it: `~/Library/Android/sdk`, `~/Android/Sdk` and, on
Windows, `%LOCALAPPDATA%\Android\Sdk`. The clang that builds for the host builds for it too:
the NDK's toolchain gives the clang resource directory (compiler-rt's
builtins, libunwind), and its `ld.lld` (`--ld-path`). The
NDK it was built and tested with is r30, `ndk;30.0.16248370`.

*The runtime* is POSIX's, with what the systems keep from an app said
unsupported, as WASI's is. iOS starts no other program
(`ProcessError.Unsupported`; a harness runs its tests in its one process),
has no process tree, connection list or hardware counters (libproc is
not in its SDK), and an app's user is `mobile`. Bionic has `backtrace`
only from API 33, so a trap's frames come from `_Unwind_Backtrace`; it has
no POSIX shared memory (`SharedMemory` is unsupported); a file is copied by
reading and writing, as `copy_file_range` is API 34's.

*Running.* `sable run --target` and `sable test --target` (of the files or
directories named) run the program where it runs (`DeviceRun`):

- iOS's simulator: the executable is packaged as `<name>.app` with an
  `Info.plist` (`dev.sable.<name>`, `MinimumOSVersion`, the
  `iPhoneSimulator` platform), signed ad hoc by `codesign -s -`, installed
  on the booted simulator (`SABLE_IOS_SIMULATOR` names one) with `simctl
  install`, and the installed executable started with `simctl spawn`, which
  gives its status; `simctl launch` starts it as iOS starts an app, its
  output and errors sent to files in its data container as it is spawned,
  and waits until the simulator's `launchctl` no longer lists it, but says
  nothing of how it ended. `sable build`, of a file or a package, writes
  the `.app` beside the executable, which keeps its whole name (`tool.v1`
  is `tool.v1.app`). A device's app is signed with a team's
  certificate by Xcode, and is not run here.
- Android: the executable is pushed to `/data/local/tmp` and run by `adb
  shell`, whose status is the program's, on `ANDROID_SERIAL` or the first
  device adb lists that runs the target's ABI (`ro.product.cpu.abilist`:
  `arm64-v8a`, `x86_64`) — an emulator booted with `emulator -avd <name>
  -no-window`. Where none does, each is said with what it runs, and the
  target to build for it where there is one.
- WASI (not a phone, but run as one is): the module is run by wasmtime
  (`WASMTIME`, or on the path) with this directory (`--dir=.`), the network
  and name lookups (`-S inherit-network=y,allow-ip-name-lookup=y`), and
  threads on a shared memory for `wasm32-wasip1-threads`; a module starts no
  other program, so a harness runs its tests in its one process.
- The browser: the module is run by Node, which stands in for the page
  (§5.2.16), and its tests in its one process too.

The app's entry is `main`, which runs and returns: enough for a program
and its tests. Not done yet: `UIApplication`'s lifecycle on iOS
(`UIApplicationMain` with a delegate that runs `main` on a thread of its
own and ends the app when it returns), and an Android app — an APK or AAB.
The plan for the APK: the program built as a shared library
(`lib<name>.so`, `--emit dylib`) for `android.app.NativeActivity`, which
an `AndroidManifest.xml` with `android:hasCode="false"` names, so the APK
has no Java of its own; its `ANativeActivity_onCreate` starts the runtime
(`sable_runtime_start`, as `LibraryLifetime` does for a library) and runs
`main` on a thread of its own, finishing the activity when it returns,
with standard output to logcat. Packaged by the SDK's build-tools —
`aapt2 link` with the manifest and `android.jar`, the library under
`lib/<abi>/` (`arm64-v8a`, `x86_64`), `zipalign`, `apksigner` with a
debug key — and installed with `adb install`, started with `am start -W`;
an AAB is `bundletool`'s. `tools/android/apk.sh <file.sb>` is that plan by
hand, until the compiler does it: the file exports `sable_app_main`, which
`tools/android/native_activity.c` runs (`tools/android/hello.sb` is one),
built for the ABI the device says it runs and against its API level's
platform (an app built against a preview platform installs on that preview
alone); its status is the app's. An app's system ends it for a system call
its filter does not let through, which it does not do to a program started
from a shell, as `sable run` and `sable test` start theirs: what the runtime
may call on an old Android only an app shows, and that app makes a folder and
a file and reads what they are. A JNI entry (`JNI_OnLoad`,
`Java_<class>_<method>`) is for an app that has Java of its own and calls
into Sable, the same library with more exports.

*CI.* iOS needs a macOS runner with Xcode and an iOS simulator runtime,
which GitHub's macOS images have: ci.yml's `ios` job boots one, runs
`tests/compiler/codegen/mobile-tests.sb` and `sable test
tests/lib/Sable.Core --target arm64-apple-ios-simulator`. An arm64 Android emulator needs an arm64 host
with hardware virtualization, which no hosted runner gives (the arm64 macOS
runners have no nested virtualization); GitHub's x86-64 Linux runners have
KVM, which runs an x86_64 system image. So ci.yml's `android` job installs
the emulator and an x86_64 image with the SDK's `sdkmanager`, makes a
device with `avdmanager create avd`, boots it (`emulator -avd <name>
-no-window -no-audio -gpu swiftshader_indirect`, then `adb wait-for-device`
and `sys.boot_completed`), and runs `tests/compiler/codegen/mobile-tests.sb`,
`sable test tests/lib/Sable.Core --target x86_64-linux-android`, Sable.Math.Geometry's exact predicate and Delaunay
tests (#320) and `tools/android/apk.sh`'s app there, with the
image's NDK. `aarch64-linux-android` is built there, not run.

### 5.2.14 Sysroots: another machine's C library

A build for another machine compiles the runtime with that machine's C
headers and links the program with its C library: a *sysroot*, given with
`--sysroot <dir>` or found at `$SABLE_HOME/sysroots/<triple>` (the triple as
`--target` writes it; `NativeTarget.sysrootHome`). Nothing else changes for
the build: the sysroot is part of its key (`NativeOptions.key`), by its
path and by what tells another put at that path since from it
(`NativeBuild.sysrootStamp`: the stamp `sable target add` leaves in one, or
the size and time of a few headers), and so of the key of the runtime
compiled with its headers. A
missing one is said with where it is looked for and how to get one
(`NativeBuild.noSysroot`).

`sable target add <triple>` provides one (#396), as `rustup target add`
does: `sable target list` names every target there is to build for, whether
this machine can, what it needs where it cannot, and the sysroot found, and
`sable target remove <triple>` takes one away, and never what is not right
under `$SABLE_HOME/sysroots`. Linux's are
`x86_64-unknown-linux-gnu` and `aarch64-unknown-linux-gnu`, made from
Ubuntu 22.04's (`jammy`) packages — `libc6`, `libc6-dev`, `linux-libc-dev`,
`libgcc-11-dev` and `libgcc-s1`: glibc 2.35, so a program built with them
runs on that glibc and every later one (Ubuntu 22.04, Debian 12, RHEL 9 and
on). The packages are the release pocket's, which is never changed, from
`archive.ubuntu.com` (x86-64) and `ports.ubuntu.com` (arm64), or from
`$SABLE_SYSROOT_MIRROR` (a URL or a directory laid out as the archive is,
`pool/main/…`). Linking is lld's, in the compiler's process (§5.8).

A library's archive is written by the compiler itself, for every target
from every host (§5.8): no `ar`, `llvm-ar` or `llvm-lib` is looked
for or run, and `AR` is not read (#844). A WebAssembly module, WASI's or the
browser's, is linked in the process too, so clang needs no `wasm-ld` beside
it. What that link takes of a wasi-sdk besides its sysroot is compiler-rt's
builtins, looked for in the wasi-sdk the sysroot is of, in `$WASI_SDK_PATH`,
in `/opt/wasi-sdk`, then where clang says its own are; a build that finds
none stops before it compiles the runtime or the library, saying so. A
component of `wasm32-wasip2` is linked by `wasm-component-ld`, a program of
wasi-sdk's that runs `wasm-ld`: clang runs it, and where it has not both the
build says that first as well (`NativeBuild.missingWasmLinker`).

How a sysroot is made (`compiler/src/Driver/Sysroots.sb`), which every
provided target follows:

- **A pin.** `Sysroots.pinned` lists, for each triple, the release it is
  from, the archive and each package's path and SHA-256 — those of the
  release's `Packages` index, whose own checksum the release's signed
  `Release` file holds. Moving to a newer release is a change of the pins,
  reviewed as code. The download is checked whatever it came from: a package
  that does not match is refused, and nothing is installed.
- **Every package is checked before any is opened.** They are downloaded to
  a temporary directory and the sysroot made beside its place
  (`<triple>.tmp-<id>`), then moved there whole: a failed `add` leaves
  nothing behind, and what one that was killed left the next `add` or
  `remove` of the triple removes.
- **Only what a build needs** is taken out: `lib`, `lib64`, `usr/lib`,
  `usr/lib64` and `usr/include`, not documentation or programs. A `.deb` is
  an `ar` archive whose `data.tar` is zstd's (Ubuntu's since 21.10) or
  gzip's; one with xz (Debian's) is refused, as no pinned release has one. An
  entry that leaves the root (`..`) refuses the package.
- **Links become copies** of what they name — a symbolic link to another
  package's file, to a link, a hard link, a linked directory — so that the
  sysroot is the same on every machine, Windows without the privilege of
  making links among them. A link that names nothing in the sysroot, or a
  place outside it, is left out. The libraries' linker scripts (`libc.so`)
  name absolute paths, which lld looks for under the sysroot.
- **A stamp.** `sable-sysroot` in it says which pin made it (the triple, the
  release, each package and its checksum). `add` of a sysroot already there
  with the same stamp does nothing; one made otherwise — by hand, or by an
  older pin — is not replaced until it is removed.

A target with no pin keeps `--sysroot`, or a sysroot put at its place by
hand. Windows's is one of these: Microsoft's license lets nobody
redistribute its C runtime and SDK, so the user makes it with xwin (§5.2.15).
Another target provided next is a pin of its own in `Sysroots.pinned`, with a
reader for its packages' format beside the `.deb`'s and the directories its
build needs, made, checked and stamped as above.

Tests make packages as dpkg-deb does and serve them from a directory, never
the network (`SysrootTests`): a sysroot made and found by a build for its
target, a package that does not match its checksum, one with a file outside
its root. The pins themselves were checked by hand: the x86-64 sysroot,
made on Windows, built a program that ran on Ubuntu 22.04 (WSL), and the
arm64 one linked one. CI cross-builds programs for arm64 Linux on the
x86-64 runner with the sysroot `sable target add` makes, and runs them on
the arm64 runner (`linux-cross` in ci.yml).

### 5.2.15 Cross-building for Windows

`sable build --target x86_64-pc-windows-msvc` (or `aarch64-pc-windows-msvc`)
from macOS or Linux builds for MSVC's ABI, linked by LLVM's `lld-link`
against Microsoft's C runtime and the Windows SDK (#397). MinGW
(`x86_64-w64-mingw32`) is not a target: the runtime's Win32 layer, the
C runtime it links (`-fms-runtime-lib=dll`, the system's Universal C
Runtime), a trap's backtrace from the PDB and the link's flags
(`/STACK`, `/DEBUG`, `/OPT:REF`) are MSVC's, so a program cross-built is
the one a build on Windows makes, and there is one Windows target to test.

*The sysroot* is Microsoft's CRT and SDK laid out as clang's `/winsysroot`
takes them — `VC/Tools/MSVC/<version>/{include,lib/<arch>}` and
`Windows Kits/10/{Include,Lib}/<version>/{ucrt,um,shared}` — and is given
to clang as `-Xmicrosoft-windows-sys-root <dir>`, from which it takes the
headers and the libraries; clang picks the newest version of each.
[xwin](https://github.com/Jake-Shadle/xwin) makes one from Microsoft's own
package manifest, each file checked against the manifest's SHA-256:

```sh
xwin --accept-license --arch x86_64 splat --use-winsysroot-style \
    --preserve-ms-arch-notation --output ~/.sable/sysroots/x86_64-pc-windows-msvc
```

It is found where every target's is (§5.2.14, #396):
`--sysroot <dir>`, else `$SABLE_HOME/sysroots/<triple>`. Sable does not
fetch it as it fetches a Linux sysroot: Microsoft's license lets each user
download the packages, having accepted it, and nobody redistribute them,
so there is no pinned archive to check — the user runs xwin, whose
`--accept-license` is theirs to give. On Windows, clang finds Visual
Studio's by itself, and `--sysroot` is needed only to use another; `sable
target list` says of this machine's own target too that it needs them where
they are found neither by the prompt's variables (`VCToolsInstallDir`, `LIB`,
the `cl.exe` on `PATH`) nor by Visual Studio's setup (`vswhere`).

*The link* is `-fuse-ld=lld`, which for an MSVC triple is `lld-link`; with
link-time optimization too, as lld reads bitcode. LLVM calls compiler-rt's
builtins for what the machine has no instruction for (F16, 128-bit
division), which neither Microsoft's CRT nor its linker has: the link takes
the target's, the sysroot's
`clang_rt/clang_rt.builtins-<arch>.lib` (copied from LLVM's release for
Windows, `lib/clang/<version>/lib/windows/`), or the one clang has for the
triple, on Windows too, where the target's architecture may be another
(#1076); this machine's for another target, never. A static library is
archived with the compiler's own `llvm-lib`, the target's builtins in it.
What is missing says so: no `lld-link`, a sysroot without the CRT
(`msvcrt.lib`, `ucrt.lib`) or the headers, or a builtin the program calls
and no builtins for the target, is a setup error naming the layout and the
xwin command, or the file and where it goes.

*In CI*, `windows-cross` makes the sysroot on the x86-64 Linux runner with
xwin (a pinned release, checked against its SHA-256), adds compiler-rt's
builtins from LLVM's release for Windows (pinned the same way), and keeps
both in the Actions cache, so Microsoft's few hundred MB are downloaded
only when the cache key changes; it cross-builds examples 01 and 02, and
`windows-cross-run` runs them on the Windows runner. `TargetTests` checks
clang's link command against a sysroot of empty directories, which needs
no download.

### 5.2.16 The browser: a module the page calls back into

`sable build --target wasm32-browser` (or `wasm32-unknown-browser`) builds
for a web page (#515). A WASI program is a command: wasmtime runs `_start`,
which runs `main` and exits. A page cannot wait in `main` — it would never
get its thread back — so a browser's program starts, returns, and is called
again by the page: on each `requestAnimationFrame`, input event or timer.

*The module* is WASI's, preview 1, built as a reactor: the same runtime and
wasi-libc as `wasm32-wasi`, compiled with clang's `--target=wasm32-wasip1`,
and linked with `-mexec-model=reactor`, whose `_initialize` runs the
constructors (the runtime's start among them) and returns. Its exports are
its memory, `_initialize`, `main` — which reads the arguments the page
gives, runs the program's `main`, and returns its status — and each
`@export` function. After `main` the instance stays, with its globals:
`main` gives them their values and, unlike a command's, does not destroy
them, since the page's calls after it use them. One thread: no
`Thread`, and the executor runs everything on it.

*Waiting for the page* (#797). The page does nothing while the program
runs, so a task cannot wait in the program for what the page finishes
later — a promise settled, a timer. A call of the page's that a task waits
for (`JavaScript.call` and `JavaScript.wait`, Sable.Core, docs/06 "Calling
JavaScript") is opened in the runtime (`runtime/page.c`, the browser's
runtime alone, `SABLE_BROWSER`) with the wait list the task parks in. When
no task can run until such a call is settled or a sleeper is due, the
executor goes back to the page (`main_away` in `tasks.c`) instead of
waiting, and the page's call into the program returns: `main`, an export,
or `sable_run`. The tasks stay where they suspended. The page settles a
call once, by its handle (`sable_page_room` and `sable_page_settle`, which
the loader calls), which queues its task, and calls `sable_run`, which runs
what can run: the loader does both as the page's promise settles, in the
order the page settles them, and calls `sable_run` again by `setTimeout`
when `sable_next_wake` says the earliest sleeper is due — a sleep is not
spun through while a call is open, or while main has returned. A `main`
that is not async returns as before, its status the program's, and the
tasks it leaves waiting run on in the page's later calls. An async `main`
is polled by the runtime (`sable_task_main_browser`, from the entry
AsyncLowering makes for a module that outlives `main`): when it waits for
the page, the `main` export returns before it has finished
(`sable_main_waiting` says so), and the rest of the entry — its status read,
its frame given back, the tasks drained — is its finish (`main$finish`),
which the runtime calls in whichever `sable_run` it finishes in
(`sable_main_status`). The tasks are dropped as a program's end drops them
only once none waits for the page or a sleep. `Thread.blockOn` cannot go
back to the page — its caller is on the stack — and waits as before.

*The language* (SYNTAX.md §24, "JavaScript"): `@extern("js",
"env.requestFrame") fn requestFrame()` declares a function the page gives,
which the program calls as it calls C's — an import from the module's
import `env` by the name `requestFrame` (`env` when only the name is
written), lowered to LLVM's `wasm-import-module` and `wasm-import-name`,
for which wasm-ld needs no definition. `@export("js", "frame") public fn
frame(_ milliseconds: F64)` is a function the page calls: on WebAssembly
every `@export` function is an export of the module by its name (`wasm-export-name`,
and `llvm.compiler.used`, without which link-time optimization drops it
before wasm-ld sees it is exported). What crosses is what crosses to C —
integers, floats, `Bool`, a `RawPtr` (an address in the module's memory,
which the page reads there) — and an `Int` or an `I64` is a BigInt in
JavaScript. Both are for wasm32 alone: elsewhere they are S3223.
`#if os(browser)` and `Platform.operatingSystem == .Browser` tell the
browser's program apart; `#if arch(wasm32)` holds for WASI's too.

*The page's side* is `runtime/browser/sable.mjs`, an ES module the build
writes beside the module and the compiler carries: no package, and nothing
of npm's. `load(source, options)` fetches and instantiates the module with
the page's imports (or throws the address and status of a response that is
an error; `options.imports`, or a function given the program, for
imports that read its memory), answers its WASI imports as a page can, and
calls `_initialize`; `program.main()` runs `main` and gives its status, or
`undefined` when an async `main` waits for the page, and `program.ended`
is a promise of the status once `main` has finished (or the program
exited, in `main` or in any other call of it; a trap rejects it); `program.settle(handle, value)`, `resolve` and `reject` settle a
call the program waits for, with a value's text (a promise's once it
resolves) or an error's message — a value that cannot be written as text,
as an object that refers to itself cannot, rejects it with the error that
says why — and `program.run()`, which they ask for
as the page's microtasks run, runs the program on — a page calls it itself
after an export of the program that left tasks to run;
`program.exports` are the module's exports, whose functions are called
through the loader: what ends the program in one is thrown to its caller,
and the functions of a program that is over throw an error that says so;
`program.idle` is a promise of the status a process would end with, once
`main` has finished and none of the tasks it left waits for the page or a
sleep; and `program.bytes(address,
count)`, `floats`, `ints` and `string` read what the program gives by
address, a view made afresh each time, as the memory's buffer is replaced
when it grows. What WASI asks it answers so: the standard output and error
to the console a line at a time (or to `options.stdout` and `stderr`, as
text, or with `options.bytes` as the bytes written),
standard input as one that is empty, whose first read is its end, the
clocks from `Date` and `performance`, random bytes from `crypto`, the
arguments and variables the page gives, a sleep the executor cannot go
back to the page for (a thread's, or a task's in `Thread.blockOn`) spun
through, as a page has nothing to block on, and no
files, directories, sockets or processes,
which the program sees as unsupported, as WASI reports what it has not.

```js
import { load } from "./sable.mjs";

const program = await load("canvas.wasm", {
    imports: program => ({
        env: {
            requestFrame: () => requestAnimationFrame(t => program.exports.frame(t)),
            present: (pixels, count, width) => draw(program.bytes(pixels, count), width),
        },
    }),
});
program.main();
```

`examples/browser-canvas` is that program: it paints a canvas's pixels in
its memory, gives the page where they are, and asks for the next frame.

*Running it here.* `sable run` and `sable test --target wasm32-browser`
run the module under Node (`NODE`, or on the path), which stands in for
the page: `run.mjs`, carried beside the loader, loads it with the loader,
gives it the arguments and `--env` variables, writes its output byte for
byte, and exits with what `main`
returns, once it has finished and none of its tasks is left
(`program.idle`), or as soon as the program exits, also where the page has a
timer or a connection open, or would call an export later: an async `main` waiting for
the page is run on as the page settles its calls, and one waiting for a
call the page never settles leaves Node nothing to run, which ends saying
so, with 1. Standard input is empty here too: what is piped to `sable run` or
`sable test` does not reach the program. The harness runs its tests in the one
process, as for WASI, from its async `main`, so a test may wait for the page. The
page's imports are what the modules `--imports <module.mjs>` names give,
to `sable run` and `sable test` alike (#619), and to a package's tests
also its `tests/**/*.imports.mjs`, in the order of their paths, before
the command line's: each module's default export is what `load` takes as
`imports` (an object of modules of functions, or a function given the
program that returns one), a later module's function standing over an
earlier one's. `--imports` without `--target wasm32-browser` is a usage
error. A JavaScript function none gives stops the program when it is
called, naming it. In CI the selfhost-browser job installs Node and runs
`tests/compiler/cli/browser-tests.sb` — the loader alone over a stand-in for
the module (which any machine with Node runs), the example built, and called back
a frame at a time from a stand-in for `requestAnimationFrame`, the pixels
read where the program says they are — and the WASI job Sable.Math's
fixed-point tests under Node.

*Not done yet.* A module with threads (wasm32-wasip1-threads' shared memory
and a page's workers, which need cross-origin isolation); WASI's files over
a page's storage; a binding of the DOM, WebGPU or Web Audio, which are
libraries of `@extern("js")` functions and a loader's imports, not the
compiler's (SableLang/Platform#13, #14, #16); a `wasm32-unknown-unknown`
module without wasi-libc, whose runtime would need a C library of its own;
and a JavaScript object crossing, or a string as an `@extern("js")`
function's parameter or result, which would need the component model or a
loader that knows the function's signature: a string crosses as text through
`JavaScript.call`, or as an address and a count of bytes.

### 5.2.17 Tests a change reaches: `sable test --affected`

`sable test --affected <base>` runs only the tests that a change since
`<base>` can reach (#629). Its use is a pull request's CI, whose runners
start empty, so that a cache of results would not help: the tests are chosen
from the change against the base branch, as Nx's `nx affected` chooses
projects. Master and the nightly jobs still run everything, and catch what a
selection misses.

*The change* is what differs from the merge base of `HEAD` and `<base>`: the
commits since, staged and unstaged edits, and new files git does not ignore.
A rename is both of its paths, a file deleted is the module it declared at
the base, and a file whose `module` line changed is both of its modules. With
no merge base (a shallow checkout: CI fetches with `fetch-depth: 0`) every test
is selected, and the command says why. A `<base>` that names no commit, as a
branch misspelled, is an error (#4378).

*The runs.* Each package and program selected is a run of its own, given the
options that say how tests are built and run. One that names a file a run
writes (`--output`, `--lcov`, `--cobertura`, `--junit`, `--trx`,
`--json=<path>`) is refused where there are several, as each would write over
the last (#2918).

*Units.* Each changed file maps to the unit it is part of:

- a module of a package's library, by the module its files under `src/`
  declare; in a package of many (`modules:`, the standard library's), every
  file under the module's directory, its generators' among them, so that a
  change to a generator reaches every unit that uses its module;
- an executable, which a package's tests may run, so its change selects
  every test module of the package;
- a test module: the files under `tests/` that declare it, all built into
  the package's harness;
- a test program of its own, a directory `[tests] programs` names: built and
  run apart (`sable test <directory>`), every file under it its own;
- a package's generators, the files under its `generators/` but
  `generators/tests/` (docs/08 §8.1), and each of their snapshot cases, a
  directory under `generators/tests/` with every file under it (§8.8).

A unit depends on those declaring a module it imports or names in full
(`UnitGraph.direct`, as an incremental build finds them, §5.4), across a
workspace's members too. A name written in full is of the longest module it
starts with: `Nest.B.Leaf`, and `module Nest.B` itself, are of `Nest.B`,
not of `Nest`, whose names `Nest.B` does not see. A module nested in another
so depends on it only as any module does, by importing it or naming
something of it in full. Every library module is seen by every unit; a test
module by the other test modules of its package; a program by nothing but
itself.

A package's generators are compiled apart from it (docs/08 §8.5), and are
no unit's import: they reach their snapshot cases, and the library modules,
test modules and executables, of the package and of those depending on it
directly (§8.2), that write an attribute they answer to (`@json`, or a
member's `@rename`), or every one of those when a package generator runs
with no declaration for it (`always: true`). A file the manifest gives the
generators (`generatorInputs`, §8.3) reaches the package's units that use a
generator, and a file of a snapshot case reaches that case alone. The units a change touches, and every unit that depends on one of
them, directly or through others, are affected, by the whole of what they
depend on and not by its interface: a change to a body changes behavior,
and inlining and specialization carry bodies from one unit into another.

*What runs.* The test modules, programs and generator snapshot cases
affected, and the library modules affected that declare `@test`s; with
`--doc`, the doc examples of the library modules affected too. A package's
snapshot cases run first, as `sable test` runs them, those selected alone
whatever the filters, and without its harness when nothing else of it is selected. A package's are run in its harness, under a
`--filter` of their files' names (put together with those given); a program,
or a module of a package of many, by its directory. Nothing else is built.
A harness all of whose tests are selected runs with no filter of files;
otherwise the filter names the files selected or, shorter, excludes those
not, and one still too long for a command line (Windows takes 32,767
characters) gives way to running the whole harness.

*What imports do not show* is declared in the manifest: the test programs,
and what a change selects beyond imports, each a `TestReach` of `code` and
the `tests` a change to it selects.

```sable
import Sable.Build

let manifest = Package {
    name: "parser",
    version: "0.1.0",
    tests: TestSelection {
        // Each a test program of its own.
        programs: ["examples/*"],
        reaches: [
            // With no tests named: every test.
            TestReach { code: ["ci/", "../shared/schema.json"] },
            // What a test module reads as it runs selects it alone.
            TestReach { code: ["tests/grammars/"], tests: ["tests/GrammarTests.sb"] },
        ],
    },
}
```

Each is a pattern as `include` takes, relative to the package, which may go
up out of it first (`../`). A pattern of `tests` names tests by their files:
the test modules, programs and library modules holding a file it matches,
which are selected (with what depends on them, as for any change) and run.
One that names no test `sable test` builds is *run apart*: `--list` says so,
and `--list --json` lists it in `apart`, for the tool that runs those tests
(this repository's `tests/compiler`, run by `tools/compiler-tests.py`) to
take from there; `sable test` runs nothing for it. Tests are named by their
files rather than by module because a test of another tool has no module,
and because one spelling then serves both. The global inputs, a change to
which selects every test, are the package's manifest, the workspace's, the
lock file and the toolchain's pin (`sable-toolchain`): the toolchain, the
standard library with it, is one input of a user's package. A file under a
package that maps to no unit and that no reach's code names is listed as
*unmapped*: never selected, never passed over in silence.

There is no other spelling of "a change here selects these tests": what were
`inputs` (every test) and `data` (a test module's fixtures) are reaches, with
no tests named and with the module's file named. The canonical TOML has them
as `[[tests.reaches]]` tables of `code` and `tests`.

*The lock file* is compared by package: its version at the merge base with
its version now, entry by entry. A package added, gone, or locked otherwise
(its version, source, checksum or dependencies) has changed, and so has every
package that depends on one that has, directly or through others, in either
version; the units of the workspace's members among them are touched, and
nothing else. A lock file that cannot be read in one of its versions is a
global input as a whole.

*Code followed through its dependencies.* A reach's code may name the
package's own sources: a compiler's code generator, whose tests are the
programs the compiler builds, which need running only when a change reaches
the code that makes them.

```sable
tests: TestSelection {
    reaches: [TestReach { code: ["src/CodeGen/", "src/Lowering/", "../runtime/"], tests: ["../tests/e2e/"] }],
}
```

A change to a file it names, or to a source file of the package those depend
on, selects the reach's tests; `--list` says which change and how
(`reached:`), and `--list --json` lists each reach reached in `reached`.
Modules are too coarse for this, as a compiler's lints may share a module
with its binder and its language server one with its driver, so the graph is
of files, built only for a package whose reaches name a source file of its
own. A file depends on another, of a module it sees (its own and those it
imports), that declares at the top level a name it writes; on a file
extending a type the closure declares (or one of another package) when a
file of the closure writes one of the extension's members, or at once when
the extension adds what is used unnamed (a conformance, an initializer, a
subscript, an operator); and on a file that puts on a type an attribute a
generator of the standard library answers to (`@syntax`), whose
declarations no file has, when it sees its module. That reaches more than
is used, never less but by a name no file writes (one a package's own
generator writes, which is not followed). A file gone, whose module the
code is in, reaches it too; and every reach naming tests is reached when
every test is selected.

*Systems.* The selection is the same on every machine: a file is read in every
branch of its `#if`s, so that what one names, imports or declares, its tests
among them, counts whichever system or feature the branch is for. A file whose
whole body, after its module and imports, is one `#if os(a) || os(b)` without
an `#else` is built for those systems alone, and what it reaches is selected on
them alone; one that has changed is read as it was at the base too, and is for
the systems of either text.

*Output.* With `--list`, the selection and, for each test, the changed file
that reached it, each reach reached and its tests run apart; with `--list
--json`, one object for CI: `count`, the `platforms` the whole needs
(`["all"]`, or the systems named), the `tests` (each `name`, `package`,
`kind` — `tests`, `program`, `generator` (a snapshot case, named
`generators/tests/<case>`) or `library` — `directory`, `tests` and
`docExamples` (whether it has tests to run, and doc examples), `reason` and
`platforms`), the `changed` files, the `unmapped` ones, `everything`, why
every test was selected, or null, and `reached`: each reach naming tests that
a change reached, its `package`, `reason`, `tests` and `apart` (patterns
relative to the repository's root). An empty selection succeeds and says so.

*In this repository* `lib/package.sb` declares the standard library's
selection, run in `lib/`: each directory of `tests/lib/` is a program, and
the runtime (`../runtime/`) reaches every test. `compiler/package.sb`
declares the compiler's, run in `compiler/`: its unit tests (`tests/`)
through the graph of its modules, the fuzz seeds (`fuzz/`) and the syntax's
sources reaching the tests that read them, and its code generator: the
lowering and its passes (`src/SIL/`), the emitter and the native build
(`src/CodeGen/`), the choice of the library's files a program is built with
(`src/Library.sb`), and the runtime, which reach the programs built with the
compiler, `../tests/compiler/`, `../tests/lib/` and `../lib/` (the library's
tests and doc examples), all run apart. A change to the formatter, a lint,
the language server or the driver's commands does not reach them.
`tools/affected-tests.py` takes the library's part of its plan from the
selection in `lib/`, and from the one in `compiler/` the compiler's unit
tests and whether to add the test files that build the library and the
examples.

*In CI.* A pull request runs what its change reaches. `ci.yml`'s first job,
`select`, fetches the pinned release and runs `tools/ci/select.py`, which
makes both selections against the pull request's base (the checkout has the
whole history, for the merge base) and writes the jobs' matrices: with the
end-to-end set, every file of `tests/compiler`, every module's tests and doc
examples, and every platform's job; otherwise the files of `tests/compiler`
`tools/affected-tests.py` maps the change to (among them each with a case
that names a changed file, `{root}/<path>` or `//@ files:`, or a directory it
is in: a change to `lib/` runs the cases that check and lint `lib/`; and for
a Markdown file with a `sable` block the one that parses every such block), the modules the selection in
`lib/` reaches, the compiler's unit tests when the selection in `compiler/`
has one (or the change reaches a module the compiler imports), and each
platform's job (WASI, iOS, Android, the cross-builds, ThreadSanitizer,
NumPy, the editors) when what it runs is reached. The shards are the full
run's, cut in proportion to the weight of what is selected; a job with
nothing to run is skipped, not started. The compiler's build, the syntax's
generated files and the bootstrap always run. macOS and Windows each run only
for a change that reaches code that can differ there (#773): a file of
`select.py`'s `PLATFORM_PATHS`, the one list of them (the runtime, the
compiler's native build and link and its discovery of toolchains and
sysroots, the debuggers' scripts, the bootstrap, CI), for both; a source file
named for the system (`TimeZone+Windows.sb`, `_posix`), or one that asks for
it, before the change or after, with `#if os(...)` or
`Platform.operatingSystem`, for the systems it names (one that names Linux,
or none, for both); one that asks for the processor (`#if arch(...)`,
`Platform.architecture`), for macOS, the only one of them on arm64; or a test
the selection says is for some systems alone, for those. Any other change
runs Linux's jobs alone, and the build, the bootstrap, the tests and iOS (with
macOS) are not started on the others; nor are the cross-builds, unless the
change is to what they build or are made with. A push
to master, the nightly workflows, a dispatch, and a pull request labeled
`ci:full` run everything on every platform, and so does a change to CI's own workings
(`.github/`, the test scripts, the bootstrap), a missing merge base, or a
selection that fails; the job's summary says what was selected, why, and
what was not run. `select.py` takes the end-to-end set from the reach
of `compiler/` that is reached and whose tests run apart under
`tests/compiler/`, `tests/lib/` or `lib/`. A release before `reached` says
nothing of reaches, and `select.py` then takes any change to `compiler/src/`
to reach the code generator, until the pin is a release that has it.

macOS's jobs are apart from the other systems', with the same steps
(`selfhost-macos`, `selfhost-tests-macos` and so on): GitHub's "re-run failed
jobs" runs again every job that needs one of them, and a macOS build that
found no runner would have Linux's and Windows' tests run again too. They
start only once the compiler is built for macOS.

*Not done yet* (#629): CI's time on three pull requests (one of the library
alone, one of the front end, one of code generation), with the selection
against a full run, which only CI's runs of them can measure.

### Deliberate departures from Cargo

- **No `reflect:`.** What a program reflects on is said in its code:
  `@reflectable`, or `extension T: Reflectable {}` for another package's
  type, and reflection is generated where a program asks for it (docs/06
  §6.3). An earlier design had the manifest list types to keep for
  reflection; with nothing looking a type up by name, the list had nothing
  to do, and `[reflect]` is an error.
- **No `categories`, `homepage` or `documentation`.** The registry records
  a package's description, repository and keywords; `Package` has no field for
  the others, so one written is an error.
- **Memory-model knobs in profiles** (`arcChecks`, `exclusivity`,
  `leakCheck`) — these are the ones programmers will actually want to toggle.
- **`edition` is a year, and editions may change syntax** but never ABI. A
  package declares its edition; packages of different editions interoperate.
  An edition the running toolchain does not have is an error at `edition:`
  that lists those it has, and says of a later one that a later sable is
  needed for it (#4408). There is one so far, 2027.
- **The manifest is Sable**, evaluated before the build and published as it is
  written (§5.2.6).

### 5.2.18 C libraries a package links

A package whose `@extern("c")` functions are in a C library, other than the
system's own C library, names it (#1752):

```sable
import Sable.Build

let manifest = Package {
    name: "shapes",
    version: "0.1.0",
    linkedLibraries: [
        .library("my_shapes", paths: ["c/lib"]),
        .library("m", when: .os(.Linux)),
        .library("user32", when: .os(.Windows)),
    ],
}
```

- The name is what a linker takes: `my_shapes` is `libmy_shapes.a`,
  `libmy_shapes.so` or `libmy_shapes.dylib`, and `my_shapes.lib` on Windows
  — a static library or the import library of a DLL, as the linker finds it.
- `paths:` are the folders it is in, relative to the package, looked in
  before the system's own.
- `when:` is a dependency's (§5.2.4): the library is linked only in a build
  for that system or architecture. One in another folder on each is listed
  once for each.
- Every program with the package in it links it: its executables, its tests
  and benchmarks, and those of a package that depends on it, which writes
  nothing. A library file in one of the folders is part of the build's key, so
  one built again is linked again.
- Those a build script finds, `sable:link-lib=` and `sable:link-search=`
  (§5.6), are linked beside them: a script is for a library whose place is
  found out, or that the build itself compiles.
- A shared library is looked for by the system as the program starts, and
  the build copies none: it is beside the program on Windows, or on `PATH`;
  elsewhere where the system looks, or beside the program with the profile's
  `rpath: true`.
- `sable publish` puts the folders in the package as any other files, unless
  `include:` or `exclude:` leaves them out.

A function no library has is an error at the `@extern` function that names it
(S8000), and a library that is not in its folders, nor where the system has
its own, an error that says where it was looked for. In the canonical TOML each
is a `[[linked-libraries]]`, with `name`, `paths` and `when`.

### 5.2.19 Where a package of the graph comes from: `overrides:`

A program has one copy of each package, and two dependencies that name another
commit of the same one cannot be built together as they are. The package that is
built says which it is, as it is the one that is tested:

```sable
import Sable.Build

let manifest = Package {
    name: "app",
    version: "1.0.0",
    dependencies: [
        .git("views", "https://example.com/views", rev: "4fb6d86"),
        .git("pages", "https://example.com/pages", rev: "91c02ab"),    // names another 'views'
    ],
    overrides: [
        .git("views", "https://example.com/views", rev: "4fb6d86"),
    ],
}
```

- An override holds for the whole graph: wherever a package depends on that
  name, its own manifest's `dependencies:` too, it gets that source, and no
  other version is asked of it than the override's. `sable.lock` has the result.
- It is any source a dependency has: `.git`, `.path`, which is relative to the
  manifest that says it, or `.registry`. With a path a change to a library is
  tried in a program without an edit of what is between the two.
- It says the source alone. `features:`, `when:`, `optional:` and the like stay
  as each dependency has them, and are an error in an override.
- Only those at the top are read: of the package that is built, or of
  `workspace.sb` where there is one. Of a package that is used from a path or
  from git, or is a member of the workspace, they do nothing, which is a warning,
  unless the top overrides the same name.
- One of a name that nothing depends on is a warning, and one of a member of the
  workspace an error, as a member is built from where it is.
- `sable publish` checks the package with them, and who depends on it has them
  not: what it is published with is its `dependencies:`.

In the canonical TOML they are `[overrides]`, each as a dependency is.

---

## 5.3 Resolution

**PubGrub**, not the naive backtracking resolver. It is the correct algorithm
and, more importantly, it produces an explanation when resolution fails:

```
error: cannot resolve dependencies

  Because image depends on color-space ^2.0.0 and platform depends on color-space ^1.8.0, image is incompatible with platform.
  So, because render-engine depends on both image ^0.6.0 and platform ^1.4.0, resolution failed.

note: a dependency graph holds one major version of each package, so color-space ^1.8.0 and color-space ^2.0.0 cannot both be used (docs/05 §5.3)
```

A pre-release is chosen only where a requirement names one. Where that is
why no version of a package is left, it says so (#4416):

```
error: cannot resolve dependencies

  Because render-engine depends on platform ^2.0.0 which doesn't match any versions, resolution failed.

help: platform 2.0.0-beta.1 is a pre-release; name it to use it: sable add platform@2.0.0-beta.1
```

Rules:
- Semver, with `0.x` treated as `0.x.*` (breaking at minor).
- **One major version of a package per graph** — no two copies of the same
  major, because protocol conformance coherence requires it. This is a real
  constraint that Cargo does not have, so the `note:` above says it, for two
  minor versions below 1.0 too.
- Lock file is committed for binaries, not for libraries.
- Only one of a package's `dependencies:` may be `optional: true`: a feature
  turns on no development or build dependency, and no tool.
- Feature unification across the graph, with `dep:` and `pkg?/feature`
  syntax copied from Cargo because it is correct.

---

## 5.4 Build graph and incremental compilation

### Units

The compilation unit is the **module**, not the file. Modules within a package
may import one another in a cycle, and a change in one compiles again those of
the cycle it reaches. Packages form a DAG: a cycle of dependencies,
build-dependencies and tools is an error that names the packages, as a package's
entry in the cache is made of the entries of those it depends on. So is a
dev-dependency that depends on the package whose tests it is for; the tests of
two members of a workspace may each use the other member.

### The design: a query engine

This section and the two after it are the design. *As built*, below, says what
there is, and *The query engine: what is left* what is not.

A demand-driven query engine (Salsa / `rustc` query model):

```
  file_text(path)              → string
  parse(path)                  → SyntaxTree
  module_decls(module)         → DeclarationTable
  resolve(symbol_ref)          → Symbol
  type_of(decl)                → Type
  sil_for(function)            → SilFunction
  object_for(module)           → ObjectFile
```

Each query memoizes on a fingerprint of its inputs. A change to a function body
invalidates `sil_for` and `object_for` for that function only; a change to a
signature invalidates its dependents. **Red-green marking** avoids re-running a
query whose inputs changed but whose result did not — the single most important
optimization in the engine.

The on-disk cache lives in `target/<profile>/cache`, keyed by
`(toolchain, profile, target, fingerprint)`.

### Separate compilation and `.sbi`

Each module emits an interface file containing:

- Public and `package` declarations with full signatures
- Generic bodies eligible for cross-module specialization
- `@inline(always)` bodies
- **Escape summaries** (the key one — see `02-memory-model.md §2.2`): as
  they come of lowering the unit, not of its source, they are written beside
  its object, in its `.roots` (As built, below), not in the `.sbi`
- Which public unions are `@frozen`, and their cases
- Conformance records

`.sbi` is a binary format with a stable version header, designed so that a
change to a private implementation detail does not change the file, and
therefore does not invalidate downstream modules.

### Parallelism

- Package-level: parallel across the dependency DAG.
- Module-level: parallel within a package once signatures are resolved.
- Function-level: SIL passes and IRGen are embarrassingly parallel.
- Target: linear scaling to 16 cores on a 100-module build.

### As built

What there is (docs/04, "Incremental builds, as implemented") is a
fingerprint-keyed cache rather than the query engine: the unit is the package's
library (and a binary's entry file) — a workspace package's cut into runs of
its files of about 1 MB of source each, as LLVM's memory and stack on a unit
grow with it, and so does the time a change to it takes to compile and link
again — each compiled to an object from a compilation of the whole program and
cached in `target/<profile>/cache` under `(toolchain, profile, target,
fingerprint)`, where the fingerprint is the unit's content and the interfaces
of the units it depends on. An interface is a hash of each file's public
surface —
declarations, signatures and the bodies other units lower (generic
functions, `const fn`s, a subscript's `modify`, defaults); the body of an
ordinary function, or of the `get` or `set` of a property or a subscript, is no
part of it. Each unit's is written to a binary
`.sbi` in `cache/interfaces/`, keyed by the unit's content (`SBI`, a
version, the payload and its SHA-256; one of another version, cut short or
corrupt is worked out again): each file's fingerprint, its extensions'
fingerprint, the dotted names it writes, which of the types its extensions
extend it took to be concrete (no type of the name, the standard library's
included, takes type parameters, is in one that does, or is a protocol),
and its source with every body other units
cannot see blanked — line breaks kept, so that every declaration and every
body other units lower is where it is in the file, and their debug
information and trap messages come out the same. The next build reads an
unchanged unit's interface from it rather than working it out, and parses
and binds a unit whose object it keeps from that source rather than from
the unit's own: the compiled units are type-checked and lowered against the
others' interfaces. Of a unit that changed, the files that did not change keep
what they had: `--timings` counts the `files whose interface was worked out`.
What gives a `some P` — a function, or a property's or a
subscript's getter — keeps its body there, as what it hides is what the body
gives: the body is bound for the units compiled against it (#2931). A unit found to need compiling is parsed from its
source; so is the whole program, when a build falls back to compiling it
whole, which a note says with what the unit reported, `-v` with the code.
What lowering a unit finds wrong in the package's own source, and no more of
the program takes back (S3062 of a call's own arguments, a value used after its
move, a constant that cannot be computed), ends the build there instead: the
whole program would be compiled to say it again (#6596). A global of the standard library,
or of a package other than the one holding the entry point, is set up by
the initializer its own unit lowers, which a read runs the first time it
reaches it (#755, #769): a dependency's unit taken from the cache shows no
body to order it by. The standard library's wait for that, and so does one
of a package whose initial value only makes a value (`ValueMaking`): however
it is made, by literals, an `#embed`, functions and initializers of the
program's, which are followed into their bodies, and loops in them, with
nothing among it that the rest of the program or whoever runs it could tell:
no input or output, no `unsafe`, no call of C or of a protocol's requirement,
no wait, no global that may change, and no deinit that does any of these. What
a binding of Objective-C's asks its runtime for is taken for such a value
(`ValueMaking.objectiveCs`): the runtime itself, a selector and the C function
that sends a message, of which `sable bind` makes a global for each message,
but not a class, as a framework loaded later may bring one (#6543). When
it is made cannot be told, but for a trap in it, which waits with it; and one
the program never reaches is not in it, nor what its initializer alone reads,
such as the text of an embedded file (#1429, #1764): the linker drops an
initializer nothing calls. A global of the program's own with an `#embed` in
its initial value is set up so too; its others are written by the program's
start, and read with no check, so they are there whatever reads them. The
unit holding the entry point is compiled again when a file it read such a
body in changes (`<key>.reads`, below). A `let` whose initial value is
literals alone, of whatever package, is set up by no unit (#1774,
`SilGenLiteralLets.sb`): a number, a string, or a tuple or a struct of them is
written where it is read, as a `const` is, and one with an inline array in it,
or that is referred to, is constant data in each unit that names it. A
library's symbols carry its value. The rest of a package's
are all reached as the program starts, those of the modules it is made of
(below), by the unit holding the entry point,
a package's after those of the packages whose modules it imports and before
the program's own, in the order each package declares them, as the whole
program sets them up (#1143). A library C links has no entry point: the
unit of its own package does the same in the constructor that starts the
library as it is loaded, before C first calls in (#1149), as C++'s static
initializers run; a static library's runs as the program that links it
starts, a shared one's as it is loaded. The unit holding the entry
point, which sets up the program's own globals as it starts, orders them
by what their initial values read through the functions they call
(S3411): it reads those functions' bodies in other units from their files as
written, bound as the declarations the interfaces gave, and notes the files
it read beside its object (`<key>.reads`, each with its hash); it is compiled
again when one of them changes, though no interface has (#522). A static of
a type declared in a function has its place in that order as any other, but
is set up by an initializer that its own unit lowers, as what it calls may
be that body's: such a body is part of its file's interface, for the unit
with the entry point to find the static in (#6572). A dependency's body is
read for the order of the starts and the ends only where it may matter to it:
it names none of the program's own globals, and leads to one only through what
it may call of the program's, a member of a type or a function value. Where
none of those reads one, or a function value that any `deinit` may call reads
each that they read, the order is known without the dependencies' bodies
(`SilGen.leadsNowhereInPackages`, `endReadsOfOwn`, #6589). Where one of the
program's globals may run any closure as it goes, as a `ThreadLocal` does,
every body of the program is read for the closures it makes. What each
function reads, calls and makes is kept beside the interfaces
(`interfaces/*.order`, `OrderRecord`, `KeptReferences`, #6670), under the hash
of every file's text without its bodies and comments, and with the files it was
read from: a build after an edit inside some bodies reads the functions of the
files edited alone, and every one where a declaration changed, one of a type in
a body that inherits or conforms among them. The order is kept with them, and
is taken as it was where each of those functions reads and calls what it did
(`SilGen.keptOrder`); `SABLE_CHECK_FRONT=1` works it out all the same, and holds
the two to each other. `--timings` counts the `functions followed for the
globals` and those `followed before`. The
units are lowered each after those it depends on, and a unit's checks and
stack promotion take a call to another's function as the whole program's
would (#1057, #996): beside its object (`<key>.roots`, a library's in its
cache entry) each unit writes a summary of each of its functions, in the
words docs/02 §2.2 lists — which parameters a result is rooted in, which
closures are kept past the call, which of the caller's variables what the
heap holds may be put in, and, where stack promotion runs, which parameters
it only borrows and which plain parts it reads of one laid out in place
(#1260) — and the units lowered after it check their direct calls
against that, and make in the frame an object given only to borrowed
parameters, rather than assume the worst of a body they do not see. A call
through a class's table or a witness is taken at the worst, as the whole
program takes it. The units of a package cut into several call one another,
so one is lowered before another it calls: one refused so is lowered once
more after the others, before the unit the program starts in, and the
program is compiled whole only if it is refused again, for something it took
the worst of (compiler/src/SIL/SilUnitErrors.sb). A unit notes the
summaries it took of others' (`<key>.relied`); when a unit it took them
from says otherwise of one, it is compiled again too, though no interface
has changed, and a body changed with its summary as it was compiles no
other unit. Its key does not say what it took, so every build asks it, of
the units it finds by their keys and again of those it compiles: undo a
change, and each unit is found, one of them as it was compiled against the
change (#2938). Its object goes before its records are written again, so
that no build finds it beside records that are not its own. A unit compiled
again is told what a build from nothing tells it: the summaries of the units
lowered before it, and not those that are kept of the units lowered after
(`IncrementalBuild.promisesBefore`, #6671). What the `.sbi` does not hold yet, of what is
planned above: declarations as symbols rather than source — binding them is
still the front end's work on each build, over the interfaces' shorter
text.

**Generator runs** (#1208). The source generators (docs/08) run before the
units are found, and what they wrote is source of the units like any other.
Each run is kept in `$SABLE_HOME/cache/library-checked/<identity>/generated/`,
its files with their mappings (docs/08 §8.4) and its messages, keyed by the
generator program, the generator's name and the run's input: the
declaration or the package's declarations it is given, in the form the
program reads them, and for a package generator the manifest's
`generatorInputs`, by path and text (docs/08 §8.6). A
generator can read nothing else, so nothing else invalidates a run: a
function body edited runs no generator, and a build whose runs are all kept
neither compiles nor runs a generator program. A declaration edited runs
the generators it is given to, an input file the package generators of its
package, a generator's file every run of its program. In front of the
runs, each package's output is kept by its front key (#1241): its files
with every function body the description cannot read left out, its
inputs, its generators and its dependencies' front keys, so a build whose
edits are all inside such bodies neither describes the package's
declarations nor parses its files for them; a file's print is kept by its
text, so only the files that changed are parsed, for their prints
(docs/08 §8.6). `--timings` counts `generator runs` and `generator runs
kept` (`-v` says them too, of a build that fails), `generator files
parsed` and `generator packages described`, and splits `generate` into
reading the packages' files, their front keys, parsing them, describing
their declarations, compiling the generator programs and running them
(`generate: read`, `key`, `parse`, `describe`, `compile`, `run`). Measured
on Den (an IDE on Anbu, whose generator is given 500 KB of markup) with a
function body changed in a file the generator does not read: `generate`
went from 15.4 s to 4.3 s with the runs kept, its run (14 s) and its
program's compile (2.4 s) gone, then to 0.15 s with the front key, parsing
(1.5 s) and describing (2.4 s) gone, reading the 1,946 files (80 ms) and
their key (14 ms, one file parsed) left; the build from 42 s to 32 s, then
to 26–28 s.

**What a program is made of** (#6518). Of its own package a program has every
module. Of the packages it depends on it has those its files reach: a module
they import, one such a module imports, and so on (`ModuleReach`). An import
under `#if` counts where the file is compiled for it, and so does a module
written in full with no import (`Shapes.Round.area(2)`), or by an alias of one
above it. The other modules of a dependency are not checked, lowered, compiled
or linked for the program, and none of their globals is set up as it starts: a
module that registers something of itself does so only in a program that
imports it, and a conformance or an `@export` in one no file imports is not in
the program. So it is for an executable, a library C links, a program of
tests, whose own files are its tests and documentation examples too, of
benchmarks or of fuzz targets, and a source generator's. A session of the REPL
has every module, as its next entry may import any. A single file built with
no package is all its program's own.

A package is cut into units over all its modules, and a unit is then compiled
of its files the program reaches, whose text its key has: an import added
brings the module in, one removed leaves it out, and two programs that reach
the same modules of a dependency share its unit. Two that reach different ones
have a unit each. `sable check` and `sable lint` read a package's every module,
so what is wrong in a module of a dependency that a program does not reach is
said where that package is checked, not by the program's build. A build that
finds an error looks at the modules left out for what to say of it: that one of
them has the member asked for, and which import brings it.

**What a program keeps of its types** (#4323). The linker leaves out what
nothing names, but what a unit makes for a type — witness tables,
describers, boxers, error erasers, reconveners, casters — is found by the
runtime, not by a name: each unit had a constructor that registered all of
its own, so a program that imported a large module kept every type of it,
with the code its tables name. Now a type's metadata keeps what was made for
it, and what names the metadata keeps the type:

- In a unit the metadata's last field points at the type's **entry**
  (`sable.entry.T`): the metadata, what is registered of it, and a generic
  class's shape. The entries are in a section of their own (`sable_types`;
  `__DATA,__sable_types` in Mach-O, `.sabtyp$m` in COFF), each in one COMDAT
  with its metadata, or an atom of its own, so the linker keeps an entry with
  its metadata and joins those left into one array. Metadata and entry point at
  one another, which needs neither ELF's link order nor Mach-O's
  `live_support`. The COMDAT is of the two, not of the entry alone: ThinLTO
  makes a name no other unit uses its unit's own, and takes it out of a COMDAT
  that has nothing else in it; the entries of such names were then one section
  of the unit's object, which the linker keeps or leaves out whole, and with it
  every type of the unit (#6518).
- What is registered is another unit's to know, and every unit's copy of the
  metadata must be the same, so the entry only names it
  (`sable.registered.<hash>`). Each unit says in its `.abi` what it made for
  each type (`SilUnitInfo.registers`), and the last object of the link
  (`<key>.registers.o`, `IncrementalBuild.registrationsObject`) defines the
  name for each type that has something, the describers only where a unit's
  code may write a value out by one (#928). Of a type with nothing the name
  is an empty list: weak, or on Windows `/alternatename`.
- What is made once for every instance of a generic type, its template
  tables and what runs a deinit, is found by the generic type's name. It is
  an entry too, of no type (`sable.generic.<hash>`), in one COMDAT with the
  list it points at, which each instance's entry points at.
- As the program starts that object gives the runtime the array
  (`sable_register_types`), which fills the same registries as before.
- A type may also be asked about by an equal one, made as the program runs
  (`Box<T>` of a `T` opened from a `Type`), though its own metadata is named
  nowhere. Such a one is only made of its type arguments, and an instance of
  a generic type only by a shape of it. So the list of a type also names
  those made of it that something was made for, and the list a shape points
  at (`sable.shaped.<hash>`) those of its generic type: a type is named by
  the first of its arguments that is of a module other than Sable.Core, or
  made of one; an instance with none such by the shape, any other type by
  its first argument (`LlvmEmitter.keeperOf`).

So a type stays where code of the program names its metadata: makes an
object of it, boxes a value of it, casts to it, writes `T.self` or gives it
as a type argument to code compiled once. A cast to a protocol, a `Mirror`
and a describer looked up by a type known only as the program runs start
from the metadata of a value or a `Type` the program has, so what they ask
for is there. A program that loads plugins or is reloaded keeps all of every
unit's, as the code it loads may name any type: the object calls each unit's
function that registers all it made (`sable.registers.<hash>`), which in any
other program nothing calls. A linker that keeps the whole section (GNU ld)
keeps more, and nothing is lost. Still registered by a constructor, and so
always kept: the templates of every array, slice, optional and union, the
conformances no template serves, what a program lists (`@reflectable(callable)` types),
and the eraser of errors whose type is made as the program runs.

A unit's globals are the same (#6518). What they hold is shared as the program
starts its second thread (docs/02 §2.7), by a function each unit registers. It
names the globals set up as the program starts. One set up on first use is not
named there: its initializer hands the runtime what shares it
(`sable_global_shared`), so a global nothing reaches keeps neither itself nor
its type.

As packages on Windows, in KB, before and after:

| program | dev | release |
|---|---|---|
| `print("hello")` | 125 → 150 | 116 → 87 |
| the same, with `import Sable.Hosting` | 10,553 → 679 | 10,908 → 124 |
| one text of a `Localizer` | 1,017 → 911 | 1,087 → 720 |
| one line logged | 12,215 → 1,816 | 12,526 → 1,206 |
| a small `Sable.Web` server | 19,636 → 14,172 | 15,345 → 11,586 |

What is left of the second in a dev build is `sable.debug.types`, which a
debugger reads the types by (a word each, and the linker keeps it whole);
the first has it as well now, because the last object names the library's.
A dev build for Linux keeps every function whether or not it is used
(`--no-gc-sections`), and so every type.

**What a rebuild lowers** (#921). The unit of reuse is the unit's object:
a unit whose key is unchanged is neither checked, lowered, optimized nor
emitted, and its object is linked as it was (ThinLTO's own cache, at the
link, keeps what it can of the cross-unit optimization). That is sound
because nothing of another unit's lowering is in it: what several units
need — a generic's instance (made where it is used, as C++ makes a
template's), a witness thunk, a reflection function, a global's storage,
class metadata — is made in each unit that needs it and linked
`linkonce_odr`, so a unit's request is its own and is keyed by its own
files and what it can see of others; a local type's tables, describer and
boxer for the protocols another unit can name are made in the unit that
declares it (#914), from its own files; the unit holding the entry point
sets up every global, and depends on every unit. So the keys need not hold
what other units ask of a unit: a new specialization of A's generic asked
for by B is B's change, made in B. A value one unit boxes may be written out
by another, which finds its type's describer by the metadata the box holds
(#928): the boxing unit has the describer of everything it boxes, of each
type it takes as a `Type`, which another may open to make a value, and of
each class of its own that derives from another module's, whose objects a
unit that knows only the base may box. It says in its `.abi` what it made
for each type, tables and describers, and the build registers those of the
types the program has left ("What a program keeps of its types", below); the
describers only where the `.abi` of a unit of the program says its code may
write a value out by one. So neither the keys nor the objects depend on who writes what out.
Caching a unit's optimized SIL or IR
instead would save less (the object is what clang makes of them) and buy
nothing in soundness.

What did not hold was the keys' precision. A rebuild of compiler/ after a
line added in a body of an ARC pass lowered 6 of its 8 units (the entry
file's, the package's six cuts, the standard library's): an interface
holds the line and column of every token of code another unit may lower
(a generic body, a default argument, an initial value, a body with an
attribute), since that code's debug information and trap messages carry
them — so a line added in a body moved the places of what came after it
in the file, every unit sharing the file's module took the whole
interface, and every unit took every extension's. Now an interface has a
shape too, its tokens without their places, and its places are in prints
by name: a top-level declaration's as before, and each member of a type
or an extension whose code another unit lowers on its own
(`FileInterface.placed`, `placedExtensions`), under the names a unit
lowering it writes — a method's own; a property's and its type's; its
type's for an initializer, a deinit, a subscript or a case's raw value; an
operator's, or anything not recognized, every unit's. A name is looked
for where it was written: one the unit writes, in the modules the unit
declares, imports or spells out (`visibleModules`, as `UnitGraph` finds
dependencies); one a print the unit reaches mentions, in those the
print's module sees, where code lowered from it names it. A member of a
type under its own name is reached through a value, from any module, so
it is a unit's only once its type's print is (a `build` of one type is
not every `build`'s); a static field's is under its own name, which a
unit reading it writes. A type's own print is without its members'
places, and does not mention its methods with a body of their own unit
and its stored fields (a unit reaching the type lowers one only where it
names it); it still mentions its generic or attributed methods, which a
witness made where the type is used as a protocol may specialize without
naming them, and a protocol mentions its requirements. A unit sharing a
module is keyed by the other's shape, and, as a unit of another module
already was, by the prints of what it reaches: of its dependencies, and of
their types' members; of every unit's extensions' members, which any unit
may see, once it reaches the type they extend (when the program declares
it). Every unit was keyed by the extensions' shape too, and so were the
standard library's and a dependency's archives, which lower none of the
program's code; since #995 only by those below ("Dependents only"). The unit
holding the entry point still takes every place. That holds because code is lowered from another unit's file only where the unit reaches
it by a name it writes, or one mentioned by what it names — the premise the
keys by name of other modules (below, "Dependencies by name") rest on
already; what a module shares beyond names (a subclass of a class that is
not open, an overload) is a change of shape. So a line added in a body
compiles again its own unit, the entry's, and the units that name what
moved below it; the case `a-line-moved-compiles-again-only-the-units-that-lower-what-moved`
of `tests/compiler/packages/incremental-tests.sb` holds both to it, and the
program to printing the line moved. `--timings` names each unit lowered
(`lowered: <unit>`). Measured on compiler/ (8 units, Windows, a loaded
machine, `-j 6`): a line added in a body of `LanguageServer/Completion.sb`
lowered 8 units before (SIL passes 125 s, 808 MB of IR, 320 s in all) and
2 after (the entry's and its cut: 15 s, 115 MB, 142 s); a line added in
`IncrementalBuild.sb` lowers 3 either way (its cut names `lower`, whose
default argument moved), in an ARC pass 6 either way, in `Binder.sb` 7
either way — what those name is named all over; no change is fresh in 2–3
s.

**What a rebuild checks** (#1228). A unit compiled again has every file
parsed from its source (the units kept, from their `.sbi`); of a dev
build's unit compiled in parts before, only the files a change reached
are bound, checked and lowered, the rest taken from the last build
(**Parts kept**, below); every other unit compiled again is bound,
checked and lowered whole. What a change reached is said by a record each
unit of the program's own (a dependency's too, not the standard
library's) writes once the build compiling it has succeeded, `cache/fronts/<unit>.front`
(`DeclarationFingerprints.sb`, the one place the representation is), under
the unit's name rather than its key, so that the next build of the unit
finds it whatever changed. It holds:

- a salt: the build's settings and the standard library's source, another
  of which reaches every body;
- each body — a function's, an initializer's, a deinit's, an operator's, an
  accessor's or a subscript's with a body of its own, an entry file's
  top-level code; a local function or a closure is its body's — under its
  file and the names of the declarations around it, with its print (its
  declaration's tokens, body included, after its file's module and imports
  and what is written around it (`BodySurroundings`, #2415: the type,
  parameters and attributes of the property or subscript an accessor is of,
  and all but the members of the types and extensions it is in), without
  places: a body moved by a line is the same body; with an `#embed` in it,
  what the file's read, #2807) and the names it
  uses: those it writes and that are written around it, those of every type
  its expressions have, whatever it is made of (`TypeSymbol.componentTypes`,
  which each kind of type says, #2416), which it may use without writing
  them, and, of a unit whose parts are kept, those of the program's types
  whose layout the code of its functions has (`LayoutNames`, #1755,
  `SilType.componentTypes`): `init() {}` gives each property its initial
  value, which may be made of types nothing of the type names; and each
  member one of these finds on a type it uses, as `Type.member`, the ones
  its code calls without a name among them (`next` of a `for`);
- each of those names' fingerprint as it was when the body was checked.

A name's fingerprint is that of every declaration of the program under it,
as the units' interfaces (`FileInterface`, above) already print them: a
top-level declaration's print (a type's with its members' signatures, so a
member's change reaches the bodies that use the type), the members of
types and extensions with code another unit lowers, the members of
extensions, and what each extension conforms its type to, under the type's
name; each taken without its places (`DeclarationPrint.shape`), and with the
scope of its file (its module and imports; "Dependencies by name", below). A global, a constant and a function `fn
Type.f` adds are under the name code uses them by (`DeclarationPrint.called`);
imports are in their file's bodies' prints; what is left under everyone's
name (an operator, a `comptime` block) every body uses. A name no
declaration of the program has (a local's, the standard library's) has the
empty fingerprint, so one declared now reaches the bodies that wrote it.

**What a declaration is made of** (#2415-#2419). A declaration reads the
same though what it is written with is something else now: `fn g(_ x: A =
h()) throws(Bad)` puts an `A`, a call of `h` and a `Bad` into a body that
writes only `g()`. So the `.sbi` (since its version 8) has, of each
declaration, those in types and extensions too, the names it is written
with (`DeclarationMakeup`): of a type its header, stored properties with
their initial values, cases and aliases; of an extension its header; of an
alias or an associated type all of it; of a member, a global or a constant
its attributes, type parameters, parameters with their defaults, result,
error, constraints and initial value, and its body where that says what the
`some` of its result is (what a `const` function computes reaches by any
change the bodies that have it computed). They are read off all of the declaration but what
is left out by name (its own name, its parameters', a body), so that what a
new kind of syntax writes is among them. A name's fingerprint takes in
those of all the names its declarations are made of, all the way down
(`NameFingerprints.of`; declarations made of one another have one print
between them). A member's is under `Type.member`, so that a changed member
of a type reaches what uses that member rather than all that uses the type's
name. A name is not resolved here, so a body may be reached by another
declaration of the same name; it is never passed over.

So an added overload reaches the bodies writing its name, a changed signature
those that call it, a new conformance those using a value of the type, and
an extension that changes what a name finds (a method of a type's own
rather than a protocol's default) those writing the name;
`tests/compiler/packages/front-end-reach-tests.sb` has a case of each.

**#996's summaries in the fingerprint.** What a function does with the
references it is given (`gives:`, `keeps:`, `fills:`, `borrows:`, `identifies:`, `reads:`, docs/02
§2.2) is a result of lowering, not of the source, so it cannot be in the
`.sbi` or a print worked out before anything is lowered. A unit's record is
therefore made after the unit is lowered, and a name's fingerprint in it
includes the summaries, under the name a body calls each function by (a
method's own, a property's for its accessors, a type's for its
initializers), of the unit's own functions and of the other units' it
relied on (its `.roots` and `.relied`). A summary that says nothing is left
out, as it is the same as none. So a body that changed its function's
summary reaches the bodies that call it: in another unit that unit is
compiled again (its `.relied` no longer holds), and its record shows the
callers reached by the name; a body changed with its summary as it was
compiles no other unit and reaches no other body. When bodies are lowered
on their own, the summary of one lowered again because it changed is
compared after its lowering in the same way, and the callers it reaches
are lowered again.

`--timings` counts `bodies checked` (every body of the units compiled
but those of the files kept), `bodies changed` (its own print, or new)
and `bodies reached` (changed, or using a name whose fingerprint changed);
with `-v` it names each body reached and the name that reached it
(`reached: <unit>: <body> (uses <name>)`). Parsing is not worth keeping
between processes: a file's parse is about 0.5 ms a file (440 files in
0.2 s, most of them the kept units' `.sbi`).

**Parts kept** (#1228, `KeptParts.sb`, the one place the representation
is). A unit compiled in parts (**Parts**, below) also writes
`cache/fronts/<unit>.kept`: what it is compiled with (its key without its
own files and without what it sees of other units: the settings, the
toolchain, the standard library), the hash of what it sees (the other
units' declarations it sees, and the program's extensions as its key
takes them), its key (where its `.roots`, `.relied`, `.asks` and `.abi`
are), the hash of the `.front` written with it (#2940: a build that fails
writes neither, and two that are not of one build keep nothing), each
file's text hash, each body's place (of top-level code, that of each of its
statements, between which other bodies may be) and the hash of its text and of
what it embeds (#2807), whether it was warned of, the hash of each file's imports, each part with its key, its functions and the functions
always inlined it copies, the print hash of each function of the shared
part, the functions each part that calls one has its own copy of (those
always inlined: a part written takes their SIL from the part kept that has
them, as it has no symbol of theirs to link with), and which instances of generic functions each function asked for,
with where it is; what each global is laid out as, whose memory is in
the shared part: where one's type is another size now, or it is a new table of
numbers, which no unit sets up, the unit is lowered
whole; and the globals each part names, which a shared part written again
declares though only a part kept names them. Each part emitted also saves its functions' SIL beside its object
(`<key>.sil`, `SilPrinter.printExact`), its first line naming the types'
declarations it is read with (`<hash>.head`). A field with the name of one
of its class's superclass is written with where it is too (`#held, 1`), and
a body whose SIL does not fit the types it is read with is not taken: the
unit is lowered whole (#6623).

The next build of the unit with the same settings reaches: each body that
is new, whose text or column changed, or whose top-level statements moved
apart (#4384), that was warned of, that takes a
`#line` (written in it, or the default of what it calls: `precondition`'s) and
moved (#3065), or that uses a name whose fingerprint (above) changed; each instance of a generic function whose code names
a type of the program declared otherwise now, whose layout it has though the
generic's body names no such type, with its part and what asks for it, and
the shared part where its functions, or what it registers, name one
(`KeptParts.mentionsOf`, #1424), and so the part of a function no body has (a
memberwise initializer); where what it sees changed, the shared part and
the parts of the functions of other units' files it has (their generic
functions' instances, the functions always inlined it copies); every
body of a file whose imports changed (what a name finds there may be
another declaration, #992); then, to a fixed point, each part copying a
function always inlined of a part reached. An instance of a generic
function whose body is reached, or whose types changed, is lowered again
from its generic as it is now, though what asks for it is kept: the record
says what each is of, the generic function and its type arguments, for it to
be asked for again without lowering what asks (`SilUnit.wanted`,
`SilGen.askAgain`, #1406). Only a generic function declared in a body is
asked for by the body that holds it, which is reached with it. A place is in a name's
fingerprint only where code a body lowers carries it (a generic's body, a
field's initial value), so a line added above a declaration reaches only
the bodies that lower its code. The parts of the files with no body reached are kept whole; a changed file
that has no body (structs, constants) reaches by the names it declares, as any
other does (#4385). Of a file with one, only the bodies reached are bound, checked and lowered
(`Compilation.keepsBody`, `SilUnit.keepsBody`): the others are declared,
as checked before, with what root inference said of them last as #1057's
promises, and their SIL is read from the part's saved SIL, moved by the
lines the bodies above them gained or lost, and spliced in before the
part is emitted, with the closures and instances it has. Of the saved text only the
functions taken are parsed (`SilTexts`). A body kept
keeps its warnings, but for those of circles of classes (S3460), which are
found again. Every file of the unit is parsed, for its
declarations (0.2 s of a 5 s rebuild of compiler/'s largest unit, 0.45 s
of a 6.5 s one of SableLang/Den's). What lowering says of the unit is the last build's for
what was kept, with what it says now over it; but nothing of the layout of a
type declared otherwise since, which no code kept has. Only the parts reached are
emitted, each keyed by its SIL as a part of the whole unit is (`UnitParts.plan`,
apart from those) and so written once (#3067); the others' objects are linked
as they were. In a dev build the functions of a part are emitted by
name, so that a part's IR is the same whichever of its bodies were kept.

An instance asked for anew belongs in the part of the file its generic function
is in, which a part kept does not have, or which there was none of: that part is
reached too, with what it reaches in its turn, and what is reached is lowered
again (`KeptPlan.reachMissing`, #6725), three times at most.

What lowering made is then compared with what was kept, and the unit is
lowered whole, in parts, as before, if: a function
of the shared part kept is not the one kept; the shared part does not
register with the runtime what the unit's code has it register (a witness
table, a boxer, a describer: lowering a body makes them, and its SIL kept
does not say so, `LlvmEmitter.registered`); a vectorized function is
lowered; an instance a kept part has is no longer asked for; the program
has its first global, or has lost its last (the entry point calls what sets
them up); a body kept
has no saved SIL; a part, kept or written, names a function the unit had
and has in no part now (`KeptParts.lacking`: each part records the
functions its IR names that others define); lowering reports an error; a
function has two bodies, one kept and one lowered now, say
(`SilVerifier.definedTwice`). The
bodies kept are bound then (`SemanticModel.bindReleased`), for the unit's
lowering to find them as it finds the rest (#1424). The front record (above),
made with the bodies kept as they were, may find a body kept reached
after all — by a summary of #996 that lowering changed: it is lowered
too, and the unit lowered again (`reached after lowering`), twice at
most, then whole. A unit's first build in a cache, one built with other
settings, the unit the program starts in compiled again with its key as
it was (for what its shared part makes of the others': their globals'
bodies, #522, what they ask, #953), one whose code tries each type that
conforms to a protocol, a `const fn`'s body, and one with more than half
its bodies reached are lowered whole too, and record what the next
build keeps. A function always inlined is lowered wherever it is, for the
parts written to copy. What the functions kept took of other units'
functions is what those say now (each part records the other units'
functions it calls), so a summary another unit changed reaches the bodies
kept that call it — and another unit compiled again with its key as it
was, as its `.relied` no longer holds (#1057), keeps its parts, reaching
only those bodies; what no body calls now is not in its `.relied`.

`--timings` counts `files kept`, `files reached`, `bodies kept`,
`functions from SIL kept` and `units kept in parts lowered whole`; with
`-v`, `reached file: <file> (<why>)`, `kept none: <unit>: <why>`, `parts
not kept: <why>` and `reached after lowering: <body> (<why>)`.
`SABLE_CHECK_FRONT=1` checks a build that kept parts against the unit
checked and lowered whole in the same process: each file is checked and
its warnings compared with those kept and said now; each part written has
the functions and the IR the whole unit's has; each part kept has the
functions it had and the key the whole unit's lowering gives it, but for
the globals, the C functions and the witness tables it does not name and the
text of its file, which may be another unit's (`UnitPart.like`): a key says all
that the unit declares, more than the part depends on, so that a part of a unit
lowered whole is never found by a key that says too little, and one kept is
right though its key would be another now (#2994); the shared part's functions
are as kept;
and the unit's roots and types are the same, what it relied on of other
units, and what it asks, but for what a body that is gone asked before. An
internal error says which, and writes the IR of a part that differs
(`<hash>.reached.ll`, `<hash>.whole.ll`). `front-end-reach-tests.sb` has a one-body change
checking and lowering that body alone (and again with lines added above
it), a generic's body, an instance asked for anew, an added overload, a
changed signature, a new conformance and an extension changing what a
name finds, each reaching and checking only the bodies that use it, a
summary changed and one not, within a unit and across units, a unit
compiled again for another unit's summary keeping its parts, under
`SABLE_CHECK_FRONT`, and a case that the objects of a build from kept
parts are those of a clean build, byte for byte. `sable test`'s harness
is not kept so: its SIL passes run over the whole harness (inlining
across its files, and removing what is not reached), so a part's code
depends on other files' bodies; nor is an optimized build's, whose parts
are LLVM's.

Measured on compiler/ (macOS, M1 Max, load average 6–8 from other work,
`-j 2`, a dev build, five edits each, the builds of the two compilers
taking turns), a condition changed in a body of `Driver/ExplainCommand.sb`,
whose unit has 52 files and 884 bodies: 6.4–6.8 s with every body of the
unit checked and lowered (#1227's parts: bind 1.09 s, SIL 1.53 s, verify
0.13 s, the parts' keys 0.28 s, the index 0.18 s), 4.6–5.8 s with its
parts kept (1 body checked, 883 kept, 15 functions' SIL read back: bind
0.80 s, SIL 0.61 s, verify and keys 3 ms, the index 0.06 s), the rest —
parsing every file (0.2 s), declaring the program and binding its
signatures (0.73 s), the link (0.9 s) — as it was. A build from nothing is
as before (185.3 s and 186.7 s), as is the first build in parts (14.4 s
and 14.2 s). On SableLang/Den (ported to 0.23.0 for the measurement; the
unit of the edit has 193 files and 1,017 bodies; load average 10–17), a
string changed in a body of `Den.Workspace/FileNaming.sb`: 24.1–28.2 s
before #1227, 13.8–15.5 s with its parts, 6.5–8.1 s with parts kept (1
body checked; the unit graph 4.1 s to 0.7 s and the index 2.9 s to
0.08 s, SIL 1.44 s to 0.65 s, the parts' keys 0.47 s to 0.05 s; parsing
every file 0.45 s); its build from nothing 700 s and 10.9 GB at most, 692 s
and 10.7 GB with #1227's parts, 713 s and 9.9 GB before.

Measured on compiler/ (macOS, M1 Max, load average 20–60 from other
work, `-j 2`, a dev build), an `if` of four lines added at the top of a
body in `SIL/ReuseMemory.sb`, which compiles its unit again (one of 15,
40 files, about 1 MB): 19.3 s in all, of which generate 1.7 s, parse
0.2 s, declaring the program 0.22 s, binding the signatures 0.30 s,
checking the unit's bodies 0.31 s, the index 0.18 s, lowering it 1.43 s,
emitting it 1.57 s, clang 10.7 s and the link 0.49 s. So checking and
lowering only the body reached would save at most about 1.7 s of the
19.3 s; the back end, which #1227 splits by file, is the rest. With the
records, the same edit reaches 1 of the unit's 659 bodies (the unit is
another cut once this change's files are in the package, 16 units), and
making and comparing its record takes 38 ms; a build of every unit
records 13,982 bodies in 0.67 s of 246 s.

**Parts** (#1227). A dev build of a package — unoptimized, not a
library's archive, a plugin, a hot-reloaded program or `--emit llvm-ir`;
`sable test`'s harness too, below — emits and compiles a unit
compiled again in parts (`UnitParts.sb`,
`LlvmEmitterParts.sb`): one a source file of the unit, with the functions
whose source file it is (an instance of a generic function is in the part
of the file declaring it, wherever it is used), and a shared one with what
no file has: the entry point's shim, what runs as the image is loaded,
every global's storage and initializer, the functions C calls by name, the
`@vectorized` functions (whose builds name one another), and the functions
of no file. Each part is a module of its own, written by the same emitter:
what a part uses that every unit already writes its own copy of — a type's
metadata, a witness table, a helper — it writes as every unit does
(`linkonce_odr`, the linker keeps one); another part's function or a
global it declares; a function always inlined that its code calls and
another part has it copies in, internal, as LLVM's always-inliner drops a
callee's body once it is inlined everywhere in its module. Debug
information is per part, a compile unit each, the shared part's keeping
every class's description for the formatters, as the unit's did.

Each part is kept as `cache/objects/parts/<key>.o`, with a marker
`<key>.part` beside it once it is compiled (the shared part's holds the
what the unit registers of its types, which a kept part is not written to
learn), and the unit's `<key>.parts` lists them for the link. A part's key
is a hash, after the unit's SIL is lowered and before it is emitted, of:
the build's settings and the toolchain; the module's own text without its
functions and types — globals, externs, exports, registrations, witness
tables; the types the part's code names, and those they name (a class's
with its vtable), so a field added changes the parts that use its type,
and a type in the module's list only because another unit's lowering, in
the same process, came to it first changes none (the shared part takes
those the module's own text names too); its own file's text; each
function's SIL print, with what the IR takes of it beyond the print (its
scopes, inlined sites, display name, frame) and how the unit links it; the
signature and linkage of each function of another part it calls, and the
whole print of what a part compiled for vectors calls, which it copies;
and the text of each file of another unit whose source the debug
information carries, of those its functions name; and, in a build without
debug information (`sable test`'s), what each function of another part it
calls reads of the header of an object it is lent, as the caller may leave
the header out. That, and the objects laid out as globals, are worked out
from the unit's whole module once, for the emitters of all its parts
(`ModuleFacts`, #1419). So a body changed
compiles its file's part again; a signature changed, its part and those of
the files calling it; a generic body changed, the part of the file
declaring it alone, as its instances are there; and a unit compiled again
for another unit's change that reaches none of its code compiles nothing:
`tests/compiler/packages/unit-parts-tests.sb` has a case of each, and one
that two builds from nothing make the same parts, byte for byte.
`--timings` counts `parts emitted` and `parts reused`, and `-v` names each
part emitted (`emitted: <file>`). `SABLE_CHECK_PARTS=1` writes every part,
kept or not, and compares its IR's hash with the one it had when its
object was compiled (and keeps what each key is of, `<key>.key`, and the
IR, `<key>.ll`, beside it): an internal error says which part's key missed
what its code depends on, and writes the IR it has now as `<key>.now.ll`.
`incremental-tests.sb`'s case that builds the program again from nothing
after each change (`fresh.py`) runs so, as a unit compiled again is in
parts and one compiled from nothing whole.
Markers are touched as they are used, which the least recently used go by.

**What is kept, and how long** (#6459, `KeptSize`). `cache/` keeps the
objects, parts and interfaces of the last few builds, by their size: three
times what the last build of each program built there used, together, or 64
MB where that is less. Past it the least recently used go, until a quarter
below, and so does, however little there is, what no build used for 14 days.
What the last build of a program used, in those 14 days, stays, with the SIL
its units' next compile takes bodies from; so do the parts a shared library is
linked of, in a cache of its own (`cache/shared/<package>`). A build does not look at every
file for it: it writes what it used, with the sizes, to
`cache/objects-used/<program>`, and adds what it had not used the time
before to the sum in `cache/objects-used/total`; only past the limit, or a
day after the last time, are all the files looked at. One with nothing to do
looks at nothing, and nothing goes where no build runs: `sable clean`
removes the whole of `target/`. A test harness's parts,
`target/test-parts/`, and a fuzz harness's are kept the same way. So is what
a link's ThinLTO keeps in `cache/thinlto` (#6624), to a limit of its own:
three times what the last link of each program used, by when an entry was
last read, or 64 MB, and 14 days; the lists are in `cache/thinlto-used/`.
Which entries a link used is asked of the folder after it, a look at each.

A unit compiled for the first time in a cache is compiled whole, as one
object, or a large one of a program's own in a few groups (below), and in
parts of a file each from its next compile on (`<hash of its name>.unit` in
`cache/objects/parts/` says it was compiled before): with nothing of its
parts to keep, the whole costs less, as each part writes its own copies of
the metadata, witness tables and helpers it uses (a build of compiler/ from
nothing in parts took 3 min 41 s rather than 2 min 49 s: emit 36 s rather
than 30 s, LLVM 270 s of processor time rather than 242 s, the link 1.65 s
rather than 0.8 s for 1,186 objects rather than 16). The first change to a
unit after that compiles all its parts, side by side.

LLVM generates a module on one thread, so a unit of more than some 40,000
SIL instructions is compiled the first time in groups of its files of about
that size, at most 8 (`UnitParts.firstGroups`, #4329). How it is split hangs
on its code alone: `-j` says only how many are compiled at once, so the
objects are the same bytes. `SABLE_FIRST_PART_SIZE` sets the size, a test's
(`a-large-unit-is-compiled-in-groups-the-first-time`). A package of 300 files
and 2,400 functions takes 5.8 s rather than 9.8 s from nothing with `-j 24`,
waiting 0.9 s for LLVM and not 5.1 s, and 8.2 s rather than 10.1 s with
`-j 1`, as the IR of one is let go of before the next is written (a peak of
476 MB, not 829). An optimized unit is
in the same parts the first time as from then on (below).

Each part of a unit is compiled as soon as it is written (#4326), whether of a
library, a program or a test harness: the parts are written one after another
on the thread that lowers, in their order, each handed to the build's pool,
and the next is written once fewer than `-j` compile. LLVM so has the first
while the last is still to be written, and the IR of a few is held, not of
all. A build that finds, once it has written them, that a change reached more
than it lowered lets go of what it compiled and writes them again.

**Optimized units in parts** (#1227). An optimized build linked with
ThinLTO (`lto = "thin"`, the release profile's default; not a library's
archive, a plugin, a hot program or printed IR, nor one with debug
information, which is compiled whole) splits a unit after
its SIL passes (`UnitParts.groups`): runs of its files' parts, the shared
one in the first, each of about 60,000 SIL instructions, at most 8, so
that LLVM optimizes and generates them side by side, as `-j` lets it; the
link's ThinLTO optimizes no more modules at once than `-j` says either, and
as many as the machine has cores where nothing does. A link for Windows uses
every core whatever `-j` says: lld-link writes the options it is given into
the PDB, so the number would make two builds of one package differ.
What the link of compiler/ takes, on Windows with 24 hardware threads
(#6778, 110 modules, `--timings`): about 1,100 to 1,300 s of CPU time and a
peak of 9.5 GB, of which the build holds 1.6 GB before the link starts; with
four threads the peak is 4.0 GB, and the link three times as long (361 s for
120 s). So each thread more adds about 0.3 GB. Of the modules' time 20 % is
the import of functions, 46 % the optimizer and 34 % code generation. What a
build after a change takes is below.
Whether the SIL passes inline across a unit's files: they do — the inliner
copies in what the unit has the body of, its own functions from any file
and the instances of generic ones it uses — and LLVM inlines what is left
within each part, and ThinLTO across the parts at the link, as across
units. What the linker keeps one of is `weak_odr` in such a part rather
than `linkonce_odr`, as another part may use what its own does not, and a
copy of another unit's function, internal, is copied into each part that
calls it. Each part is keyed as a dev build's is, by its SIL once the
passes have run on the unit whole (#1406): what they inlined from another
file is in it by then, so a rebuild writes and compiles the parts the
change and what it is inlined into reach, and the others' objects are
linked as they were; lld's ThinLTO cache (`cache/thinlto`, below) keeps the
backends that did not change. Unlike a dev build's, a unit is in these parts
the first time too (#6795). ThinLTO's key of a module has the hashes of it
and of each module it imports from, so that of a unit whole in one build and
split in the next it finds nothing, nor of any module that imports from it.
The link of compiler/, on Windows with 24 hardware threads:

| | Modules made | CPU time | Peak |
| --- | --- | --- | --- |
| From nothing | 187 of 187 | 1,255 s | 9.7 GB |
| An empty line added to a file of a unit | none | 7 s | 3.3 GB |
| A condition added to a function of it, the first change | 12 | 173 s | 4.7 GB |
| A constant of it changed, the second | 12 | 169 s | 4.6 GB |
| Another condition, the third | 12 | 170 s | 4.7 GB |

A build from nothing pays for it: with each unit whole it made 115 modules in
1,025 s, and LLVM took 326 s of thread time before the link rather than 431 s,
as each part writes its own copies of what it uses; but the peak was 12.4 GB.
Parts of twice the size cost half as much more from nothing, and a change
makes larger modules anew. `SABLE_OPTIMIZED_PART_SIZE` sets the
size, a test's, to split a small program
(`an-optimized-unit-is-optimized-in-parts` and
`the-first-change-after-a-release-build-finds-what-thinlto-kept` of
`unit-parts-tests.sb`).

An optimized unit compiled again keeps the bodies no change reached too
(**Parts kept**, above, #1406; `KeptParts.join`). The passes need every
body, so what is kept is not objects but SIL as lowering made it, before
any pass: each file's functions as `cache/objects/parts/<hash>.raw`, named
by the hash of the text, and the unit's declarations (`<hash>.head`), which
`cache/fronts/<unit>.kept` names, with the functions the unit alone defines
and those it has copies of. A rebuild reaches the same bodies as a dev
build's and checks and lowers those; every other function is read back, with
the witness tables and what else the kept bodies had registered, and the
libraries' code copied in, the passes run and the parts written as for a
unit lowered whole, its functions, types and tables in the order of their
names, so that the parts' keys do not hang on what was kept. The text says what
the passes ask of a class besides, its `let` fields and those an actor alone
may read (`SilPrinter.print`, `exact`). What the front
record finds reached by what lowering said (#996) is found before the
passes. `SABLE_CHECK_FRONT=1` compares the module, before the passes, with
the unit lowered whole: each function's SIL, as text and by its numbers
(`SilFacts`: a field's index, not only its name, which another field may
have), and linkage, what is registered,
the roots, types, asks and what it relied on. Which body had a type
registered with the runtime, or asked another unit for its tables, is not
known: what one that is gone did lasts, unused, until the unit is next
lowered whole, in a dev build too, and is all that the check lets differ.

**Builds after edits, held to clean builds** (#6640,
`tools/fuzz/edits.sb`). A package of three modules is made at random and
edited many times over: bodies, fields, methods, superclasses, conformances,
names, files, lines, and what does not compile, for a build. After each edit
it is built with the cache there is, some of which is taken away now and
then, and from nothing, dev or release by the seed, half of the runs with
`SABLE_CHECK_FRONT` and `SABLE_CHECK_PARTS`. What the compiler says, what
the program prints, both exit codes and each object that both have under one
key must be the same. What differs is reduced to the fewest builds and
declarations and written down with its seed. `edits-tests.sb` runs a few
seeds for a few edits; with 0.29.0, each of them (4 to 6) finds a difference
within seven edits of a dev build (`--checks off`).

**A test harness in parts.** `sable test`, unoptimized, with no
debug information, no coverage, no `--emit llvm-ir`, and for this machine
(a harness for another is built once, to run there), still checks and
lowers the program with its harness whole (`TestHarness.compile`), and runs
its SIL passes. The program is checked once, with the harness, which only
names its tests; it is checked alone as well only where that finds an error,
so that the error is the program's own, or where the program has something of
the harness's name (#1257). Then the harness is written as the one unit of a
program compiled separately (`HarnessParts.sb`): every function and global is
the unit's, and what its code does not reach is left out as a program
compiled whole leaves it (`SilUnitInfo.reached`). That is decided over the
whole program, so a part's key says which of its functions are left out, and
which of those the tables and metadata name: the parts of two fuzz targets,
or of two builds that reach something else of a file, are apart (#6564). The
other units of a build, optimized ones too, write all they have, and their
keys have nothing of it. Its parts are a dev build's
— one a file, the standard library's files the harness has among them, and a
shared one, keyed in the same way, with each file's text — kept in
`target/test-parts/objects` (beside the program's `target`, or the
directory's under `tests/lib/<Module>`), and linked with the object that
registers what they made for their types and the runtime. The key's salt is the
compiler's executable and the options (`--doc`, `--exclusivity`, the
target), not a library read from a checkout, whose code the keys already
have. As with a unit, a harness is built whole the first time, and in parts
from its next build on (a large one in a few groups of files the first time,
below): each package's harness for itself, as a workspace's
packages share one cache (from nothing, in parts costs two to three times
the whole, #1421). The tests run as before: the program is the same,
in other objects. `unit-parts-tests.sb`'s
`a-test-run-again-compiles-only-the-parts-a-change-reached` counts the
parts. A part's key has whole the body of a function that calls inlined for a
processor of its own (`@vectorized`) copy into it, and of nothing else the
part names: the shared part, which names every test, was compiled again for
each before (#1257). On `tests/lib/Sable.Text` (1,362 tests, 386 parts;
Windows, a loaded machine, the least of three runs; before is 0.24.0 with the
harness in parts of #1421, which took 5.4 s of the 0.23.0 release's 7.9 s
with nothing changed):

| | before | after |
|---|---|---|
| nothing changed | 12.1 s, 0 parts | 9.0 s, 0 parts |
| a body of a test changed | 13.5 s, 2 parts | 8.9 s, 1 part |
| a body of `Sable.Text/Base64.sb` changed (`SABLE_LIBRARY_SOURCE`) | 22.1 s, 2 parts | 16.5 s, 1 part |
| the first build in parts, once | 18.8 s, every part | 13.0 s, every part |

**The memory of a large harness** (#5896). The first build of a harness of
more than some 40,000 SIL instructions (`UnitParts.firstSize`; a test's
`SABLE_FIRST_PART_SIZE` sets another) is written in groups of files of about
that size, one after another, each compiled as soon as it is written
(`PartsCompiler`) and let go of then: as one module, its IR and what LLVM
makes of it were most of what a build of thousands of tests held. No more
wait than `-j` compiles at once. The parts of a later build go the same way.
What the compiler writes for the tests themselves, their closures and cases,
is in files of 512 tests each (`TestHarness.testsPerFile`), so that it is
split too.
The trees, the declarations and the bound bodies are let go of before the
first is written (`TestHarness.lower` gives the SIL alone). The library is
declared from its symbols, as for a build, where it is known to check
(`TestHarness.againstSymbols`). On a package
of N tests of the usual shapes, 20 a file, one in five with three cases
(Windows, `-j 2`, peak of memory committed by a clean `sable test`):

| tests | before | the whole harness | one class of 20 tests |
|---|---|---|---|
| 1,000 | 1.4 GB | 0.9 GB | 0.7 GB |
| 2,000 | 2.2 GB | 1.0 GB | 0.7 GB |
| 4,000 | 3.7 GB | 1.4 GB | 0.8 GB |
| 8,000 | | 2.3 GB | 1.0 GB |

before being the same with a filter and without; at 4,000 the class took 7 s
from nothing rather than 63 s. What is left of the whole is the front end's and
the SIL's, about 0.2 MB a test; of a class, the syntax and the declarations
of every file, about 0.05 MB a test.

**The harness of a filter** (§5.1) is kept beside the package's whole one
(`target/harness/<package>/filtered-<options>-<key>`), its key the sources, the options
and the filter as it was written; a run looks for the whole one first, and one
without a filter never takes a filter's. Its parts are in the same
`target/test-parts/objects`, keyed by what they hold, as the whole one's are.
`HarnessFilter` says which tests a filter may select, as `runTests` would; the
files of the others are lowered on demand, as the standard library's are, and
checked when the first of their functions is reached (`SilGen.reaches`).

What is left is the front end, once: the program checked and lowered with
its harness and its passes run, and the tests' own 2.7 s. A change to the
standard library's source checks and lowers it whole once more first
(LibraryCheck), as before.

Measured on compiler/ (macOS, M1 Max, a loaded machine, `-j 2`, each
interleaved with the build before this change, `sable` built from the same
commit without it):

| | before | after |
|---|---|---|
| dev, from nothing (two runs) | 172.4 s, 74.9 s | 169.1 s, 78.0 s |
| dev, a line added in a body of `Driver/ExplainCommand.sb`, the first time after a build from nothing | 16.9 s | 14.5 s (126 parts emitted) |
| dev, the same, after (three runs) | 15.3–15.7 s | 5.85–5.95 s (1 part of 126; emit 10 ms, LLVM 45 ms) |
| release, the same body (three runs, the first after a build from nothing) | 69.4 s, 27.0 s, 26.3 s | 41.8 s, 21.8 s, 21.7 s (5 parts; LLVM 11.3 s rather than 16.9 s) |

The rest of a dev rebuild is the front end (bind about 0.95 s, SIL about
1.35 s) and the link (0.85 s). A field added to `BuildTimings`, a class 14
files name, compiles again 25 of the 542 parts of the 6 units it reaches
(their shared parts, and the files whose code names the class or a type
holding it), where before those 6 units were compiled whole;
`SABLE_CHECK_PARTS` found the other 517 the same. A compiler built in
release parts runs as fast as one built whole (`sable fmt --check lib
compiler/src` 4.37 s of processor time either way).

Measured again on compiler/ (Windows, 16 cores, a machine other work kept
busy, so the processor time is given; `-j 8`), statements added in a body of
`Driver/ExplainCommand.sb`, before #1406 and after:

| | before | after |
|---|---|---|
| dev: SIL | 1.02–1.16 s | 0.13–0.17 s (0.14–0.21 s by the clock) |
| dev: bind | 2.5–2.8 s | 0.63–0.73 s |
| dev, in all, by the clock | 22–36 s | 7.1–8.2 s |
| release: bodies checked and lowered | 844, the unit's | 1 |
| release: bind; SIL; the SIL kept, read back | 3.3–3.4 s; 3.0–3.2 s; — | 0.7–0.9 s; 0.2 s; 1.5–1.6 s |
| release: the SIL passes, over the unit whole | 8.8–9.4 s | 8.4–9.9 s |
| release: parts written and compiled, of 5 | 5 (emit 3.4–3.8 s, LLVM 37–39 s) | none where the passes leave the code as it was, else 1 (emit 0.9 s, LLVM 8.8–9.5 s) |

Of the bind, 1.4 s was the library of the checkout declared from its source
and checked (`SABLE_LIBRARY_SOURCE`, below).

A build from nothing takes the memory it took before parts and records were
kept (0.23.0): compiler/, dev, one unit at a time (`-j 1`), 4,296 MB at its
peak with 5,891 MB committed, where 0.23.0 took 4,301 MB and 5,884 MB for the
same source; with `-j 4`, side by side, 9.22 and 9.20 GB committed, which
hangs on the units LLVM compiles at once (8.6 to 9.2 GB from one run of
0.23.0 to another).

**A small program over libraries of generic code** (#1372). What a program
of 20 lines instantiates from two libraries is most of its unit: a program
that calls 120 generic types and functions of two published packages, one
line of it changed, was 16.7–16.9 s with 0.23.0, 10–12 s of it LLVM on
that unit. In parts, the instances are in those of the files declaring
them, which the line does not reach: 1.8–2.2 s, one part of 130 written and
compiled, in under 40 ms (Windows). The build before it, the second of
all, makes every part, once: 9.9 s. (`a-line-changed-in-a-program-of-a-librarys-instances-compiles-its-own-part`
of `unit-parts-tests.sb`.)

**What a symbol says without its source** (#182). What lowering and binding
read of another unit's declaration is a fact on its symbol, so that one read
from the build cache serves as one that was declared: `Symbol.isSynthesized`
(an implicit initializer, a flags type's `contains`); `Symbol.attributes`,
each attribute's name and argument list as written, with those of the
extension a member is declared in; `isNonisolated`; `FunctionSymbol.hasBody`;
an enum's raw values; and a type's const-generic predicates, bound once as
`ValuePredicate`s that are evaluated without syntax. Lowering's index of what
another unit can see (`SilProgram.index`) is built from the compilation's
symbols, not by walking the other files' syntax; a unit walks its own files
whole, for the declarations in its bodies. `SilProgramTests` holds the two to
the same declarations in the same order.

What still reads another unit's source is the bodies another unit lowers: a
generic function's instances, `@inline` bodies, default arguments, `const
fn`s, constants' values, field initializers and, for the entry unit, every
global's initializer, and a type's reflected attribute values. They are bound
from their file in its file scope, so a unit's symbols can stand in for its
trees only where each such file can still be had when one of them is asked
for — which the standard library's always can, since it comes with the
compiler.

**What a library's unit gives, as built** (#182, stage 4; #3072). A library
unit's entry in the build cache keeps, beside its archive, the unit's declarations
(`<unit>.symbols`, `LibrarySymbols`): its symbols, a table of declarations in
preorder, each with its kind, name, container, accessibility, flags, attributes
and the facts above, followed by the types each refers to, written as trees: a
declaration of the table by its index, one of another unit by module and dotted
path, which reading resolves against the units read before it. They read back as
symbols with no syntax that write back to the same bytes, and describe every
declaration of Sable.Core as the bound ones do (`LibraryInterfaceTests`).
Default arguments, initial values and accessors are not in the symbols:
they are expressions and functions, in the source. The symbols say which
declarations' bodies may lead to a union of a type parameter (`UnionArguments.asking`,
#1000): those alone are parsed and bound where a program gives one an existential
(S3150), or a type a union may not have beside another (S3151), and the standard
library has none. With them goes the SIL of the functions
other units copy rather than call (`LibraryInterface.copiesSil`, #1108). The
`interface` fuzz target holds the symbol reader to refusing what it cannot read
and to writing what it reads back the same.

**Declarations from the interface** (#182). A build whose standard library
unit is in the build cache takes the library's declarations from there
rather than declaring them: its entry keeps `std.symbols`
(`LibrarySymbols` in Sable.Symbols) — the symbols in `SymbolInterface`'s form,
and for each, what taking them in place of the files needs: the place of its
declaration (file, offset, length, kind), whether a constant's value is a
literal, each property's and subscript's accessors, and the array extensions,
`@derive`d members, inherited initializers and `@autoclosure` callees the
compilation otherwise finds by declaring. It is written with the entry, from
the library declared alone — the same for every program — and refused
unless its SHA-256, version and files are right; the entry's key holds the
compiler's identity, so a changed compiler has another.

`Compilation.create(trees, options, libraries: [symbols])` reads the modules (fresh symbols
for each compilation) and declares only the program's files. Nothing of the
library is parsed: its trees are deferred ones, whose text is parsed
when something first asks for a node, and whose module and imports are read
off the lines before its declarations (`SourceHeader`). What only a file says
is found when asked for: `Symbol.declaringSyntax` parses the file and finds
the declaration where the interface says it is (`SymbolSource`; `isDeclared`
answers without), `getDeclaredSymbol` gives a parsed file's declarations
their symbols, `getFileScope` resolves its imports — so an instance bound from
source, a default argument, a non-literal constant, a place a diagnostic points
at come out as they do when the file was declared. Lowering lists the library's
functions, accessors, globals and `@builtin`s from the symbols
(`Compilation.interfaceDeclarations`) rather than from the outline of its
files. `--timings` says how many of the library's files a build parsed
(`library files parsed`): for the program below, none. A build of one file
takes `--timings` as a package's does (`sable build --timings main.sb`): an
unoptimized one goes through the same incremental build and times the same
phases; an optimized one, compiled whole, times its parse, compile, emit
and clang. Nor does an
extension the program writes of its own type cost one: the incremental
build looks for an extended name in the library's text only when no unit
declares a type of it, and only as a whole word, so `extension Point` of the
program's `Point` reads neither `CodePoint` nor `FloatingPoint` (#479).

A program that extends a type of the library's takes its declarations from the
symbols too (#1406): the extension's members come after the library's own, as
they do where the library is declared from source, whose extensions are attached
first, and the type's conformances are checked again with it.

The library is declared from its source, as before, whenever that could differ
or is not worth it: a program that brings a file of the library or declares
in one of its modules; a first build, which compiles the library; a compile of a
single file (an optimized build, `sable dump sil`, a fallback to compiling
whole) until a compile of it has checked the library whole (below); `sable check`,
`sable test`'s harness, the documentation, and the language server, whose
hovers and navigation read the library's files all the time. A library with
something the symbols do not hold — a generator function (one that
`yield`s), a lazy or observed property, a `comptime` block, a hidden `some`,
an attribute of its own — has none; `LibrarySymbolsTests`
(`compiler/tests/Driver`) fails when the standard library gains one. What a
source generator wrote is not among these: it is source like any other, and
its declarations are in the symbols of the library it was written for.

**A single file's compile** (#703) has no build cache entry of the library
to take symbols from. The compile that first checks the library whole with
a program (Pipeline, LibraryCheck) keeps them instead, written from the
library declared alone with the constants that compile computed, beside the
record that the library checks: `$SABLE_HOME/cache/library-symbols/<identity>/`,
named as that record is, by the library's files, the target and the profile,
and by the files' order (`Library.keepSymbols`). A release has both beside
the compiler, in its `cache/`, for the programs that import nothing beyond Sable.Core, and the
runtime a file built by itself links (`sable cache warm --output`,
`LibraryCheck.kept`), so that the first build on a machine checks no library
and compiles no runtime. The compile made again after it, and every later
compile of a program whose library is those files, which reaches into none
of it (`Compilation.reachesIntoLibrary`) and brings none of its files, takes
the library's declarations from them (`Library.keptSymbols`), as do the
generators' describer (`GeneratorRequests`) and a program that reaches into
the library only until it does (its compilation is then declared from
source, and checks the library whole, as before). Lowering on demand lists
the functions of a file lowered on demand from the symbols too
(`SilGen.takesInterface`), and reads the file only when it lowers one of
them: a program sorting and joining an array reads 25 of Sable.Core's files
rather than 277, and `examples/09-todo-api.sb` 960 of its library's 1,605.
`--timings` says how many it read (`library files parsed`), of the compile
not made again. What it compiles is the same, to the byte
(`build-cache-tests.sb`, `cli-tests.sb`'s
`a-build-is-the-same-whatever-the-cache-held`).
A program that lowers and does not compile, one with no entry point or
whose lowering reports an error, is made again too before that is said: what
is reported, and the module `sable dump sil` writes with it, as lowered, its
own functions and those of the library they reach, does not depend on
whether the library was known to check (#1636).

**A dependency's declarations from its interface** (#471). A registry, git
or path dependency's entry has its symbols too, `<package>.symbols`: of its own files,
and what its generators wrote for them, written
from the compilation it was compiled in, naming the declarations of the
libraries it was compiled against — the standard library's, its own
dependencies' — by module and path, and the facts that name one of theirs (a
protocol a member is derived for, an initializer a class inherits) the same
way. A program given them reads the standard library's first, then each
dependency's after those it depends on, against those read before it
(`Compilation.create(trees, options, libraries: [...])`), each over the dependency's
files deferred as the standard library's are. As far as each is kept and has
them: a dependency compiled now, or with none, is declared from its source,
and so is every one after it, which may name it; without the standard
library's, none is used. `--timings` says how many of the kept dependencies'
files a build parsed (`kept dependencies' files parsed`). The generators'
run over a kept dependency's files is kept as well (docs/08 §8.6), so a
second project using it parses none of them
(`a-warm-build-parses-no-file-of-a-kept-dependency` of `build-cache-tests.sb`).
`SABLE_LIBRARY_SYMBOLS=source` turns them off, and `=interface` gives them to
every compilation, made in the process: what the tests hold the two to each
other with. `tests/compiler/cli/library-interface.sb` compares what `sable
dump sil` writes of the examples, the corpus and smaller programs both ways,
and `LibrarySymbolsTests` binds every body of the whole library against its
own symbols.

A body the program makes code of is still read from its file. What that is, and
what it costs in a build that compiles the one unit (processor time of `sil`, the
median of 7 builds of each compiler by turns; x86-64 Linux, a machine with other work,
30 Dec 2026, #6260), before the archive had the templates below and now:

| program | files parsed | now | `sil` | now | for |
|---|---:|---:|---:|---:|---|
| three lines that print one | 0 | 0 | 9 ms | 9 ms | |
| `x as? any Debug`, `x` an `any P` | 21 | 0 | 145 ms | 13 ms | |
| the same, of an `any Any` that holds a dictionary of sets | 93 | 12 | 971 ms | 112 ms | the functions of `Dictionary`, `Set` and `Array`, and their `Debug`, compiled for these types |
| `T` given as a generic function's, cast `as? any Debug`, called with an `Int`, an array and a dictionary | 7 | 5 | 72 ms | 72 ms | the same of `Dictionary` and `Array` |
| `["a": 1, "b": 2]` | 3 | 3 | 65 ms | 59 ms | `Dictionary`'s and `Array`'s functions, compiled for these types |
| `print` of an array of a derived struct | 2 | 2 | 18 ms | 16 ms | the array's functions, compiled for the struct |
| a class with `==`, `<` and `hash(into:)` of its own | 1 | 1 | 12 ms | 13 ms | `Hasher.combine`, compiled for what it hashes |
| `throws` an error union of its own, and `print` of it | 1 | 1 | 14 ms | 12 ms | `print`, compiled for the union |

Each is for a body the program has no code of its own for until it is compiled
for the program's types, whose instances no library could have. Where
code no one wrote is said to be, in a table or a describer the program makes of its
own type, is told without the file parsed (`Compilation.placeOf`).

What `x as? any Debug` takes of the library's types, the archive has (#6260): the
tables of `Debug` and what it refines of its types, and the templates of its
generic ones, arrays and optionals, which are most of what a program casts an
`any P` to, or prints. Nothing of the library's own code asks for them, so its unit
makes them last (`SilGen.serveUnasked`) and says so in its `.asks`: `serves`, the
protocols, and `when`, what those templates ask of others' types, which a unit that
casts then answers for its own. One that does says `wants`, and makes none of
them (`SilGen.isMadeByLibrary`). They are registered only in a program some unit of
which wants them (`IncrementalBuild.wantsServed`): what is not registered nothing
refers to, and the linker leaves it out, so a program without a cast is no larger.
Another protocol's templates a program still makes, of the library's files.

**Dependents only.** A unit depends on the units declaring a module it
imports or names in full (`Shapes.Square` needs no import; read off the
file's tokens, so however it is written, #2934), on the units
that share one of its modules (what one declares there, the other sees as
its own), and on what those depend on; the unit holding the entry point
depends on every unit, since it sets up every global, and every unit on the
standard library, which depends on none. A unit's key covers the interfaces
of its dependencies, so a changed interface compiles again exactly the
units that depend on it, and the `public import`s that reach its files, which
change what they see and no interface. What makes that sound is that a unit's lowering
reads no fact of the units that depend on it: separately compiled, an
`open` class's methods are dispatched through its vtable whatever
subclasses the unit sees (any module may add one), while a class that is
not open can be subclassed only in its own module, which the unit's key
covers; and a unit makes storage only for the globals it names (the entry
unit, for all). A body inside an extension is its unit's own, as any other.

Extensions are part of their unit's interface: a file sees the members an
extension adds only where it imports their module (docs/03 §3.2), and a
function's symbol has the module that gives it in its name
(`Geometry.Dot.wide$in$Drawing`), so neither an overload nor a member of the
same name changes what a unit that does not depend on them compiles to. A
unit's key has the shape of every extension of the units it depends on, and,
for each member the unit names, what its signature mentions: `dot.hid()`
lays out the `Hidden` it returns, though the unit never writes that name
(before #995 such a unit was kept when `Hidden` changed, and read its fields
where they had been). One kind of extension still reaches a unit that does not
depend on its own,
the standard library's included: a conformance. The metadata of a type lists the
protocols it conforms to with the functions that meet them, which is how
`value as? any P` finds them, and each unit that makes a value of the type
writes that metadata, the linker keeping one. So a unit that puts an `Int` in
an existential writes `Int`'s, with the conformance a module it never heard
of declares. Every unit is therefore keyed by the shape of the extensions
that conform a type, and of those that may declare what meets a conformance,
since an overload beside it changes its name: those of the same type, of a
class when a class is conformed (it may inherit the member), and of what is
not known to be a type, such as a protocol, whose extensions give its
defaults (`ConformingExtensions`). Of those, a unit has the ones of a type it
can see: one that it, a unit it depends on or the standard library declares
(#1413). A program that conforms nothing by an
extension has none, and links the standard library's archive every such
program shares, whatever members it adds to the library's types. The body of
a member of an extension of `Int`, or of any type the program does not
declare, counts as interface, as it may be generic: the units that depend on
it are compiled again when it changes.

A package of five small units is built again after such an edit in 1.2 s
where it took 10, most of it the standard library. compiler/ itself (a dev
build, 15 units, `-j 2`) goes from 291 s to 114: only the standard library is
spared, as the cuts of one package share modules and so depend on each other.
The case `a-change-to-an-extension-compiles-the-units-that-see-it`
of `incremental-tests.sb` holds which units each edit compiles, and that every
object is, byte for byte, the one an empty cache gives.

Clang runs on units in parallel; lowering is still one unit at a time,
but within a unit the SIL passes that change one function at a time
(`SilFunctionPass`: the ARC passes, `simplify`, the loop passes; #920) run
on the build's jobs, each thread taking the largest function left, and the
verifier checks functions the same way. Such a pass reads of other
functions only what none of its runs changes — names, signatures, the
module's tables, a summary made before its threads start — and the
module's caches it fills give the same answer whoever asks first, so the
IR is the same, to the byte, for any `-j`
(`tests/compiler/cli/parallel-passes-tests.sb`). The passes that look
across functions — specialization, devirtualization, the inliner,
`promote-to-stack`, which reads its callees' bodies, and
`borrow-captures` — run between them, on one thread.
An unoptimized debug build is compiled this way, and so is an optimized one
whose profile has `lto = "thin"` — the default — or `"off"`: each unit's SIL
passes run on the unit — assuming the worst of what another unit defines —
its object is LLVM bitcode, and the link optimizes across units with
ThinLTO, keeping ThinLTO's own cache beside the objects (`cache/thinlto`;
kept to a size and an age as the objects are, *What is kept, and how long*).
A unit changed links again with ThinLTO's
backend run for it and for the units that import from it: those that call
its small functions. The link takes the standard library's object first,
each package's after those of what it depends on and the entry's last, so
that no library imports from the program that uses it: ThinLTO takes a
constant several units have a copy of, as a type's metadata, from the
first (#927). `lto = "fat"`, and
an optimized build with debug information, compile the program whole. A
package's native library (a `.library` with `native:`, §5.2.2) is built the same way, its own
unit leading in place of an entry file.
The standard library is compiled to archives (`libsable_std.a`, Sable.Core's,
and one for each other module the program reaches) and
the runtime to another (`libsable_runtime.a`), each kept in the shared build
cache below; a program's link takes its units' objects, then those archives.
*Each module of the standard library is a unit* (#4296, `LibraryGroups`), or
the modules that import one another are (Sable.Serialize and
Sable.Serialize.Json, the only ones): an entry of the cache keyed by its own
files and by the entries of those it imports, so that every program that
reaches the module uses it, whatever else it imports, and a program that
imports one module more compiles none of the others again. Each is
compiled in a compilation of its own files and the symbols of those it imports
alone (`IncrementalBuild.makeUnits`), so its entry is the same bytes whichever
program made it. It makes for its own types what the code of those asks, and
inlines their small functions, whose SIL their entries keep for it (`.small`):
a call from one module to another costs what it would in one unit. What no
module's unit can say is in a last one, of no file, that sees them all
(`BuildUnit.joins`) and is made for each set of modules: what one asks of the
types of another it does not see, and the metadata of each type that another
module than its own conforms to something (`extension Int: Serializable`),
which is linked before theirs. That one is lowered again for a new set, but
most of it is compiled once: it is split by module (`UnitParts.moduleGroups`),
a function in the part of the last module it is of or names, and each part's
object is an entry of the cache (`library part`) under what LLVM prints of the
module it is compiled from and the options (`PartCache`). A program that reaches
one module more has that one's part to compile, and the shared part, with the
metadata. A program whose extensions conform a type of
the library's has each module compiled with it, in entries of its own.
`--timings` counts all of the library as one unit. A program with a shared library, a plugin, a hot program, a session
and a library for C have the library as one unit, of the modules reached.
An archive holds nothing of the program it was first built for: what a
library's code asks of every type that conforms to a protocol (a cast to
`any Disposable`, a type opened as `Hashable`) it makes for the types it sees
alone, and its entry's `.asks` says what it asked, which the program's units
make for theirs (#953, docs/06 §6.2), and no type of the program's is laid
out in it: not that of a `const` or of a `let` made of literals, which every
other unit asks after (`SilGen.mayName`, #1755). A unit of the program's own keeps the
same beside its object, and the unit the program starts in, compiled after
the others, makes it for their types: it is compiled again when they ask for
something else (`.asked`). A unit's key has its dependencies' entries, since
what they ask is in their bodies.
*The libraries are made before the program* (#1707). A build makes the
libraries its cache lacks in passes of their own
(`IncrementalBuild.separately`): the standard library, then each dependency
once all that it depends on is made, and last the program. Each pass takes
the libraries made before it from the records the cache keeps of them, never
from their files, as a build with a warm cache does, so that a program's IR
and objects, and a dependency's, are the same bytes whether or not the cache
had its libraries, and however many threads `-j` gave
(`a-build-writes-the-same-objects-with-a-cold-and-a-warm-cache` of
`build-cache-tests.sb`). A library's records are written once its unit is
lowered, so the next pass does not wait for its object, which is compiled
meanwhile.
An unoptimized build of a single file (`sable build -O0`, `-g`, and `sable
run` of either) is compiled the same way, the file its one unit, so that it
compiles only itself against a warm cache; an optimized one is compiled
whole, the library with it, so that the SIL passes see all of it.

**What a unit binds of the files it does not own** (#182). Lowering a unit
— and lowering a library known to check cleanly on demand, as `sable
check`, a single-file build and the language server do — binds another
file's body only where it reaches it: a generic function's instance, a
function lowered on demand, a global's or a field's initial value, a
constant. Each is bound by a model of the one member it is in
(`SemanticModel.getMemberModel`, which shares the file's accessor
functions, so a setter's `newValue` is the parameter declaring it gave),
not by binding every body of its file (`SilGen.bodyModel`); a file the
lowering checks, or has bound already, is read as it is. Compile-time
evaluation searches a file's text for `const` and `comptime` before
walking its tree, and finding the generators searches a function's text for
`yield`.

*What a link leaves out.* The library's archive holds a few large objects,
of which a program reaches little. On macOS a program is linked with
`-dead_strip`; on Linux and Windows every unit and the runtime are compiled
with a section per function and datum
(`-ffunction-sections -fdata-sections`) and linked with `--gc-sections` (but
not a debug build, whose debug information GNU ld would leave at address 0) and
`/OPT:REF`, which folds functions of the same code into one as well (ICF;
no metadata or witness table folds, as each names its type or points to its
metadata), but not in a debug build, linked with `/OPT:NOICF` so that a
debugger and a backtrace tell them apart (#762); wasm-ld leaves out what
nothing reaches unasked.
The witnesses of the library's errors — of `Error` and what it refines, for
each type of its that is one and is not generic — are its units' too
(#4312): a program that holds a `CryptoError` as `any Error`, as a failed
`try!` does to say it, makes the witness table, whose entries name them, and
reads neither the error's file nor those of `Error`'s defaults.

What the units' constructors register (the templates of arrays and
optionals) stays, as `.init_array` and `.CRT$XCU` are roots, and so does the
debugger's table of types (`llvm.used`, `SHF_GNU_RETAIN`). Linux programs
are not linked with `-rdynamic`, whose exported symbols would all be roots; a
trap's backtrace names their frames from `.symtab`.

*Libraries compiled optimized* (#298). A library's unit — the standard
library's, and each registry or git dependency's — is compiled optimized
in every profile, as Swift ships its standard library: a dev build calls
optimized library code, and only the program's own units are unoptimized
and fully debuggable. An optimized build compiles its libraries with its
own settings. An unoptimized one compiles them with
`BuildSettings.forLibrary`: the SIL passes of opt-level `s` (the
specialization pass for size, devirtualization, borrowing, the inliner,
closures, simplification and the ARC passes) and LLVM's for `-Os`, to a plain
object (no bitcode: an unoptimized link does no link-time optimization),
with the build's debug information. Its cache entry is keyed by those
settings (`option optimize=True`, `option sil=s`, `option clang=-g -Os …`),
not by the program's, nor by the profile's name; two unoptimized profiles
with the same checks and debug information share one entry. (The release
profile's library — `-O3`, ThinLTO bitcode, no debug information, no
`DEBUG` — is compiled differently, so has its own.)

*In parts* (#1192). LLVM has all of such a library to generate. A release
build leaves that to the link, which generates each module on one thread, and
the whole of it again when the program uses another name of it (the module's
key in `cache/thinlto` has what is used); with the library one module, most of
a release link was that one thread (#4324). So a large library is split after
its SIL passes (`UnitParts.emitLibrary`), as an optimized unit compiled again
is (`UnitParts.groups`, above): at most 16 parts of 60,000 SIL instructions or
more, each a run of its files, compiled side by side to objects of the one
archive (`std.o`, `std.1.o`, …). Each is compiled as soon as it is written
(`LibraryCompiler`), and the next is written once fewer than `-j` compile, so
that the IR of a few is held at once and not of all (#3921); the last one done
writes the entry, once the unit's records are known. How it is split hangs on
its code alone, not on `-j`. A linker takes from an archive the objects
something names, and the shared part registers what the library has for the
whole of it, so each other part names it (`EmitPart.anchor`) and it is never left out. The SIL
passes inline across the parts; LLVM does not, but for ThinLTO at a release
build's link. A library compiled optimized with no ThinLTO for an optimized
program (`lto = "off"`) stays whole, as nothing would. On a loaded 24-thread
Windows machine, a program whose package has a table of 1,200 C functions,
from an empty cache: 243 s before and 116 s in parts, its release build 129 s to
148 s (processor cycles 765 and 750 thousand million, the release build's
480 to 530: the parts are a gain of time, not of work). In parts too (#4324),
the release build of a package that prints one localized message
(`Sable.Globalization`, `Sable.Localization`; loaded, from an empty cache)
takes 126 s rather than 302 s (the library's code generation no longer waits
100 s, the link takes 36 s rather than 111 s), and once a line that calls
another function of the library is added 9 s rather than 121 s; its program is
2% larger, and 26 of the library's benchmarks linked so take 0.98 of the time.
With the standard library's entries there, as a release of the compiler has
them, 5.7 s and its release build 11.4 s.

*What a dev program gets from it.* Every check the profile asks for: the
library is parsed with the program's `DEBUG`/`RELEASE` and lowered from the
same compilation, so `assert`, `assertionFailure` and `#if DEBUG` in it
hold in a dev build as in the program's own code, and its exclusivity
checks, overflow traps and ARC checks are as the profile says.
`precondition` holds in every build. This differs from Swift, whose
library is built once, in release mode, and so keeps only its
preconditions: Sable compiles the library for the build's settings anyway,
so a dev program loses no trap by its library being optimized
(`a-dev-build-links-the-standard-library-optimized` of `incremental-tests.sb`).

*Debugging.* The archive keeps its line tables and debug information, its
compile unit marked optimized: lldb shows its frames with `[opt]` and says
once that the program "was compiled with optimization". A breakpoint in
the library's code stops there, the backtrace names its frames and the
program's, and the formatters show the program's values; in a library
frame some variables may be unavailable, and stepping inside it is coarse
(`a-dev-build-stops-in-the-optimized-library-and-shows-the-programs-values`
of `debugger-formatter-tests.sb`).

*Why both optimizers, and why for size.* The SIL passes are what make the
library's generic code fast: LLVM alone cannot see through value witnesses and
metadata. The specialization pass makes the instances the library's own code
needs. `-Os` runs as fast as `-O2` and is smaller.

*The cost: a library's first build* takes longer than an unoptimized one
would. It is paid once per compiler, target and settings, and every later
build links the entry; a release of the compiler carries the dev and release
entries prebuilt (`sable cache warm --output`), so a user's first build does not
pay it. A release build of the compiler verifies the library's SIL once, after
the passes ("When the SIL is verified", below).

*One witness-table convention (#299).* An existential has Swift's
layout, always boxed — the box, the value's metadata and a table pointer
per protocol — and every witness table is one inline list of entries in the
generic calling convention (docs/06 §6.2). A call through an existential is two
dependent loads, the table and then the entry, and an existential of one
protocol is three words, so copying one is cheap.

*The inline buffer (#299 step 2)* is not built. A value of up to three
words kept in the existential itself rather than in a box would save the
box's allocation, but an existential would then no longer be what SIL, its
ARC passes, the ownership checks and the interpreter take it to be — a
struct whose one counted field is a reference — and copying, moving and
destroying one would go through the value witnesses of what it holds. That
is its own change, to be measured on its own.

### Symbols

A program's symbols are its functions' and records' SIL names behind
`sable.` (#300), shortened, linked so that the loader has nothing to do
with them, and needed by nothing at run time:

- **Hidden.** Every definition a unit makes is `hidden` — a function only
  it defines, and a `linkonce_odr` one another unit may make too (a generic
  instance, a thunk, a type's metadata, a witness table) — and so is every
  declaration of another unit's, and the runtime is compiled
  `-fvisibility=hidden`. The static linker binds each reference and keeps
  one copy of each `linkonce_odr` definition; nothing is exported or bound
  by name as the program loads, and in the executable every one is a local
  symbol. C reaches a library through the functions it exports
  (`@export`), which stay visible, and a Sable shared library has records
  of its own (docs/06 §6.2).
- **An extension's member says its module** where the type is another
  module's: `Sable.Core.Int.tag$in$Two.A` is what `extension Int` of `Two.A`
  gives, beside `Sable.Core.Int.tag$in$Two.B`, so two modules that do not see
  one another may each give a type a member of one name (spec/SYNTAX.md §11).
  The module comes last, after the parameters an overload is told by. The type's
  own module's extensions name a member as its body does.
- **No two types have one name** (`TypeSymbol.path`, `SymbolPaths`), and the
  names of all that is made for a type begin with its own. One a body declares
  is named through the body, which says what tells it from its siblings, only
  where it has some: `App.f.S`, and of two `f`, `App.f$Int.S` and
  `App.f$String.S`, `App.f$Int$by$x.S` where the labels differ, and last a
  number. A closure is `$0`, `$1` in what it is written in, and a type an
  extension nests in another module's type is `App.$Theirs.Outer.S`. Two that
  had one name all the same are an error of the build.
- **Shortened by substitutions** (`SymbolNames`), as Swift's mangling is:
  a name is written chain by chain — a qualified name such as
  `Sable.Core.Collection` — and a run of a chain's parts is `~` and a letter
  for a module of the standard library (`~a` is `Sable.Core`) or a word
  names are full of (`~A` is `witnesses`, `~B` `generic`), or `~`, a number
  and `_` for a prefix of a chain the name has had before, numbered as each
  chain ends where it is four characters or more; a `~` of the name is
  `~~`, and an `@` (SIL's `@thick`, `@opaque(T)`) `~^`, since an ELF linker
  reads `name@version` as a symbol's version — lld truncates the name, and
  fails a shared library's link (a plugin's, `-shared`) on a version no
  script defines. `sable.witnesses.Sable.Core.ClosedRange$of$Int.Sable.Core.Collection`
  is `sable.~A.~a.ClosedRange$of$~M.~a.Collection`; most of a program's own
  names have nothing to substitute and are as they were. The emitter writes
  SIL names throughout and shortens every `@"sable.…"` last; a backtrace
  reads a symbol back with the same tables (`runtime/symbols.c`), and the
  debugger names functions by their DWARF names, which are not mangled.
- **Strippable.** `strip = "local"` in a profile (§5.2.11) leaves the local
  symbols out of the link (`-x`, `--discard-all`) and keeps the debug
  information: a trap's backtrace then names a frame by the subprogram its
  address is in, read from `.debug_info` (the `.dSYM`'s on macOS) — its
  DWARF name, `App.inner at main.sb:4:5` — and lldb finds it as before. On
  macOS a package so built has its `.dSYM` made beside it, which the
  backtrace reads; the debugger reads the objects, as without.
- **Relative pointers.** The records' pointers to data are distances from
  the field on macOS and Linux (docs/06 §6.2, "Relative pointers"), which
  the static linker resolves: no rebase at load time, and records that hold
  nothing else are read-only data. Pointers to code stay absolute.

### The build cache

What a build makes that does not depend on the program — the C runtime's
archive, the standard library's, and each registry or git dependency's — is
kept in `$SABLE_HOME/cache/<key>/`
(default `~/.sable/cache`), shared by every project and every build, and made
lazily the first time a target and profile need it. `target/` keeps only the
project's own units. An entry is a directory: the archive, the object it
archives (a static library C links takes that whole), the library's `.abi`
record of the types it laid out, its `.asks` of a program's types (above),
the declarations a program takes from it, `<unit>.symbols`, and `entry.txt`, the key it was
made for, the profile of the build that made it, and the name and size of
each of those files.

A **dependency** from a registry or git — one whose own dependencies are too
— is a library unit like the standard library (`UnitPlan.Package`): its
archive and symbols go in an entry of the shared cache, so a dependency
that two projects use, at the same version, for the same target and
profile, is compiled once (`BuildCacheTests`). Beside it is a second,
smaller entry (`interface` in `sable cache list`) holding the unit's
interface file — its declarations with the bodies other units do not need
blanked, which the build binds a kept unit from — keyed by its source and
what it is parsed for alone, since that is all it depends on: a project
that has never built the dependency finds it there, and neither parses its
bodies nor works its interface out. A package of the workspace — a path
dependency — stays a unit of the project, its object in `target/`: it
changes as the project does, is used by that workspace alone, and is named
in diagnostics and debug information relative to it; the shared cache
would only fill with versions nobody else can use.

The key is a SHA-256 over:

- the package's name and version, and its source checksum — every file's
  name and text (a module's of the standard library: its own, parsed for the
  target and profile);
- the **compiler's identity** (`CompilerIdentity`): a hash of its version and of
  its executable's bytes, which embed `lib/`'s source and the runtime's, and of
  the files `SABLE_LIBRARY_SOURCE` has it read instead — so a
  compiler rebuilt with any change, even under the same version number, finds
  none of the entries an earlier build of it wrote;
- the target triple;
- the settings the library is compiled with (`BuildSettings.forLibrary`),
  which are not the program's in an unoptimized build: the opt-level and
  the SIL passes it picks (`s` for every unoptimized profile), debug
  information, link-time optimization (bitcode or not), exclusivity,
  overflow and ARC checks, `debug-assertions`, reflection,
  position-independence, and the LLVM library's version (`llvm=sable-llvm
  23.1.5`). No C compiler's is among them (§5.8). The profile's name
  is recorded, not keyed, so two profiles that compile the library the same
  way share its entries;
- the enabled features, and the keys of the entries it was compiled
  against: a dependency's, the standard library's and those of its own
  dependencies; a module's of the standard library, those of the modules it
  imports (Sable.Core depends on nothing kept);
- and the fingerprint of the conformances the program's extensions declare
  of the types the library can see, its own and those of what it depends on,
  whose metadata lists them — none, in most programs, so they all link one
  archive. A conformance of a type of the program's own (`@derive`) is not
  among them: the library names no such type, and stays the entry it was
  (#1413).

An entry is made in a temporary directory beside where it goes and renamed
into place, so builds running at once and the language server see it whole
or not at all; two builds that need the same entry at once each make it,
and the first to rename keeps it. A write that fails while one is made fails
it, and one that cannot be renamed into place (Windows refuses while another
program has a file of it open) is tried again for two seconds and then fails
the build with the system's reason (#2314). An entry that has lost a file
since, or has one of another size than `entry.txt` says, is moved away and
made again by the build that needs it (#2312). A unit whose archive does not link, or
whose `.abi` disagrees with the program's, makes the build compile the
program whole, as with any unit: a note names the two units and the type, and
with `-v` what each has of it. Only the units of the build are compared:
another toolchain's in the same `target/` have other keys (#1755).

`sable cache list` shows the fetched packages, and the entries summed up: a
row for each kind of a package's, target and profile (the runtime's too) with
how many there are, their size and when one was last used, and one row for all
that other builds of the compiler made. With `-v` it shows each entry, and
where two are of the same package, target and profile, what tells each from
the others: a version, a flag, a module, a feature, as in `(release, -flto)`
(#1412). Its JSON has each entry either way. `sable cache
prune [--max-age 30d]` removes the entries another build of the compiler
wrote, its records that a library checks cleanly and its library symbols
(`library-checked/` and `library-symbols/`, below), the entries, packages
and evaluated manifests no build has used in that many days (default 30; a
build notes that it used one at most once an hour, so one stays up to an hour
longer than that, but for `--max-age 0`, which removes all),
entries that lost a file, and what an interrupted build left
half-made: a `<hash>.tmp-<pid>-<machine>-…` directory whose process is gone, or
that is older than a day. The cache may be shared by several machines or
containers, as a volume for `$SABLE_HOME` that CI jobs mount is, where the file
system renames a directory in one step: `<machine>` says whose process it is (a
hash of the host's name and, on Linux, of the start of the system and the
process namespace), and another's is judged by the day alone (#2322). A build removes those too as it starts, and `sable cache
list` counts what is unfinished, being made or left, and what is broken in
its last line (#1414), and the records kept for each compiler, those two and
the identities (`compiler-identity/`, a file for each executable, and on
Windows for each answer of the C compiler about itself, which is not started
to ask again while it is the same file; `prune` removes them by age), which can be most of a cache where the compiler is
developed (#2315). The library's files written out for debuggers in
`$SABLE_HOME/sources/`, a directory for each text a file has had, are listed
there too: `prune` removes those that no build described in as long, except
this compiler's own library's, which the units kept in the cache name, and a
build that describes one again writes it again. `sable cache clean` removes
everything, the records and those files too. Each is renamed out of the way before it is deleted, so that no build
finds half of one. What cannot be removed, as a file another program has open
on Windows, is named with the reason and not counted: a warning of `prune`,
an error of `clean`, which then exits with 1 (#2313). `sable cache warm [--target <triple>]
[--profile dev|release]` makes the entries a build for that target and
profile needs now: the runtime, and every module of the standard library
(`--import <Module>` for that one and what it imports). With
`--output <dir>` it writes them to `<dir>` instead: a release of the compiler
carries the host's Sable.Core alone, for the dev and the release profile, in
a `cache/` directory beside `sable`, which is read as
prebuilt and never written (`tools/release/package.sh`), so a first build
on a fresh machine compiles only the program, and the modules it reaches
that Sable.Core does not, each once for all that come after: with Sable.IO
five modules, 16 seconds in a dev build and 12 in a release one at `-j 2`.
What is wrong in the program is said before any module is compiled for it.
Each module is kept as soon as it is made, so a build that is stopped leaves
the next one less to do.
(All of the modules are 1.2 GB for the two profiles, 0.4 compressed; those
five 60 and 21 MB, Sable.Core 19 and 6.) The release
profile's is `-O3` with ThinLTO, which is what a package's release build is
unless its manifest says otherwise. Another target's entries are
made in the user's cache on first use.

**Nothing to build.** `cache/builds/<program>.txt` says what the last build of a
program was made of (the settings, and each unit's files), the program's size,
time and hash, its warnings, and the names of what its link wrote beside it: a
PDB, a DLL's import library, a `.dSYM`. A build of the same with all of them
there does no more than say the warnings again. One of them that is gone, or a
program that is not the one written, is linked again of the objects kept
(#4379).

**Two builds of one package at once.** Those of one profile and target come one
after the other: each holds the system's lock on `cache/.lock` while it looks
at what is kept, compiles and links, and one that has to wait says so
(`Waiting for another build in 'target/dev'`), then keeps what the first made
(#4381). Of another profile or target, whose cache is another, they run side by
side. The lock goes with the process that holds it, whatever ends it. Where a
file system or a system (WASI) has no locks, or the folder cannot be written,
none waits: two at once may then compile the program whole, having said that
the units did not link.

**The same bytes.** A release build of a package is the same, byte for byte,
in whatever folder it is made and whatever the cache held: the program, its PDB
and a library alike (#686). A dev build made again from nothing in the same
folder, with the same `$SABLE_HOME`, is the same too; in another folder it
differs, since its debug information names its source files by where they are.
This is of one compiler, one target and one system's libraries and SDK.

What `target/` held can make a difference to a dev build, to the order of the
code: a unit compiled again is split in parts ("Parts", above), which it was
not the first time. An optimized unit is written in the order of its
functions' names, and a large one (from about 120,000 SIL instructions) in the
same parts ("Optimized units in parts", above), the first time as after an
edit, so a release build is the same after an edit too (#4297, #6795).
`sable build --from-scratch`, in any profile, uses nothing that is kept of the package, nor changes it: it makes
the program that a build with no `target/` makes, and takes as long. It is
the one to publish from a folder that was built in before. The libraries
kept in `$SABLE_HOME` are used: each is made from nothing once, for its key.
`reproducible-build-tests.sb` holds it.

**The library, known to check cleanly.** A standard library unit in the
cache with its symbols, made for a program that extends nothing, is proof
that the library's files — Sable.Core and the modules imported, for that
target and profile — bind and lower without a word: the build that finds or
writes it (and `sable cache warm`) records them in
`$SABLE_HOME/cache/library-checked/<compiler identity>/`
(`LibraryCheck.markChecked`), as a build or a `sable check` that checked the
library whole with nothing to say does (`LibraryCheck.passed`). A record is of
one set of modules, and beside them is a list of all the files found to check,
of any set (`LibraryCheck.isCovered`): a module sees none it does not import,
so a set that is new, as a program's that imports one module more, is known
where each of its modules is there whole, with all it imports, and every file
is on the list. The identity is that of the compiler's executable: of a library
read from a checkout (`SABLE_LIBRARY_SOURCE`) a record is named by the contents
of its files too, and a file is on the list with the contents of its module and
of all that one imports, so that an edit to one module has that checked again
and those that import it, and no other (`LibraryCheck.nameOf`, `wholeNameOf`;
`--timings` names each `library module checked`). `sable cache prune` drops
those not written lately, which each edit leaves some of. A fresh process then checks none of it again for a
program that cannot change how it binds or lowers
(`Compilation.reachesIntoLibrary`): a build of one file and `sable check`
bind only the program's bodies, and lower only the library functions it
reaches. `sable check` looks further at a program that does extend the
library's types: where no body of the library can see what it gives them,
the library is left alone as well (`LibraryCheck.checkFor`, `closely`), and so
are the modules a module of the library imports, where that one is checked from
its files (`sable check lib/Sable.Text`); a
build, which makes code for those types, does not. Where the library is not
known, its bodies are checked after the program's, and only once those have no
error (`Pipeline.bodiesChecked`, `after`): a program with one would have the
library checked each time, and never found to check. A check that keeps what it finds of
a program's bodies ("The bodies of a program, kept", below) has the library
checked before the program instead, by itself (`Pipeline.learn`): found with
those of the library, they could not be kept, and the next check would begin
again. The build that checks the library whole, the first in a cache (or
each, with `SABLE_CHECK_LIBRARY` set), then compiles the program again
that way before any pass, so that it builds the same program as every build
after it (#750): lowered whole, the passes met the library's functions in
another order and numbered what they made otherwise. The **language
server** checks no more than a build does: its SIL checks — use after move,
overlapping accesses, roots — lower the package with the library on demand
(`LibraryKnowledge.of`), and a server that checked the
library whole with nothing to say records it for the next. Its compilation
still declares the library from its source, so go-to-definition and hover
land in the library's files as before. The editor's files are parsed with
neither `DEBUG` nor `RELEASE`, so they are recorded apart from a build's.
Measured on a small file (`"a,b".split(",")` and an interpolation), a fresh
`sable lsp` built Release, on a loaded machine: the first diagnostics (the
type errors) come 0.7 s after the file is opened, before and after; the
complete ones, with the SIL checks, 5.3–5.6 s after with the library
checked whole (lowering 4.6–4.9 s), 2.6–2.9 s once it is known (lowering
1.9–2.1 s). A dependency's files read from disk are library files to
these checks: the package's own are its documents and what its generators
write (`Analysis.isOwn`), and `LibraryCheck.checkFor` records any library file
that is not the standard library's by its name, features and text, so a
dependency known to check cleanly with the package — a server that checked
it whole found nothing — has its bodies left alone too, until its text
changes. Since a unit binds only the members of other files it reaches
(above), the same small file's checks lower in 0.46–0.47 s against
0.60–0.62 s before, and complete 1.1 s after the file is opened (load
average about 10); a first server, with the library not yet known, lowers
it whole in 1.7 s. A build's records are not the server's: its files are
parsed with `DEBUG` or `RELEASE`, so the server learns its own.

Where only some of the files are on the list, `sable check` binds and lowers the
bodies of the others alone (`LibraryCheck.skippedInPart`, #6615): of a workspace
whose packages import ever more of the library, each module is checked once.

Beside the list is `<name>.functions` (#6586, `LibraryFunctions.sb`): what root
inference said of each function of the library that a check lowered. A check needs no more of a function of a library known to check, so
the next, of any program, lowers none of them, where they
and what they are generic over are the library's own. An instance of a type of
the program's is not kept, as another program may have another of its name. The
file has the key of the list, so of one compiler with one library, target and
profile; what is found of a function does not hang on which other modules a
program imports. It is written after a check that found nothing wrong
of a program that cannot change how the library lowers, holds with each function
all those it calls, names how many it has, and is not read where that is not so.
It grows to 40,000 functions, and no further. The SIL checks of a package of
3,600 lines after an edit of a body went from 1.18 s of processor time to 0.26
(docs/selfhost.md, "What the commands cost").

Measured (#182), `sable` built Release, on a machine under a load average
of 10–35, so the times are rough:

| Build | Before | Cold cache | Warm cache |
|---|---:|---:|---:|
| `examples/01-hello.sb`, `sable build -O0` | 5.4 s | 6.2 s | 1.1 s |
| the same, `-g` | 5.3 s | 5.8 s | 1.1 s |
| the same, `-O2` (whole, as before) | 7.0 s | 8.0 s | 7.0 s |
| `examples/ssg` as a package, dev, clean `target/` | 7.7–8.3 s | 10.1 s | 4.0–4.5 s |
| the same, release (`lto = "thin"`), clean `target/` | 10.4 s | 12.9 s | 5.5 s |

"Before" had the runtime cached and nothing else; a warm cache leaves a new
project's first build its own unit to bind and lower against the library's
source, which is #182's later stages. The benchmarks are optimized single
files, compiled whole as before; their times are unchanged.

**Measured** (#182) on `tools/incremental/genworkspace.py`'s workspace (100
packages, 110k lines, 102 units), `sable` built Release, on a machine under
a load average of about 130 — so the times are rough; the unit counts are
exact. Before is keying by the whole program's interface, after is keying by
dependencies and binding kept units from their `.sbi`:

| Edit (dev profile)                          | Units before | Units after | Before  | After   |
|---------------------------------------------|-------------:|------------:|--------:|--------:|
| A function body (pkg50 / pkg0 / pkg99)      | 1            | 1           | 4.8 / 8.9 / 5.4 s | 3.5 / 2.5 / 3.4 s |
| A new public function in a leaf (pkg99)     | 102          | 2           | 19.3 s  | 2.7 s   |
| … in a package half the others use (pkg50)  | 102          | 51          | 20.1 s  | 10.9 s  |
| … in the package every other uses (pkg0)    | 102          | 101         | 18.0 s  | 14.7 s  |

Of a body edit, parsing fell from 0.37–0.59 s to 0.15–0.30 s (496 of the
501 files are parsed from interfaces) and binding from 1.1–2.3 s to
0.5–0.9 s. `IncrementalTests` counts the units each kind of edit compiles.

*A member that is a library alone* is only type-checked by `sable build`,
its files and its dependencies' as one program, and what that says is kept
in `target/<profile>/cache/checked/<member>.json` by the text of those files
and what they are parsed with, as `sable check` keeps its answers in
`target/check/` (#1681). A build whose files are those of the last says the
same again and parses, checks and lowers none of them; `-v` says it as `cache
<member> check: hit`. Before, each build checked and lowered every such
member: on the workspace above, unchanged, `sable build` took 16 min 20 s
and takes 12.5 s (Windows, one run before and three after, on a machine
several other builds were loading, so the times are rough; a first build is
as long as before, 14–16 min).

### The library of a checkout: `SABLE_LIBRARY_SOURCE`

A compiler carries its standard library and runtime, as `#embed` constants.
With `SABLE_LIBRARY_SOURCE=<root>` set, it reads a checkout's instead:
`<root>/lib/**` (the library's source, `lib/package.sb` among it, and its
generators) and `<root>/runtime/*` (the C, and `runtime/browser/`'s modules),
from disk, under the names the embedded copies have. One place
decides where they come from, and every reader goes through it
(`LibrarySource`, `compiler/src/Symbols/LibrarySource.sb`). Its files, by
name and content, are hashed into the compiler's identity, with a mark that
it reads a checkout: nothing the build cache holds from the embedded library
is used with it, and two runs over the same files share their entries.
(`sable --version` says the executable's own identity, with a checkout or
without.) Among
them the library's own unit: a build that finds it kept declares the library
from the symbols beside it (`std.symbols`), as with the embedded one, and the
first build of a library changed declares it from its source. A root that
is not a directory, has no `lib/package.sb`, `lib/Sable.Core` or
`runtime/sable_runtime.c`, or cannot be read is an error (exit status 2),
never the embedded library instead. It is what lets a released compiler
build `compiler/` against the checkout's library (docs/selfhost.md,
Bootstrapping).

A file on disk may declare a module `Sable` or `Sable.*` only in the `lib/` of
that checkout, or of the one a command is run in, or that an editor has open;
any other is refused (S2012, #2666), whatever its package is.

### Shared libraries (#6554)

A machine whose programs are all written in Sable, by one compiler, holds
the standard library, and each package they share, once per program. With
`shared-libraries = true` in the profile (`Profile`'s `sharedLibraries:
true`), or `--shared-libraries` on the command line of `sable build` and
`run`, a package's or a file's, a program is linked against its libraries as
shared ones instead. Any package can be one: its author has nothing to
declare or to list. Static is
the default, and a build that does not ask is what it was: the same IR, the
same objects, the same keys. Linux alone has them now; another target is
refused, and so is a program that loads plugins, is one, is built with
`--hot`, is a library C links (`--emit dylib|staticlib`), or names another
runtime profile than the full one: each would have a runtime of its own, or
a table of the runtime's symbols in the wrong image.

It is not `--emit dylib`, a library for C, which has a runtime inside it and
exports only what `@export` names. A shared library here is a unit
of separate compilation, linked apart, and speaks Sable's own ABI, which is
not stable. What keeps two that disagree apart is a key, in the library's
name.

**What is built.** A library is compiled *in a build of its own*: of its own
files and of those it depends on, never of a program's. So nothing of a
program is in it, or in its key, which is what lets every program use one
file. Every package a program depends on, directly or through another, is one,
each `lib<package>-<key>.so`, wherever its source is from: a path, git or a
registry. No manifest lists them, and only the program itself is in the
executable: where its own package has a library too (`src/lib.sb`, or a
`.library` target), that is one more shared library, which the package's
programs have in common. A package that cannot be built so stops the build,
which names it and says why.

A package that is a library alone is built by itself: `sable build
--shared-libraries` in its folder makes its library, and those of the packages
it depends on, in `target/<profile>/`. It is the very one, under the same
name, that the build of a program makes of the package, in whichever folder
either is. With `--message-format json`, an artifact of the kind `library`
says where it is.

The first is the standard library: every module of it and the C
runtime, `libsable-std-<key>.so`, since the two call one another and a
process can have one runtime. The first build that needs it makes it, in two
entries of the build cache: the library's unit, as a static program's is but
of every module, and what was linked of it, the shared library and
`exports.txt`, the names it defines, read back from its dynamic symbol table:
what the linker did is what a program may count on. A program's build copies
the library beside the executable, which finds it there (`$ORIGIN`).
Programs installed together need one copy of it, in a directory the loader
looks in (`/usr/lib`), as of any shared library.

Making it is a compile of every module, minutes and gigabytes of memory where
it is optimized; it is made again only for another compiler, target or
profile. Of several builds at once that need the same one, the first makes it
and the others wait for it.

Each package's follows, after those it depends on (`SharedLibraries.all`),
compiled by itself (`IncrementalBuild.build`, of its files and its dependencies'
alone) and linked against the libraries that have the rest, every name it uses defined by
one of them (`-z defs`). The C libraries its manifest and its build script
name are linked into it, not into the program. All of its modules are in it,
whichever the program uses. Its entry has the library, `exports.txt`, the
unit's records (`.abi`, `.symbols`, `.asks`, `.roots`) and the package's
interface (`package.sbi`, as `.sbi` above), which are all that a program is
compiled against: what is compiled is the interface's text, which has no body
that is not part of it, so nothing else of the source can get into the program
(`ProgramSources.blanked`). Its files are named by the package
and its version (`shapes-1.0.0/src/lib.sb`), not by where they are, so that
two workspaces that use one package have one library.

A registry's or git's package, with none on disk among those it depends on, is
compiled as it is in a static build: whole, and optimized in `dev` too. One on
disk is compiled as the program's own code is (#6588): in `dev` unoptimized, to be
debugged, and in both profiles in parts (*Parts*, above), which are kept for
the next build in the project's `target/<profile>/cache/shared/<package>`. After a
change the parts it reached are compiled, and the library is linked of all of them.
In `dev` only the bodies it reached are checked and lowered, as of the program's own
code (`KeptParts`), where it reached nothing the library has for other images:
the tables of its types, which are made of its declarations, and the bodies others
copy. Where it did, and in `release`, the unit is checked and lowered whole. What the
parts of an optimized one inline of each other is what a workspace's do.
It is in its parts from the first time it is compiled, where a unit of the
program's is whole or in groups then: it is one unit however large the package is, and
its first change would else compile all of it once more.
Of a library's parts in `dev`, the shared one has the records of the types and
classes the package declares, and every other declares those it names
(`ModuleFacts.tables`); a program's parts write each what they name, as the linker keeps
of it what is reached. A record leads to those of its type's fields, and so to
most of a package's types. A part kept that takes one the shared part has no more is
written again. What several parts have, an instance of a generic, the link keeps once,
and `--gc-sections` drops what only the others used.

**How a program binds to it.** A program's units are compiled as in any
separate build, optimized ones too: nothing of a library is compiled whole
with the program, and `lto = "fat"` is thin (none with debug information).
Once a unit's module is built, what it has that the
library exports is made an import (`LlvmNative.takeImports`): a
declaration is looked up by the loader rather than bound in the image; a
definition every unit may have a copy of becomes the library's, a type's
metadata a declaration, a function's body one LLVM may inline and does not
write (`available_externally`). So an instance the library made is the
library's, and one it did not is the program's own. A call over the edge is
a call through the loader's table, one indirect jump.

**What is exported** is every function, witness table, metadata record and
global that one unit of a static build could name of another: what is
`hidden` there is `protected` here, seen from outside and still bound inside
the library as if hidden, so that the library's own code is no slower.
Nothing outside can take a name's place, but for a record two libraries may
both have (docs/06 §6.3). A library also makes what a program
might ask of its types (`SilGen.serveOthers`): the witness tables,
describers and boxers of each of them, for every protocol the library sees,
which in a static program the unit it starts in makes once some code casts
to the protocol. Of a type, a protocol and what says that the one conforms to
the other, each may be another image's: the one that has any of the three
makes them (`SilGen.isServedElsewhere`), and one that has none of them leaves
them to those that do. Nor is made again what a library linked against
exports already, an instance's tables, boxer or describer
(`SilUnit.isMade`): a library of one class would otherwise have the tables of
every instance the standard library has. What an
image registers of its types with the runtime (docs/06 §6.3) stays its own.

**What may be inlined over the edge** is what already crosses units: the
bodies of generic functions, those with an autoclosure (`isCopied`) and the
others an interface has, the layout of types, the values of constants. All of
it is in the key.

**The key** is of the library's interface, and of all that what is linked
against it may have taken of its source (`SharedLibraries.interfaceKey`), so
that a library whose other bodies changed is of the same key, and serves the
programs that are there:

- the compiler's identity, the target, the settings that change code
  (`codeOptions`), and the features turned on;
- every file's interface, token for token, with the bodies in it, and what those
  embed; but not where in the file each thing is;
- what the unit's records say: the layout of its types, the values of its
  constants, what its functions were found to do that a caller is compiled by
  (`.roots`), which of its globals a program starts with;
- every name the library exports, and what its types' records say they conform to;
- the C libraries it links, and the keys of the libraries it is linked against.

Where there is doubt, it is in. So a key changes for more than what breaks a
program: a function added, a private one too, since a body of the interface
may call it; and a changed body that uses an instance of a generic type the
library did not have. The package's version is not in it, so that a patch
release can take the place of the one before. Nor is a line of its source: what
a program has of those, in the traps and the debug information of a body it
copied, is as of the version it was compiled against. The standard library's key
is of its whole source, which is the compiler's.

What an entry of the cache is found by is another key, of all the library is
made of. A library is linked under that, what it exports read, and its own key
then written over it (`ElfLibrary.renamed`), which takes no second link.

The key is part of the file's name and of its `soname`, so that a
program names the one library it was built against, and libraries of two keys
are there side by side. It is the ELF version of
every symbol the library exports as well, but for the types' records, so that
another library put under that name is refused too. Either way the loader stops before any code runs,
and says which library was wanted, by its package and its key:

```text
app: error while loading shared libraries: libsable-std-8d1f0c52a7b3e964.so: cannot open shared object file: No such file or directory
app: /usr/lib/libsable-std-8d1f0c52a7b3e964.so: version `sable-std-8d1f0c52a7b3e964' not found (required by app)
```

`sable libraries <program>` says the rest: every library a program needs, where
it is, and of one that is not there which others of its package are; `--sysroot`
where the program is of an image, whose folders are under it.

There is no other compatibility: a library and a program built by another
compiler do not go together, and are built again.

**Installed libraries.** `sable install --libraries <dir>` puts a package's
library in a folder of the system, with those of the packages it depends on, and
`sable build --installed-libraries <dir>` builds a program against what is there,
with none of the packages' sources (`InstalledLibrary`). That option is the one
thing that says where they are: no variable, no folder looked in besides, no file
of the machine's. The program is given the folder to find them in as it runs
(`RUNPATH`, after its own; without the `--sysroot` it is under), and nothing is
put beside it but the library of a package that is not there. The folder has

- `lib<package>-<key>.so`, what a program needs to run, of any number of keys;
- `interfaces/<package>/`, what it needs to be built, one of each package, the
  last installed: `library.json` (the version, the library and its key, the
  compiler, the target, the features, the packages it depends on, the key of
  each and which of them it hands on, docs/08 §8.2), the package's files as its interface has them, with their bodies blank,
  what its generators wrote among them, its `generators/`, what those files embed
  and generators read, and the records of its unit.

`--target` and `--sysroot` are for `sable install --libraries` what they are for a
build (#6606): a system's libraries are made on any machine, `sable-std` among
them, and its programs built with the same two. A folder is of one target; another's
library is not put there, nor a program linked against it. Which C library one was
linked with, and where that was, is in no library's own key, only in its entry's in
the cache, as nothing of it is in what a program is compiled against.

A dependency is taken from there by its name, wherever the manifest says its
source is — a path, git, a registry — which is then not looked at, nor
fetched; a member of the workspace never is. It has to be a version the manifest
takes and to have the features asked for; that is an error, not a reason to build
another. No lock file is written, as what the system has is no one's to lock. The
program is held to what it shares with its libraries: the compiler, the
target, and of its profile `debug-assertions`, `deny-reflection` and
`arc-checks`; how else each is built is its own. Each library names the keys of
those it was linked against, and one of them being another now is an error that
says which package is to be installed again. `docs/11-shared-libraries.md` is the
guide for authors and distributions.

`sable test` links a package's tests statically, whatever the profile says, with
`--coverage` too.

**What is refused besides** is a program that separate compilation cannot
build. A static build compiles such a one whole, with the library's source; a
program with shared libraries has the library already, so its build stops and
says what could not be lowered on its own: known of a program that is right
are a `deinit` that may read a global, of a type declared in a function, and
a global of the program's own whose initial value may need itself.

**What it saves and costs**, measured on x86-64 Linux (Ubuntu 24.04), both
built by the `release` profile, stripped. *hello* prints a line and waits for
one; *edge* is a program of casts, reflection, JSON and tasks. Memory is what
belongs to the process alone while one runs, then while two do
(`smaps_rollup`, private pages); the start is the median of 200 whole runs.

| | file | private memory, one | of each of two | whole run |
|---|---|---|---|---|
| hello, static | 158,360 | 0.5 MB | 0.2 MB | 0.8 ms |
| hello, shared | 12,064 | 14.4 MB | 1.4 MB | 4.2 ms |
| edge, static | 1,157,840 | 8.2 MB | 7.3–9.3 MB | 1.8 ms |
| edge, shared, before the tables were distances (#6587) | 149,152 | 27.8 MB | 14.5 MB | 6.3 ms |

The library is 93.8 MB stripped: every module, as no one program
decides which are left out. So sharing the standard library alone saves room
only where many programs, or large ones, are installed: about a hundred like
*edge*. Making it took about three to four minutes and 9.8 GB of memory
optimized (`-j 6`), two and a half minutes for `dev`.

It is with packages that it pays. *window* lays out, draws and encodes an
Anbu document of a text and a button. *Den* is an IDE on Anbu, its own
library, and thirteen packages of Platform, without a line of any of them
changed; *its tests* are a second program, which drives it with no window. Those of
Den were measured before #6587, which takes 3 to 5 % off a library.

| stripped | static | shared |
|---|---|---|
| window | 29.3 MB | 0.6 MB |
| Den | 135.6 MB | 0.9 MB |
| its tests | 142.0 MB | 1.5 MB |
| the standard library | | 93.8 MB |
| Anbu | | 83.2 MB |
| Den's own library | | 50.1 MB |
| thirteen packages of Platform | | 53.9 MB |
| all | 306.9 MB | 284.0 MB |

| | static | shared |
|---|---|---|
| window, whole run, the least of 150 | 6.7 ms | 22.0 ms |
| window, private memory of each of two | 4 to 5 MB | 10 to 12 MB |
| its tests, started to list their names | 10.6 ms | 22.7 ms |
| its tests, two of them at once, private memory | 320 MB | 345 MB |

Most of the start, and of what is private though the file is shared, was
relocations: addresses in metadata and tables, which the loader writes as it
loads a library, the same for every program however little of it it uses. Those of
tables and records are distances now, which it has nothing to write for (#6587,
docs/06 §6.3). By the `release` profile:

| relocations in the standard library | before | now |
|---|---:|---:|
| witness tables, value witnesses, metadata, conformances, what is registered | 88,794 | 0 |
| constants with no name (a string literal's metadata, arrays, pointers to records) | 31,544 | 5,578 |
| globals and the runtime's own | 4,390 | 3,333 |
| all | 124,728 | 8,911 |
| pages written | 1,384 | 48 |
| all in Anbu | 160,790 | 14,527 |
| pages written there | 1,370 | 84 |

What the loader does for *window* is under a third of what it was (0.8 against 2.8 million
cycles). What is left of the difference to a static program is mostly the program's: it
sets up every global of its packages as it starts, where a static one has only those it
reaches (148 against 35 million instructions).

A call over the edge, of 200 million in a loop that each wait for the one before, the
least of 7 runs, `release`; both functions multiply, add and mask:

| | static | shared |
|---|---|---|
| a function that is not inlined | 0.78 ns | 0.77 ns |
| the same, called inside its library | 0.78 ns | 0.77 ns |
| an `open` method of a class of the library | 0.89 ns | 0.87 ns |
| a function that a static program inlines | 0.22 ns | 0.76 ns |

So the jump through the loader's table costs nothing that can be measured beside a
call; not to be inlined does, of a function that does next to nothing. (The `open`
method's code is the same as before the tables of a shared library were distances; where
the linker puts it moves its time by a tenth of a nanosecond either way.)

A program on shared libraries is built again faster after a change to it, as it is
linked with nothing of theirs. A change to a package costs what it does in a static
build and the package's library linked again, which in `dev` has all its debug information.
A static build cuts a workspace's package into several units, 17 of Anbu, and a library is
one, so more is read back of what the last build kept. In `dev`, of Anbu's *hello*, built
for Linux from Windows, the standard library's own build among it the first time (#6588,
`-j` of 24 on a machine 80 to 99% busy with other work, processor time beside):

| | static | shared |
|---|---|---|
| all of it | 257 s, 604 s | 364 s, 1061 s |
| after the first line of Anbu | 29 s, 16 s | 35 s, 23 s |
| after the next ones | 5.5 to 6.6 s, 8 s | 18 to 19 s, 24 s |
| after a line of the program | 22 s, 54 s | 6.5 s, 9 s |

Of the 18 s, linking the library is 3.1 s; what is not in a static build is mostly the
declarations, constants and keys of one unit of 20,000 bodies.

### Dependencies by name (#182, stage 9)

Keying a unit by the whole interfaces of the units it depends on compiles
again every dependent of a package when anything another unit could see of
it changes — a new public function in the package every other uses compiled
101 of the 110k-line workspace's 102 units. A unit is now keyed by what of
its dependencies it may use, declaration by declaration: the fine-grained
dependency tracking of a query engine, recorded where the interface is
worked out rather than by a long-lived process.

*What is recorded.* With each file's interface (`FileInterface`, kept in
the unit's `.sbi`), `InterfaceFingerprint.of` writes:

- for each top-level declaration other than an extension, a
  `DeclarationPrint`: the name it declares, the fingerprint of its own part
  of the interface (its signature, its members, and the bodies other units
  lower — generic, `const`, kept by an attribute — with the positions the
  file's fingerprint has; how a body that is left out is written, `=> e` or
  a block, is left out with it, #1087), and the names that part mentions. A declaration
  that may matter to a unit that never writes its name — an operator, a
  global or constant (whose initial value the entry unit runs), `fn
  Type.method`, anything not recognized — is named `*`;
- the file's *uses*: every name it writes, bodies included — an
  identifier, or a keyword, which names a declaration too (`struct get`,
  or a free function `region`, declared in backticks and called as
  `Words.region()`); a name a part of the interface mentions is counted the
  same way.

*The key.* `IncrementalBuild.dependencyKey` takes, for unit *u* and each
unit *d* it depends on (`UnitGraph`, as before):

- *d*'s whole interface when *u* holds the entry point (it sets up every
  global and so reads every unit) or shares a module with *d* (what one
  declares there the other sees as its own);
- otherwise *d*'s modules and the fingerprints of the declarations *u* may
  use: those named `*`, those whose name *u* uses, and, closed over, those
  whose name a selected declaration mentions — a function's result type, the
  class a subclass names, a generic body's callees — across all of *u*'s
  dependencies, until nothing new is named.

A declaration taken is taken with the scope of its file
(`FileInterface.scope`): a hash of the file's module, its imports and what
`public import`s hand on to them, in which the names it is written with are
looked up. `struct U: Named` reads the same whichever module `Named` is of,
and is another type (#6655): up to 0.29.0 a unit using `U` was reused, and the
program was the old one. So an import added to a file compiles again the units
that use what the file declares; one using other files of the module is
reused. An extension's shape, and with it the conformances, has it too.

The language calls some members with no name written: `for` calls
`makeIterator` and `next`, a set `hash(into:)`, `"\(x)"` `format`, and a
generic function what its constraints require. They all meet a protocol's
requirement. A protocol of the program mentions its requirements, and a
type's print its generic members; so a member of an extension of a type
that conforms to something, or that such a type inherits or conforms to, is
reached by the type's name as well as its own (`ConformedTypes`, #2937),
and by every dependent where the program does not declare the type.

Names are compared as written, without modules: a name *u* writes that is
some other declaration's too only costs a compilation that was not needed.
A declaration added, removed or changed in *d* changes *u*'s key exactly
when its name is among those, so an addition that could change *u*'s
overload resolution or name lookup (it has a name *u* writes) compiles *u*
again, and one *u* cannot see does not. What is not by name stays as it
was: a unit is keyed by every extension of the units it depends on and by
every conformance an extension declares (above, "Dependents only"), and the
units' ABI records are compared before the link, which compiles the program
whole if two units laid a type out differently.

*Why not a query engine with red-green marking.* The work a red-green
engine saves over these keys is recomputing fingerprints that did not
change; here that is the interface phase and the key computation, 45 ms and
33 ms of a 2 s build on the 110k-line workspace. What it decides — which
units' code is stale — is what the keys decide, now at the granularity of
declarations. A long-lived engine pays off once binding is incremental
(below); until then the build's time is binding and lowering the units the
keys say are stale.

Measured on `tools/incremental/genworkspace.py`'s workspace (100
packages, 110k lines, 102 units), dev profile, `sable` built Release, load
average 7–9; before is keying by dependencies' whole interfaces (this
series' items 1–3 in both):

| Edit | Units before | Units after | Before | After |
|---|---:|---:|---:|---:|
| A function body (pkg50 / pkg0 / pkg99) | 1 | 1 | 2.0 / 2.0 / — s | 1.9 / 2.1 / 2.2 s |
| A new public function in a leaf (pkg99) | 2 | 2 | 2.1 s | 2.1 s |
| … in a package half the others use (pkg50) | 51 | 2 | 8.4 s | 2.1 s |
| … in the package every other uses (pkg0) | 101 | 2 | 13.2–14.2 s | 2.2 s |
| A used function's signature (pkg0's `run0_0`, called by 6 units) | 101 | 8 | — | 3.3 s |

The key computation (`unit graph`) takes 33 ms against 28 ms before.
`edits-compile-again-only-the-units-they-reach` of `incremental-tests.sb` holds
the counts.

### Hot reload (#324)

`sable run --hot file.sb` runs the program built for hot reload and, each
time the file is saved, builds a patch of it, which the program applies
where it calls `HotReload.applyPending()` (`Sable.Interop`): a game between
frames, a server between requests. A file saved while the program is still
being built is a patch as soon as it runs. A function's new body runs from
the next call on; one running finishes in its old body.

- *Through slots, not patched code.* A program built with `--hot` calls each
  function its files declare through a stub of its name, which jumps to what
  a slot holds — the body, at first — so every call, vtable and witness
  table reaches it through the slot (compiler/src/CodeGen/LlvmEmitterHot.sb).
  A reload writes another body's address there: data, which every platform
  lets a program write, where code patched in place is refused on macOS.
- *A patch is the unit compiled again* (`--emit patch`), as a plugin is
  (docs/06 §6.3, "Plugins") but bound to the running program: the runtime,
  the functions of other units and every global are the program's, found by
  name in the table each hot unit registers as it starts
  (`sable_hot_register`); its own functions are exported by name and put in
  the program's slots (`sable_hot_apply`, runtime/plugins.c). Its types'
  records are its own, known by name as any image's are. A patch is never
  unloaded, as a frame may be in it.
- *Its IR can be read.* `--emit llvm-ir` with `--hot`, or beside
  `--emit plugin` or `--emit patch`, prints the file's unit as that build
  emits it, and builds nothing (#726).
- *What a body made is its own.* An async function suspended as the patch
  comes, and a generator at its `yield`, go on and end in their old body:
  that body laid out the frame they left, and the new one may hold more
  (#980). So does a closure made before, with what it captured, and with it
  the functions and types declared in the same body. None of these has a slot
  (`SilUnitInfo.declared`): a patch gives new bodies to what is declared at
  the level of a file or a type, and what is in such a body comes with it.
- *What a caller assumes is the signature's.* Code compiled beside a
  function's body is otherwise compiled by it: the body copied in, an object
  made in the caller's frame as the callee does not keep it, a field not read
  again as the callee does not write it. A patch may change each of these
  while the caller runs, so in a program built with `--hot` every use of a
  function with a slot is, to the passes, one of another unit's function
  (compiler/src/SIL/HotSlots.sb): its body shows nothing (#1070). A hot build
  gives up for it inlining and those savings between the program's own
  functions, deinits included, so it allocates more and runs slower than a
  release; the standard library, generic instances, and what a body declares
  within it are optimized as ever, as no patch replaces them. A patch's own
  functions are compiled for one another, as they come together.
- *What a caller was checked against is held to.* That a function keeps no
  closure it is given, and what its result or what it stores may refer into,
  is inferred from its body (docs/04 §3.3), and lets a caller give it a
  closure that refers into the caller's frame. These are beside each slot,
  and a patch whose function keeps or refers into more is refused,
  `PluginError.Incompatible`: what it would keep may be gone.
- *Bodies only.* A patch carries the manifest of the program's files —
  their interfaces, the declarations' shapes — and one that differs (a
  signature, a type's fields, a new global) is refused, `PluginError.Incompatible`:
  the program has to restart to see it. Migrating state across a layout
  change, which the issue names next, is not built. Nor is a generic
  function's instance replaced: it keeps the body it was made of. A change
  that calls a function of the library the program never linked traps when it
  is called.
- *Measured* (Windows x64, a shared machine under load, a 40-line program
  importing Sable.Concurrency, Sable.Interop, Sable.IO and Sable.Time, from
  the save to the program printing what the new body returns): 514–576 ms
  with `sable run --hot -g`, of which the patch's build is about 500 ms,
  and 575–649 ms with lldb attached to the program;
  946–970 ms without `-g`, where LLVM optimizes the unit. `sable run --hot`
  keeps the compiler in its process, so a patch costs the unit's lowering,
  compile and link alone: the libraries are the program's, compiled once,
  and a patch lowers no global's initializer (`SilGen`'s `patch`), which
  halved it. A cold `sable build --emit patch` costs more: the process's
  start and its first lowering.
- *With a debugger.* A `-g` program run under lldb, with a breakpoint on a
  function, stops in the patch's body once it is applied — lldb adds the
  patch's location to the breakpoint as it loads, and shows the new line —
  and the slot's stub is a tail call, so it is no frame of its own
  (Windows, CodeView; macOS and Linux, DWARF, not tried).

### The query engine: what is left

The cache above is a query engine with its memo tables on disk and its
dependency edges hashed into keys: each cached thing's key is the
fingerprint of exactly the fingerprints it was computed from. What a query
engine adds is a long-lived process (the language server, or a build daemon)
keeping its values in memory between revisions, and red-green marking over
recorded edges in place of recomputing every key. It is specified here
against the code that exists, so that it can be built one query at a time.

**Inputs** (re-read at each revision, compared by content hash): `text(file)`,
`options(file)` (features, target, generator attributes), `units(program)`
(the plans: which files each unit has), `settings`.

**Queries**, each a pure function of the queries it reads:

| Query | Value | Reads | Today |
|---|---|---|---|
| `parse(file)` | syntax tree | `text`, `options` | `SyntaxTree.parse` |
| `declared_types(file)` | concrete and other type names | `parse` | part of `concreteTypeNames` |
| `concrete(program)` | the concrete type names | `declared_types` of every file | `InterfaceFingerprint.concreteTypeNames` |
| `file_interface(file)` | `FileInterface` | `parse`, `concrete` ∩ the file's `extendedNames` | `InterfaceFingerprint.of`, `.sbi` |
| `unit_facts(unit)` | modules, imports, dotted names | `parse` heads, `file_interface`'s references | `UnitFacts` |
| `unit_graph(program)` | each unit's dependencies | `unit_facts` of every unit | `UnitGraph.dependencies` |
| `unit_interface(unit)` | hash of its files' fingerprints | `file_interface` | `unitInterfaces` |
| `conformances(program)` | hash of the extensions that conform a type, and of what may meet them | `file_interface` | `conformances` |
| `declarations(program)` | bound declarations (a `Compilation`) | the compiled units' `parse`, the others' interface trees | `Compilation.create` |
| `check(unit)` | diagnostics | `declarations`, the unit's trees | `IncrementalBuild.diagnostics` |
| `lower(unit)` | SIL, IR and ABI records | `declarations`, `unit_graph`, `unit_interface` of its dependencies, `conformances` | `SilGen.lowerUnit` |
| `object(unit)` | `.o` | `lower` | `LlvmCompile.compile` |
| `link(program)` | executable | every `object`, every ABI record | `NativeObjects.link` |

**Memo entries.** Each holds the value, the fingerprint of the value, the
revision at which it was last verified, and the list of queries it read in
the order it read them, each with the fingerprint it had then.

**Red-green marking.** At a new revision an input whose hash changed is red,
the rest of the inputs green. To use a memoized query, `try_mark_green(q)`
walks q's recorded reads in order: a green read is passed over; a read not
yet verified at this revision is verified first by `try_mark_green` itself,
and if that fails it is executed again, and the new value's fingerprint is
compared with the one recorded — equal, and the read counts as green (this
is early cut-off); different, and q is red. When every read is green, q is
green and its value is reused without running it; when one is red, q runs
again, recording its reads afresh. Reads are walked in order because a later
read may only exist because of an earlier one's value (which modules a unit
imports decides which interfaces it reads).

Early cut-off is where the gain is. An edit to an ordinary body makes
`parse(file)` red, `file_interface(file)` runs again and its fingerprint is
unchanged, so `unit_interface`, `unit_graph` and `conformances` are green, and
of `lower` and `object` only the edited unit's are red (its trees are read).
A new public function changes one `unit_interface`, and `lower` is red for
exactly the units whose `unit_graph` entry lists that unit — what the keys
above already compute, but without hashing every file's interface again.

**On disk.** `file_interface` is persisted as the `.sbi`, `object` as the `.o`
and its `.abi`, keyed as they are today; a cold process starts with every
entry unverified and marks them green against what is on disk, which is
exactly today's build. The in-memory engine is the same algorithm with the
values kept.

**What blocks it.** `declarations` is all or nothing: a `Compilation` cannot
replace one tree, so any red tree rebinds every declaration (~0.2 s on the
110k-line workspace, most of a warm build). The engine pays off once
binding is per module — `module_declarations(module)` reading the
`parse` of that module's files and the `module_declarations` of what they
import, with a `Compilation` assembled from them — so that a body edit
rebinds nothing but the edited file's bodies. The language server needs the
same: it builds a package's `Analysis` from every tree of the package and
its dependencies on each snapshot (`AnalysisCache` keeps only the latest),
and would read `parse`, `declarations` and `check` from the engine, sharing
them with `sable build` in one process. Until binding is incremental, the
server would gain only `parse` (already reused per document) and the
interface trees of dependencies, which it cannot use while it navigates
into their bodies; what it takes from the cache today is that the library
checks cleanly (§5.4, "The build cache").

**What a check holds** (#997). A check binds all the modules of a program
together and keeps them until it is done; until #997 it lowered them all
together too. Measured, before that, on macOS (arm64) with `sable -j 2 check compiler/src`, the compiler's
12.1 MB of source checked as one program with the 1,651 files (12.8 MB) of
the standard library it imports, the library known to check cleanly: a peak
of 2,870 MB in 21 s (3,120 MB the first time, when the library's bodies are
bound and lowered with it). By what the process held as each step ended:

| What | MB | Objects |
|---|---|---|
| the program's trees, parsed | 445 | 4.8M |
| the library's trees, parsed | 395 | 4.1M |
| the declarations and signatures, with the red nodes walked to reach them | 290 | 2.7M |
| the bodies, bound, with their red nodes | 530 | 6.0M |
| the SIL the move and root checks read (45,130 functions: 795 MB the program's, 385 MB instances and library functions reached) | 1,200 | 11.6M |

The SIL is the peak (all of it before this was built, below): root
inference goes over a module to a fixed point, so all of a module's SIL is
held at once, and let go of once it is checked. Letting go of each
function's bound body once it is lowered was tried: 2,728 MB, 5% less,
since most of what a body holds is held elsewhere too (its red nodes by the
tree, its types and locals by symbols), and ordering the globals reads the
bodies after lowering.

**A check's SIL, a module at a time, as built** (#997). The checks that run
on SIL (moves, exclusivity, roots: `Pipeline.errorsOf`) lower and check a
program of several modules one module at a time
(`SilGen.checkByModule`), as a build lowers units: each module (or those that
import one another, together) is a `SilUnit` of the one compilation, lowered after the modules it imports
(the standard library's as one module, where its bodies are checked at all),
and checked against what root inference found of the functions of those
before it — the `CheckedFunctions` it was given, as a check of a package's
binary goes by its library's (#861), rather than `.roots` words: the
summaries, escapes, stores and local results whole. Its SIL is let go of
before the next is lowered. The standard library's functions a module
reaches are lowered and checked by the first that reaches each, and so is
an instance of a generic function, of those types; the modules after it go
by what was found. What is said of an instance is the same wherever it is
made, and what one keeps of an argument it is given is an error, said at a
call or in the instance (`RootChecker.reportKept`), after which what that
module lowered is lowered again in each module that reaches it
(`CheckedFunctions.refuse`), to be said at each call. An instance of a
library function is not lowered at all where one alike was (#4302,
SilGenAlike.sb): of types of the program's the checks on SIL can tell no
difference between, which hold data alone (no reference, closure, region or
object), are of no generic type, can be copied, and conform to the same
protocols of the library, whose requirements are plain functions of such
values. Its root summary is the other's. One given a reference or a closure
is lowered for each type, as what it keeps is said at its calls. A module is lowered
as the whole is, of its own files: nothing a build's unit makes only for
another unit to ask for (no `SilUnitInfo`: its classes' describers, the
tables and answers other units ask about), and each file's declarations
are walked once for all the modules (`SilProgram.walking`). What every
module works out of the declarations alike is worked out once too (#4301,
`DeclaredProgram`): the functions' names, accessors, the classes inherited
from, the entry point, and which functions wait to be reached. A module reads
it, and adds what the bodies of its own files declare; what it lowered is
added to what those before it did, not copied. What a cast, a call that
opens a Type or a box needs of every type that conforms to a protocol or
derives from a class (their witness tables, boxers and describers) is made by
the first module that asks and finds no error, and by those after it of the
types in their own bodies alone (#6544, `SilGenServed.sb`). With no entry
point, the module checked last orders every global of the program
(`SilUnit.setsUpGlobals`), as the whole does (S3411).

A generic body is lowered as an instance of it, so one nothing calls is
given one for the checks alone (`SilGenStandIns.sb`, #4287): a type
parameter that asks nothing of its type is a struct nothing is known of,
`@noncopy` for a `T: ~Copyable`, and one with constraints is the first type
that meets them, of a few of the library's, of the module's own, or `any P`.
Of that instance the checks on SIL are said and nothing else. A body no such
type is found for is checked once something calls it, as is a generic
function in a body. Each body is looked into once: what such an instance
calls is lowered again only for type arguments the checks can tell from
those before, and takes its root summary from the one like it otherwise
(`SilGenAlike.sb`, `standingKey`). A check that must look into the standard
library with a program (one that may change how it binds) does so only for
the files it was asked for: a module's generic code is checked with its own
directory, or with `SABLE_CHECK_LIBRARY` set.

A module by itself sees less than the whole, so what it finds is not what
is said: a module that finds an error is checked once more after the
others, against what they found, and where one still finds one, the program
is checked whole (`SilGen.check`), which says what is wrong. A program that
checks clean module by module is taken to check clean whole, as a build
takes its units that lower clean: a module takes the worst of what it does
not see. What it lowered is kept for a later check
(`CheckedProgram`) only where no module was checked again, whose summaries
may be the worst. A program of one
module is checked whole. `tests/compiler/sil/check-by-module.sb` holds it
to what the whole says: roots and moves across modules, two modules that
import each other, a generic function's instances and what one keeps of
an argument, and the globals.

Measured as above (`sable -j 2 check compiler/src`: Compiler.Syntax,
Symbols, SIL, CodeGen and Main, after the standard library's 1,651 files
when they are checked), against the compiler before it, alternately in one
window (whose peaks were lower than the table's, taken earlier): the peak is 2,075 MB warm, from 2,695 MB (23% less), and 2,195 MB
cold, from 2,935 MB (25% less); a package's check of compiler/ (its tests
too, the lints beside) 4,470 MB, from 5,085 MB (12% less). The processor
time is the same within the spread of runs: 23.95 to 24.6 s warm against
23.5 to 24.0 s, 35.0 to 36.4 s cold against 34.4 to 36.0 s, 47.9 to
50.1 s for the package against 47.1 to 49.2 s (1 to 2% more on average,
pairs from 0 to 0.8 s apart). What is left of the peak is the trees,
declarations and bodies of the whole (about 1.7 GB)
with the SIL of the largest module, Compiler.SIL.

**A check's modules, each against the interfaces of what it imports, as
built** (#997, #861). `sable check` of a package checks a large program of
several modules (a megabyte of source and more) a module at a time from its
declarations on (`ModuleChecks`, Driver/ModuleChecks.sb): each in a
compilation of its own, which has the module's files and declares what the
module imports, the standard library's and the program's own modules before
it, from their symbols (`LibrarySymbols`, as a build does a dependency's).
Its trees' nodes, bodies and SIL are let go of once it is checked, and
several modules are checked at once, each on a thread of its own: as many as
`-j` says, or up to four. (`-j 2` checks the whole on one thread and lints it
on the other, which is faster there.) Compilations share only the parsed
files, which nothing changes, so binding needs no lock. Of more than sixteen
modules, those that follow each other are checked together until they are a
sixteenth of the program (`ModuleChecks.together`, #6552): each compilation
declares what comes before it again, so one for each of many small modules
would do work that grows with their number times the program.

1. *The plan.* The program's declarations are bound once, whole, for what
   only the whole says: the modules in the order of their imports, each
   one's symbols, the reference cycles, and what the lints of a module ask
   of those after it (`Compilation.laterModules`: who imports it, what they
   conform to or override). That compilation is let go of before any module
   is checked. A program is checked whole where its modules import each
   other, a declaration is wrong, or a module after another could tell it
   something: a file sees nothing of a module it does not import but a
   conformance (SE-0444), so only a later module's conformance of a type to
   a protocol that the earlier one knows (`Compilation.standBefore`).
2. *The turns.* A module binds its bodies and lowers its own functions
   beside the others; then it waits for what the modules before it lowered
   (`ModuleTurns`), and lowers what its functions reach of the library and
   of generic functions' instances, but for what one before it has. So each
   is lowered once, by the first module that reaches it, whatever thread is
   first. Its roots are worked out against what those before it found, as
   above, and its own globals ordered for what surely needs itself (S3411),
   the bodies of the modules before it that they run read as written.
3. *What is said.* Each module gives its warnings and lints as text, with
   their places, and these are put in the order a check of the whole gives
   them. A module that finds an error, or a lint that cannot answer without
   the whole (`Lints.runApart`), ends the others, and the program is checked
   whole, which says what is wrong. `tests/compiler/packages/check-modules-tests.sb`
   holds the two to the same bytes; `SABLE_CHECK_MODULES=0` checks every
   program whole, `=1` any program of two modules by module.

Checked so, `compiler/` takes a third of the processor time that 0.25.0
took, and a fifth of the wall time with `-j 8`; its peak is an eighth below a
check of the whole with `-j 1`, and above it where many modules are checked
at once (docs/selfhost.md, "A module at a time", has the numbers).
`--timings` says, beside each phase's times, the most memory the process
had held when the phase ended.

**A dependency checked once** (#4299, #6615). The bodies of a package's
library are bound, lowered and checked by the first check that has them, and
by no other: `sable check`, `sable lint` and `sable build` of a package go by
what a check found of each package it depends on (`KnownPackages`,
Driver/KnownPackages.sb), of this command or of one before it, a member of the
workspace or not. A member is checked after those it depends on, and its check
finds it of those too that are no members, or of which nothing is known. Of
the files of a package that is known no body is bound, lowered or checked
again, nor are its generic functions' instances that its own check had; what
the package above makes of them, an instance for a type of its own, is lowered
with it. `--timings` counts the `bodies checked`, those `checked before` and the
`functions lowered`, the instances and what the compiler makes among them.

What is known of a package is in `target/<profile>/cache/checked/<package>.known`:
what the compiler warned of in it, the lints aside, and of each of its functions
what root inference said, which the callers' checks need. It is under a key
that holds the compiler, the target and, of the package and of each that it
depends on, every file's path and text, what `#embed` reads and what it is
parsed with (its features, `#if` symbols, profile and generators' attributes):
a change of any of these, and the package is checked again, with all that depend
on it. A record that is cut short, or of another format, is none.

The rest of what an answer hangs on is the program above, and is asked of each
one, once its declarations are bound. A module sees nothing of one that it does
not import (SE-0444), so what is declared after a package's modules changes them
in one way only (`Compilation.standBefore`): by a conformance of a type they
know to a protocol they know. Then, or where a file of the program is of one of
their modules and `Compilation.leavesAsTheyAre` finds that it may be seen, the
package is checked with the program, as if nothing was known, and `--timings`
says which and why. A class derived from one of the package's makes the calls
of its methods dispatch: in a check those of an open class do in any case
(`SilGen.check`'s `dispatchesOpen`), which may find an error that is none, and
hides none. So an error found on SIL is looked for again with the program
lowered as it is and nothing known: what is said is what a check of the whole
says.

`sable check` checks the members of a workspace that do not depend on each other
at once (`MemberRuns`, #6669), each on one thread, where one that is checked
alone has those of `-j`: up to four, and no more together than the files of the
heaviest member and its dependencies take, or 4 MB, so that the peak of a check
stays about that of its largest member. Each starts after the members it depends
on have ended, with what they found. The generators run on one thread. What is
said is in the members' order for any `-j`; with `-v` or `--message-format json`,
whose steps are told as they are taken, the members are checked one by one.

A build only checks a member that is a library, with its files and its
dependencies' alone. `sable check` writes the answer of that beside its own
(`PackageBuilder.libraryAnswer`), as it checked the same files, together with
the tests and the binaries where those change nothing of it: a `sable build`
after it checks no library again.

**The bodies of a program, kept** (#4300). `target/check/<package>.bodies` has,
of a program checked without an error, each function lowered, the file it is
of, what root inference found of it and which functions it calls
(`BodiesRecord`, `CheckedBodies`). It is under a key that holds the compiler,
and the target, and it has what every file of the program declares, as that of
the lints does, and each file's text, with what `#embed` reads. What is said of a
function depends on its body, on those declarations and on what was found of
the functions it calls. So after an edit inside bodies a check binds the bodies
of the files edited and lowers their functions, and of the other files those
that call one of which something else is found now, a round at a time until
nothing else is. It has the lints of the other files as they were too.

The program is checked whole where that does not tell: where a body edited
declares a class that inherits, as whether a class is inherited from says how
its methods are called; where no instance of a generic function is left; where one that only the
compiler asks for, as what a value is boxed by does, is not asked for again;
where what is found changes many calls away;
and where anything is wrong on SIL, which is said as a check of the whole says
it. `--timings` says why, and counts the `bodies checked` and those `checked
before`. A program of less than 200 KB keeps none, as a check of it costs no
more than reading them; `SABLE_CHECK_BODIES=1` keeps them of any, and
`SABLE_CHECK_BODIES=0` of none. Of a library read from a checkout
(`SABLE_LIBRARY_SOURCE`) the key holds the files the program has, and no others:
an edit to a module it does not import leaves all that is known of it.

A package's binary is a program without the tests, and is answered by the check
of all its files where none of them names what only the tests declare
(`Compilation.standAlone`): a word written in one that is the name of such a
function, variable or member is bound, so a helper of the tests may be called as
a function of the library, a type parameter or a local of the binary is. The
name of a type that only the tests declare is not looked into so. Where the
binary does not stand alone it is checked by itself as well, and `--timings`
says which file names what, `checked by itself too`.

**What an edited declaration reaches** (#4300). `target/check/<package>.names`
has what each file declares, a checksum of each declaration with the names it is
written with, and what each uses: every name written in it, and those of the
types its expressions have (`DeclaredNames`). After an edit of a declaration the
files that have none of the names it changes hold as after an edit inside
bodies, of the bodies and of the lints both: the changed declarations' own, those
of the declarations written with one, all the way, and of a type that comes to
conform to a protocol or to inherit, the ones above it. A member is told by its
name and its type's, or that of a type that inherits from or conforms to it; one
that the language or the library may call unnamed, an initializer, an operator
or what a protocol of the library asks for, by the type's alone. A name is not
resolved, so a file may be checked for another declaration of the same name, and
none is passed over. The program is checked whole after a change of what every
file may see without a name: an operator of no type, a `comptime` block, a
`public import`. The functions of the files that declare a type that changed are
lowered again, the instances for such a type and those of types that stand in.
Where the program writes a union with a type parameter in it, an edit inside the body of something
generic reaches what calls it as an edited declaration does: which unions a call
leads to is said of the call (S3150, S3151).

**The lints of a file, kept** (#4300). `target/check/<package>.lints` has, of
each linted file, what the lints that look at one file by itself said
(`LintsRecord`), under the hash of its text and of what every file of the
program declares (their text without the comments and the bodies nothing outside
them depends on). After a change of a body, those
lints run over its file alone. The ones that ask what other files write
(`Lint.readsOtherFiles`) are asked of each file whether what they said of it
holds (`Lint.holds`): `unused_private` and `unused_internal` keep, of each
declaration, the file a use of it was found in, and look again for one whose
use was in a file edited, and for one that had none; `unused_import` holds
where no generated file beside the file is edited, and
`union_without_payload` where it said nothing. After a change of a declaration
they run over the files it reaches too; one of a lint's level or of the compiler
runs every lint over every file.
`--timings` counts the files linted and those whose lints were kept.

Of a file that is linted again, `redundant_types` is not asked of each member
again (#6586), as it binds one several times: the record has, of each function,
initializer and property with a type that might go, which of them do
(`KeptMembers`), under which member of the file it is and its text. What is
around it is in the record's key, the file's own declarations too. The reports
are made anew from that, so their places and levels are those of the file as it
is.

**A folder checked or linted again** (#6586). `sable check <folder>` and `sable
lint <folder>` have no `target/`, and keep the same in
`$SABLE_HOME/cache/library-checked/<identity>/folders/` (`FolderCheck`), for each
folder, command and target in a directory of its own, those of the twelve used
last: what was said, which is said again where nothing changed, and the records
of bodies, names and lints above, so that `sable check lib` after an edit checks
what the edit reaches. A lint lowers nothing, and binds the files it lints again
alone. The library's own files are bound with what the language calls of them
unnamed, an operator's function or what a literal makes: an edit of what one of
those modules declares (`DeclaredNames.usedUnnamed`) has the folder checked
whole. Of a folder of less than 200 KB nothing is kept, as of a package.

---

### When the SIL is verified

The SIL verifier (docs/04 §2.1) looks for the compiler's own mistakes, not
the program's. Since #923 an optimized build does not run it unless asked:

| What is built | Verified |
|---|---|
| an unoptimized build (`sable build`, `-O0`, `-g`, hot reload and its patches), and the units of the libraries it links, which are compiled optimized | as lowered and after the last pass |
| an optimized one (`--release`, a file at `-O1` and above, which is its default, `sable bench`), its libraries' units included | not at all |
| `sable test` and `sable fuzz`, at any level | as lowered and after the last pass |
| SIL that is to be read (`--emit sil`, `sable dump sil`), at any level | as lowered and after the last pass |
| what the compiler interprets itself: a manifest, a build script, source generators | as lowered, whatever the build's profile |
| anything, by a debug build of the compiler | as lowered and after every pass |
| what the compiler's own fuzz targets `Main.frontEnd` and `Main.differentialRun` compile, though a fuzzer is a debug build (#934) | as lowered and after the last pass; after every pass for one input in sixteen, chosen by its text, and again for one that fails, to name the pass |

`SABLE_VERIFY_PASSES` asks for more, of any build: `once` verifies as
lowered and after the last pass, `1` as lowered, after every pass and
after the step that follows them, which puts what a call is lent back in its
place, so that a failure names the pass. `sable build --timings` says what it took
(`verify`, and `pass: verify`).

One check is made of every build as lowered, verified or not (`check slots`
in the timings): that no vtable or witness table has two methods in one slot,
which would call one for the other (#1586).

**For a bug report.** A verifier's failure is an internal error that stops
the build. An optimized build that skips the verifier goes on with the same
bad SIL, and what would have been that message may be clang rejecting the
IR, or a program that leaks, crashes or answers wrongly. So when an
optimized program misbehaves and its dev build does not, or the compiler or
clang fails on it, build it again with the variable set and report what it
says:

```bash
SABLE_VERIFY_PASSES=1 sable build --release
```

Nothing has to be cleaned first. The verifier only reads the SIL, so the
code is the same with it and without; but an object in a cache says nothing
of how it was made, so an optimized build asked to verify has `verified` in
the keys of its units, its libraries' and its executable, finds only what
was verified, and compiles the rest again.

CI asks for `once` where a plain optimized build would go unchecked:
`tools/compiler-tests.py` sets it for every command of `tests/compiler`
(unless the variable is set already; a case that wants a user's build
writes `env: SABLE_VERIFY_PASSES=`, and those of `tests/compiler/sil` ask
for every pass), as do the builds of the compiler itself
(`.github/actions/build-port`, `bootstrap.py stages`). The library's tests
are `sable test`'s, and the fuzz targets of the compiler are built
unoptimized, as debug builds of it. What `sable cache warm` puts in a
release's package is a user's: the release profile's units unverified.

## 5.5 The registry

- Content-addressed, immutable. A published version is never mutated or
  deleted; yanking marks it unresolvable for new builds only.
- Every package signed; the lock file records the hash.
- `sable publish` requires a clean tree, a tag, passing tests, and a
  `--dry-run` that shows exactly what will be uploaded.
- A mirror/vendoring story (`sable vendor`) from day one — enterprises will not
  adopt a language whose builds require a network call to a startup's server.
- Namespacing: `org/package`, with unprefixed names reserved for the standard
  ecosystem.

**As built.** A registry is a directory or a URL (`$SABLE_REGISTRY`, a
manifest's `registry:`, or `--registry`). A directory registry is a
private or local one: `index/<name>.json` (the owners' keys, every key that
ever owned it, the signed changes of the owners, and each version with its checksum, dependencies and ECDSA
P-256 signature) and `blobs/<sha256>.tar`. Who writes to it holds the system's
lock on its file `.lock` from reading an index to writing it, so two at once
come one after the other, and where a file system has no locks nothing is
published (#3093). A network registry serves the same files, and an API for
writing:

```
GET  config.json                     {"api": "v1"}: is it there
GET  index/<org>/<name>.json         the index, as a directory keeps it
GET  blobs/<sha256>.tar              an archive
GET  api/v1/search?q=&limit=         {"packages": [{name, version, description}]}
GET  api/v1/me                       {"user"}: whom the token stands for
PUT  api/v1/packages                 {name, entry (signed), archive (base64)}
POST api/v1/yank                     {name, version, yanked, key, signature}
POST api/v1/owners                   {name, action: add|remove, owner, key, signature}
```

Writing takes `Authorization: Bearer <token>` (`sable login` keeps it in
`~/.sable/credentials.json`, mode 0600; it reads it from standard input, and
at a terminal does not show it as it is typed), which says who may write to the
server and under which namespaces: a user publishes `user/…` and the `org/…`
its token names; only a token of the standard ecosystem publishes an
unprefixed name. The package's own key says who owns the package, and signs
every version, yank and owner change — the last two over text naming the
state they change, so a request cannot be replayed. The client verifies
every entry and archive as it does a directory's, so the server is trusted
to keep packages, not to vouch for them, but for who the owners are the first
time a package is used (below); the server checks besides that an
archive's `package.sb`, evaluated, is the package and version its entry claims.
`sable registry serve --root <dir>` is the reference server, and `sable
registry token` issues its tokens (only their hashes are kept). With `--list` it
prints those issued: each one's id, which is the first 8 digits of its hash (more
where two begin alike), the day it was issued, its user and the organizations;
with `--message-format json`, a `registryToken` object each (§5.1). `--revoke
<id>` takes one back, and `--revoke --user <name>` every one of a user's: the
server reads the tokens at each request, and answers 401 to it from the next one
on. The server listens at
the address of its `--listen` URL and no other, `http://127.0.0.1:8742/` where
there is none: `http://[::1]:<port>/`, `localhost` for loopback, another
address of the machine's, or every one it has for `[::]` alone, and every IPv4
one for `0.0.0.0`.
A path in the URL is one it serves under; a host's name is refused. A request
that writes is refused before its body is read where there is no such endpoint
or its token is not the registry's (#3096), and one to yank or change owners has
at most 16 KB of it. An archive has at most 32 MiB, which `sable publish` says
before it sends a larger one and the server answers 413 to (#3097).

A signature is worth what is known of its key, and the index that has the
signature has the owners' keys too (#3098). So the first use of a package,
the resolution that puts it into `sable.lock`, trusts the keys the registry has
for it then, and keeps them there as its `owners`. From then on a version is
taken only where one of these keys signed it, or a key that one of them added
with `sable owner --add`, directly or through another so added: the index keeps
each change of the owners with its signature (`changes`), and a client follows
them. The lock file gains the new keys when it takes such a version. A version
by any other key is an error of `sable update`, and of every command that
resolves; so is an entry whose signature does not verify, whether or not the
package is in the cache already. A build whose manifests and lock file are as
they were at the last one keeps that one's resolution, and asks the registry
nothing (#3106): it builds what the lock file names, each package on disk held
to its checksum.

Where a package's owner truly is another, or has lost the key, the error is
right to ask: find out from the owner you know, take the package's
`[[package]]` out of `sable.lock` and run `sable update`, a first use again. A
lock file written before `owners` were kept gains them at the next command that
writes it; `--locked` does not ask for them. What this does not protect
against: a registry that is wrong at the first use (`sable install`, which has no
lock file, is always one), a key that was stolen, and a removed owner's key,
which the registry refuses and a client does not.

What a registry says is printed on one line, a line break as a space and any
other control character as an escape (`\u{1B}`): the descriptions `sable search`
shows and the reason of a refusal. A name in an answer that is no package's name
is an error (#2857).

`publish` refuses a dirty tree (`--allow-dirty`), a commit without a tag for
the version — `v1.2.0`, `1.2.0`, or a member's `name-v1.2.0` —
(`--allow-untagged`), and failing tests (`--no-verify`), which are what `sable
test` runs of the package: a package with nothing to test passes (#3091). `search`,
`install` (a package's binaries, built with the release profile, into
`~/.sable/bin`), `uninstall`, `owner` and `cache list|prune|clean|warm` (§5.4,
"The build cache") exist. The package `install` unpacks is a workspace of its
own, and nothing above the temporary directory it is unpacked in is read
(#2942); an archive whose manifest is not of the name and version asked for is
refused.

`sable vendor` copies every registry package the lock file has into `vendor/`,
beside whatever else is there. It removes only what it wrote itself, a folder
with a `.sable-checksum`: a package copied before that no dependency needs any
more, naming it. A folder of the user's own where a package is to go is an
error, and is left as it is (#2943).

A build compares the files of each registry package it uses with those the
archive had when its checksum was checked, whose hashes are kept beside them
in `.sable-files` (#3107). In `vendor/` a file changed, missing or added is an
error that names it: `sable vendor` copies the package again, and a path
dependency is the way to change one. In `$SABLE_HOME/cache` the package is
fetched again. Lines that git ends as Windows does, in a checkout there, are no
change. The list guards against an edit nobody noticed, not against someone who
writes the list too.

`sable install --path <dir>` installs the package in that directory as it is
there (#1422), whether or not its manifest lets it be published: it is built
where `sable build --release` builds it, in its own workspace with that
one's lock file, and installed as a registry's package is, `--bin` and
`--force` among it. `$SABLE_HOME/installed.json` has the directory as its
`path`, which `sable install --list` says; `uninstall` takes the package's
name. A binary is recorded as its package's that installed it last: one
replaced with `--force` is the other package's no more, one installed alone
(`--bin`) joins those its package has there, and one the package no longer
has is removed when it is installed whole. The binaries of a package are put in
place together: where one cannot be, all stay as they were. A workspace that is not itself a package is refused: a member is
installed by its own directory.

What a real deployment needs beyond this: TLS in front of the server (it
speaks plain HTTP), a store that is backed up and served from more than one
machine (it is a directory), sign-up and token management for third parties
(tokens are issued by hand), a policy for who holds the standard ecosystem's
token and org names, rate limits, and a mirror (`vendor/` covers offline
builds, not a second registry).

## 5.6 Build scripts

`build.sb` runs before the package compiles, for code generation and native
library discovery. Unlike the manifest it is an ordinary program — it may
read files and run tools — so it is sandboxed by default, and the manifest
declares what it needs:

```sable
build: .script("build.sb",
               allowNet: false,             // the default: no network
               allowExec: ["pkg-config", "glslc"],
               allowRead: ["$OUT_DIR", "shaders/"],
               allowWrite: ["$OUT_DIR"],
               allowEnv: ["PKG_CONFIG_PATH"]),
```

The split is the point of §5.2: what a package *is* stays evaluable data,
and what it *does* before compiling is a sandboxed program with its powers
written down.

A command runs the scripts of the members it is asked for and of what they
depend on, for `sable build` without their dev-dependencies: another member's
script that does not compile does not stop `sable build -p` of this one.

A build script that wants more than it declared fails rather than being
silently permitted. `cargo` not having this is a known supply-chain weakness and
there is no reason to repeat it.

**As built.** The script is compiled with the standard library and run by the
SIL interpreter, as a manifest is (§5.2.6), before any command that compiles
the package (`build`, `run`, `check`, `test`, `doc`, …), for the profile in
use. Every runtime call that touches the machine asks the sandbox first, so
the declaration is enforced, not trusted:

- It reads under `allowRead` and `allowWrite`, writes under `allowWrite`, and
  always reads and writes its own `$OUT_DIR`
  (`target/<profile>/build/<package>-<version>/out`). Paths are taken from
  the package's directory with links followed, so a link cannot lead out, one
  to what does not exist yet neither: what is done is done where it leads.
- It uses the network (`Sable.Net`: sockets, and names looked up) only with
  `allowNet: true`. A local socket is a file, and one it binds, connects or
  sends to is where it may write. What it was told there is in no key: it runs
  again as any other script does, so what it fetches is better pinned, by a
  checksum the script holds it to.
- It opens no native library, whose code nothing would confine.
- It runs only the programs `allowExec` names. Such a program is a process of
  its own, which the interpreter cannot confine: `allowExec` is the line.
  One named by a path is the package's, whatever directory it is started in.
  A name in `allowExec` that is an executable of one of the package's
  `tools:` (§5.2.2) runs that tool, built for this machine at the version the
  lock file holds, before the script starts — exactly that executable, never
  one found on `PATH`. An executable of a tool's package that its
  `executables` leaves out is refused, not looked for on `PATH`.
- It sees only the build's variables: `OUT_DIR`, `SABLE_PACKAGE_DIR`,
  `SABLE_PACKAGE_NAME`, `SABLE_PACKAGE_VERSION`, `SABLE_PROFILE`,
  `SABLE_FEATURES`, `SABLE_TARGET_OS`, `SABLE_TARGET_ARCH`; and those of the
  build's environment that `allowEnv` names, one that is not set left out. Its
  working directory is its own.
- A program it runs is given the variables the script sees, those the script
  sets (`Environment.set`, `Command.environment`), and the few that programs
  need to run at all, as the build began with them, and no other of the
  build's (#3457): a token in a CI job's environment reaches no such program
  unless `allowEnv` names it. The few are, on Windows, `PATH`, `PATHEXT`,
  `SystemRoot`, `windir`, `SystemDrive`, `ComSpec`, `TEMP`, `TMP`,
  `USERPROFILE`, `APPDATA`, `LOCALAPPDATA`, `ProgramData`, `ProgramFiles` and
  `ProgramFiles(x86)`; elsewhere `PATH`, `LD_LIBRARY_PATH`,
  `DYLD_LIBRARY_PATH`, `DYLD_FALLBACK_LIBRARY_PATH`, `TMPDIR`, `HOME`, `LANG`,
  `LC_ALL`, `LC_CTYPE` and `TZ`. They are there whatever environment the
  script gives the program (`Command.environment`, `clearEnvironment`), and the
  script does not see them itself. What else a program reads
  (`PKG_CONFIG_PATH`, `SDKROOT`, `HTTPS_PROXY`), the manifest names.
- It has files, pipes and the standard streams by handles of the
  interpreter's, never by the system's descriptors or handles. The script runs
  in the compiler's process, so a number it names (`OwnedFd`, `OwnedHandle`, in
  `unsafe` code) would be the compiler's: closing or duplicating one is
  refused.
- A bare name is looked up in the `PATH` the build began with, and the program
  started with that `PATH`. The script may not set another `PATH`, nor what the system loads libraries into
  every program by: `LD_*` and `DYLD_*` on Linux and macOS, nor `PATHEXT` on
  Windows. What a program makes of its arguments is for who lists it in
  `allowExec` to know.
- A refusal stops the build, naming the path or program and the list to add it
  to, or `allowNet`; so does a trap or a type error in the script, with what it
  wrote to standard error.
- It runs for at most 1,000,000,000 steps of the interpreter and in at most 1 GB
  of memory; past either the build stops with an error. Nothing raises the
  limits: work that takes more is for a program the script runs (`allowExec`,
  `tools:`).

What it leaves: the `.sb` files it writes under `$OUT_DIR` are compiled into
the package's library, and what it prints as `sable:link-lib=NAME`,
`sable:link-search=DIR`, `sable:rerun-if-changed=PATH` and
`sable:warning=TEXT` goes to the link (and the test harness's), the cache and
the user, a warning in every build, whether the script runs in it or not (a path tool's as its script runs alone). A C library whose name and folder are known needs no script: the
package names it (§5.2.18). It runs again only when its text, the manifest, the profile, the
features (its package's, or those of a build-dependency, which are the whole
graph's), the target, the toolchain (its identity, §5.4, not its version alone), a variable `allowEnv` names, a tool it runs (its locked version and
source; for a path tool, the executable built), or a file it read or
directory it listed changed, or what `$OUT_DIR` holds is not what it left —
the sandbox records those, so they need not be declared; what a program it ran
read, it names with `rerun-if-changed`: a file, or a directory, which stands
for every file under it, by its path and what it holds, but for what builds
write in `target/`. Its `buildDependencies` are resolved
and locked with the rest, and the script is compiled with their libraries (and
theirs) — but they are not part of the package's program. What those
libraries' source generators write (docs/08), and the standard library's
(`@syntax`), is part of them, under `target/generated-for-build-scripts/`; the
script may use its build-dependencies' generators itself, but not its own
package's, which are compiled after it.

The language server and the commands that ask it (`sable query`, `sable
refactor`) run no script: they read the `.sb` files the last build's left, of
whichever profile was built last, as part of the package. The server reads
them again when a build has run the script. Until one has, a name that is not
found says that the script may be what writes it. Such a file has no lints,
and a rename that would change one is refused.

A build script is for code that comes from outside the program, such as a
schema file, a C header or a shader. Code that comes from the program's own
declarations is written by a source generator (docs/08). A generator can read
the declarations but cannot read, write or run anything.

## 5.7 Formatting and linting

- `sable fmt` has **no options**. One style, enforced, settled by argument once
  and then never again. Go's decision, and it was correct.
  A formatted file's lines end in LF on every system, whatever they were
  written with: those inside a multi-line string, a raw string and a block
  comment too. No string changes its value by it, as each line break in one
  is an LF however the file writes it (spec/lexical.md §1).
  Nothing in a string's interpolation is broken over lines, not a `match` or
  a closure of several statements either: it is one line, in a multi-line
  string too (spec/lexical.md §6).
  A file that is not UTF-8 is refused and left as it is, as by every command
  that edits source (`fix`, `refactor --apply`, `add`, `remove`, `workspace`):
  the bytes that are not text would not come back. So is one that would not
  parse as formatted, which is a bug of the formatter's (#2841).
- `sable check <path>...` checks files and directories by themselves, each as a
  program of its own, in the order given (#6586): one that has an error or is
  not there keeps none after it from being checked, and what two of them say
  alike is said once. It takes of a package's options `--target`, those that
  refuse code and `--timings`, whose one table is of all of them.
- `sable check` runs the lint set over every file of a package that a command
  builds: its library's, its binaries' entry files and those under `tests/`
  and `benches/`, not what a generator or a build script wrote. Lints are in three tiers: `error` (always
  fatal), `warn` (default on), `allow` (opt in). Configured per package by
  the manifest's `lints:` (and for a workspace's members by its `shared:`,
  §5.2.3), and in the code by a comment the lints read (#1216):
  `// sable:allow <lint>[, <lint>]` at the end of a line covers the reports
  that start on that line; on a line of its own, the statement or
  declaration after it; `// sable:allow-file <lint>` among a file's first
  comments, before `module`, the whole file. `sable:warn` and `sable:deny`
  (an error) are written the same, to raise a lint's level. A lint set to
  `allow` is not run over a file where none of these raises it. What follows a
  `:` after the names is the reason, `// sable:allow unused_private: it keeps
  the timer alive`, for whoever reads it. The innermost
  wins: a line's over a statement's, a statement's over the one around it,
  any over the file's. A name no lint has is S3399, once for a comment. The editor's quick fix
  writes the comment for the line, the declaration or the file.
  `sable check --deny-warnings` fails on a warning too, a lint's or the
  compiler's (§5.1): what a CI job runs to keep a package free of them.
- `sable lint` in a package is `sable check` with only the lints said: it
  shares the work between the package's programs and keeps its answer in
  `target/check/` as the check does, each for the other (#3099). So a package
  with an error of any kind is not linted. Levels given on the command line
  are worked out anew. `sable lint <paths>` runs the lints over some files,
  and never checks the bodies of a library those cannot change:
  inside a package its own files are compiled with it and have its manifest's
  levels (`sable lint tests`), and files outside one, or run from outside it,
  or standard input (`-`), are a program of their own.
- The library, the binaries and the tests are linted as one program, so what
  only the tests or one binary uses is not unused. A binary that declares a
  name another binary or a test of its module declares (two with a `main`),
  or one of several that start with statements, is linted with the library
  alone; a name it writes counts as a use of whatever the others declare by
  that name. The language server lints the same files by the same rule
  (`PackageLints`), so an editor and CI report the same.
- `sable check` checks the library by itself too, where something is built of
  it by itself: it has a root file, the package has no executable, or another
  package depends on it. The files beside an executable's entry that are none
  of that are only ever built with the executable, and what they say without
  it is not said (#3186).
- A source file, a manifest or a lock file that is there and cannot be read
  is an error in every command, `cannot read '<file>': <reason>`, and never
  taken as empty (#3181). `sable fmt` says so of a folder too, and formats
  the rest.
- `sable check`, `sable lint` and `sable fix` take the same options that say
  which code is meant (#2855). `--target <triple>`: the code is checked as it
  is compiled for that target, its `#if os(...)` and `#if arch(...)` branches
  and the library's for it, so code only another platform compiles (a
  `wasm32-browser` program) is linted and fixed too. `--features`,
  `--all-features` and `--no-default-features`: the code behind
  `#if feature(...)`; and `--locked`. `lint` and `fix` take them with paths in
  a package too.
- The lints are built into the compiler. Third-party lints, as packages
  implementing a `Lint` protocol against the `SemanticModel` API, are not
  offered.
- `sable fix` applies the fixes lints carry (`var` to `let`, an unused import
  removed, ...), and `sable fix --check` says what it would change. A file it
  cannot write is as it was, said with the reason, and the exit status is 1.

## 5.8 LLVM in the compiler

The compiler builds every module in memory through LLVM's C API, and
optimizes, writes and links it in its own process, through one shared library,
`sable-llvm` (#926). No code writes IR as text. A release ships the C runtime
as bitcode, so that clang compiles only a package's own C, a runtime for a
target nothing was shipped for, and the C of a fuzz build.

### What is shipped

`sable-llvm` (`.dll`, `.so`, `.dylib`), about 60 MB, is beside `sable`: LLVM
with the X86, AArch64 and WebAssembly backends, its C API, lld's four linkers,
and a C++ shim (`tools/llvm/shim.cpp`) for what the C API lacks. The compiler
opens it (`DynamicLibrary`) when it first emits code, so `sable fmt` never
loads it.

It is not linked into `sable`:

- LLVM's Windows archive is built `/MT` with its own allocator; `sable.exe`
  is `/MD`. Behind a library's C interface each keeps its own.
- The pinned release builds a compiler that loads a library with nothing
  new: no C++, no change of the link. A static link would add LLVM's 70 MB
  to the link of every build of `compiler/`.
- A contributor needs no C++ compiler.

On Linux only the names of `tools/llvm/exports.txt` are exported and libstdc++
is inside, so a program or a plugin with a C++ library of its own does not meet
it.

### Where the library comes from

[SableLang/LLVM](https://github.com/SableLang/LLVM), a packaging repository and
no fork, holds the shim's source, LLVM's version and the archives' checksums. It
links `sable-llvm` for each host from LLVM's own release archives, and on macOS,
where LLVM publishes one for only some of its releases, from LLVM's unmodified
source. `tools/llvm/release.txt` pins one of its releases, with the checksum of
each archive.

`tools/bootstrap/bootstrap.py fetch-llvm` fetches the pinned library, checks it
and unpacks it into `$SABLE_HOME/llvm/<version>/`; `bootstrap.py pin-llvm
<version>` writes the pin of another.

**Where the library is.** `LlvmLibrary` looks for `sable-llvm.dll`,
`sable-llvm.so` or `sable-llvm.dylib` (SableLang/LLVM's archives' names):
where `SABLE_LLVM_LIBRARY` says, if set; else beside the running `sable`
(a link to it followed, off Windows); else in
`$SABLE_HOME/llvm/<version>/`, the version `tools/llvm/release.txt` pins
(`LlvmLibrary.pinned`, a test holds the two equal). Without it the
compiler says where it looked and how to get it, and stops when it first
emits code. A release carries the library beside `sable`
(`tools/release/package.sh --llvm`, its licenses in `licenses/llvm/`,
beside those of `licenses/`), and CI
copies it beside each compiler it builds. One of another major than the compiler
is for, whose C API may differ, is refused.

**Following LLVM.** A point release is a new pin and a run of the tests. A
major also changes the C API, and what its passes and its printer do: the tests
that read IR follow the printer.

### What the C API lacks

Of LLVM 23:

| Need | The C API | So |
|---|---|---|
| a part of a part of an aggregate (`extractvalue`, `insertvalue` of several indices) | one index a call | an instruction a step |
| functions, blocks, instructions, flags, atomics, COMDATs, inline and module assembly, operand bundles | yes | calls |
| attributes; metadata kinds, nodes that name themselves; module flags | yes (`captures(none)` and its like take an integer encoding) | calls |
| debug information | yes, `DIBuilder` | calls |
| a file's source text in its `DIFile`, which the line table carries where asked (`DebugInfo`'s `sources`) | `LLVMDIBuilderCreateFile` takes no source; `LLVMDIBuilderCreateFileWithChecksum` does, with a checksum | calls (the checksum is the text's MD5) |
| a function's `targetFuncName` (a trampoline's: what it hands on to) | `LLVMDIBuilderCreateFunction` takes none | shim (`SableLlvmDIBuilderCreateTrampoline`) |
| `dso_local`, of an exported global of a program not in units | no setter | not set: `.External`, so an object for Linux reads it through the global offset table, a load the linker takes out of a program |
| remarks of the vectorizer | yes, a diagnostic handler | calls |
| passes and their order | `LLVMRunPasses` with a pipeline's text: `default<O3>`, `thinlto-pre-link<O3>`, `asan`, `tsan`, `sancov-module`, `pgo-instr-gen` | calls |
| a profile's path for `pgo-instr-use` | no parameter | shim (not needed: Sable's profiles are its own) |
| bitcode with ThinLTO's summary | no: it writes it without | shim |
| ThinLTO's link in process | only `libLTO`'s older interface | lld does it where lld links; a shim over `lto::LTO` where Apple's linker does |
| function and data sections and the target's other options | only processor, features, ABI, level, relocation, code model | shim |
| loop alignment and other `-mllvm` options | `LLVMParseCommandLineOptions`, once a process | calls |
| lld | no | shim (`lld::lldMain`) |
| UBSan | not an LLVM pass: clang inserts it | only for C |

**One link at a time.** lld keeps its state in globals: two links at once
crash the process, so the shim holds a lock, and a process that links several
programs at once waits here. ThinLTO inside a link still uses every thread it
is given. Optimizing in several threads needs no lock, each module in a context
of its own.

Three things that end the process rather than report an error, so that the
builder must not let them happen:

- A module with no source file name crashes the reader of ThinLTO's summary:
  it is always set.
- Bitcode with a summary is written only after the pre-link passes, which
  name what has no name; without them LLVM stops.
- `LLVMGetCondition` on a switch crashes.

### The builder

`compiler/src/CodeGen/LlvmBuilder.sb`. The emitter says in calls what it
wants:

```
let sum = builder.binary(.Add, left, right, wraps: .NoSigned)
let held = builder.load(.pointer, address, facts: [.NonNull, .Storage(.Reference)])
builder.branch(if: builder.compare(.Equal, held, builder.null()), absent, present)
```

- **`LlvmModule`**, one a module: the functions it declares, the
  intrinsics called and its variables. **`LlvmBuilder`**, one a function: its
  definition, constants, arithmetic, vectors and aggregates, memory, calls,
  blocks, places in the source and a debugger's variables. Each method's
  comment names the C function that does it, and `LlvmBuilderTests.sb` checks that
  `tools/llvm/exports.txt` has it.
- **`LlvmValue`, `LlvmBlock`, `LlvmMetadata`** are a word each, which only the
  builder that gave it can read, so passing one counts no references. A value
  knows its type, so the emitter gives a type only where LLVM asks for one (a
  load, a call's result, a constant).
- **`LlvmType`** (`compiler/src/SIL/LlvmType.sb`) says what a type is made of
  and belongs to no module, since a SIL type keeps its layout for every
  thread. `LlvmEmitter.llvmType(_:)` gives a SIL type's. LLVM's own types
  belong to a context: `LlvmNative` keeps a table from these to those.
- **`LlvmDebugBuilder`** (`LlvmBuilderDebug.sb`) is a module's debug
  information, `LLVMCreateDIBuilder`'s: files, the unit, functions, scopes,
  places, variables and types, each an `LlvmMetadata`, and the module's flags.
  A type that refers to itself is `reserve`d first and made `as:` what was
  reserved.
- **`LlvmFact`** is an instruction's metadata and **`LlvmAttribute`** a
  function's, a result's or a parameter's promise.
- **`LlvmName`** is what a value is called where the IR is printed.

A function is built in this order:

```
let given = builder.define(name, .i64, [(type: .pointer, name: "p0")], attributes: promised, linkage: .Hidden)
builder.place(entry)                // the blocks, in the order they are printed in
builder.place(loop)
builder.open(loop)
let index = builder.phi(.i64)       // its values come later
builder.open(entry)                 // written in any order
...
builder.addIncoming(index, next, from: step)
builder.complete(attributes: [.NoInline], inComdat: true)
```

- `define` gives the parameters as values; what is known of the function only
  once its code is (its target features, its COMDAT) is said to `complete`.
- A block is `place`d and then `open`ed, for those of SIL, or `start`ed after
  the one being written, for those a helper makes. `atEnd` is for an edge's
  own block.
- `phi(type)` with `addIncoming` is for values that come later; `phi(type,
  ways)` where they are all there.
- `place` is the source's place of what follows (`none` for none, and
  always so inside `atEntry`); `declareVariable` names a variable for a
  debugger, with the steps to it from its slot.
- `slot(type)` is storage made where the function starts, `slot(bytes:align:)`
  the same of a size known only then, and `whereUsed` marks one that shares
  memory with others never live at once. What empties such a slot goes where
  its life starts: `atStart(of: slot) { ... }`.
- `sizeOf(type)`, `offsetOf(type, path)` and `difference(a, b)` are constants
  the target settles. `difference` takes two sizes or offsets, or two
  addresses. An alignment is `offsetOf(.structure([.i8, type]), [1])`.
- `clear(address, type)` leaves storage all zeros.

A variable of the module is begun with its name, its type and what is said of
it, and is complete with its value, which is said part by part:

```
let record = llvm.constant(name, type, linkage: .HiddenOnce, inComdat: true)   // or 'variable'
record.open()                       // the struct
record.address(destroy)             // each part's type is the variable's to say
record.sizeOf(objectType)
record.open()                       // an array in it
for method in methods { record.function(method) }
record.close()
record.close()                      // and the variable is done
```

- The parts are `integer`, `zero` (null for a pointer), `address` of a name C
  has, `function` by its SIL name, `sizeOf`, `alignOf`, `offsetOf`, `string`,
  `distance`, and `value`, a constant that a function's builder made (`array`
  makes one of several).
- No object is made of a part, so a table of a thousand entries costs none: the
  parts are words in one array, of which a `close` makes one.
- What a value refers to is made **before** its variable is begun: there is one
  `LlvmInitializer`, and a variable begun within another stops the compiler.
- `open` and `close` know where in the variable they are, so `distance(to:)`,
  a reference relative to its own place, is given the target alone.
- `Appending` is a linkage, for `llvm.global_ctors`
  (`LlvmEmitter.constructors`) and `Debug`'s lists.

`LlvmModule` also defines a struct by its name (`define(_:)`) and declares a
constant of the runtime's (`declareConstant`).

There is no way in for text: what has no method yet gets one, with its C
function's name.

**How the module is made** (`LlvmBuilderApi.sb`): `LlvmModule`,
`LlvmInitializer`, `LlvmBuilder` and `LlvmDebugBuilder` go to `LlvmNative` (the
module, its context, the types made, the globals by the emitter's name, the
metadata by `LlvmMetadata`'s handle) or a function's `LlvmNativeFunction`. What
the emitter asks of a value (its type, its name) is answered without LLVM.

- A name is mangled as it is set (`"sable." + SymbolNames.mangle`).
- What is called before it is declared is declared by the call, of the
  call's type (`LLVMAddFunction`); what is named before it is made (a
  variable's address in another's value) stands in as an unnamed
  global. Where the name is declared or defined, a declaration of the same
  type is kept, and anything else is replaced (`LLVMReplaceAllUsesWith`) and
  deleted. What a unit never defines is declared from its signatures
  (`externalDeclarations`); something named and never made stops the compiler.
- Types are made once each; a named struct by `LLVMStructCreateNamed`, its
  body with it. The data layout and triple are the target's.
- A slot is made where the function starts, before an instruction that
  stands in for the entry's own code (a `freeze`, erased when the function is
  complete). A block placed at the end (`atEnd`) is in the function from the
  start, as LLVM's builder asks a block's module for the data layout, and moved
  to the end, in order, when it is complete.
- A path of more than one step is an `extractvalue` or `insertvalue` a step
  (the C API takes one index), the steps named after the instruction's own
  name: `t5.e1`, `t5.i1`.
- `LlvmNativeLifetimes` marks where each slot is live, over each instruction's
  uses (`LLVMGetFirstUse`) and each block's successors. What empties a slot
  where its life starts is built in a block that is never run, copied
  (`LLVMInstructionClone`) to each start and deleted.
- A module flag is a node added to `llvm.module.flags` by hand:
  `LLVMAddModuleFlag` has no `Max`.
- What LLVM's builder folds as it builds (an operation of constants) is a
  constant.
- Nothing is `dso_local`: the C API has no setter.

`--emit llvm-ir` and `sable dump ir` print the module through LLVM's printer,
and `SABLE_IR_OUT=<directory>` writes each unit's there before its passes, to
read or to compare two builds. No code reads what they print.

A crash in LLVM ends the compiler, not a child; a fatal error it reports is said
with the function it was compiling (`LlvmFatal.sb`).

### Optimizing and writing objects

The emitter hands its module over (`EmittedIr`, `LlvmEmitter.emitUnit`), and a
task compiles it in the compiler's process (`CodeGen/LlvmCompile.sb`): a unit, a
whole program, an object (`--emit obj`), a test or benchmark harness, a library,
a plugin's, a hot program's or a patch's unit. `--emit asm` and `sable bench
--emit asm` (`LlvmOutput.Assembly`) and `dump ir --after-llvm`
(`LlvmOutput.Text`) are made the same way. So is the vectorization report,
whose remarks come through a diagnostic handler
(`LLVMContextSetDiagnosticHandler`).

**What is set on the module** (`LlvmCompile.prepare`): the target's processor
and features on each function it defines where the runtime may be inlined into
it (a function with features of its own keeps them, before the target's),
`uwtable` on Linux and Windows, Apple's frame pointers as clang 23's driver
asks (`"frame-pointer"` `"non-leaf-no-reserve"` on arm64, `"all"` on x86_64),
`optsize` and `minsize` at `-Os` and `-Oz`, a function's alignment where the
build aligns code, the `PIC Level` module flag where the build is `-fPIC`,
`source_filename` the unit's name, and an unoptimized Windows program's
functions external, which a backtrace names. The module is verified
(`LLVMVerifyModule`) before its passes: what breaks LLVM's rules, debug
information among it, is the compiler's error rather than an object with no
debug information.

**What clang sets without being asked, set explicitly**
(`LlvmCompileSettings`), as clang 23's driver and `EmitAssemblyHelper` set it
for the IR they are given:

| | clang | in process |
|---|---|---|
| Pipeline | `default<On>`; `thinlto-pre-link<On>` with `-flto=thin`, `lto-pre-link<On>` with `-flto`; O2's at `-Os` and `-Oz`, which LLVM 23 has no pipeline of its own for | `LLVMRunPasses` with that text |
| Loop vectorization | at -O2, -O3, -Os | `LLVMPassBuilderOptionsSetLoopVectorization` |
| SLP vectorization | at -O2, -O3, -Os, -Oz | `…SetSLPVectorization` |
| Unrolling, interleaving | above -O1 | `…SetLoopUnrolling`, `…SetLoopInterleaving` |
| Merging functions | `-Xclang -fmerge-functions` at -Os, -Oz | `…SetMergeFunctions` |
| Code generator's level | None at -O0, Less at -O1, Default at -O2, -Os, -Oz, Aggressive at -O3 | the target machine's |
| Relocation model | PIC for every triple here but WebAssembly's (static) | `SableLlvmTargetMachine2` |
| Sections per function and datum | `-ffunction-sections -fdata-sections` on Linux and Windows | `SableLlvmTargetMachine2` |
| Processor and features | the driver's default for the triple | the same (`NativeTarget.describe`) |
| Instruction selection | `-fno-global-isel` (AArch64 macOS), `-mllvm -fast-isel=false` (WebAssembly) | `LLVMSetTargetMachineGlobalISel`; LLVM's own option, once a process (`LlvmCompile.prepareProcess`): at -O0 LLVM turns FastISel on again whatever the target machine says |
| Loop alignment | `-falign-loops=32` at -O2, -O3 | each loop's latch given `llvm.loop.align` 32 (`LlvmCompile.alignLoops`) |
| ThinLTO's summary | `-flto=thin` | `SableLlvmThinBitcode` |
| Code model | the target's default (small) | the same, unset |
| Frame pointers | Apple's: `-mframe-pointer=non-leaf-no-reserve` on arm64, `all` on x86_64 | `"frame-pointer"` the same on macOS's and iOS's functions (`LlvmCompile.appleFramePointers`) |

What the C API has no setter for, the shim's `SableLlvmTargetMachine2` sets,
and every target machine is made by it: sections, `UseInitArray`, `EmitAddrsig`
(on ELF and COFF, as clang's `-faddrsig`), the relocation model, the debugger
tuning (`llvm::DebuggerKind`: LLDB on every target, as clang's `-glldb`, where
clang's driver would choose GDB off Apple's systems; CodeView is not tuned, and
Windows is given the same) and `ObjectFilenameForDebug` (CodeView's
`S_OBJNAME`: the unit's name, or a part's file, which its key has (#6640), not
the object's path, which would make the same
unit another object in every folder, nor its file's name, which is a hash of
how it was made). The command line clang leaves out of CodeView
(`-gno-codeview-command-line`) is left out here. Without `UseInitArray` LLVM
writes an ELF object's constructors to `.ctors` and its destructors to
`.dtors`, which neither glibc's start-up nor lld runs, and COFF's and Mach-O's
in reverse.

### The link

A Windows program or DLL is linked by lld in the process
(`SableLlvmLink`, `LlvmCompile.link`): the arguments clang's driver is given
are made lld-link's as clang 23 makes them (`clang -###`: the output, the
static C runtime's and `oldnames` default libraries, `-nologo`, `-debug`
for `-g`, `-dll` and its import library, `-Wl,` taken off, and with `-flto`
the link's optimizer's level, `-opt:lldlto=`, as ld64.lld's `--lto-O` and
ld.lld's `-plugin-opt=O` say it: the build's own), and lld-link
finds Visual Studio's libraries and the Windows SDK itself. Any argument it
does not know leaves the link to clang. ThinLTO's link is lld's own, in
the process. The link runs in its directory: one at a time, the
process's directory changed for it and back, since lld reads relative paths
from it and a PDB names it (#686).

A Linux program, shared library or relocatable link is lld's too
(`ld.lld`, `LlvmCompile.ldLldArguments`), on a Linux machine or with a
sysroot: as clang 23's Gnu toolchain makes them (`clang -###` against a
sysroot laid out as Ubuntu's): the emulation, `-pie` and the dynamic linker
for a program, `-shared` or `-r`, glibc's `Scrt1.o`, `crti.o` and `crtn.o`
and GCC's `crtbeginS.o` and `crtendS.o`, the directories given then the
system's, `-plugin-opt=` for the link's optimizer where `-flto` is given
(its processor, level, ThinLTO and sections), the rest in order with
`-Wl,` taken off, then `libgcc`, `libgcc_s`, `-lpthread` for `-pthread`
and `libc`. What it needs is found as clang finds it
(`LinuxLinkFiles.find`): the newest GCC of a triple clang knows for the
architecture under `usr/lib/gcc` or `usr/lib64/gcc`, the start files in
the multiarch directory or `lib64`, and the dynamic linker; where any is
missing (musl's systems among them), or an argument is one it does not
know (`-static`), clang links. A distribution's clang may add
options of its own (Ubuntu's `-z relro --build-id`); upstream's are what
it follows.

A macOS link is written the same way (`ld64.lld`,
`LlvmCompile.ld64LldArguments`), from clang's Darwin toolchain: the
architecture, `-platform_version macos` with the oldest version built for and
the SDK's (its `SDKSettings.json`), `-syslibroot`, `-dylib` or `-r`, `-lSystem`
and compiler-rt's builtins. The SDK is the one given, SDKROOT's, or the Command
Line Tools' or Xcode's (`AppleLinkFiles.find`); with none, with `-g` (after
which clang's driver runs dsymutil), or with an argument it does not know,
clang links. It is used only on a Mac host. A static library's units are joined
otherwise, as ld64.lld has no `-r`: objects by Apple's linker through clang,
bitcode in the process (`LlvmCompile.joinBitcode`). ld64.lld writes the debug
map only for the symbols it keeps, so a macOS program with debug information
and `strip = "local"` is stripped by `strip -x` after its `.dSYM` is made.

**WebAssembly's link.** A module of WASI's preview 1, with threads or
without, and the browser's are linked by lld's wasm flavor in the process
(`LlvmCompile.wasmLdArguments`, #844), given what clang 23's driver gives
`wasm-ld`: wasi-libc's start file, a command's or for the browser a
reactor's, its libraries, the threads' where the target has them, and
compiler-rt's builtins (`WasiLinkFiles`). It is handed objects still:
`wasm-ld` sees no name an `@export("js", …)` function is exported by in
bitcode before it is optimized. Where clang's driver runs Binaryen's
`wasm-opt` after an optimized link if one is on the path, this link does
not, so that a module does not depend on it.

**Bitcode only for the compiler's lld.** ThinLTO's or LTO's bitcode, and the
runtime as bitcode, are written only where lld links in the process
(`NativeBuild.linksBitcodeFor`, which asks what `LlvmCompile.lldArguments`
does): Windows' link from any machine, Linux's where its start files are found
(on a Linux machine or in the sysroot), macOS's on a Mac with its SDK. Any
other link is another LLVM's, which cannot read LLVM 23's bitcode: Android's
through the NDK's clang (LLVM 21 in r30), a `wasm32-wasip2` component's through
wasi-sdk's `wasm-component-ld`, iOS's through Xcode's, a Linux link without its
start files through the system's clang. Those are handed objects, the runtime
compiled to one, and an optimized build has no link-time optimization there (a
manifest that asks for it is warned). Moving Android's into the process would
need its driver logic written as `ldLldArguments` is, the NDK's builtins and
libunwind among it, and is not done.

**lld's fatal errors.** A fatal error of lld's (a damaged archive, a COFF
link with no entry point) returns with what lld said (#1646):
`SableLlvmLink` runs it under LLVM's `CrashRecoveryContext`, enabled for the
link alone. The compiler says the link failed, and leaves any later link of
the process to clang, as lld cannot run again after one. That context is the
calling thread's alone, and lld for ELF reads its inputs on several: an error
met on another ends the process with nothing said. So the libraries a program
names are looked through first (`LinkInputs`: an archive's members, an ELF
file's sections), and a link of one that is damaged has `--threads=1`. Damage
it does not see, as in a system's own library, still ends the compiler so.

**Archives.** A static library is written in the process: a Windows
target's by lld's `llvm-lib` (`lld-link /lib` through `SableLlvmLink`),
compiler-rt's builtins merged in; an ELF, Mach-O or WebAssembly
target's by `NativeArchive` (the GNU format, or Darwin's with `__.SYMDEF`
and members aligned to 8), each member indexed by its symbol table (a
WebAssembly object's is in its `linking` section) or, for bitcode, by
what LLVM itself reads of the module (`LLVMGetBitcodeModuleInContext2`:
every definition that is not local or LLVM's, `_` before it on Mach-O).
A Linux or WebAssembly library of objects is the same bytes as `llvm-ar
rcsD` writes. No archiver is run for any target (#844).

### Debug information

**The debugger's tuning.** The target machine tunes DWARF for LLDB on every
target (where clang's driver tunes it for GDB off Apple's systems), as
`sable debug` runs LLDB first; CodeView is not tuned.

**The unit's language.** Sable has no code of DWARF's, and the unit says C's
(`DW_LANG_C`). One of the range DWARF leaves to users is not taken by the
debuggers in use: with it, Ubuntu 24.04's LLDB 18 says it has "no plugin
for the language" and shows no local variable, and no global's value; GDB 15
and LLDB 23 show them. What a debugger does not know of Sable from the
language it learns from the types' names, by the formatters.

**Files with their text.** `LLVMDIBuilderCreateFile` takes no source; a
file whose text goes in the line table (the standard library's) is made by
`LLVMDIBuilderCreateFileWithChecksum` with the text's MD5, as clang
describes a C file, so a debugger shows a library frame's source.

**Trampolines (#1233).** `SableLlvmDIBuilderCreateTrampoline` in the shim
is `LLVMDIBuilderCreateFunction` with a trampoline's target
(`targetFuncName`, `DW_AT_trampoline`), which no C API sets and which
cannot be set after: a subprogram without one is made without the
operand, and a definition's is distinct. Each witness thunk's subprogram
is made with it, and lldb steps through the thunk into the method. Ubuntu
24.04's LLDB 18 does not read the attribute, and steps through by the
thunk's lines (docs/04, *Debugging*). GDB 15 steps over the call: `break
Demo.Dog.name` stops in the method there.

### The runtime shipped, clang only for C

A program with no C of its own is built, at every level and
profile, with no C compiler on the machine.

**What the release ships.** The runtime's C is compiled once, on the machine
that packages the release, into bitcode before any of LLVM's passes (`clang -c
-emit-llvm -O2 -Xclang -disable-llvm-passes -fvisibility=hidden`, `-fPIC` for
ELF, the target's flags), one module a profile (minimal, standard, full), so
that the front end emits what an optimized build needs (lifetimes, type-based
alias information, no `optnone`) and every variant is made from it. They are
entries of the release's prebuilt build cache (`cache/` beside `sable`), warmed
by `sable cache warm --output` as `tools/release/package.sh` packages it, with
the dev and release profiles' runtimes and a single file's (`-O2`, joined
whole) compiled from them, and the standard library's archive
(`NativeBuild.runtimeBitcode`, kind `runtime-bitcode`). Their key is the
runtime's source and the flags, not the clang that made them (`shipped`):
bitcode is read by its LLVM or a newer one, so the packaging machine's clang
must be of LLVM 23 or older. On Windows, compiler-rt's builtins
(`clang_rt.builtins-<arch>.lib`, 128-bit division, F16) are copied from that
clang into `lib/` beside `sable`, where a link takes them from
(`NativeBuild.windowsBuiltins`). The install scripts say where the system's C
library is missing (glibc's start files, macOS's SDK, the Windows SDK), which a
link needs.

**How the compiler uses it.** Every runtime a build links (each level,
`-Os`/`-Oz`, ThinLTO or LTO bitcode, sections, alignment, a profile's
stubs) is compiled in the process from that bitcode
(`LlvmCompile.compile(foreign: true)`, `prepareForeign`): the target's
triple and data layout as LLVM gives them, each function's processor and
features the target's (`NativeTarget.processor`), keeping those a
function asks for of its own (`__attribute__((target))`) beyond the
module's common ones, and the level's attributes and alignment. Its key
names the library (`llvm=sable-llvm 23.1.5`), not clang. What a smaller
profile leaves out is stubbed from the full profile's bitcode and the
smaller one's, read in one context (`RuntimeProfiles.absentStubs`); a
plugin host's table of the runtime's symbols is read from the bitcode and
built through the API (`NativeBuild.pluginHostModule`).

**Xcode's bitcode.** The runtime's bitcode made locally on a Mac is Apple
clang's, which asks a function with a big frame to probe its stack by
calling `__chkstk_darwin` (`"probe-stack"="__chkstk_darwin"`). LLVM's own
AArch64 cannot; LLVM's clang 23 asks for no probe on any target but with
`-fstack-clash-protection` (`"inline-asm"`), so `prepareForeign` drops a
probe by call from every function it reads, as clang 23 compiles C.

**Where clang still compiles it.** Where nothing shipped matches — for a
target the release has no bitcode for (another platform, WebAssembly, the
browser, a `--sysroot` of one's own), or where `SABLE_LIBRARY_SOURCE`
names a checkout whose `runtime/` differs from the one shipped — clang
makes the bitcode once, kept in the build cache under a key that names
that clang (`cc=`). Without clang the build says so before compiling
anything (`NativeBuild.missingRuntimeCompiler`): "the runtime is not
shipped compiled for <triple> with this compiler …, and compiling it
needs a C compiler".

**What asks no clang.** The target's description (`NativeTarget.describe`): its
triple normalized by LLVM (`LLVMNormalizeTargetTriple`) and, for Apple's
systems, written as clang's driver writes it (`arm64`, the version in three
parts, `NativeTarget.asClangWritesIt`), its data layout from a target machine
(`LLVMCreateTargetDataLayout`), and its processor and features from a table of
what clang 23's driver gives each target by default, checked against `clang
-###` for each. The host's triple is the compiler's own. `clang --version` keys
no cache but those of what clang compiles (a package's C, the runtime made
locally, a fuzz build), nor decides a thunk's prologue (LLVM 23 is the
compiler's). Linux's link finds glibc's start files itself (`LinuxLinkFiles`).

**`sable fuzz` (#1234).** The harness is compiled in the process at `-O1`
with what clang's `-fsanitize=fuzzer,address` adds: `sanitize_address`
and `optforfuzzing` on each function, every frame pointer kept, and after
the pipeline SanitizerCoverage (`sancov-module`: edges with indirect
calls, inline 8-bit counters, the table of blocks, traced comparisons,
the stack's depth on Linux) and AddressSanitizer (`asan`, use after scope
checked), their options given to LLVM once a process
(`LlvmCompile.askSanitizers`), as clang's BackendUtil runs them. clang
compiles the runtime and the shim with AddressSanitizer and UBSan, and
links them with libFuzzer's and the sanitizers' runtimes: it reads no IR,
so Ubuntu's clang 18 links what LLVM 23 compiled. The runtime's C is not
instrumented for coverage: filling an array with the input would reach
new edges and new counts of them with each length, and libFuzzer would spend its
time on those.

**ThreadSanitizer** (`tools/tsan/run.sh`, CI's tsan job). `sable build --emit obj
--sanitize thread` writes the object with what clang's
`-fsanitize=thread` adds: `sanitize_thread` on each function and, after
the pipeline, `tsan-module` and `function(tsan)`
(`LlvmCompile.compileForThreadSanitizer`); clang compiles the runtime with
the sanitizer and links the two.

**Not done.** A release carries no runtime for another host's targets: `sable
target add` still needs clang to make one.

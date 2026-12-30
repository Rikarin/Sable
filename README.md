# Sable

**A systems language with C#-shaped syntax, Swift-style value semantics and
reference counting, Rust-style move checking, and compile-time checks on how
memory is used — compiled ahead of time to native code through LLVM.**

```sable
module Tour

/// A closed union: a `match` over it must cover every case.
union Shape {
    Circle(radius: F64)
    Rect(width: F64, height: F64)
}

protocol Describable {
    fn describe() -> String
}

extension Shape: Describable {
    var area: F64 => match self {
        case .Circle(let r)      => 3.14159 * r * r
        case .Rect(let w, let h) => w * h
    }

    fn describe() -> String => "a shape of area \(area)"
}

union ShapeError { Negative(side: F64) }

/// Errors are typed: callers know exactly what can go wrong.
fn square(side: F64) throws(ShapeError) -> Shape {
    guard side >= 0.0 else {
        throw .Negative(side: side)
    }

    return .Rect(width: side, height: side)
}

fn main() {
    let shapes: Shape[] = [.Circle(radius: 1.0), .Rect(width: 2.0, height: 3.0)]
    var total = 0.0
    for shape in shapes {
        print(shape.describe())
        total += shape.area
    }

    print("total area: \(total)")

    do {
        print(try square(side: 4.0).describe())
        print(try square(side: -1.0).describe())
    } catch .Negative(let side) {
        print("a side cannot be \(side)")
    }
}
```

```
$ sable run tour.sb
a shape of area 3.14159
a shape of area 6.0
total area: 9.14159
a shape of area 16.0
a side cannot be -1.0
```

> **Sable is pre-1.0 and changes often.** The language, the standard library
> and the toolchain all work end to end, but nothing is stable yet: expect
> source changes between versions, and don't ship production code on it.

## Why Sable

- **Familiar syntax.** If you read C# or Swift, you can read Sable: braces,
  `fn`, `struct`, `class`, `protocol`, `extension`, generics with `where`
  clauses, string interpolation.
- **Memory safety without a garbage collector.** Values are copied, classes are
  reference-counted, and move-only types (`@noncopy`) are checked at compile
  time. Exclusive access to mutable state is enforced, statically where it can
  be and at run time where it can't.
- **Most data doesn't need to be a graph.** Sable lets you say where memory
  lives — inline, in a region that is freed all at once, or counted — and
  checks that references don't outlive what they point into. See
  [the memory model](docs/02-memory-model.md).
- **Protocols, unions and generics.** Protocols with associated types and
  default implementations; closed unions whose `match` must be exhaustive;
  structural unions like `Int | String`; generics that are specialized for
  speed by default and boxed (`any P`) when you ask.
- **Typed errors.** `throws(MyError)` says exactly what a function can throw,
  and a `catch` that doesn't cover every case is a compile error.
- **async/await and actors**, with `Sendable` checking at actor boundaries.
- **Reflection you only pay for when you use it**, and source generators
  instead of macros: ordinary Sable functions that write code while a package
  compiles.
- **C interop.** `@extern` and `@export` follow the platform's C calling
  convention, `sable bindgen` writes declarations from a C header, and a
  package names the C libraries it links.
- **One tool.** `sable` builds, runs, tests, benchmarks, formats, lints,
  documents, debugs and manages packages, and serves the language server.

## Getting started

### Install

On Linux (x86-64, arm64) and macOS (Apple silicon), install the latest release,
or update to it, with:

```bash
curl -fsSL https://github.com/Rikarin/Sable/releases/latest/download/install.sh | sh
```

On Windows (x64), from PowerShell:

```powershell
irm https://github.com/Rikarin/Sable/releases/latest/download/install.ps1 | iex
```

It installs into `~/.sable/toolchains/<version>` (`%USERPROFILE%\.sable` on
Windows; set `SABLE_HOME` to move it), points `~/.sable/bin/sable` at it
(`bin\sable.cmd` on Windows), and checks the download against the release's
`SHA256SUMS`. Add `~/.sable/bin` to your `PATH`, then:

```bash
sable --version
```

The compiler, LLVM and the linker come with it: Sable needs no C compiler.
What it takes from your system is the C library a program links with:

- **macOS**: Apple's SDK, `xcode-select --install`
- **Linux**: the C library's development files, such as
  `sudo apt-get install libc6-dev libgcc-13-dev`
- **Windows**: Visual Studio's C++ build tools, with the Windows SDK

You need `clang` only for a package with C sources of its own, `sable
bindgen`, `sable fuzz`, or a target whose runtime the release does not have
compiled; and `lldb` (or `gdb`, on Linux) only for `sable debug`.

`sable toolchain install <version>` installs other versions beside it, `sable
toolchain default <version>` makes one the default (the one
`~/.sable/bin/sable` runs), and `sable toolchain pin` picks one for a
workspace.

The release is also a container image, with clang for packages that have C
sources:

```bash
docker run --rm -v "$PWD":/work ghcr.io/rikarin/sable:latest build
```

In GitHub Actions, the repository is an action that installs the toolchain your
workspace pins (or the latest), puts `sable` on the path and caches builds:

```yaml
- uses: Rikarin/Sable@v0.30.1
- run: sable build
```

Elsewhere (Intel Macs, or a commit no release has), build from source. The
compiler is written in Sable (`compiler/`), so it is built by a released
`sable`: one you have, or the one the repository pins. Python 3 fetches and
checks what the build needs: the LLVM library the compiler emits code through
(once, into `~/.sable/llvm`), and the pinned release:

```bash
git clone https://github.com/Rikarin/Sable.git && cd Sable
python3 -I tools/bootstrap/bootstrap.py fetch-llvm
```

With a released `sable`, built against the library and the runtime of the
checkout, not those the release carries:

```bash
cd compiler && SABLE_LIBRARY_SOURCE=$PWD/.. sable build --release
```

With no `sable` at hand, on a platform a release is for:

```bash
python3 -I tools/bootstrap/bootstrap.py fetch
python3 -I tools/bootstrap/bootstrap.py stages --stages 1
cd compiler && ../target/stages/stage1/sable build --release
```

The compiler is `compiler/target/release/sable` (`sable.exe` on Windows), the
library and the runtime inside it. Run it from there, or install it as a
toolchain beside the released ones, with `sable toolchain install <version>
--from <directory>` and `sable toolchain default <version>`. On Windows the
default is `~/.sable/bin/sable.cmd`, which runs the toolchain
`~/.sable/default-toolchain` names.

### Your first program

A single file runs directly:

```bash
sable run hello.sb
```

For anything bigger, make a package:

```bash
sable new hello
```

```bash
cd hello && sable run
```

That gives you this layout:

```
hello/
├── package.sb     the manifest
└── src/
    └── main.sb    the entry point
```

### The manifest

A package's manifest, `package.sb`, is itself written in Sable, so it is
type-checked and your editor completes it:

```sable
import Sable.Build

let manifest = Package {
    name: "hello",
    version: "0.1.0",
    edition: 2027,
    dependencies: [
        .registry("sable-json", "^1.2"),
        .path("shared", "../shared"),
        .git("http", "https://github.com/example/http.git", tag: "v0.4.0"),
    ],
}
```

It runs at build time in a sandbox: no I/O, no clock, nothing that would make
one machine's build differ from another's. `sable add` and `sable remove` edit
it for you, keeping your comments and layout. Workspaces of several packages,
features, build profiles and build scripts are all described in
[docs/05](docs/05-toolchain.md).

## The `sable` command

| Command | What it does |
|---|---|
| `sable new`, `sable init` | start a package |
| `sable run`, `sable build` | compile (and run) a package or a single file |
| `sable check` | type-check without generating code — fast |
| `sable test` | run `@test` functions; `--doc` also runs doc examples |
| `sable bench` | run `@bench` functions and compare with a baseline |
| `sable fuzz` | fuzz `@fuzz` functions with libFuzzer |
| `sable fmt` | format source; there are no options, by design |
| `sable lint`, `sable fix` | run the lints over the package, its tests and benches too, at the levels your manifest sets; apply their fixes |
| `sable doc` | generate documentation |
| `sable debug` | build with debug info and run under lldb (or gdb with `--gdb`), with Sable-aware formatters |
| `sable diag` | read a running program's counters, traces, heap and tasks |
| `sable repl` | an interactive session |
| `sable clean`, `sable cache` | remove the target directory; list, prune, clean or warm the shared cache |
| `sable add`, `remove`, `update`, `tree`, `vendor` | manage dependencies |
| `sable tool` | run or list the package's tools, at their locked versions |
| `sable publish`, `yank`, `search`, `owner`, `login`, `logout` | work with a registry |
| `sable install`, `uninstall` | install a published package's binaries in `~/.sable/bin`, or remove them |
| `sable libraries` | the shared libraries of Sable's a program needs, and where each is ([docs/11](docs/11-shared-libraries.md)) |
| `sable registry` | serve a registry of your own, and issue its tokens |
| `sable toolchain` | install, list, choose and pin toolchain versions (see Install) |
| `sable target` | add the C library of another machine, for `--target` |
| `sable explain S3004` | the full explanation of a compiler diagnostic |
| `sable bindgen header.h` | Sable declarations for a C header |
| `sable lsp` | the language server, for editors |
| `sable completions bash` | a completion script for bash, zsh, fish or powershell |
| `sable dump`, `interpret` | the compiler's layers as text, and its SIL interpreter, for the compiler's own tests |

`sable help <command>` shows each command's options. `--target <triple>`
cross-compiles, and `--message-format json` gives machine-readable diagnostics.

## Editor support

The VS Code extension in [editors/vscode](editors/vscode) gives you
highlighting, diagnostics as you type, completion, go to definition, find
references, rename, hover, inlay hints, formatting, code actions, tasks and
debugging. [editors/](editors/) also has setups for Vim and Neovim, Helix, Emacs
and Sublime Text, and any other editor with LSP support can run `sable lsp`.

For an IDE made for Sable there is [Den](https://github.com/SableLang/Den),
laid out like Xcode and written in Sable itself.

## Made with Sable

[SableLang](https://github.com/SableLang) has the projects built on the
language. Like Sable they are young, and change often:

| | |
|---|---|
| [Den](https://github.com/SableLang/Den) | An IDE for Sable: edit, build, test, debug and commit, laid out like Xcode |
| [Anbu](https://github.com/SableLang/Anbu) | A UI toolkit: text, layout, styling, markup, reactive state and controls |
| [Platform](https://github.com/SableLang/Platform) | Windows, input, graphics, audio and XR, a package for each backend |
| [Engine](https://github.com/SableLang/Engine) | The Vixen game engine, being ported from C# |
| [Raven](https://github.com/SableLang/Raven) | A shading language and its compiler, to GLSL, SPIR-V and GLSL ES |
| [Geometry](https://github.com/SableLang/Geometry) | Meshes: operations on them, UV unwrapping, remeshing and baking |
| [DataFrame](https://github.com/SableLang/DataFrame) | Tabular data, as pandas and Polars are to Python |
| [Clients](https://github.com/SableLang/Clients) | Clients for databases, caches, message brokers and Kubernetes |
| [PDF](https://github.com/SableLang/PDF) | PDF documents composed in code |

## Learning the language

| | |
|---|---|
| [spec/SYNTAX.md](spec/SYNTAX.md) | **The language reference**, with an example for every construct |
| [docs/10-best-practices.md](docs/10-best-practices.md) | Best practices: which construct to reach for, what each costs, and how to write Sable when coming from C# |
| [examples/](examples/) | Sample programs, from hello world to an async service and a static site generator |
| [docs/01-overview.md](docs/01-overview.md) | The design: what Sable is for, and what it deliberately leaves out |
| [docs/02-memory-model.md](docs/02-memory-model.md) | Inline values, regions, reference counting, and how references are checked |
| [docs/03-type-system.md](docs/03-type-system.md) | Protocols, unions, generics, variance and effects |
| [docs/05-toolchain.md](docs/05-toolchain.md) | The `sable` command, manifests, packages and builds |
| [docs/06-runtime-and-stdlib.md](docs/06-runtime-and-stdlib.md) | The runtime, reflection and the standard library |
| [docs/08-source-generators.md](docs/08-source-generators.md) | Source generators |
| [docs/09-globalization.md](docs/09-globalization.md) | Locales: what `Sable.Globalization` is built on, and why |
| [docs/11-shared-libraries.md](docs/11-shared-libraries.md) | Shipping the standard library and packages as shared libraries: a guide for authors and distributions |
| [docs/diagnostics/](docs/diagnostics/) | What every compiler diagnostic means — the pages `sable explain` prints |

## Status

The compiler, runtime, standard library, package manager and language server
are all built and tested. What's still missing is tracked in
[GitHub issues](https://github.com/Rikarin/Sable/issues): the label
[`compiler`](https://github.com/Rikarin/Sable/issues?q=is%3Aissue+is%3Aopen+label%3Acompiler)
has the compiler's,
[`stdlib`](https://github.com/Rikarin/Sable/issues?q=is%3Aissue+is%3Aopen+label%3Astdlib)
the standard library's and
[`runtime`](https://github.com/Rikarin/Sable/issues?q=is%3Aissue+is%3Aopen+label%3Aruntime)
the runtime's, and `priority: high` marks what comes first.

## Contributing

Bug reports and pull requests are welcome. [CONTRIBUTING.md](CONTRIBUTING.md)
explains how the repository is laid out, how to build and test the compiler,
and the tools that help when working on it.

## License

Sable is licensed under the [Apache License 2.0](LICENSE). Test data from
other projects keeps its own license, which lies beside it, as in
[tests/lib/Sable.Drawing/shaping](tests/lib/Sable.Drawing/shaping/), and
[licenses](licenses/) has those of the data the library's tables are made
from.

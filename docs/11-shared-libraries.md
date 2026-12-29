# Shipping shared libraries

A guide for package authors and for those who put a system together of programs
written in Sable: how the standard library and packages are built as shared
libraries (`.so`), installed, linked against and updated. How it works is in
docs/05 §5.4, "Shared libraries", and docs/06 §6.3.

It is for Linux, on x86-64 and arm64. The programs and the libraries of a system
are built by one release of the compiler: Sable has no stable ABI, and none is
promised here. What does not go together is refused, by name, before any of it runs.

A program is linked statically unless it asks for this, and needs none of what
follows.

## For the author of a package

Nothing has to be declared. A package that others can depend on can be a shared
library; its modules, types and functions are the library's, and its
dependencies are libraries of their own.

```bash
sable build --shared-libraries      # in a program's package: the program, its libraries beside it
sable build --shared-libraries      # in a library's: its library, and those it depends on
```

They are in `target/<profile>/`. `sharedLibraries: true` in a profile of
`package.sb` says the same as the option.

What a program takes into itself of a package, which a new library cannot change
in a program that is there:

- the bodies of generic functions, and of the other functions that are part of
  its interface: those that take an `@autoclosure`, are `const`, return `some`, or
  extend a generic type;
- the layout of its types: their stored fields, private ones too, and their cases;
- the values of its constants.

A release that changes none of these, and adds, removes and renames nothing, is
one that programs take without being built again. Where a function is generic only
at its surface, giving the work to one that is not keeps the work out of the
programs.

## Building and installing the libraries of a system

`sable install --libraries <dir>` builds a package with the `release` profile and
puts its library in a folder; `--installed-libraries <dir>` names the folder that
already has what it is to be linked against. Here the folder is `/usr/lib/sable`,
and each package of the system is made in a staging folder, `$DEST`:

```bash
# The standard library and the runtime, one library: once for each release of the compiler.
sable install sable-std --libraries $DEST/usr/lib/sable

# A package on disk, against what is installed. One it depends on that is not
# there is built and put in $DEST too.
sable install --path shapes --libraries $DEST/usr/lib/sable --installed-libraries /usr/lib/sable

# One of the registry.
sable install shapes@1.2 --libraries $DEST/usr/lib/sable --installed-libraries /usr/lib/sable
```

Install the libraries a package depends on before it. `--features`,
`--no-default-features` and `--all-features` choose the features it is built with:
a program that wants another one is refused, so turn on what the system's programs
use. The folder then has

| | | needed |
|---|---|---|
| `libshapes-<key>.so` | the library | to run |
| `interfaces/shapes/` | what programs are built against it by | to build |

so that a distribution can have a package of each: one of libraries, which any
number of keys of one Sable package can be installed of side by side, and one for
development, of which there is one version at a time. The interface has the package's
declarations and comments, and the bodies that are part of its interface; every
other body is blank. The package's source generators are there too, and run over a
program that depends on the package, or on one that hands it on (`isPublic: true`),
as they do with its source.

The profile is that of the package's own manifest. `strip: "symbols"` makes the files a
third smaller or more, and what a trap prints less useful.

## Building programs

```bash
sable build --release --installed-libraries /usr/lib/sable
```

The program is `target/release/<name>`: its own code, and its own instances of
generic types. A dependency that is installed is linked against where it is, and
the source its manifest names is neither compiled nor fetched. One that is not is
built, and its library put beside the program: install that one with the program, or
as a library of the system, but not both.

The program finds the folder by itself as it starts, and looks beside itself
first; the system's loader needs no setting. The libraries may be moved to a folder
the loader looks in, or be found by `LD_LIBRARY_PATH`, as any.

A program's build asks for `debug-assertions`, `deny-reflection` and `arc-checks` as
the libraries were built. So a `dev` build, whose assertions are on, is refused
against libraries of `release`: use a profile with `debugAssertions: false`, or
libraries installed with `--profile dev` in a folder of their own.

## Building an image on another machine

`--target` says what the libraries and the programs are for, and `--sysroot` where
the root of that system is on the machine that builds, whose C library they are
linked with. Give both commands the same two. So an image is built against its own C
library, and one for arm64 on x86-64:

```bash
root=/build/image                            # with the C library and its headers in it
for="--target aarch64-unknown-linux-gnu --sysroot $root"

sable install sable-std $for --libraries $root/usr/lib/sable
sable install --path shapes $for --libraries $root/usr/lib/sable --installed-libraries $root/usr/lib/sable
sable build --release $for --installed-libraries $root/usr/lib/sable
sable libraries --sysroot $root $root/usr/bin/app
```

The program is in `target/aarch64-unknown-linux-gnu/release/`, or `target/release/`
where the target is the machine's own. It looks for its libraries in
`/usr/lib/sable`: a folder under the sysroot is named as the image has it. Installed
elsewhere, in a staging folder, the libraries are found by where that folder is on the
machine that builds, so build programs against the ones in the root.

The machine that builds needs clang, once for each target, to compile the runtime.
Without `--sysroot`, the C library is the machine's, or for another target the one
`sable target add` puts in `~/.sable`. A library's key is the same whichever it is, and
wherever the root is; what it takes of the C library, by symbol versions, is what the
one it was linked with has, so use one no newer than that of the systems it runs on.

One folder has the libraries of one target.

## What a program needs

```bash
sable libraries /usr/bin/app
sable libraries --json /usr/bin/app
sable libraries --installed-libraries /usr/lib/sable     # those a folder has
sable libraries --sysroot /build/image /build/image/usr/bin/app
```

```text
libsable-std-007bf4e6e1f9a4f8.so  sable-std 0.29.0  /usr/lib/sable/libsable-std-007bf4e6e1f9a4f8.so
libshapes-427c994e5328d2d3.so  shapes  not found: there is /usr/lib/sable/libshapes-9d20c5b1a7e64f03.so
```

It ends with the status 1 where one is not found. The names are those of the
program's `NEEDED` entries, so a tool that reads those for C libraries finds them
too: the file name, with its key, is what a package of a program should depend on.

## Updating

- **A library whose interface is as it was** has the same key, and so the same file
  name. Install it over the one there: every program uses it when it next starts.
- **One whose interface, or a body that is part of it, changed** has another key.
  Install it beside the one there, build the packages that depend on it again, then
  the programs, and take the old one away when `sable libraries` finds nothing that
  needs it. Until then the programs that are there run with the old one.
- **Another release of the compiler** changes every key.

The way to tell is the file's name. Installing is what works it out: no tool compares
two versions of a source.

What is wrong is said by name:

| | said by | |
|---|---|---|
| a program's library is not there | the loader, as it starts | `error while loading shared libraries: libshapes-427c994e5328d2d3.so: cannot open shared object file` |
| another was put under its name | the loader, as it starts | `libshapes-427c994e5328d2d3.so: version 'shapes-427c994e5328d2d3' not found` |
| which others there are | `sable libraries` | `not found: there is …` |
| a library is there of another compiler, target or profile, or was built against another of a package | `sable build` | which library, what it was built with, and what this build has |

The loader's message is all a program can say: none of its code has run, nor any of
the runtime's.

## What it saves and costs

Measured on x86-64 Linux, `release`, stripped (docs/05 §5.4 has the whole tables and
what was run). *Den* is an IDE on Anbu and Platform.

| | static | shared |
|---|---|---|
| a program that prints a line | 0.16 MB | 0.01 MB |
| a window with a text and a button | 30.7 MB | 0.4 MB |
| Den | 135.6 MB | 0.9 MB |
| the libraries, once: the standard library, Anbu, Den's own, thirteen of Platform | | 285.6 MB |
| the window's whole run | 6.1 ms | 16.6 ms |
| private memory of each of two windows | 6.9 MB | 20.9 MB |

So it saves room from the second or third program with an interface on, and costs
about 10 ms and 14 MB for each that runs, most of it what the loader writes into the
libraries' tables.

A call into a library costs what a call inside a program does: 0.8 ns, where the next one
waits for its result, of a function that is not inlined, as within the library; 0.9 ns
for 0.8 of an `open` method. What is lost is inlining: a function that a static `release`
program would have inlined, a multiplication, an addition and a mask, takes 0.8 ns where
it took 0.2. Generic functions are inlined as ever.

Making the standard library, optimized, takes three to four minutes and 10 GB of
memory, once for each release of the compiler; Anbu takes four minutes. Den's build
against the installed ones takes 75 seconds, its own package a library included
(`-j 4`). The interfaces of all fifteen libraries are
145 MB, which only a machine that builds needs.

## What is not supported

- **Another system than Linux.** macOS and Windows are refused; static programs are
  as ever there.
- **Libraries and programs of two compilers**, or of two targets.
- **Plugins, `--hot`, and libraries for C** (`--emit dylib`, `staticlib`): each has a
  runtime of its own.
- **Another runtime profile than `full`.**
- **`sable check`, `test`, `lint` and the language server against installed
  libraries**: they read a package's source. Tests, with `--coverage` too, are linked
  statically whatever the profile says.
- **A static stored property of a type declared in a function**, in a package: a
  package with one is refused.

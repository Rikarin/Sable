# 8. Source generators

A source generator is a Sable function that the compiler runs while it
compiles a package. It reads the declarations that carry its attribute and
writes new Sable source. The new files are compiled with the package as if
someone had written them by hand. This is the model of Roslyn's source
generators: the generator adds code, and never changes the code that is
already there.

Generators are what Sable has instead of macros. §8.10 says why.

```sable
// app/src/model.sb
module App

import Json

@json
public struct User {
    var name: String
    var age: Int
}
```

```sable
// json/generators/json.sb: the 'json' package's generator
module JsonGenerators

import Sable.Generators
import Sable.Text

@generator("json")
fn json(_ declaration: Declaration, into output: inout Output) {
    let body = TextBuilder()
    body.appendLine("extension \(declaration.name): JsonWritable {")
    body.appendLine("    public fn writeJson(into w: inout JsonWriter) {")
    body.appendLine("        w.beginObject()")
    for field in declaration.fields {
        body.appendLine("        w.field(\"\(field.name)\", self.\(field.name))")
    }
    body.appendLine("        w.endObject()")
    body.appendLine("    }")
    body.appendLine("}")
    output.add(file: "\(declaration.name).json.sb", body.build())
}
```

`App` gets an `extension User: JsonWritable` that nobody wrote. It is in the
build, the language server and the debugger like any other file.

---

## 8.1 Where generators live

A package's generators are the files under its `generators/` directory, next
to `src/`, `tests/` and `benches/`, except `generators/tests/` (§8.8). They are
not part of the package's library or binaries, and a build never links them.
The compiler builds them as a separate program, the *generator program*, and
runs that program in the SIL interpreter.

`@generator` anywhere else is S3093, as nothing would run it: in a
`generators/` directory among a package's sources, `src/generators/`, too, and
in the sources of a package that a workspace keeps under a `generators/`.

A generator is a top-level function with `@generator("name")`. There are two
kinds, told apart by their first parameter:

```sable
// Run once for each declaration that carries @json.
@generator("json")
fn json(_ declaration: Declaration, into output: inout Output)

// Run once for each package, with every declaration that carries @route.
@generator("route")
fn routes(_ pkg: Package, into output: inout Output)
```

`name` is the attribute it answers to. `@generator("json")` runs for every
declaration that carries `@json` or `@json(...)`. One package may have any
number of generators, but no two may share a name.

A *declaration generator* sees one declaration at a time, so each run can be
cached on that declaration alone. A *package generator* sees all of them at
once, for output that needs the whole set: a table of routes, a registry of
services, a list of commands. It runs when at least one declaration carries
its attribute. With `@generator("name", always: true)`, it runs for every
package that can see it, even one with no such declaration, as long as the
package has a file that declares a module for its output to go in: not for a
package of generators alone, its own included. That is how a
generator adds code unconditionally, such as helper types its other output
uses, or types generated from input files (§8.3). With `@generator("name",
with: ["other"])`, it is also given the declarations that carry `@other`, and
runs for them; and after its own package's, those of every package it depends
on, directly or not, each with its `packageName`. That is how it reads what a
dependency declares: the declarations, not a description made of them. The
files those packages list for their generators (§8.3) are its
`dependencyInputs`, and `pkg.input(path, in: packageName)` is one of them.

The compiler rejects an attribute it does not know (S3092), so a generator
also names the attributes it reads on members and parameters:
`@generator("json", members: ["rename", "skip"])`. A package that can see the
generator may then write `@json` where a generator is given declarations
(§8.2), and `@rename(...)` or `@skip` on fields, cases, initializers, methods
and parameters.
Written anywhere else, they are S3093.

An attribute that says a member is one for a query alone, as a relationship
is, can mark it `@expressionOnly` (SYNTAX.md §21.2), so that the member's
author need not write that too:

```sable
@generator("entity", members: ["key", "belongsTo"],
    expressionOnly: ["belongsTo": "load it beside the row"])
```

Then `@belongsTo("customerId") var customer: Customer? => inQuery()` is what
`@expressionOnly("load it beside the row")` on it as well would be: its use
outside a closure read while compiling is S3217 with that message (`""` for
none), in every package that sees the member. Each name is one of `members:`,
said once (S3230). The attribute then goes on a function or a computed
property alone, and is S3093 on anything else. An `@expressionOnly` written on
the member itself comes first. Of two generators that read one attribute, the
package's own is taken, then its dependencies' in the order of the manifest.

## 8.2 Which declarations a generator sees

A generator runs over three kinds of package:

- the package that has it,
- every package that depends on that package directly. The package's tests
  also count when it is a dev-dependency, and
- every package that one of those is handed on to: whose dependency depends on
  it with `isPublic: true`.

The standard library's modules have generators too, in
`lib/<Module>/generators/`, embedded in the compiler (`LibraryGenerators`).
They run for every package with a file that imports the module, and their
attributes are known in the files that do: Sable.CommandLine's
`@commandLine` (and `@option`, `@flag` and `@argument` on its fields),
Sable.Diagnostics' `@events`
(and `@event` on its methods), Sable.DependencyInjection's
`@injectable`, `@container` and `@interceptable`, Sable.Localization's
`@localizable` (which reads the package's inputs, §8.3),
Sable.Serialize.Protobuf's `@protobuf`, Sable.Syntax's `@syntax`,
Sable.Testing's `@mockable`, and Sable.Web's `@controller` (and the verbs,
binding sources, filters and versions on its methods and their parameters)
and `@openApiClient` (a typed client of an OpenAPI document, which may be
one of the package's inputs: a type for each schema of its components, for an
object or an enum written where it is used, named after that place
(`OrderAddress`, `CreateOrderBody`), and for the objects of an `allOf`
together).

So writing `@json` in your package takes one thing: depending on the package
whose generator answers to `json`. A transitive dependency's generators do not
apply. If they did, adding a dependency deep in the graph could change what a
package compiles to.

A package written over others, such as an SDK whose module hands on theirs with
`public import`, hands on their generators too by saying so of the dependency:

```sable
// sdk/package.sb
import Sable.Build

let manifest = Package {
    name: "sdk",
    version: "1.0.0",
    dependencies: [.registry("ui", "2.1", isPublic: true)],
}
```

Whoever depends on `sdk` then has the generators of `ui`, and of what `ui` hands
on, as if it had named `ui` itself: its attributes, in its library, its tests,
its doc examples and the editor, and its own `generatorInputs` given to them.
What each generator may do is the same (§8.5), whoever brought it. Only one of a
package's `dependencies` is handed on; `isPublic` on a dev-dependency, a build
dependency or a tool is an error of the manifest. A package's build script sees
the generators of its build-dependencies and of what those hand on.

The error of an attribute no generator the package sees answers to (S3092) names
the package it depends on, however far down, that has one. An attribute only a
dev-dependency's generators answer to is one in the files under `tests/` and
`benches/` and in doc examples alone: in any other file it is S3092 too, in every
command, for `sable build` runs none of these generators, and the program would
be without what they write.

A generator is given the declarations that carry its attribute:

- structs, classes, actors, unions, enums and protocols, at the top level of
  a file or nested in another type, and
- functions at the top level of a file, and methods in a type or an
  extension.

Those of its library's files are the package's own under `src/` and what its
build script wrote (docs/05 §5.6), which the compiler compiles with them.

A doc example's code is the body of a test function (`sable test --doc`), so
what it declares is local, and a local declaration is given to no generator
(S3093). A declaration with a generator's attribute that has its lines to
itself in an example is the exception: it is lifted out of the example's
test to the top level of a module, on the lines it was written on, and given
to the declaration generators as a test file's would be. The example is then a
module of its own, which imports the one documented: two examples may each
declare an `Order`, and such an example sees what is `public` and what is
`package`, as its reader does, where any other sees the module's internal
declarations too. A package generator, run over the package's own files, is not given it, and
is not run again for the examples.

If two generators visible to one package share a name, that is an error
(S3230). It is also an error for a generator to take the name of a built-in
attribute (`derive`, `inline`, `test`, and the others in SYNTAX.md §22),
because the attribute would then mean two things.

A library generator may be compiled with files of the library as well as its
own, where both read the same text: `@localizable` reads Fluent files with the
reader the program has (`FluentParser.sb` of Sable.Localization), so that a
file one takes the other does. `LibraryGenerators.shared` names them. They
import nothing, and are held to §8.5's rules as any file of a generator is.

## 8.3 What a generator is given

`Sable.Generators` describes each declaration as plain data. It is a value,
not the compiler's symbols:

| Member | What it is |
|---|---|
| `keyword` | How it is declared: `"struct"`, `"class"`, `"actor"`, `"union"`, `"enum"`, `"protocol"` or `"fn"` |
| `name` | Its name, as declared but for the backticks of a keyword, which `keywordEscaped()` puts back (`typeName` adds a type's generic parameters) |
| `container` | For a nested type or a method, the type it is in, as `Outer.Inner`; otherwise `""` |
| `moduleName` | The module of the file it is in: `Main` for a script, a file with statements and no `module` line |
| `isPublic`, `isStatic` | Its modifiers |
| `isPackage` | Whether every module of its package sees it: it and each type it is in is `public` or `package`. A `Member` has it too |
| `isPrivate` | Whether only its own file sees it, so that no generated file can name it: it or a type it is in is `private` |
| `typeParameters` | Its generic parameters' names, in order |
| `conformances` | Its base list, each as written |
| `allConformances` | Every protocol it conforms to, by name, its base list's and those declared elsewhere: `"Source"` for `Source<Int>`, whose arguments `supertypes` has |
| `superclass` | A class's superclass, by name, or none |
| `trigger` | The attribute that started this run, with its arguments (one written twice on a declaration starts two; a package generator is given the declaration once, with the first): an `AttributeUse` (Sable.Core's `Attribute` is the protocol an attribute type conforms to) |
| `attributes` | Every attribute on the declaration, each an `AttributeUse` |
| `documentation` | Its doc comment's text, the lines without their `///`, or `""` for none. A `Field`, a `Case` and a `Member` have it too |
| `type`, `supertypes` | A type as a `TypeRef`, with its generic parameters as its arguments, and what it derives from and conforms to, with theirs |
| `constraints` | What a type's generic parameters must be: each `parameter`, and the `type` |
| `initializers`, `methods` | A type's own, each a `Member`: name, modifiers, effects, parameters, what it returns, its attributes, whether it is `mutating` (`isMutating`) or `consuming` (`isConsuming`), what it says it throws (`thrown`) and its own generic parameters (`typeParameters`). With no initializer declared, the memberwise one. A protocol's `methods` are its requirements and those of the protocols it refines, each with the protocol it is from (`declaredIn`); an initializer, operator or subscript it requires is among them, by its `keyword`, with its attributes |
| `properties` | Every property a type declares, not its extensions': stored and computed, static and not, each a `Member` with its `keyword` (`"var"`, `"let"` or `"const"`), `isStatic`, `isComputed`, `isSettable` (where it can be read: `private(set)` is not), its type as `returned`, and its attributes. A protocol's required properties (`"var"`, with their type as `returned` and `isSettable`) and associated types (`"associatedtype"`), each with its attributes, those of the protocols it refines among them |
| `isFinal` | Whether nothing derives from it |
| `packageName` | A dependency's declaration's package (§8.1, `with:`), or `""` |
| `fields` | A type's stored fields: name, type, `var` or `let`, `isPublic`, `isSettable` (where it can be read: `private(set)` is not), whether it has a default, its attributes |
| `cases` | A union's cases and their payloads, each a field whose `location` is its name, or its type where it has none, or an enum's cases and their raw values |
| `parameters` | A function's parameters: label, name, type, whether it has a default and which, its attributes, its `modifier` (`"inout"`, `"out"`, `"consuming"`, `"in"` or `""`), `isVariadic`, `isAutoclosure`, `isEscaping` and `isSendable`. A `Member`'s are the same |
| `returnType`, `returned` | A function's return type, as written and resolved |
| `isAsync`, `isThrowing`, `thrown` | A function's effects, and the type it says it throws; none for `throws` alone |
| `isMutating`, `isConsuming` | Whether a method is `mutating`, or `consuming` |
| `imports` | The imports of the file it is in, each as written after `import`, on one line and without comments: `Sable.Text as Words`, `Sable.Collections.{Deque as Line}` |
| `importedModules` | The modules that file imports, by name: those `imports` names, and what each hands on by `public import`, through any number of modules, a dependency's and the standard library's too. Output that depends on whether the file has a library asks this |
| `file` | That file's name, for messages |
| `location` | Where it is, for messages (§8.4): its name, or its keyword where it has none (`init`, `subscript`). A `Member`'s is the same; one a refined protocol requires, or the memberwise initializer, is at the name of the type given |

Each type is given twice. `type` is the type as it is written in the source
(`String?`, `Int[]`, `Pair<A, B>`). `resolved` is a `TypeRef`, what the
compiler resolved it to:

| `TypeRef` member | What it is |
|---|---|
| `kind` | `"struct"`, `"class"`, `"actor"`, `"union"`, `"enum"`, `"protocol"`, `"optional"`, `"array"`, `"dictionary"`, `"tuple"`, `"function"`, `"parameter"` for a generic parameter, or `"unresolved"` |
| `name` | The type's name, without its module or arguments |
| `moduleName` | The module that declares it, or `""` |
| `text` | The whole type, as the compiler writes it |
| `arguments` | Its generic arguments; an optional's or an array's element; a dictionary's key and value; a function's parameters, then its result |
| `qualifiedName` | Its name with those of the types it is in: `Outer.Inner` |
| `suffix` | An array's brackets, `[]` or `[:]`, or `[4]` or `[..4]` of one held inline; a function's `async` and `throws` |
| `argumentMarks` | What it says of each of its `arguments`: a tuple's label, or a function parameter's `inout`, `@escaping` and `@Sendable`; else `""` |
| `thrown` | The one type a function says that it throws; empty for `throws` alone |
| `isPublic`, `isFinal` | Whether it and all it is made of is public, and whether nothing derives from it |
| `conformances` | Every protocol it conforms to, by name: `"Source"` for `Source<Int>` |
| `attributes` | The attributes on its declaration, by name |
| `identity`, `short` | The type written with the modules its names are in, which tells it from every other, and without them, for a message |

Code that names types is written with a `TypeWriter`, of the module the file
is in: `source(type)` is the type as code there writes it, `name(type)` the
same where more follows (`(any Clock).self`), `source(of: parameter)` a
parameter's with its `@escaping`, `@Sendable` or `@autoclosure`, and
`importLines()` the imports they need.

With these, a JSON generator can tell that a field's type is itself `@json`
(`field.resolved.has(attribute: "json")`), or that it is an array of
`Equatable` values (`field.resolved.kind == "array" &&
field.resolved.arguments[0].conforms(to: "Equatable")`).

What resolves is what the package declares, what its dependencies declare,
and what their generators wrote. The package's own generators' output is not
there, because a generator's output is never another generator's input
(§8.5). A type that does not resolve is `"unresolved"`. The generated code is
type-checked like everything else, so such a type is still reported where
generated code uses it.

An argument is given as its label and its source text, and a string literal is
also given as its value. With `@json(rename: "user_name")`,
`declaration.trigger.argument(named: "rename")` is `"\"user_name\""` and
`declaration.trigger.string(named: "rename")` is `"user_name"`. Fields, cases
and parameters have attributes too, read the same way:
`field.attribute(named: "skip")`.

A package generator is given a `Package`: the package's `name`, its
`declarations` in source order, and its `inputs`. Inputs are files that the
package's manifest lists for its generators. Each is a directory, meaning
every file under it, or a single file:

```sable
import Sable.Build

let manifest = Package {
    name: "api",
    version: "1.0.0",
    generatorInputs: ["schemas/"],
}
```

An entry names a path inside the package: one that is absolute or leaves it
with `..` is an error of the manifest, and so, in a package from a registry or
git, is a link that leads out of it, so that no dependency reads a file of the
user's (#3073).

Each input is given whole, as its path relative to the package, its `text`,
line endings and control characters as they are in the file, and its `bytes`.
A file that is not UTF-8 (an image, a font) is read by its `bytes`: in its
`text` each ill-formed sequence is U+FFFD. This
gives a generator data from outside the program without breaking §8.5,
because the files' contents are part of its input and its cache key. A listed
file that does not exist, or a directory that cannot be listed, is a manifest
error, placed at the entry.

## 8.4 What a generator gives back

`Output` collects what a run produces:

```sable
output.add(file: "User.json.sb", text)              // a new source file
output.add(file: "Routes.sb", text, inModule: "Api") // in a module of the package's choosing
output.error("@json cannot be put on a union")       // the build fails, at the attribute
output.warning("'cache' is not written", at: field.location)  // a warning, at the field
```

A file written from an input can say where its spans came from, with
`mappings:`. A `SourceMapping` is a span of the text written (UTF-8 bytes),
the input's `path`, and where in the input it came from (lines and columns
from 0, columns in UTF-16 units); `SourceMapping.copied` works that out from
the byte offset of the input the span was copied from:

```sable
let name = "Report"   // read from the input, at byte 'offset'
let before = "public fn shown(_ value: "
let text = before + name + ") -> Int => 1\n"
output.add(file: "Views.sb", text, mappings: [
    SourceMapping.copied(text, at: before.utf8Count, length: name.utf8Count, from: input, offset: offset),
])
```

A line of an input ends where an editor has it end: at `\n`, `\r\n` and
`\r`, and nowhere else. `copied` finds an input's lines once, so that a
mapping costs the same wherever in the input it is.

A copied span (`copied: true`) is the input's text as it is: a diagnostic in
it points at the input, its line and column there, and the language server's
rename and references of a name in it edit and find it in the input. A span
not copied maps to its whole origin, for diagnostics alone. A rename whose
name an input also writes outside every copied span says so, and leaves
those to be renamed by hand. Mappings are apart, in any order, and in the text:
one that overlaps another or is past the text's end is S3234, at the attribute,
and is left out. Sable.Syntax's `SourceText(mappings:)` reads
the same `SourceMapping`.

Text that comes from outside goes into what is written with
`stringLiteral()`, a literal of it with its quotes, and a name with
`keywordEscaped()`, which puts a keyword in backticks:

```sable
text.appendLine("    let \(field.name.keywordEscaped())Label = \(label.stringLiteral())")
```

A message is reported at the attribute that started the run, unless it says
`at:` a declaration's, field's, case's or parameter's `location`. A package
generator's message without `at:` is reported at the first declaration's
attribute.

The compiler places each file in a module. By default this is the module of
the declaration that produced it. For a package generator it is the first
declaration's module, or, when there is none, the module of the package's
first library file (or of its first binary). `inModule:` names another module,
which must be one the package declares; the file then goes with the first
declaration given that is in it. The compiler starts the file with the
module's `module` line and the imports of the declaration's file, so a
generator writes only declarations and any imports of its own. A file may not
declare a `module` itself. What a generated file names from those imports is a
use of the declaration file's import: `unused_import` (S3302) does not report
an import only the generated code needs.

A generated file is named after its package, generator and file name:
`target/generated/<package>/<generator>/<file>`, where the `/` of a package
called `org/name` is a `~`. Diagnostics in it point there, and the build
writes the file to that path so that an editor or a debugger can open it. The
build itself compiles the text it has in memory, so two at once, a debug and a
release one, do not disturb each other; the files are those of the last one.
Each is written again on every build, so editing it changes nothing, and a
file the generators no longer write is removed, the last ones too when the
package sees no generator any more.

Within one generator, two runs may not produce the same file name (S3234).
File names may not contain `/` or `..`, and must end in `.sb`.

## 8.5 The rules

A generator must give the same output for the same input, on every machine.
The rules that keep `package.sb` data (docs/05 §5.2.4) apply here too, and are
checked the same way:

- **No effects.** Nothing that reads, writes or waits: no `Runtime`, `print`,
  `Task` or `Region`. (`Sable.Text`'s `joined` does what
  `Runtime.joinStrings` does.) A generator may import only `Sable.Generators`,
  `Sable.Text`, `Sable.Collections` and `Sable.Math`. The only files it sees
  are the inputs its package lists (§8.3).
- **Nothing that varies.** No random number but from a generator with a seed
  (`SeededRandomNumberGenerator(seed:)`), no `hashValue` and no `Hasher()`
  without a seed, and no `Platform`: the machine that runs a generator is not
  the one its output is for. What hashes without a name for it, a
  dictionary's keys, does so with one seed while compiling, and a dictionary
  and a set are gone through in an order that is the same every time (that
  of insertion, as long as nothing is removed). A runtime call
  that would ask the system for anything stops the run (S3231).
- **No conditional compilation.** No `#if` in a generator file. Code that
  depends on the platform belongs in the generated output, behind its own
  `#if`.
- **Bounded.** Each run is limited in steps, whatever other runs the build
  makes: 50,000,000 for each declaration it is given, or for the package
  where a package generator is given none, and 100 more for each byte of the
  package's `generatorInputs`, so that a generator that reads a document has
  the steps a long one takes.
  A generator that loops forever stops with S3231 at the attribute that
  started it, which says how many steps it ran and what its limit was. A
  step is an operation of the interpreter: a call of the library's that
  searches or copies text (`split`, `firstIndex(ofAny:)`, `+=`) is a few,
  however long the text, and a loop over its bytes some ten for each.
  `@openApiClient`, written so, takes some 40 for a byte of its document, a
  megabyte in well under a minute. A generator that does more may need a
  higher limit. The package that uses it raises the limit
  for every generator run over its files, up to 2,147,483,647 for one run:

  ```sable
  import Sable.Build

  let manifest = Package {
      name: "ui",
      version: "1.0.0",
      generatorInputs: ["components/"],
      generatorStepLimit: 200_000_000,
  }
  ```

  The canonical TOML writes it as `step-limit` under `[generators]`. A run
  kept from an earlier build (§8.6) is taken whatever the limit.
- **Total.** A trap, such as an index out of range or a failed `!`, is S3231,
  at the attribute, with the trap's message. The other declarations still
  run.
- **Additive.** Generated files are compiled, but their attributes do not
  trigger generators. The output of a generator is never another
  generator's input, so the order generators run in cannot matter.

Breaking a rule is S3230, reported at the generator's line. `sable check`,
`sable lint`, `sable test` and `sable publish` type-check the generators of the
packages they are run for and hold them to these rules, whether or not
anything uses them; a dependency's are compiled only where a run of them has to
be made (§8.6).

Build scripts (docs/05 §5.6) are the other way of generating code. They can
read any file and run tools, inside a sandbox the manifest declares. A
generator can see the package's declarations and its listed inputs, and can
do nothing else. Code that comes from the program, or from data files the
package carries, goes in a generator. Code that needs a tool, such as a C
header's bindings or a compiled shader, goes in a build script.

## 8.6 Running them

A build parses the package's files and then runs the generators before it
type-checks anything. The steps are:

1. Find the generators visible to each package (§8.2).
2. Compile each generator program, once per program text. The compiled SIL
   stays in memory for the life of the process.
3. Bind the package's declarations, without the bodies, to resolve the types
   given to the generators (§8.3).
4. Collect the declarations each generator answers to, and give them to it as
   data: one run per declaration for a declaration generator, one per package
   for a package generator.
5. Parse what comes back with the package's features. Add the files after
   the package's own and compile the whole program.

A run's output is kept, its messages with its files and their mappings
(§8.4), keyed by all that can change it:

- the generator program: its files, by path and text, the source of
  `Sable.Generators` it is compiled with, and the compiler's identity
  (docs/05 §5.4), which covers the toolchain and, with
  `SABLE_LIBRARY_SOURCE`, the library it reads;
- the generator's name;
- the run's input, in the form the program reads it: for a declaration
  generator, the declaration with the types it uses, resolved; for a
  package generator, every declaration given to it (those of its `with:`
  and of its dependencies' among them), the package's name, and each input
  file's path and text.

That is everything a generator can see. It runs in the interpreter with no
effects (§8.5), so it cannot read a file, the clock or the environment, and
it is compiled for no target: what the target or the profile changes
reaches it only through the declarations it is given (a declaration behind
`#if os(...)` or `#if DEBUG` is given or not), which are in its input. A
location is given as an index into the run's declarations, not as a line,
so a declaration that moves in its file keeps its key, and a kept message
is reported where the declaration is now.

A build keeps each run under `$SABLE_HOME/cache`, in the directory of the
compiler's records of its library, which `sable cache` prunes and cleans.
When every run of a generator program is kept, the program is neither
compiled nor run; otherwise only the runs not kept are made. So editing a
function body runs no generator. Editing a declaration runs the
declaration generators for that declaration, and the package generators
whose input it is in. Changing an input file runs the package generators
of the package that lists it. Changing a generator's files runs that
program's generators again, for every declaration. A run that trapped or
ran out of steps (S3231) is not kept, and is made again by the next build.
`sable build --timings` counts the runs made (`generator runs`) and those
taken from what was kept (`generator runs kept`).

What a package's generators wrote over all its files, when they reported
nothing, is kept besides, its files' mappings with them, under the
package's front key (#471, #1241):
the generators it can see, its inputs, how its files are parsed (target,
profile, features, the generators' attributes), each file's path and its
text with every function body the description does not read left out, and
the front keys of the packages it depends on. A build whose package has
the same front key — another project using the dependency, the same one
again, or one whose edits are all inside such bodies — takes what was kept
and neither describes the package's declarations nor parses its files for
them: a file's print is kept by its text, so only a file that changed is
parsed, for its print. A mapping points into an input file, whose text is
in the key, so an edit elsewhere leaves it where it was. The description
binds declarations without their bodies, so what it reads is outside
them; a body is left out of the print only where what the declaration is
cannot depend on it, so these are kept in: a function's `=> e` with no
return type written (its type is `e`'s), the body of a declaration whose
signature says `some`, of a `const` or `comptime` one, and an accessor of a
property whose type is not written.
Comments and spacing outside those bodies are in the print, as the
description gives types and values as written. `sable build --timings`
counts the files parsed for the generators (`generator files parsed`) and
the packages described (`generator packages described`), and splits
`generate` into reading the files, the key (`generate: key`), parsing,
describing, compiling the programs and running them. With
`SABLE_CHECK_GENERATOR_KEYS=1` a package whose output was kept is
described anyway, and a description other than the one kept with it is
an error: the tests of the cache run with it, so a print that missed
something the description reads shows there. The standard library's
generators (`LibraryGenerators`) are kept as a package's are, so a build
with nothing new to generate does not compile them.

The language server keeps a package's runs for the life of its process, by
the same key, and writes them to no disk (the standard library's it reads
and writes as a build does): typing in a function body never runs a
generator, and typing in a declaration runs only the runs it is in.

Generators run in the SIL interpreter. They are slower than compiled code
would be, but this affects only the build. What the generator writes is
compiled and optimized like any other source, so the program is as fast as if
the code had been written by hand. Interpreting is also what makes §8.5
possible: the interpreter gives a generator only what the rules allow, so a
dependency's generator cannot touch the machine it runs on.

A loose file (`sable run file.sb`) has no package, so it has no generators but
the standard library's.

## 8.7 In the editor

The language server runs a package's generators as `sable check` does, and
compiles their output with the package. It runs its dependencies' generators
too, on their files as they are in the editor, so a change to a dependency
shows in the packages that use it without a reload. Go-to-definition on a
generated member opens the file under `target/generated/`, or the input it was
copied from. A generator's message is reported where it points, in the file
being edited.

An input (`generatorInputs`) that an editor opens in the server, a markup file
with code in it, is not read as Sable. The generators are run on its text as it
is open, and what they say they copied from it (`SourceMapping.copied`, §8.4)
is code of the document: its errors and warnings are shown there, its names are
colored, and completion, hover, go to definition, references, highlights,
signature help and rename work at a place in it, their answers in the document's
own lines and columns (#6498). Of the rest nothing is said, nor is anything
answered that is of a whole source (its symbols, its folding, formatting), so
that a server for the markup may be asked beside this one. A generator that
copies an expression only once it parses leaves nothing to complete in it: copy
what is written as it is, an unfinished `den.` included.

A package's `generators/` directory is a project of its own. Its files are
checked against §8.5 as they are edited. Each case under
`generators/tests/` is a project of its own too, compiled with the package's
generators.

## 8.8 Testing a generator

A generator is tested with snapshots. Each directory under
`generators/tests/` is a case:

```
json/generators/tests/nested-types/
    model.sb                       the source the generators run over
    inputs/schema.json             inputs, for package generators (optional)
    expected/json/User.json.sb     each file the generators write
    expected/diagnostics.txt       each message they report (optional)
```

`sable test` runs the package's generators over each case, as for a package
whose files are the case's `.sb` files, and compares what they write and
report with `expected/`. A difference fails the test and shows both
versions, and names what they would not show: a blank at a line's end, a line
break fewer. Lines may end with LF or CR LF in either. `sable test --bless`
writes `expected/` from what the generators produce, to start a case or to
accept a change after reading the diff; where it cannot write all of it, the
case fails and `expected/` is as it was.

A case is a test of the run, named `generators/tests/<case>`, and runs before
the package's `@test` functions: names, `--filter` and `--exact` select it,
`--list` lists it, and it is counted, reported and printed as JSON as they
are (docs/05 §5.1). `--bless` writes the cases selected.

The case's files are compiled too, with what the generators wrote and with
the package's own library and its dependencies, so a case may import the
package that declares the generators, and code a generator writes against
the package's types is checked against them. Without that, a generator
could write code that does not compile and its snapshot would still pass. A
case that should not compile, because it tests a generator's error, says so
with an `expected/diagnostics.txt` that has an error in it.

`expected/` holds what the generators wrote, as they wrote it. `sable fmt`
leaves a case's `expected/` alone, as it leaves `target/generated/`, so a
generator need not write formatted code for its snapshot to pass.

## 8.9 Diagnostics

| Code | Meaning |
|---|---|
| S3230 | A generator breaks a rule: an import or call it may not make, a wrong signature, or a name that is taken |
| S3231 | A generator trapped, or ran out of steps |
| S3232 | A generator reported an error with `output.error` |
| S3233 | A generator reported a warning with `output.warning` |
| S3234 | A generator's output is not a file it may write: a bad name, a name used twice, a `module` declaration, or a module the package does not declare |

## 8.10 Why not macros

Sable has no macros and is not planning any. Generators cover what macros
would be used for, and avoid their costs:

- **The grammar stays fixed.** A macro system needs syntax for quoting and
  splicing, and every tool that reads Sable then has to expand macros first.
  A generator writes plain Sable, so the formatter, the language server and a
  person reading `target/generated/` all see ordinary code.
- **No hygiene problem.** Macros need hygiene rules so that a name a macro
  introduces does not capture a name at the call site. Generated code is a
  separate file, compiled under the same name rules as any other file.
- **What you read is what runs.** A macro's expansion is visible only through
  a tool. A generated file is on disk, can be stepped through, and its
  diagnostics point at its own lines.
- **Incremental by design.** A generator's input is data about one
  declaration, so it can be cached. A macro sees arbitrary tokens, so it
  cannot be.

What macros can do and generators cannot is change existing code: rewrite a
function body, or add syntax. That is the point. `comptime` and `const fn`
(SYNTAX.md §21) cover computing values at compile time, `@derive` covers the
built-in conformances, and generators cover the rest.

One thing a generator cannot do is see a closure in a body, which a library
that translates closures, a query into SQL, needs. That is no macro either: a
type that conforms to `FromExpression` is made from an ordinary closure by its
own `const init`, which the compiler runs with what the closure says
(SYNTAX.md §21.2). The closure is bound first, by the rules every closure is,
and keeps its meaning and its type; the initializer gets that as a value, and
gives back a value of its type. It adds no syntax, changes no code, and names
nothing at the call site. Its errors are at the part of the closure they are
about. A generator writes declarations from declarations; a `FromExpression`
type makes one value from one closure, and the two work together: a generator
writes `Order`'s table and columns, which the initializer then asks for.

## 8.11 Next

- **`sable generate`**, which writes `target/generated/` without building, is a
  small addition once there is a use for it.
- **Stored fields from a generator.** An extension cannot add stored fields,
  so a generator cannot either. Roslyn's generators add them through
  `partial` types. Sable has no `partial`, and adding it would be a language
  decision, not a generator one.
- **Patterns checked while compiling.** .NET's `[GeneratedRegex]` reads a
  literal pattern at build time and reports a bad one as an error. Sable's
  `Regex` (Sable.Text) cannot do that through a generator: a generator sees
  declarations, not the
  `Regex("…")` calls in bodies. Nor through `const fn`: `compileError` takes
  only a literal message, so it could not say what is wrong where, and every
  function the parser calls, its class's initializer and methods among them,
  would have to be a `const fn`. What would: a check in the compiler that runs `Regex.init` in the SIL
  interpreter, as generators are run, for each call whose pattern and options
  are constants, and reports the `RegexError` it throws at the literal's place.

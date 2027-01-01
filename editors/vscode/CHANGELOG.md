# Changelog

## Unreleased

- In a folder that is not trusted Sable files are highlighted and the snippets work; `sable` is not run
  there until the folder is trusted.
- The Test Explorer follows the disk: a package or a test file made, changed, moved or deleted outside the
  editor, and a folder opened or closed.
- `/** */` and `//!` are colored as the documentation they are, a line of `////` as a comment, and the code
  in a ` ```sable ` example of a doc comment as code.
- A hexadecimal float, `0x1.8p3`, is colored as one number, and `??=`, `&+=`, `&-=` and `&*=` as one operator.
- `#file`, `#line`, `#column`, `#function`, `#module`, `#expression`, `#available` and `#embed` are colored, and
  so is a comment after `#if` and `#elseif`.
- Names with letters outside ASCII, `let größe`, are colored whole.
- The `\` that joins two lines of a multi-line string is an escape, no longer marked as an error.
- A `"""` in the middle of a line of a multi-line string is text, and `#"""#` a raw string of one quote.
- An unfinished `"\(` or `#"` no longer colors what is below it: a hole, a parenthesis in one and a one-line
  raw string end at the end of their line, as in the compiler.
- **Move the declaration** offers the workspace's sources alone: no manifest, and nothing under `vendor/` or
  `node_modules/`.
- **New Package…** takes a name with an organization, `org/name`.
- **Collect Logs** writes every `sable.*` setting there is.
- A long trace in the **Sable** output no longer holds up the other extensions: what Collect Logs keeps is cut
  once every 4 MB, not at each line.
- `buildArgs` of a debug configuration goes to the build of a `.sb` file too.
- **Explain** opens a code's page as a document that is only read: nothing asks to be saved, and a code has one page.
- **Run** and **Debug** are over the function the program starts in: one marked `@main` on the same line too,
  and never a method called `main` or one in a comment or a string.
- The target in the `{}` menu says **no target** while no language server runs, instead of turning forever,
  and never shows the target of the file left for the one now active.
- With `sable.lints.enable` off, the lints a `check`, `build`, `test` or `bench` task reports are listed in
  Problems.
- The terminal of a `build`, `check`, `test` or `bench` task shows letters outside ASCII whole.
- A task's run replaces in Problems what that task listed, and no other: a `sable test` that ends well
  leaves the errors of the `sable build` before it.
- Debugging a test leaves nothing in the temporary directory: its harness is removed when the last
  session has ended.
- The `$sable-test` problem matcher finds a failed test whose argument has a space in it, `each("a b")`.
- `;` ends a word: a double click on `total` in `var total;` selects the name alone.
- **Choose What the Package Is Analyzed For…** offers every system `#if os(...)` knows, iOS, Android
  and a browser too, each with its own architectures, and this machine, the default, again.
- A keyword used as a name is not highlighted as a keyword: a label (`in:`, `for:`), a member
  (`cache.get(k)`, `x.default`), a name in backticks. Every label has the same color.
- The `docatch` snippet binds the error (`catch let error`), and `test` has an `expect`.
- The Sable Packages view shows a workspace whose root is a package too once, with all its members.
- Restarting the language server while it starts leaves no second one running.
- The extension's commands work while the language server starts, and where it did not start before
  the message about it is closed.
- `build`, `check`, `test` and `bench` tasks take variables (`${input:filter}`) in their `args` and
  `cwd`, and a relative `cwd` is from the workspace folder. Where `sable` cannot be started, a task
  says why as the commands do.
- The Test Explorer lists the tests of two packages at a time, not of every package at once.
- A selection of tests whose names are too long for one command line (32,767 characters on Windows) is
  run in several, instead of failing with "spawn ENAMETOOLONG".
- Stop ends the debug session of a test, and a build that was stopped is not reported as failed.
- The Debug test profile goes on past a package without tests.
- **Run** and **Debug** above `main` in `src/bin/tool.sb` run that program; on another file of a
  package with several, they ask which.
- Debugging starts the program the build says it made: that of a workspace's member, of a target with
  a name of its own, or of another profile (`"buildArgs": ["--release"]`). Of several, it asks which.
- In a member of a workspace, tests, coverage and a task's diagnostics are on the files they are of,
  which `sable` names from the workspace's root.
- A breakpoint's condition in a `sable` session is read as Sable alone. lldb read it as C where it
  could, so that `a == b` of two Strings compared addresses and never stopped.
- Refactorings: a call or a function inlined, a parameter or a constant extracted, a signature
  changed with every call, a declaration moved to another file or module, a protocol, an extension
  or a superclass extracted, members generated, and conversions between the forms of a function,
  a closure, an `if` and a `match`. One that cannot be done says why.
- A file moved to another module's folder has its `module` line, the imports and the access its
  package then needs changed with it, after asking where something is made `public`.
- A package's manifest is `package.sb` (and `workspace.sb`) alone: the extension no longer
  activates on `sable.toml` or ships its JSON schema. Lint names and levels complete in `lints:`,
  from the language server, which has the one list of the lints.
- **The Sable Packages view**: each package's targets, modules and dependencies (`sable tree
  --json`), with build, run, test, bench and debug on each; dependencies added (the registry
  searched with `sable search --json`, or a package on disk), updated and removed through `sable`;
  a module's tooltip names what it imports; a member whose manifest has an error, or that is not
  there, shows it in its place, beside the others; a manifest saved with its lock file out of date resolved again (`sable.dependencies.resolveOnSave`).
- Diagnostics of the build, check, test and bench tasks are listed once: what the language server
  lists already is left out, and a build's own (code generation, linking) stays.
- **Sable: Collect Logs**, one file to attach to an issue.
- A switch for each kind of inlay hint: `sable.inlayHints.types`, `closureTypes`, `parameterNames`
  and `roots`.
- The server's state and the file's package are a language status item (the `{}` by the language's
  name); the status-bar item is shown only while the server is down.
- Typing `///` above a declaration inserts a doc comment's skeleton (the server's
  `sable/onAutoInsert`), with the cursor on the summary.
- Branches of `#if` that are not taken are dimmed (the `excludedCode` semantic token), the
  directive lines inside them too, and a
  language status item chooses the system, architecture and conditions each package is analyzed
  for (`sable.chooseTarget`), kept in the workspace's state.
- The Test Explorer shows tests under their suites, with their tags (`@sable:slow` filters) and why
  one is skipped; follows a run as it goes (`sable test --json`); and marks a failure where its
  expectation is.
- Prefix `^`, counting from the end (`xs[^1]`, `xs[1..<^1]`), highlighted apart from exclusive or.
- The extension runs the installed toolchain, found in `~/.sable` (on Windows, where a `sable.cmd`
  on the `PATH` could not be started, its executable), and never a compiler built in the workspace
  unless `sable.path` names it.

## 0.3.0

- A Coverage profile in the Test Explorer (VS Code 1.88 or later): the selected tests run with
  `sable test --coverage`, and each file's lines and branches are shown from its `lcov.info`.
- Every folder of a multi-root workspace: `sable.path` and `${workspaceFolder}` are the folder's.
- `sable.inlayHints.enable` and `sable.lints.enable`, to turn off the server's inlay hints and lints.
- Tests of the extension's own code, run under node against a stand-in for VS Code.
- A Debug profile in the Test Explorer: a test runs under the debugger, in a harness built with `-g`.
- `sable.showReferences`, which the language server's references lenses run to open the references view.

## 0.2.0

- Formatting, through the language server's `textDocument/formatting` (`sable fmt`'s one style).
- The Test Explorer: each package's `@test` functions, run from the gutter or the Testing view.
- Tasks for `build`, `check`, `run`, `test`, `bench`, `fmt` and `clean`, with the `$sable` problem matcher.
- Debugging: a `sable` launch configuration that builds with debug information and hands the
  program to lldb-dap or CodeLLDB, with Sable's lldb formatters loaded.
- Run and Debug above `main`; Run in the editor title; `Sable: Explain` as a quick fix on every diagnostic.
- Snippets, a fuller grammar (raw and multi-line strings, directives, doc comments), Sable code
  blocks in Markdown, and `sable.toml` validation with Even Better TOML.

## 0.1.0

- The language server (`sable lsp`) and syntax highlighting.

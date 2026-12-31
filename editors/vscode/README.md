# Sable for Visual Studio Code

Support for the [Sable](https://github.com/Rikarin/Sable) language, from the `sable` toolchain
itself: the editor features come from `sable lsp`, and building, running, testing and debugging go
through `sable` too.

## Features

- **Diagnostics** as you type, with the compiler's own messages and codes. Every diagnostic has a
  quick fix, **Explain S####**, that opens the code's page from `sable explain`.
- **Completion, hover, signature help, go to definition, find references, rename** (of a module too) and the
  **outline**, across the workspace.
- **Quick fixes** for the compiler's errors and the lints: `try` where a call can throw, a
  `match`'s missing cases, stubs of what a protocol requires, the import of a name not found, a
  parameter's label, an unused name or import; and **Fix everything that has a fix**.
- **Refactorings** at the cursor or the selection: **Add the explicit type** of a `let` or `var`,
  **Extract to a local**, **Inline** a `let` read once, and **Extract to a function** (what the
  statements read becomes parameters, `inout` where they change it, and what they declare and the
  code after reads comes back). **Organize imports** sorts the imports and drops the unused ones;
  to run it on save, add `"source.organizeImports": "explicit"` to `editor.codeActionsOnSave`.
  Each edit is formatted when the file was.
- **More of them** in the Refactor menu: a call or a function inlined, a parameter or a constant
  extracted, **Change the signature** with every call, a declaration **moved** to another file or
  module, a protocol, an extension or a superclass extracted, an initializer, a conformance or
  overrides generated, a property encapsulated, and `if`, `guard`, `match`, closures, functions and
  computed properties written the other way. One that cannot be done is grayed, with the reason;
  none is made that would leave the program wrong.
- **A file moved** to another module's folder has its `module` line, its imports and what must be
  `public` changed with it.
- **Inlay hints** for inferred types (of locals, and of closures), for the parameter an argument
  without a label is for, and for the roots the compiler infers; each kind can be turned off.
- **Status**: the `{}` by the language's name in the status bar shows the package the file is in,
  how the language server is doing (with **Restart**), and what the file is analyzed for. A
  status-bar item appears only while the server is down.
- **Doc comments**: typing `///` above a function, an initializer, a subscript or a type that has no
  doc comment yet inserts a skeleton, with the cursor on the summary: a `- parameter` line for each
  parameter, `- returns:` and `- throws:` where they apply, and an empty `sable` example (Tab moves
  on). Enter inside a `///` block continues it.
- **`#if` branches**: the ones not taken are dimmed. The `{}` item in the status bar shows the
  system, architecture and conditions the file's package is analyzed for; click it (or run
  **Sable: Choose What the Package Is Analyzed For…**) to pick others, such as Windows from a Mac,
  and the dimmed and live branches swap, with the other branch's diagnostics. Each package keeps
  its own choice in the workspace's state, until **This machine (the default)** is picked.
- **Formatting** (`Format Document`, or format on save): `sable fmt`'s one style. A file with a
  syntax error is left alone.
- **Run and Debug** above a program's `main`, and in the editor title; `Cmd/Ctrl+F5` runs.
- **The Test Explorer**: each package's tests under their suites, each case of one with arguments
  under it, with their tags and why one is skipped, as `sable test --list --json` lists them; run
  from the gutter, as the run goes (`sable test --json`), with failures (and the values that differ) shown where the test is; or debugged,
  in a harness built with debug information (the Debug profile).
- **Test coverage** (the Coverage profile, in VS Code 1.88 or later): the selected tests run with
  `sable test --coverage`, and each file of the package shows which lines they ran, and which
  outcomes of the decisions on a line (an `if` either way, each `match` arm, the right side of `&&`)
  happened, from `target/coverage/lcov.info`.
- **Tasks** for `build`, `check`, `run`, `test`, `bench`, `fmt` and `clean` in every package
  (Terminal → Run Task → sable). What `build`, `check`, `test` and `bench` report is listed in
  Problems once: an error the language server lists already is not listed again, and a build's own
  (code generation, linking) is, as are the lints while `sable.lints.enable` is off. `run`'s diagnostics are matched by `$sable`.
  A task of your own (`"type": "shell"`) can name the problem matchers: `$sable` for the compiler's
  diagnostics, `$sable-test` for the tests `sable test` says failed.
- **The Sable Packages view** (in the Explorer, where the workspace has a package): each package
  with its targets (the library, each binary, `tests/`, `benches/`), its library's modules and its
  dependencies, each with the version `sable.lock` chose, what the manifest requires, and whether it
  is a path, git or workspace package or a dev-dependency; a dependency expands into its own, as
  `sable tree` shows them. It is what `sable tree --json` prints, read again as a manifest or
  `sable.lock` changes.
  - On a package or a target: **Build**, **Run**, **Debug**, **Test** and **Benchmark**, the tasks
    above and the `sable` debug configuration (a binary target: that binary).
  - On a package: **Open Manifest**, **Add Dependency…** (the registry searched as you type, by
    `sable search`, or a package on disk; then its version requirement, the newest by default, and
    whether it is a dev-dependency), **Update Dependencies** and **New Package…**.
  - On a dependency: **Update**, **Remove**, **Open Manifest** and **Go to Source**.

  Adding, removing and updating run `sable add`, `remove` and `update`, so the manifest and the lock
  file are what the command line writes; their output goes to the **Sable** output, and an error to
  a notification. A saved manifest that leaves `sable.lock` out of date is resolved again
  (`sable.dependencies.resolveOnSave`), and the language server reads the new lock file; with the
  setting off, the view says the lock file is out of date, and **Resolve Dependencies** resolves it.
- **Debugging** with lldb: Sable's formatters are loaded, so a `String` shows its text, a list its
  elements, and a union its case.
- **Snippets**, and highlighting for Sable code blocks in Markdown.
- **Manifests**: `package.sb` and `workspace.sb` are Sable, so they get the
  same completion, hover and errors as any other file, and the names of the
  lints and their levels complete in `lints:`.

## Requirements

- An installed `sable`: the extension runs the default toolchain of `~/.sable` (or `$SABLE_HOME`),
  else the `sable` on the `PATH`. The `sable.path` setting names another one, such as a compiler
  built in its own repository, which is not used by itself.
- `clang`, which `sable` builds with.
- For debugging, an lldb debug adapter: LLVM's
  [LLDB DAP](https://marketplace.visualstudio.com/items?itemName=llvm-vs-code-extensions.lldb-dap)
  (preferred) or [CodeLLDB](https://marketplace.visualstudio.com/items?itemName=vadimcn.vscode-lldb).

In a folder that is not trusted (VS Code's Restricted Mode) there are highlighting and snippets only:
`sable` evaluates manifests and builds generators, so it is not run there. The rest comes as soon as
the folder is trusted.

## Debugging

Press F5 in a `.sb` file with no `launch.json`. The extension debugs the package the file is in, or
the file alone if it is in no package. To keep a configuration, add one of type `sable`:

```jsonc
{
  "type": "sable",
  "request": "launch",
  "name": "Debug the package",
  "args": [],
  "cwd": "${workspaceFolder}"
  // "program": "${file}"          a .sb file on its own, instead of the package
  // "bin": "tool"                 a package's binary, when it has several
  // "buildArgs": ["--release"]    more arguments for `sable build`, of a package or a file
}
```

The extension builds the program with debug information (`sable build`, whose dev profile carries
it, or `sable build <file> -g`). It writes Sable's lldb plugin with `sable debug --write-plugin`, and
starts the debug adapter with the plugin imported. A breakpoint's condition is read as Sable, by the
plugin: `name == other` compares two Strings, and `box.items.count > 2` counts a list.

## Settings

| Setting | Default | |
| --- | --- | --- |
| `sable.path` | `sable` | The `sable` binary. `${workspaceFolder}` and `~` are expanded; in a workspace of several folders, each folder may set its own. |
| `sable.server.enable` | `true` | Run the language server. |
| `sable.inlayHints.enable` | `true` | Inlay hints, all of them; each kind has its own switch: |
| `sable.inlayHints.types` | `true` | A local's type, where it is inferred. |
| `sable.inlayHints.closureTypes` | `true` | A closure's parameter and result types, where they are inferred. |
| `sable.inlayHints.parameterNames` | `true` | The parameter an argument without a label is for, unless the argument already says it. |
| `sable.inlayHints.roots` | `true` | What a reference a local holds, or a function returns, may refer into. |
| `sable.lints.enable` | `true` | Report `sable check`'s lints as you type, at the levels of `lints:` in `package.sb`. |
| `sable.diagnostics.workspace` | `true` | Report the problems of every file in the workspace, not only of the open ones. |
| `sable.dependencies.resolveOnSave` | `true` | Resolve the dependencies again when a saved manifest leaves `sable.lock` out of date. |
| `sable.codeLens.enable` | `true` | Run and Debug above `main`. |
| `sable.trace.server` | `off` | Log the language server's messages to the Sable output. |

## Reporting a problem

**Sable: Collect Logs** records the language server's messages (a verbose trace) while you do again
what went wrong; choose **Done** and it writes one file, `sable-logs-<time>.txt`, in the
extension's log folder, and opens that folder. The file holds, each under a heading:

- the versions: `sable --version` (and which binary), VS Code's, the extension's;
- the system and architecture;
- the `sable.*` settings, and the target each package is analyzed for;
- everything the **Sable** output channel showed since the extension started (its latest 4 MB),
  the server's log and the trace among it.

It holds your file paths and whatever the trace carried, which can be your code: read it before
you attach it to an issue.

## Development

```sh
cd editors/vscode
npm install
npm run check      # type-check the JavaScript (tsc, checkJs)
npm test           # the grammar, against samples and every .sb file in the repository; then
                   # the extension's code under node, against a stand-in for VS Code
npm run package    # sable.vsix
```

To try the extension, open `editors/vscode` in VS Code and run **Run the extension** (F5). To
install the package, run `code --install-extension sable.vsix`.

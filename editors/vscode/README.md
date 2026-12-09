# Sable for Visual Studio Code

Support for the [Sable](https://github.com/sable-lang/sable) language, from the `sable` toolchain
itself: the editor features come from `sable lsp`, and building, running, testing and debugging go
through `sable` too.

## Features

- **Diagnostics** as you type, with the compiler's own messages and codes. Every diagnostic has a
  quick fix, **Explain S####**, that opens the code's page from `sable explain`.
- **Completion, hover, signature help, go to definition, find references, rename** and the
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
- **Inlay hints** for inferred types, and for the roots the compiler infers.
- **Doc comments**: typing `///` above a function, an initializer, a subscript or a type that has no
  doc comment yet inserts a skeleton, with the cursor on the summary: a `- parameter` line for each
  parameter, `- returns:` and `- throws:` where they apply, and an empty `sable` example (Tab moves
  on). Enter inside a `///` block continues it.
- **`#if` branches**: the ones not taken are dimmed. The `{}` item in the status bar shows the
  system, architecture and conditions the file's package is analysed for; click it (or run
  **Sable: Choose What the Package Is Analysed For…**) to pick others, such as Windows from a Mac,
  and the dimmed and live branches swap, with the other branch's diagnostics. Each package keeps
  its own choice in the workspace's state.
- **Formatting** (`Format Document`, or format on save): `sable fmt`'s one style. A file with a
  syntax error is left alone.
- **Run and Debug** above a program's `main`, and in the editor title; `Cmd/Ctrl+F5` runs.
- **The Test Explorer**: each package's tests under their suites, each case of one with arguments
  under it, with their tags and why one is skipped, as `sable test --list --json -` lists them; run
  from the gutter, as the run goes (`sable test --json -`), with failures (and the values that differ) shown where the test is; or debugged,
  in a harness built with debug information (the Debug profile).
- **Test coverage** (the Coverage profile, in VS Code 1.88 or later): the selected tests run with
  `sable test --coverage`, and each file of the package shows which lines they ran, and which
  outcomes of the decisions on a line (an `if` either way, each `match` arm, the right side of `&&`)
  happened, from `target/coverage/lcov.info`.
- **Tasks** for `build`, `check`, `run`, `test`, `bench`, `fmt` and `clean` in every package
  (Terminal → Run Task → sable). What `build`, `check`, `test` and `bench` report is listed in
  Problems once: an error the language server lists already is not listed again, and a build's own
  (code generation, linking) is. `run`'s diagnostics are matched by `$sable`.
- **Debugging** with lldb: Sable's formatters are loaded, so a `String` shows its text, a list its
  elements, and a union its case.
- **Snippets**, and highlighting for Sable code blocks in Markdown.
- **Manifests**: `package.sb` and `workspace.sb` are Sable, so they get the
  same completion, hover and errors as any other file. (A canonical
  `sable.toml` still gets completion and validation with
  [Even Better TOML](https://marketplace.visualstudio.com/items?itemName=tamasfe.even-better-toml).)

## Requirements

- `sable` on the `PATH`, or the `sable.path` setting pointing at it. In the compiler's own
  repository the extension uses the compiler built under `compiler/target/release/` (or
  `compiler/target/dev/`) when there is no `sable` on the `PATH`. There, the server compiles the
  standard library from the workspace's `lib/`, so the extension warns when the `sable` it
  starts was built before `lib/`, `runtime/` or `compiler/` last changed, and **Sable: Rebuild
  the Language Server** runs `sable build --release` in `compiler/` with that build (or with
  `sable` on the `PATH` when there is none yet) and restarts the server on the new build.
- `clang`, which `sable` builds with.
- For debugging, an lldb debug adapter: LLVM's
  [LLDB DAP](https://marketplace.visualstudio.com/items?itemName=llvm-vs-code-extensions.lldb-dap)
  (preferred) or [CodeLLDB](https://marketplace.visualstudio.com/items?itemName=vadimcn.vscode-lldb).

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
  // "buildArgs": ["--features", "extra"]
}
```

The extension builds the program with debug information (`sable build`, whose dev profile carries
it, or `sable build <file> -g`). It writes Sable's lldb plugin with `sable debug --write-plugin`, and
starts the debug adapter with the plugin imported.

## Settings

| Setting | Default | |
| --- | --- | --- |
| `sable.path` | `sable` | The `sable` binary. `${workspaceFolder}` and `~` are expanded; in a workspace of several folders, each folder may set its own. |
| `sable.server.enable` | `true` | Run the language server. |
| `sable.inlayHints.enable` | `true` | Inlay hints: inferred types, and the roots a returned reference may point into. |
| `sable.lints.enable` | `true` | Report `sable check`'s lints as you type, at the package's `[lints]` levels. |
| `sable.diagnostics.workspace` | `true` | Report the problems of every file in the workspace, not only of the open ones. |
| `sable.codeLens.enable` | `true` | Run and Debug above `main`. |
| `sable.trace.server` | `off` | Log the language server's messages to the Sable output. |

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

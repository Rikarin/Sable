# Editor support

Every editor gets the language server, `sable lsp`: diagnostics with
`sable check`'s lints, completion, hover, go to definition, references, rename,
signature help, inlay hints and formatting. It serves every folder of a
multi-root workspace.

## Settings the server takes

As initialization options, or under `sable` in
`workspace/didChangeConfiguration`; one not given keeps its value:

| Setting | Default | |
| --- | --- | --- |
| `inlayHints.enable` | `true` | Inlay hints, all of them; each kind has its own switch: |
| `inlayHints.types` | `true` | A local's type, where it is inferred. |
| `inlayHints.closureTypes` | `true` | A closure's parameter and result types, where they are inferred. |
| `inlayHints.parameterNames` | `true` | The parameter an argument without a label is for, unless the argument already says it. |
| `inlayHints.roots` | `true` | What a reference a local holds, or a function returns, may refer into. |
| `lints.enable` | `true` | `sable check`'s lints as you type, at the levels of `lints:` in `package.sb`. |
| `diagnostics.workspace` | `true` | The problems of every file in the workspace, not only of the open ones. |
| `targets` | none | What a package is analyzed for in place of this machine, by its directory's URI (`""` for the files in no package): `{"file:///home/me/tp": {"os": "windows", "arch": "x86_64", "symbols": ["TRACE"], "features": []}}`, each member where it is given. |
| `scratches` | none | The package a file outside every package (an IDE's scratch file) is read with, as `sable repl` in it reads an entry: the file's URI, or that of a directory that holds it, to the package's directory URI, `{"file:///home/me/.den/scratches": "file:///home/me/tp"}`. |

Two more are read at start alone, for an extension that has commands of its own
for them: `prompts` (it asks for what a refactoring needs) and `references` (it
shows the places a references lens lists).

## The editors

| Editor | Directory | Highlighting | Language server |
| --- | --- | --- | --- |
| VS Code | [`vscode`](vscode) | TextMate grammar | built in, with tasks, the Test Explorer and debugging |
| Vim, Neovim | [`vim`](vim) | Vim syntax file; in Neovim, the tree-sitter grammar through nvim-treesitter | Neovim 0.11's `vim.lsp.enable("sable")`; vim-lsp in Vim |
| Helix | [`helix`](helix) | the tree-sitter grammar, built by Helix | `languages.toml` |
| Emacs | [`emacs`](emacs) | `sable-mode` | Eglot (or lsp-mode) |
| Sublime Text | [`sublime`](sublime) | the TextMate grammar, generated from VS Code's | the LSP package |

[`tree-sitter-sable`](tree-sitter-sable) is a tree-sitter grammar written by hand
from the spec (`grammar.js`, `tree-sitter.json`, `queries/highlights.scm`), for
Helix's, Zed's and Neovim's highlighting, with a scanner in C (`src/scanner.c`)
for the newlines that end a statement, nested comments and the strings without
escapes. The parser is generated, and not checked in: `tree-sitter generate`.
The tests check the grammar as data — every rule it names exists, it has every
keyword the VS Code grammar highlights, the highlight queries name only its
nodes, fields and tokens — and, where `tree-sitter` is installed, generate the
parser, run its own tests (`tree-sitter-sable/test/corpus`, each a text and its
tree) and read `tests/corpus` and `test/constructs.sb` with it, without an
error node; CI has no `tree-sitter`, so run them where it is after a change to
the grammar. It follows the syntax as it now is: generators
(`yield`), `for try`, `unsafe fn`, `throws(E)` and `rethrows(E)` on functions and function types, `async let`,
closures with a header (`{ (x: Int) in x * 2 }`) and `$0`, labeled trailing
closures, `x unchecked as T`, `try f() catch fallback` and `T[..N]`.

Not yet: a Zed extension. Zed takes a language server only from an extension
compiled to WebAssembly (Rust, not a configuration file), and builds a grammar
from a repository with its parser generated, which this one does not have yet.

`node --test editors/test/editors.test.js` checks the non-VS Code files; `npm
test` in `vscode` checks the extension. The extension's tests run its code in
Node against a stand-in for the `vscode` module (`vscode/test/vscode-mock.js`):
activation, the commands, the server's start and settings, multi-root
folders, tasks, lenses, quick fixes, debugging (CodeLLDB and lldb-dap), the
Test Explorer and coverage. Running them inside VS Code's own test host needs
`@vscode/test-electron` and a downloaded VS Code, which the repository does
not fetch; the grammar test needs `vscode-textmate` (`npm install` in
`vscode`).

# Sable for Helix

`languages.toml` registers the language (`*.sb`, and scripts whose shebang
runs `sable`) and its language server, `sable lsp`. Copy it into
`~/.config/helix/languages.toml`, or a project's `.helix/languages.toml`, with
`sable` on the `PATH`.

Helix sends `[language-server.sable-lsp.config]` as the server's
initialization options: `inlayHints.enable` and `lints.enable` turn inlay hints
and `sable check`'s lints off, and [`../README.md`](../README.md) lists the
others. Inlay hints show with `lsp.display-inlay-hints =
true` in Helix's `config.toml`.

Helix highlights through tree-sitter, with the grammar in
[`../tree-sitter-sable`](../tree-sitter-sable). Its parser is not checked in:
generate it with the `tree-sitter` CLI, point the `[[grammar]]` of
`languages.toml` at that directory, build, and give Helix the queries:

```bash
(cd editors/tree-sitter-sable && tree-sitter generate)
hx --grammar build
mkdir -p ~/.config/helix/runtime/queries/sable
cp editors/tree-sitter-sable/queries/highlights.scm ~/.config/helix/runtime/queries/sable/
```

There is no indent query yet, so a new line keeps the indentation of the one
before it.

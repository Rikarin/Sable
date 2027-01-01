// @ts-check
// The editor setups other than VS Code's, under plain node: that they agree
// with the VS Code grammar, and — where the editor or tool is installed —
// that the editor reads them as meant. A check whose tool is missing is
// skipped, and says so.
"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const cp = require("child_process");
const fs = require("fs");
const os = require("os");
const path = require("path");

const editors = path.join(__dirname, "..");
const grammar = JSON.parse(fs.readFileSync(path.join(editors, "vscode", "syntaxes", "sable.tmLanguage.json"), "utf8"));

/** @param {string} tool */
function has(tool) {
  return cp.spawnSync(tool, [tool === "lua" ? "-v" : "--version"], { stdio: "ignore" }).status === 0;
}

/** Every word the VS Code grammar's keyword rules and built-in types name. */
function grammarWords() {
  const words = new Set();
  const rules = [...grammar.repository.keywords.patterns, ...grammar.repository.types.patterns.slice(0, 1)];
  for (const rule of rules) {
    const group = /\\b\(([\w|]+)\)\\b/.exec(rule.match) ?? /\\b(\w+)\\b/.exec(rule.match);
    assert.ok(group, `a word list in ${rule.match}`);
    group[1].split("|").forEach((w) => words.add(w));
  }

  assert.ok(words.size > 80, "found the grammar's keywords");
  return [...words];
}

/** The words the VS Code grammar marks as reserved: they declare nothing. */
function reservedWords() {
  const rule = grammar.repository.keywords.patterns.find((p) => p.name === "invalid.illegal.reserved.sable");
  return /\(([\w|]+)\)/.exec(rule.match)[1].split("|");
}

test("Sublime's grammar is the VS Code grammar, regenerated", () => {
  const { generate, target } = require("../sublime/generate");
  assert.equal(fs.readFileSync(target, "utf8"), generate(), "run 'node editors/sublime/generate.js'");
});

test("the VS Code grammar has the compiler's keywords, reserved words and directives", () => {
  const syntax = path.join(editors, "..", "compiler", "src", "Syntax");
  const kinds = fs.readFileSync(path.join(syntax, "SyntaxKinds.txt"), "utf8");
  const facts = fs.readFileSync(path.join(syntax, "SyntaxFacts.sb"), "utf8");
  const quoted = (text) => [...text.matchAll(/"(\w+)"/g)].map((m) => m[1]);

  // An accessor's keyword is one only where an accessor begins, by a rule of its own.
  const accessors = /\\b\(([\w|]+)\)/.exec(grammar.repository.declarations.patterns.find((p) => p.name === "storage.type.accessor.sable").match)[1].split("|");
  const builtinTypes = /\\b\(([\w|]+)\)/.exec(grammar.repository.types.patterns[0].match)[1].split("|");
  const words = [...grammarWords().filter((w) => !builtinTypes.includes(w)), ...accessors];

  const keywords = [...kinds.matchAll(/^\w+Keyword = \d+ "(\w+)"/gm)].map((m) => m[1]);
  const future = quoted(/fn isFutureReserved\(.*\n(.*)\n/.exec(facts)[1]);
  assert.ok(keywords.length > 80 && future.length > 5, "found the compiler's words");
  assert.deepEqual(words.sort(), [...keywords, ...future].sort());

  const directives = quoted(/let directiveNames: String\[\] = \[(.*)\]/.exec(facts)[1]);
  const highlighted = JSON.stringify(grammar.repository.directives).matchAll(/#\(?(?:\?:)?([\w|]+)\)/g);
  assert.deepEqual([...highlighted].flatMap((m) => m[1].split("|")).sort(), directives.sort());

  const builtins = quoted(/let builtinNames: String\[\] = \[(.*)\]/.exec(facts)[1]);
  assert.deepEqual(/#\(([\w|]+)\)/.exec(grammar.repository.builtins.match)[1].split("|"), builtins);
  const vimBuiltins = fs.readFileSync(path.join(editors, "vim", "syntax", "sable.vim"), "utf8").match(/^syn match sableBuiltin .*#\\\((.*)\\\)/m);
  assert.deepEqual(vimBuiltins?.[1].split("\\|"), builtins);

  for (const file of ["vim/syntax/sable.vim", "emacs/sable-mode.el"]) {
    const line = fs.readFileSync(path.join(editors, file), "utf8").split("\n").find((l) => /endif.*error/.test(l));
    assert.deepEqual(directives.filter((d) => !new RegExp(`\\b${d}\\b`).test(line.replaceAll("\\|", " "))), [], file);
  }
});

test("Vim highlights every keyword the VS Code grammar does", () => {
  const syntax = fs.readFileSync(path.join(editors, "vim", "syntax", "sable.vim"), "utf8");
  const keywords = new Set(
    syntax.split("\n").filter((l) => l.startsWith("syn keyword ")).flatMap((l) => l.split(/\s+/).slice(3)),
  );
  const missing = grammarWords().filter((w) => !keywords.has(w));
  assert.deepEqual(missing, []);
});

test("Emacs highlights every keyword the VS Code grammar does", () => {
  const mode = fs.readFileSync(path.join(editors, "emacs", "sable-mode.el"), "utf8");
  const missing = grammarWords().filter((w) => !mode.includes(`"${w}"`));
  assert.deepEqual(missing, []);
});

const SAMPLE = `module Demo

/// Adds \`a\` and \`b\`.
@inline
fn add(_ a: Int, _ b: Int) -> Int {
// a comment
let total = a + b
if total > 0x10 {
return total
}
let text = "sum \\(total)"
print(text)
return 0
}
`;

const INDENTED = `module Demo

/// Adds \`a\` and \`b\`.
@inline
fn add(_ a: Int, _ b: Int) -> Int {
    // a comment
    let total = a + b
    if total > 0x10 {
        return total
    }
    let text = "sum \\(total)"
    print(text)
    return 0
}
`;

/** Runs commands in Vim with this repository's files, and gives the lines they add to s:r. */
function vim(commands) {
  const work = fs.mkdtempSync(path.join(os.tmpdir(), "sable-vim-"));
  const script = path.join(work, "check.vim");
  const out = path.join(work, "out.txt");
  fs.writeFileSync(script, `
set nocompatible
set encoding=utf-8
let &runtimepath = ${vimPath(path.join(editors, "vim"))} . ',' . &runtimepath
filetype plugin indent on
syntax on
function! s:Group(line, col) abort
  return synIDattr(synID(a:line, a:col, 1), 'name')
endfunction
let s:r = []
${commands}
call writefile(s:r, ${vimPath(out)})
qall!
`);
  const run = cp.spawnSync("vim", ["-Nu", "NONE", "-i", "NONE", "-n", "-es", "-S", script.replaceAll("\\", "/")], { encoding: "utf8", timeout: 30000 });
  assert.ok(fs.existsSync(out), `vim wrote no results: ${run.stderr}`);
  return fs.readFileSync(out, "utf8").trimEnd().split("\n");
}

/** A path as a string of Vim's, in which '/' separates on every system. */
function vimPath(file) {
  return `'${file.replaceAll("\\", "/")}'`;
}

/** The text in a Sable file of its own. */
function sableFile(text, name = "demo.sb") {
  const file = path.join(fs.mkdtempSync(path.join(os.tmpdir(), "sable-vim-")), name);
  fs.writeFileSync(file, text);
  return file;
}

test("Vim recognizes, highlights and indents a Sable file", { skip: !has("vim") && "vim is not installed" }, () => {
  const lines = vim(`
execute 'edit' ${vimPath(sableFile(SAMPLE))}
let s:r = ['filetype=' . &filetype, 'shiftwidth=' . &shiftwidth, 'expandtab=' . &expandtab, 'commentstring=' . &commentstring]
call add(s:r, 'fn=' . s:Group(5, 1))
call add(s:r, 'Int=' . s:Group(5, 13))
call add(s:r, 'attribute=' . s:Group(4, 2))
call add(s:r, 'doc=' . s:Group(3, 5))
call add(s:r, 'comment=' . s:Group(6, 4))
call add(s:r, 'if=' . s:Group(8, 1))
call add(s:r, 'hex=' . s:Group(8, 12))
call add(s:r, 'return=' . s:Group(9, 1))
call add(s:r, 'string=' . s:Group(11, 13))
call add(s:r, 'interpolated=' . s:Group(11, 20))
normal! gg=G
call add(s:r, 'indented=' . join(getline(1, '$'), '\\n'))
execute 'edit' ${vimPath(sableFile("#!/usr/bin/env sable\nmodule Main\n", "script"))}
call add(s:r, 'shebang=' . &filetype)
`);
  const results = Object.fromEntries(lines.map((l) => [l.slice(0, l.indexOf("=")), l.slice(l.indexOf("=") + 1)]));

  assert.equal(results.filetype, "sable");
  assert.equal(results.shiftwidth, "4");
  assert.equal(results.expandtab, "1");
  assert.equal(results.commentstring, "// %s");
  assert.equal(results.fn, "sableStorage");
  assert.equal(results.Int, "sableBuiltinType");
  assert.equal(results.attribute, "sableAttribute");
  assert.equal(results.doc, "sableDocComment");
  assert.equal(results.comment, "sableComment");
  assert.equal(results.if, "sableConditional");
  assert.equal(results.hex, "sableNumber");
  assert.equal(results.return, "sableFlow");
  assert.equal(results.string, "sableString");
  assert.notEqual(results.interpolated, "sableString", "an interpolation is code, not text");
  assert.equal(results.indented.replace(/\\n/g, "\n") + "\n", INDENTED);
  assert.equal(results.shebang, "sable");
});

/** The syntax group of the first place the word is at on each line, in Vim. */
function vimGroups(text, word) {
  return vim(`
execute 'edit' ${vimPath(sableFile(text))}
for s:i in range(1, line('$'))
  let s:at = match(getline(s:i), '${word}')
  call add(s:r, s:at < 0 ? '-' : s:Group(s:i, s:at + 1))
endfor
`);
}

test("Vim highlights the lines of a multi-line string as text", { skip: !has("vim") && "vim is not installed" }, () => {
  const text = `let a = """
    let first \\(let) line "let"
    1 let
    """
let b = #"""
    he said "# let \\(a)
    let
    """#
let c = #"a "b" let"#
let d = ""
`;
  const storage = "sableStorage";
  assert.deepEqual(vimGroups(text, "let"), [storage, "sableString", "sableString", "-", storage, "sableRawString", "sableRawString", "-", storage, storage]);
  assert.deepEqual(vimGroups(text, "let)"), ["-", storage, "-", "-", "-", "-", "-", "-", "-", "-"], "an interpolation is code");
  assert.equal(vimGroups(text, 'let"#')[8], "sableRawString");
});

test("Vim highlights a keyword as a name in a label, after a '.' and in backticks", { skip: !has("vim") && "vim is not installed" }, () => {
  const text = `stride(from: 0, in: 3)
fn first(in place: Int)
let v = x.in + y?.in
let v = \`in\`
for x in xs {
for x in 0...in
let s = "\\(f(1, in: 2))"
let s = [in: 1]
`;
  // The first ' in' or the name's own, by line.
  assert.deepEqual(vimGroups(text, "\\<in\\>"), ["sableLabelName", "sableLabelName", "sableMember", "sableQuoted", "sableRepeat", "sableRepeat", "sableLabelName", "sableRepeat"]);
  assert.equal(vimGroups(text, "from")[0], "sableLabelName");

  const accessors = "cache.get(key)\nget(key)\nget => 1\nset(value) {\nlet s = Shape.none\n";
  assert.deepEqual(vimGroups(accessors, "get\\|set\\|none"), ["sableMember", "", "sableAccessor", "sableAccessor", "sableNone"]);
});

test("Vim highlights a directive, a documentation keyword, a hexadecimal float and a reserved word", { skip: !has("vim") && "vim is not installed" }, () => {
  const text = `#warning("w")
/// - parameter a: x
/// - Returns: x
let macro = 0x1.8p3
let b = 0x1p-3
let c = 0xFF.byteSwapped
typealias X = Int
f(ref: 1, x.borrowing)
`;
  assert.equal(vimGroups(text, "warning")[0], "sableDirective");
  assert.deepEqual(vimGroups(text, "parameter\\|Returns").slice(1, 3), ["sableDocKeyword", "sableDocKeyword"]);
  assert.equal(vimGroups(text, "macro")[3], "");
  assert.deepEqual(vimGroups(text, "8p3\\|-3\\|byte").slice(3, 6), ["sableNumber", "sableNumber", "sableMember"]);
  assert.equal(vimGroups(text, "typealias")[6], "sableReserved");
  assert.equal(vimGroups(text, "ref")[7], "sableLabelName");
  assert.equal(vimGroups(text, "borrowing")[7], "sableMember");
});

test("Vim highlights the name a function or a type is declared by", { skip: !has("vim") && "vim is not installed" }, () => {
  const text = `fn first() { }
public static fn  second<T>() { }
fn \`first\`() { }
let first = 1
fn(first)
fn in() { }
`;
  assert.deepEqual(vimGroups(text, "first\\|second\\|\\<in\\>"), ["sableFunction", "sableFunction", "sableFunction", "", "", "sableFunction"]);
  assert.equal(vimGroups(text, "() { }")[0], "", "the name alone");

  const types = `public struct Point { }
enum small { }
extension Demo.Point: P { }
alias Pair<T> = (T, T)
class
Point()
struct Fn { fn point() { } }
`;
  const declared = "sableTypeDecl";
  assert.deepEqual(vimGroups(types, "Point\\|small\\|Pair\\|Fn"), [declared, declared, declared, declared, "-", "sableType", declared]);
  assert.equal(vimGroups(types, "point")[6], "sableFunction");
});

test("Vim ends a block comment at its '*/', after a '//' in it and after the comments in it", { skip: !has("vim") && "vim is not installed" }, () => {
  const text = `/* see http://example.com/x */
let a = 1
/* outer /* let */ let */ let b = 2
let c = 3
// see /* x
let d = 4
`;
  assert.deepEqual(vimGroups(text, "let"), ["-", "sableStorage", "sableBlockComment", "sableStorage", "-", "sableStorage"]);
  assert.equal(vimGroups(text, "let b")[2], "sableStorage");
  assert.equal(vimGroups(text, "http")[0], "sableBlockComment");
});

// A file as 'sable fmt' writes it, with strings and comments of several lines,
// lists, 'match', 'switch' and continued lines.
const FORMATTED = path.join(__dirname, "indent.sb");

test("Vim indents a file 'sable fmt' wrote as it is", { skip: !has("vim") && "vim is not installed" }, () => {
  const formatted = fs.readFileSync(FORMATTED, "utf8");
  const lines = vim(`
execute 'edit' ${vimPath(sableFile(formatted))}
normal! gg=G
let s:r = getline(1, '$')
`);
  assert.equal(lines.join("\n") + "\n", formatted);
});

test("Vim indents a file whose code is in the wrong columns, and leaves its strings and comments", { skip: !has("vim") && "vim is not installed" }, () => {
  const formatted = fs.readFileSync(FORMATTED, "utf8");
  const lines = vim(`
execute 'edit' ${vimPath(sableFile(formatted))}
let s:text = filter(range(1, line('$')), 'SableIndent(v:val) < 0')
for s:i in range(1, line('$'))
  if index(s:text, s:i) < 0
    call setline(s:i, substitute(getline(s:i), '^ *', '  ', ''))
  endif
endfor
call add(s:r, join(map(s:text, 'trim(getline(v:val))'), '|'))
normal! gg=G
call extend(s:r, getline(1, '$'))
`);
  assert.match(lines[0], /^a\|b .*\{ not code \(\|"""\|he said .*\|"""#\|and lines of its own\|\*\/$/);
  assert.equal(lines.slice(1).join("\n") + "\n", formatted);
});

test("Vim indents a new line, after a change above it too", { skip: !has("vim") && "vim is not installed" }, () => {
  assert.deepEqual(
    vim(`
execute 'edit' ${vimPath(sableFile("fn f() {\n    a()\n}\n"))}
execute "normal! 2Gob +\\<CR>c\\<CR>d()"
execute "normal! ggOunion U {\\<CR>A\\<CR>}"
execute "normal! Goswitch x {\\<CR>case 1:\\<CR>e()\\<CR>case 2: f()\\<CR>}"
let s:r = getline(1, '$')
`),
    ["union U {", "    A", "}", "fn f() {", "    a()", "    b +", "        c", "    d()", "}", "switch x {", "    case 1:", "        e()", "    case 2: f()", "}"],
  );
});

test("Neovim's language server configuration is a table that runs 'sable lsp'", { skip: !has("lua") && "lua is not installed" }, () => {
  const file = path.join(editors, "vim", "lsp", "sable.lua");
  const run = cp.spawnSync("lua", ["-e", `
    local config = dofile(${JSON.stringify(file)})
    assert(config.cmd[1] == "sable" and config.cmd[2] == "lsp", "cmd")
    assert(config.filetypes[1] == "sable", "filetypes")
    assert(config.init_options.lints.enable == true, "lints")
    assert(config.init_options.inlayHints.enable == true, "inlay hints")

    -- The server names the command of a references lens to a client that says it has it.
    assert(config.init_options.references == true, "references")
    local listed, shown
    vim = {
      lsp = {
        get_client_by_id = function(id) return id == 7 and { offset_encoding = "utf-16" } or nil end,
        util = { locations_to_items = function(locations, encoding) return { { filename = locations[1].uri, text = encoding } } end },
      },
      fn = { setqflist = function(_, _, what) listed = what end },
      cmd = function(text) shown = text end,
    }
    local show = config.commands["sable.showReferences"]
    show({ arguments = { "file:///a.sb", { line = 0, character = 0 }, {} } }, { client_id = 7 })
    assert(listed == nil and shown == nil, "no references, no list")
    show({ arguments = { "file:///a.sb", { line = 0, character = 0 }, { { uri = "file:///b.sb" } } } }, { client_id = 7 })
    assert(listed.items[1].filename == "file:///b.sb" and listed.items[1].text == "utf-16", "the places")
    assert(shown == "botright copen", "the list is opened")
  `], { encoding: "utf8" });
  assert.equal(run.status, 0, run.stderr);
});

test("Neovim's tree-sitter setup registers the grammar with nvim-treesitter, either branch", { skip: !has("lua") && "lua is not installed" }, () => {
  const file = path.join(editors, "vim", "lua", "sable", "treesitter.lua");
  const run = cp.spawnSync("lua", ["-e", `
    local function neovim()
      local autocmds, registered = {}, {}
      vim = {
        log = { levels = { WARN = 2 } },
        notify = function(message) error(message) end,
        api = { nvim_create_autocmd = function(event, opts) autocmds[#autocmds + 1] = { event = event, opts = opts } end },
        treesitter = { language = { register = function(lang, ft) registered[ft] = lang end }, start = function() end },
      }
      return autocmds, registered
    end

    -- The master branch: a table of parser configurations.
    local autocmds, registered = neovim()
    local configs = {}
    package.loaded["nvim-treesitter.parsers"] = { get_parser_configs = function() return configs end }
    dofile(${JSON.stringify(file)}).setup({ path = "/g" })
    assert(configs.sable.install_info.url == "/g", "url")
    assert(configs.sable.install_info.requires_generate_from_grammar, "generated from grammar.js")
    assert(registered.sable == "sable", "filetype")
    assert(autocmds[1].event == "FileType" and autocmds[1].opts.pattern == "sable", "started on a Sable buffer")

    -- The main branch: the parser is declared on each :TSUpdate.
    autocmds = neovim()
    local parsers = {}
    package.loaded["nvim-treesitter.parsers"] = parsers
    dofile(${JSON.stringify(file)}).setup({ path = "/g" })
    assert(autocmds[1].event == "User" and autocmds[1].opts.pattern == "TSUpdate", "TSUpdate")
    autocmds[1].opts.callback()
    assert(parsers.sable.install_info.path == "/g" and parsers.sable.install_info.generate, "main branch")
  `], { encoding: "utf8" });
  assert.equal(run.status, 0, run.stderr);
  const query = path.join(editors, "vim", "queries", "sable", "highlights.scm");
  assert.equal(fs.readFileSync(query, "utf8"), fs.readFileSync(path.join(editors, "tree-sitter-sable", "queries", "highlights.scm"), "utf8"));
});

test("Helix's languages.toml declares the language and its server", { skip: !has("python3") && "python3 is not installed" }, () => {
  const file = path.join(editors, "helix", "languages.toml");
  const run = cp.spawnSync("python3", ["-I", "-c", `
import json, sys, tomllib
with open(sys.argv[1], "rb") as f:
    print(json.dumps(tomllib.load(f)))
`, file], { encoding: "utf8" });
  if (run.status !== 0 && /No module named 'tomllib'/.test(run.stderr)) {
    return; // Python before 3.11 has no TOML reader.
  }

  assert.equal(run.status, 0, run.stderr);
  const toml = JSON.parse(run.stdout);
  const [language] = toml.language;
  assert.equal(language.name, "sable");
  assert.equal(language.scope, grammar.scopeName);
  assert.deepEqual(language["file-types"], ["sb"]);
  for (const server of language["language-servers"]) {
    assert.deepEqual([toml["language-server"][server].command, ...toml["language-server"][server].args], ["sable", "lsp"]);
  }

  assert.deepEqual(toml["language-server"]["sable-lsp"].config, { inlayHints: { enable: true }, lints: { enable: true } });
});

test("Emacs byte-compiles the mode without a warning", { skip: !has("emacs") && "emacs is not installed" }, () => {
  const work = fs.mkdtempSync(path.join(os.tmpdir(), "sable-emacs-"));
  const copy = path.join(work, "sable-mode.el");
  fs.copyFileSync(path.join(editors, "emacs", "sable-mode.el"), copy);
  const run = cp.spawnSync("emacs", ["-Q", "--batch", "--eval", "(setq byte-compile-error-on-warn t)", "-f", "batch-byte-compile", copy], { encoding: "utf8" });
  assert.equal(run.status, 0, run.stderr);
});

/** What the forms leave of a Sable buffer with the text in it, in Emacs. */
function emacs(text, forms) {
  const file = sableFile(text);
  const program = `(with-temp-buffer
    (let ((coding-system-for-read 'utf-8-unix)) (insert-file-contents ${JSON.stringify(file)}))
    (sable-mode)
    ${forms}
    (let ((coding-system-for-write 'utf-8-unix)) (write-region nil nil ${JSON.stringify(file)})))`;
  const run = cp.spawnSync("emacs", ["-Q", "--batch", "-l", path.join(editors, "emacs", "sable-mode.el"), "--eval", program], { encoding: "utf8", timeout: 30000 });
  assert.equal(run.status, 0, run.stderr);
  return fs.readFileSync(file, "utf8");
}

test("Emacs indents a file 'sable fmt' wrote as it is, at once and line by line", { skip: !has("emacs") && "emacs is not installed" }, () => {
  const formatted = fs.readFileSync(FORMATTED, "utf8");
  assert.equal(emacs(formatted, "(indent-region (point-min) (point-max))"), formatted);
  assert.equal(emacs(formatted, "(while (not (eobp)) (unless (looking-at-p \"$\") (indent-according-to-mode)) (forward-line))"), formatted);
});

test("Emacs indents code in the wrong columns, and leaves the lines of strings and comments", { skip: !has("emacs") && "emacs is not installed" }, () => {
  const text = `fn f() {
run(() => {
print("a")
})
let text = """
    a {
      b
    """
/* one {
 two */
let long = xs.first
?? 2
}
`;
  const indented = `fn f() {
    run(() => {
        print("a")
    })
    let text = """
    a {
      b
    """
    /* one {
 two */
    let long = xs.first
        ?? 2
}
`;
  assert.equal(emacs(text, "(indent-region (point-min) (point-max))"), indented);
  assert.equal(emacs("fn f() {\n}\n", '(end-of-line) (newline-and-indent) (insert "a +") (newline-and-indent) (insert "b") (newline-and-indent) (insert "c")'), "fn f() {\n    a +\n        b\n    c\n}\n");
});

/** The face, in Emacs, of the first place the word is at on each line: '-' where it is not, '' for none. */
function emacsFaces(text, word) {
  return emacs(text, `(font-lock-ensure)
    (let ((faces nil) (case-fold-search nil))
      (goto-char (point-min))
      (while (not (eobp))
        (push (if (search-forward ${JSON.stringify(word)} (line-end-position) t)
                  (let ((face (get-text-property (match-beginning 0) 'face)))
                    (format "%s" (or (if (consp face) (car face) face) "")))
                "-")
              faces)
        (forward-line))
      (erase-buffer)
      (insert (mapconcat #'identity (nreverse faces) "\\n")))`).split("\n");
}

const STRING = "font-lock-string-face";
const KEYWORD = "font-lock-keyword-face";

test("Emacs ends a string where the compiler does, a multi-line and a raw one too", { skip: !has("emacs") && "emacs is not installed" }, () => {
  const text = `let a = """
    he said "let \\""" let
    1 let
    """; let b = 1
let c = #"let \\"#; let d = 1
let e = ##"a "# let"##; let f = 1
let g = #"""
    "let \\"""
    let \\
    """#; let h = 1
let i = #"""#; let j = 1
let k = "let \\"let"; let l = '"'; let m = "" // " let
let n = #"never let
let o = 1
`;
  const faces = [KEYWORD, STRING, STRING, KEYWORD, KEYWORD, KEYWORD, KEYWORD, STRING, STRING, KEYWORD, KEYWORD, KEYWORD, KEYWORD, KEYWORD];
  assert.deepEqual(emacsFaces(text, "let"), faces);
  assert.deepEqual(emacsFaces(text, '"let').slice(1, 2), [STRING]);
  assert.equal(emacsFaces(text, "let \\")[4], STRING);
  assert.equal(emacsFaces(text, "let d")[4], KEYWORD);
  assert.equal(emacsFaces(text, 'let"')[5], STRING);
  assert.equal(emacsFaces(text, "let f")[5], KEYWORD);
  assert.equal(emacsFaces(text, "let j")[10], KEYWORD);
  assert.equal(emacsFaces(text, "let m")[11], KEYWORD);
});

test("Emacs highlights a keyword as a name in a label, after a '.' and in backticks", { skip: !has("emacs") && "emacs is not installed" }, () => {
  const text = `step(from: 0, in: 3)
fn f(in place: Int)
let v = x.in + y?.in
let v = \`in\`
for x in xs {
for x in 0...in
    in: 3,
let s = [in: 1]
`;
  assert.deepEqual(emacsFaces(text, "in"), ["", "", "", "", KEYWORD, KEYWORD, "", KEYWORD]);

  const accessors = "cache.get(key)\nget(key)\nget => 1\nget(value) {\n";
  assert.deepEqual(emacsFaces(accessors, "get"), ["", "", KEYWORD, KEYWORD]);
  assert.deepEqual(emacsFaces("Shape.none\n", "none"), ["font-lock-constant-face"]);
  assert.deepEqual(emacsFaces("x.default\ndefault: f()\n", "default"), ["", KEYWORD]);
});

test("Emacs highlights a directive, a documentation keyword, a hexadecimal float and a reserved word", { skip: !has("emacs") && "emacs is not installed" }, () => {
  assert.deepEqual(emacsFaces('#warning("w")\n', "warning"), ["font-lock-preprocessor-face"]);
  assert.deepEqual(emacsFaces("/// - parameter a: x\n/// - Parameter a: x\n", "arameter"), ["font-lock-doc-markup-face", "font-lock-doc-markup-face"]);
  assert.deepEqual(emacsFaces("let macro = 0x1.8p3\n", "macro"), ["font-lock-variable-name-face"]);
  assert.deepEqual(emacsFaces("let macro = 0x1.8p3\n", "8p3"), ["font-lock-constant-face"]);
  assert.deepEqual(emacsFaces("typealias X = Int\n", "typealias"), ["font-lock-warning-face"]);
  assert.deepEqual(emacsFaces("fn in() { }\n", "in"), ["font-lock-function-name-face"]);
});

// ---- The tree-sitter grammar ----------------------------------------------

/**
 * grammar.js, run against a stand-in for tree-sitter's DSL that records what
 * each rule is made of: the symbols it names, its fields, the strings it
 * matches and the names it aliases. No parser is generated: that needs the
 * tree-sitter CLI, which the last test uses where it is installed.
 */
function readTreeSitterGrammar() {
  const wrap = (rule) =>
    typeof rule === "string" ? { type: "STRING", value: rule, members: [] } : rule instanceof RegExp ? { type: "PATTERN", value: rule, members: [] } : rule;
  const node = (type, members, extra = {}) => ({ type, members: members.map(wrap), ...extra });
  const prec = (a, b) => node("PREC", [b ?? a]);
  prec.left = prec.right = prec.dynamic = prec;
  const token = (rule) => node("TOKEN", [rule]);
  token.immediate = token;
  const dsl = {
    grammar: (definition) => definition,
    seq: (...members) => node("SEQ", members),
    choice: (...members) => node("CHOICE", members),
    repeat: (rule) => node("REPEAT", [rule]),
    repeat1: (rule) => node("REPEAT", [rule]),
    optional: (rule) => node("CHOICE", [rule]),
    blank: () => node("BLANK", []),
    field: (name, rule) => node("FIELD", [rule], { name }),
    alias: (rule, value) => node("ALIAS", [rule], { value: typeof value === "string" ? value : value.name, named: typeof value !== "string" }),
    token,
    prec,
  };
  const source = fs.readFileSync(path.join(editors, "tree-sitter-sable", "grammar.js"), "utf8");
  const module = { exports: {} };
  new Function("module", ...Object.keys(dsl), source)(module, ...Object.values(dsl));
  const definition = module.exports;

  const referenced = new Set();
  const $ = new Proxy({}, { get: (_, name) => (referenced.add(String(name)), { type: "SYMBOL", name: String(name), members: [] }) });
  const externals = definition.externals($).map((rule) => rule.name);
  const rules = new Map(Object.entries(definition.rules).map(([name, rule]) => [name, wrap(rule($))]));
  for (const key of ["word", "extras", "supertypes", "conflicts"]) {
    definition[key]?.($);
  }

  const strings = new Set();
  const fields = new Set();
  const aliases = new Set();
  const walk = (rule) => {
    if (rule.type === "STRING") strings.add(rule.value);
    if (rule.type === "FIELD") fields.add(rule.name);
    if (rule.type === "ALIAS") (rule.named ? aliases : strings).add(rule.value);
    rule.members.forEach(walk);
  };
  rules.forEach(walk);
  const named = new Set([...[...rules.keys(), ...externals].filter((r) => !r.startsWith("_")), ...aliases]);
  return { definition, rules, referenced, externals, strings, fields, named };
}

test("the tree-sitter grammar names only rules it defines", () => {
  const { rules, referenced, externals, named, definition } = readTreeSitterGrammar();
  assert.equal(definition.name, "sable");
  assert.deepEqual([...referenced].filter((name) => !rules.has(name) && !externals.includes(name) && !named.has(name)), []);
  assert.equal([...rules.keys()][0], "source_file", "source_file is the first rule");
});

test("the tree-sitter scanner's tokens are the grammar's external ones, in their order", () => {
  const { externals } = readTreeSitterGrammar();
  const scanner = fs.readFileSync(path.join(editors, "tree-sitter-sable", "src", "scanner.c"), "utf8");
  const tokens = [.../enum TokenType \{([^}]*)\}/.exec(scanner)[1].matchAll(/^\s*([A-Z_]+),/gm)].map((m) => m[1].toLowerCase());
  assert.deepEqual(tokens, externals.map((name) => name.replace(/^_/, "")));
});

test("the tree-sitter grammar tells a line's comment from documentation as the compiler does", () => {
  const { rules } = readTreeSitterGrammar();
  // The kinds whose pattern matches all of the line, of which there is to be one: for two, tree-sitter's choice is by their precedence.
  const whole = (rule, text) => (rule.type === "PATTERN" ? new RegExp(`^(?:${rule.value.source})$`).test(text) : rule.members.some((r) => whole(r, text)));
  const kinds = (text) => ["line_comment", "doc_comment"].filter((name) => whole(rules.get(name), text));
  for (const text of ["//", "// a", "//a // b", "////", "//// a", "/////", "//\\", "// /// a"]) assert.deepEqual(kinds(text), ["line_comment"], text);
  for (const text of ["///", "/// a", "///a //// b", "//!", "//! a", "//!/", "///!"]) assert.deepEqual(kinds(text), ["doc_comment"], text);
});

test("the tree-sitter scanner nests comments and ends a raw string at its own number of '#'", { skip: !has("clang") && "clang is not installed" }, () => {
  const work = fs.mkdtempSync(path.join(os.tmpdir(), "sable-scanner-"));
  // As much of tree-sitter's header as the scanner uses, and a lexer over an argument's text.
  fs.mkdirSync(path.join(work, "tree_sitter"));
  fs.writeFileSync(path.join(work, "tree_sitter", "parser.h"), `#include <stdbool.h>
#include <stdint.h>
#include <stddef.h>
typedef struct TSLexer TSLexer;
struct TSLexer {
  int32_t lookahead;
  uint16_t result_symbol;
  void (*advance)(TSLexer *, bool);
  void (*mark_end)(TSLexer *);
  bool (*eof)(const TSLexer *);
};
`);
  const scanner = path.join(editors, "tree-sitter-sable", "src", "scanner.c");
  fs.writeFileSync(path.join(work, "main.c"), `#include ${JSON.stringify(scanner.replaceAll("\\", "/"))}
#include <stdio.h>
#include <string.h>
static const char *text;
static size_t at, end;
static bool marked;
static void forward(TSLexer *l, bool skipped) { (void)skipped; if (text[at]) at++; l->lookahead = (unsigned char)text[at]; }
static void mark(TSLexer *l) { (void)l; marked = true; end = at; }
static bool finished(const TSLexer *l) { (void)l; return text[at] == 0; }
int main(int argc, char **argv) {
  for (int i = 1; i < argc; i++) {
    text = argv[i];
    at = end = 0;
    marked = false;
    TSLexer lexer = { (unsigned char)text[0], 0, forward, mark, finished };
    bool valid[] = { true, true, true, false, false };
    bool found = tree_sitter_sable_external_scanner_scan(NULL, &lexer, valid);
    printf("%d %d\\n", found ? lexer.result_symbol : -1, (int)(marked ? end : at));
  }
  return 0;
}
`);
  const program = path.join(work, process.platform === "win32" ? "scan.exe" : "scan");
  const built = cp.spawnSync("clang", ["-I", work, path.join(work, "main.c"), "-o", program], { encoding: "utf8" });
  assert.equal(built.status, 0, built.stderr);
  const [comment, raw] = [1, 2];
  // Each text, its token and how much of it that is; a directive is none of them.
  const cases = [
    ["/* a /* b */ c */ x", comment, 17],
    ["/* /* */ */", comment, 11],
    ["/**/ x", comment, 4],
    ["/* a /* b */ c", -1],
    ['##"a "# b"## + 1', raw, 12],
    ['#"say "hi""# + 1', raw, 12],
    ['#""# x', raw, 4],
    ['#"""# x', raw, 5],
    ['#"""\na "# b\n"""# x', raw, 16],
    ["#if os(linux)", -1],
    ["#else", -1],
  ];
  const ran = cp.spawnSync(program, cases.map(([text]) => String(text)), { encoding: "utf8" });
  const said = ran.stdout.trim().split(/\r?\n/).map((line) => line.split(" ").map(Number));
  assert.deepEqual(said.map(([token, length], i) => (token < 0 ? [cases[i][0], token] : [cases[i][0], token, length])), cases);
  fs.rmSync(work, { recursive: true });
});

test("the tree-sitter grammar has the syntax added since it was written", () => {
  const { rules, strings } = readTreeSitterGrammar();
  // The words a rule spells, its own and its fields', not those of the rules it names.
  const words = (name) => {
    const found = new Set();
    const walk = (rule) => (rule.type === "STRING" && found.add(rule.value), rule.members.forEach(walk));
    walk(rules.get(name));
    return found;
  };
  for (const rule of ["yield_statement", "async_let_statement", "closure_expression", "closure_header", "shorthand_parameter", "unsafe_expression",
    "field_declaration", "import_item", "composition_type", "attributed_type", "negative_pattern", "or_pattern", "array_pattern", "range_pattern",
    "key_path_expression", "builtin_expression", "region_statement", "labeled_statement", "format_specifier"]) {
    assert.ok(rules.has(rule), `${rule} is a rule`);
  }
  assert.ok(words("for_statement").has("try"), "'for try' goes through a sequence that can fail");
  assert.ok(words("throws_clause").has("rethrows"), "'rethrows(E)'");
  assert.ok(words("cast_expression").has("unchecked"), "'x unchecked as T'");
  assert.ok(words("try_expression").has("catch"), "'try f() catch fallback'");
  assert.ok(words("modifier").has("unsafe"), "'unsafe fn'");
  assert.ok(words("trailing_closure").size === 1 && words("trailing_closure").has(":"), "labeled trailing closures");
  assert.ok(strings.has("=>"));
});

test("the tree-sitter grammar has every keyword of the VS Code grammar", () => {
  const { strings } = readTreeSitterGrammar();
  const reserved = new Set(reservedWords());
  const builtinTypes = new Set(["Int", "UInt", "I8", "I16", "I32", "I64", "I128", "U8", "U16", "U32", "U64", "U128", "F16", "F32", "F64", "Bool", "Char", "String", "Never", "Void"]);
  const missing = grammarWords().filter((w) => !reserved.has(w) && !builtinTypes.has(w) && !strings.has(w));
  assert.deepEqual(missing, []);
});

test("a label of the tree-sitter grammar is a name, whatever keyword it is", () => {
  const { rules } = readTreeSitterGrammar();
  const [name, keyword] = rules.get("_label").members;
  assert.equal(name.name, "identifier");
  assert.ok(keyword.type === "ALIAS" && keyword.named && keyword.value === "identifier", "a keyword is an identifier there");
  const query = fs.readFileSync(path.join(editors, "tree-sitter-sable", "queries", "highlights.scm"), "utf8");
  assert.ok(query.includes("(argument label: (identifier) @label)"), "which has a label's highlighting");
});

test("the highlight queries name only the grammar's nodes, fields and tokens", () => {
  const { strings, fields, named } = readTreeSitterGrammar();
  const query = fs
    .readFileSync(path.join(editors, "tree-sitter-sable", "queries", "highlights.scm"), "utf8")
    .split("\n")
    .filter((l) => !l.trimStart().startsWith(";"))
    .join("\n")
    .replace(/\(#[a-z?!-]+(?:\s+(?:@[\w.]+|"(?:[^"\\]|\\.)*"))*\s*\)/g, "");
  const tokens = [...query.matchAll(/"((?:[^"\\]|\\.)*)"/g)].map((m) => m[1].replace(/\\(.)/g, "$1"));
  const bare = query.replace(/"((?:[^"\\]|\\.)*)"/g, "");
  const nodes = [...bare.matchAll(/\(([a-z_]+)/g)].map((m) => m[1]);
  const usedFields = [...bare.matchAll(/([a-z_]+):/g)].map((m) => m[1]);
  assert.deepEqual(nodes.filter((n) => !named.has(n)), [], "node types");
  assert.deepEqual(usedFields.filter((f) => !fields.has(f)), [], "fields");
  assert.deepEqual(tokens.filter((t) => !strings.has(t)), [], "tokens");
});

test(
  "tree-sitter generates the parser, and the parser reads the corpus",
  { skip: !has("tree-sitter") && "the tree-sitter CLI is not installed, so the grammar is checked as data only" },
  () => {
    const work = fs.mkdtempSync(path.join(os.tmpdir(), "sable-tree-sitter-"));
    fs.cpSync(path.join(editors, "tree-sitter-sable"), work, { recursive: true });
    const generate = cp.spawnSync("tree-sitter", ["generate"], { cwd: work, encoding: "utf8" });
    assert.equal(generate.status, 0, generate.stderr);
    const tokens = cp.spawnSync("tree-sitter", ["test"], { cwd: work, encoding: "utf8" });
    assert.equal(tokens.status, 0, tokens.stdout + tokens.stderr);
    const corpus = path.join(editors, "..", "tests", "corpus");
    const constructs = path.join(__dirname, "constructs.sb");
    const files = fs.readdirSync(corpus).filter((f) => f.endsWith(".sb")).map((f) => path.join(corpus, f));
    for (const file of [...files, constructs]) {
      const parse = cp.spawnSync("tree-sitter", ["parse", "--quiet", file], { cwd: work, encoding: "utf8" });
      assert.equal(parse.status, 0, `${file}: ${parse.stdout}${parse.stderr}`);
    }

    const query = cp.spawnSync("tree-sitter", ["query", path.join("queries", "highlights.scm"), constructs], { cwd: work, encoding: "utf8" });
    assert.equal(query.status, 0, query.stderr);
    for (const [capture, text] of [["comment", "/* outer /* inner */ http://x */"], ["string.special", "08x"], ["type", "Reflection"], ["string", '#"a "quoted" \\n"#']]) {
      assert.ok(query.stdout.split("\n").some((l) => l.includes(` ${capture}, `) && l.includes(`text: \`${text}\``)), `${text} is a ${capture}`);
    }

    const label = path.join(work, "label.sb");
    fs.writeFileSync(label, "let a = f(get: 1)\n");
    const captures = cp.spawnSync("tree-sitter", ["query", path.join("queries", "highlights.scm"), label], { cwd: work, encoding: "utf8" });
    assert.match(captures.stdout, / label, .*text: `get`/);
    assert.doesNotMatch(captures.stdout, / keyword\.modifier, .*text: `get`/);
  },
);

test("Vim ends an interpolation at the end of its line", { skip: !has("vim") && "vim is not installed" }, () => {
  const storage = "sableStorage";
  for (const line of ['print("a \\(foo(', 'print("a \\(foo((1)', 'print("a \\(foo', 'print("a \\(', 'print("\\(f("b', 'print(#"a']) {
    assert.deepEqual(vimGroups(`${line}\nlet a = 1\n`, "let"), ["-", storage], line);
  }
  assert.deepEqual(vimGroups('let t = """\n    \\(foo(\n    let\n    """\nlet a = 1\n', "let"), [storage, "-", "sableString", "-", storage]);
  assert.deepEqual(vimGroups('let t = "\\(f("""\n    let\n    """)) let"\nlet a = 1\n', "let"), [storage, "sableString", "sableString", storage]);
});

test("Vim ends a multi-line string at a delimiter that is the first text on its line", { skip: !has("vim") && "vim is not installed" }, () => {
  const storage = "sableStorage";
  assert.deepEqual(vimGroups('let t = """\n    say """ let\n    """\nlet a = 1\n', "let"), [storage, "sableString", "-", storage]);
  assert.deepEqual(vimGroups('let t = #"""\n    say """# let\n    """#\nlet a = 1\n', "let"), [storage, "sableRawString", "-", storage]);
  assert.deepEqual(vimGroups('q = #"""# + let\nq = #"""text"""# + let\n', "let"), [storage, storage]);
});

test("Vim indents what follows a multi-line string with quotes in the middle of a line, and a raw string of a quote", { skip: !has("vim") && "vim is not installed" }, () => {
  const text = 'fn f() {\n    let t = """\n        say """ { twice\n        """\n    let q = #"""#\n    let b = #"""\n        say """# {\n        """#\n    g()\n}\n';
  const lines = vim(`
execute 'edit' ${vimPath(sableFile(text.replace("    let b", "let b").replace("    g()", "g()")))}
normal! gg=G
let s:r = getline(1, '$')
`);
  assert.equal(lines.join("\n") + "\n", text);
});

test("Vim highlights a name with letters outside ASCII whole", { skip: !has("vim") && "vim is not installed" }, () => {
  const text = `fn größer() { }
struct Größe { }
extension Demo.Größe { }
let x: Größe = 1
f(größe: 1)
x.größe
@größe
let ifü = 1
if x { }
`;
  const groups = ["sableFunction", "sableTypeDecl", "sableTypeDecl", "sableType", "sableLabelName", "sableMember", "sableAttribute"];
  assert.deepEqual(vimGroups(text, "e\\>\\|er\\>").slice(0, 7), groups, "their last letters");
  assert.deepEqual(vimGroups(text, "[Gg]rö").slice(0, 7), groups);
  assert.deepEqual(vimGroups(text, "if").slice(7), ["", "sableConditional"]);
});

test("Vim highlights what begins with a '#' in an expression", { skip: !has("vim") && "vim is not installed" }, () => {
  assert.deepEqual(vimGroups('let f = #file\nif #available(macos: "14", *) { }\n#if DEBUG\n', "file\\|available\\|if"), ["sableBuiltin", "sableConditional", "sableDirective"]);
  assert.equal(vimGroups("if #available(a) { }\n", "available")[0], "sableBuiltin");
});

test("Vim highlights a number whose prefix is a capital letter", { skip: !has("vim") && "vim is not installed" }, () => {
  assert.deepEqual(vimGroups("0XFE\n0X1.8P3\n0B11\n0O17\n", ".$"), ["sableNumber", "sableNumber", "sableNumber", "sableNumber"]);
});

test("Vim highlights the three forms of documentation, and a line of slashes as a comment", { skip: !has("vim") && "vim is not installed" }, () => {
  const text = "/// let\n//! let\n////// let\n/** let `a`\n  * - Returns: let\n  /* let */ let\n*/ let\n/**/ let\n// let\n";
  const doc = "sableDocComment";
  assert.deepEqual(vimGroups(text, "let"), [doc, doc, "sableComment", doc, doc, "sableBlockComment", "sableStorage", "sableStorage", "sableComment"]);
  assert.equal(vimGroups(text, "`a`")[3], "sableDocCode");
  assert.equal(vimGroups(text, "Returns")[4], "sableDocKeyword");
  assert.equal(vimGroups(text, "let$")[5], doc);
});

test("Vim ends an interpolation at the ')' of its own", { skip: !has("vim") && "vim is not installed" }, () => {
  const text = `let i = "\\(max(max(1, 2), 3)) let"
let s = "\\(f(g(1), "two")) let"
let l = "\\(f(of: g(get: 1), at: (2))) let"
let n = "\\(f("\\(g(1)) two", 2)) let"
let a = "\\((1)) let \\(f()) let"
`;
  assert.deepEqual(vimGroups(text, "let\"$"), Array(5).fill("sableString"));
  assert.deepEqual(vimGroups(text, "two"), ["-", "sableString", "-", "sableString", "-"]);
  assert.deepEqual(vimGroups(text, ") let"), Array(5).fill("sableInterpolationDelimiter"));
  assert.equal(vimGroups(text, "get:")[2], "sableLabelName");
  assert.equal(vimGroups(text, "at:")[2], "sableLabelName");
});

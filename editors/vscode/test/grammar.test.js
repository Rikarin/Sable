// @ts-check
// The grammar, run by the same TextMate engine VS Code runs: each line of
// a sample is tokenized, and what a token's scopes should include is checked.
// Then every .sb file in the repository is tokenized, to show that none
// throws the engine off (an unclosed string swallowing the rest of a file).
"use strict";

const fs = require("fs");
const path = require("path");
const assert = require("assert");
const textmate = require("vscode-textmate");
const oniguruma = require("vscode-oniguruma");

const root = path.join(__dirname, "..");

/**
 * As much of Markdown as holds a block of code: quotes, lists and text. Its
 * rules are those of VS Code's own grammar, whose scopes these are.
 */
const MARKDOWN = {
  scopeName: "text.html.markdown",
  patterns: [{ include: "#block" }],
  repository: {
    block: { patterns: [{ include: "#quote" }, { include: "#list" }, { include: "#paragraph" }] },
    quote: { name: "markup.quote.markdown", begin: "(^|\\G)[ ]{0,3}(>) ?", while: "(^|\\G)\\s*(>) ?", patterns: [{ include: "#block" }] },
    list: { name: "markup.list.unnumbered.markdown", begin: "(^|\\G)([ ]{0,3})([*+-])([ \\t])", while: "((^|\\G)([ ]{2,4}|\\t))|(^[ \\t]*$)", patterns: [{ include: "#block" }] },
    paragraph: { name: "meta.paragraph.markdown", match: "(?:^|\\G)[ ]{0,3}(?=[^ \\t\\n`~]).*$" },
  },
};

async function load() {
  const wasm = fs.readFileSync(require.resolve("vscode-oniguruma/release/onig.wasm")).buffer;
  await oniguruma.loadWASM(wasm);
  const registry = new textmate.Registry({
    onigLib: Promise.resolve({
      createOnigScanner: (sources) => new oniguruma.OnigScanner(sources),
      createOnigString: (text) => new oniguruma.OnigString(text),
    }),
    getInjections: (/** @type {string} */ scope) => (scope === MARKDOWN.scopeName ? ["markdown.sable.codeblock"] : undefined),
    loadGrammar: async (scope) => {
      if (scope === MARKDOWN.scopeName) {
        return textmate.parseRawGrammar(JSON.stringify(MARKDOWN), "markdown.json");
      }

      const file = { "source.sable": "sable.tmLanguage.json", "markdown.sable.codeblock": "sable.markdown.tmLanguage.json" }[scope];
      if (!file) {
        return null;
      }

      const full = path.join(root, "syntaxes", file);
      return textmate.parseRawGrammar(fs.readFileSync(full, "utf8"), full);
    },
  });

  const grammar = await registry.loadGrammar("source.sable");
  const markdown = await registry.loadGrammar(MARKDOWN.scopeName);
  assert.ok(grammar && markdown, "the grammars load");
  return { grammar, markdown };
}

/**
 * The tokens of some lines, each as its text and scopes.
 * @param {import("vscode-textmate").IGrammar} grammar
 * @param {string} text
 */
function tokenize(grammar, text) {
  let stack = textmate.INITIAL;
  /** @type {{ text: string, scopes: string[], line: number }[]} */
  const tokens = [];
  text.split("\n").forEach((line, number) => {
    const result = grammar.tokenizeLine(line, stack);
    for (const token of result.tokens) {
      tokens.push({ text: line.slice(token.startIndex, token.endIndex), scopes: token.scopes, line: number });
    }

    stack = result.ruleStack;
  });

  return { tokens, stack };
}

const LABEL = "variable.parameter.label.sable";

/**
 * A line of source, a token's text, and a scope the token must have: undefined for none but the language's.
 * @type {[line: string, text: string, scope: string | undefined][]}
 */
const EXPECTATIONS = [
  ["module Examples.Service", "module", "keyword.other.import.sable"],
  ["module Examples.Service", "Examples.Service", "entity.name.namespace.sable"],
  ["import Sable.IO", "Sable.IO", "entity.name.namespace.sable"],
  ["/// The sum of `x` and `y`.", "`x`", "markup.inline.raw.sable"],
  ["/// The sum of `x` and `y`.", " The sum of ", "comment.line.documentation.sable"],
  ["// a comment", "// a comment", "comment.line.double-slash.sable"],
  ["/* outer /* inner */ still */ let", " still ", "comment.block.sable"],
  ["/* outer /* inner */ still */ let", "let", "storage.type.sable"],
  ["public fn area(_ s: Shape) -> F64 {", "public", "storage.modifier.sable"],
  ["public fn area(_ s: Shape) -> F64 {", "fn", "storage.type.function.sable"],
  ["public fn area(_ s: Shape) -> F64 {", "area", "entity.name.function.sable"],
  ["public fn area(_ s: Shape) -> F64 {", "Shape", "entity.name.type.sable"],
  ["public fn area(_ s: Shape) -> F64 {", "F64", "support.type.builtin.sable"],
  ["public fn area(_ s: Shape) -> F64 {", "->", "keyword.operator.arrow.sable"],
  ["public actor Cache<Key: Hashable> {", "Cache", "entity.name.type.sable"],
  ["public union ServiceError {", "ServiceError", "entity.name.type.sable"],
  ["extension ServiceError: From<HttpError> {", "ServiceError", "entity.name.type.sable"],
  ["    let total = work(n)", "total", "variable.other.declaration.sable"],
  ["    let total = work(n)", "work", "entity.name.function.call.sable"],
  ["    var x = 0x1F_FF", "0x1F_FF", "constant.numeric.hex.sable"],
  ["    let r = 2.5e-3", "2.5e-3", "constant.numeric.decimal.sable"],
  ["guard let entry = entries[key] else { return none }", "guard", "keyword.control.conditional.sable"],
  ["guard let entry = entries[key] else { return none }", "return", "keyword.control.flow.sable"],
  ["guard let entry = entries[key] else { return none }", "none", "constant.language.none.sable"],
  ["for i in 0..<count {", "..<", "keyword.operator.range.sable"],
  ["for i in 0..<count {", "for", "keyword.control.loop.sable"],
  ["let tail = xs[1..<^1]", "^", "keyword.operator.from-end.sable"],
  ["let last = xs[^1]", "^", "keyword.operator.from-end.sable"],
  ["let bits = a ^ b", "^", "keyword.operator.bitwise.sable"],
  ["let v = try? load()", "try?", "keyword.control.flow.sable"],
  ["if x is Circle && y != 0 {", "is", "keyword.operator.type.sable"],
  ["if x is Circle && y != 0 {", "&&", "keyword.operator.logical.sable"],
  ["if x is Circle && y != 0 {", "!=", "keyword.operator.comparison.sable"],
  ["@derive(Serializable, Equatable)", "derive", "entity.other.attribute-name.sable"],
  ["@test", "test", "entity.other.attribute-name.sable"],
  ["let s = \"a \\(name.count + 1) b\\n\"", "name", "meta.embedded.interpolation.sable"],
  ["let s = \"a \\(name.count + 1) b\\n\"", "\\n", "constant.character.escape.sable"],
  ["let s = \"a \\(name.count + 1) b\\n\"", " b", "string.quoted.double.sable"],
  ["let s = \"call \\(f(g(1))) done\"", " done", "string.quoted.double.sable"],
  ["let raw = #\"no \\(escape)\"# + x", "no \\(escape)", "string.quoted.double.raw.sable"],
  ["let raw = #\"no \\(escape)\"# + x", "+", "keyword.operator.arithmetic.sable"],
  ["let c = '\\n'", "\\n", "string.quoted.single.sable"],
  ["let c = '\\n'", "\\n", "constant.character.escape.sable"],
  ["#if feature(extra) && !DEBUG", "#if", "keyword.control.directive.conditional.sable"],
  ["#if feature(extra) && !DEBUG", "feature", "support.function.directive.sable"],
  ["#endif", "#endif", "keyword.control.directive.conditional.sable"],
  ["    get => value", "get", "storage.type.accessor.sable"],
  ["    public fn get(_ key: Key) -> Value? {", "get", "entity.name.function.sable"],
  ["let self = Self.make(super.x)", "Self", "variable.language.sable"],
  ["fn yield() {}", "yield", "entity.name.function.sable"],
  ["let trait = 1", "trait", "variable.other.declaration.sable"],
  ["impl Foo {}", "impl", "invalid.illegal.reserved.sable"],
  // A keyword is a name as a label, after a '.' and in backticks; a label has one scope, a keyword or not.
  ["stride(from: 0, in: 3, for: x, as: y)", "from", LABEL],
  ["stride(from: 0, in: 3, for: x, as: y)", "in", LABEL],
  ["stride(from: 0, in: 3, for: x, as: y)", "for", LABEL],
  ["stride(from: 0, in: 3, for: x, as: y)", "as", LABEL],
  ["fn first(where test: Test, _ n: Int, to end: Int)", "where", LABEL],
  ["fn first(where test: Test, _ n: Int, to end: Int)", "to", LABEL],
  ["fn both<K: Hash, V: Hash>()", "V", "entity.name.type.sable"],
  ["    in: 3,", "in", undefined],
  ["let v = cache.get(key)", "get", "entity.name.function.call.sable"],
  ["let v = cache.get(key)", ".", "punctuation.accessor.sable"],
  ["print(x.default, `class`, prefix + 1)", "default", undefined],
  ["print(x.default, `class`, prefix + 1)", "`class`", "variable.other.quoted.sable"],
  ["let y = x?.in", "in", undefined],
  // And is a keyword where it is one.
  ["for x in xs {", "in", "keyword.control.loop.sable"],
  ["for x in 0...in", "in", "keyword.control.loop.sable"],
  ["    case .a: f()", "case", "keyword.control.conditional.sable"],
  ["    case .a: f()", "a", undefined],
  ["    default: f()", "default", "keyword.control.conditional.sable"],
  ["if let a: Int = b, let c: Int = d {", "let", "storage.type.sable"],
  ["let a = [1: x, 2: self]", "self", "variable.language.sable"],
  ["let a = [true: 1, false: 2]", "false", "constant.language.boolean.sable"],
  ["let s = Shape.none", "none", "constant.language.none.sable"],
  ["let s = Shape.init(1)", "init", "storage.type.sable"],
  ["    set(value) { x = value }", "set", "storage.type.accessor.sable"],
  ["    set { x = newValue }", "set", "storage.type.accessor.sable"],
  ["    let s = \"\\(x:08x)\"", "x", "meta.embedded.interpolation.sable"],
  ["/// - parameter a: the first", " - parameter", "keyword.other.documentation.sable"],
  ["/// - Returns: the sum", " - Returns", "keyword.other.documentation.sable"],
  ["#warning(\"late\")", "#warning", "keyword.control.directive.diagnostic.sable"],
  ["#warning(\"late\")", "late", "string.quoted.double.sable"],
  ["let n = macro", "macro", undefined],
  ["typealias Pair = (Int, Int)", "typealias", "invalid.illegal.reserved.sable"],
  // A hexadecimal float has its exponent, and is one number.
  ["let a = 0x1.8p3 + 0x1p-1075", "0x1.8p3", "constant.numeric.hex.sable"],
  ["let a = 0x1.8p3 + 0x1p-1075", "0x1p-1075", "constant.numeric.hex.sable"],
  ["let a = 0xFF.byteSwapped + 0XfeP0", "0xFF", "constant.numeric.hex.sable"],
  ["let a = 0xFF.byteSwapped + 0XfeP0", "0XfeP0", "constant.numeric.hex.sable"],
  ["let a = 0B10 + 0O17", "0B10", "constant.numeric.binary.sable"],
  ["let a = 0B10 + 0O17", "0O17", "constant.numeric.octal.sable"],
  ...["&+=", "&-=", "&*=", "??=", "+=", "<<=", ">>=", "&=", "^="].map((op) => /** @type {[string, string, string]} */ ([`a ${op} 2`, op, "keyword.operator.assignment.compound.sable"])),
  ["let v = a ?? b &+ c", "??", "keyword.operator.optional.sable"],
  ["let v = a ?? b &+ c", "&+", "keyword.operator.arithmetic.sable"],
  // Directives and what begins with a '#' in an expression.
  ["#if DEBUG && os(linux) // only here", "// only here", "comment.line.double-slash.sable"],
  ["#if DEBUG && os(linux) // only here", "os", "support.function.directive.sable"],
  ["#if DEBUG && os(linux) // only here", "linux", "entity.name.function.preprocessor.sable"],
  ["#elseif DEBUG /* here */ || A", " here ", "comment.block.sable"],
  ["#elseif DEBUG /* here */ || A", "A", "entity.name.function.preprocessor.sable"],
  ["#if target(x)", "target", "entity.name.function.preprocessor.sable"],
  ["#endif // DEBUG", "// DEBUG", "comment.line.double-slash.sable"],
  ["#error(\"no\") // yet", "#error", "keyword.control.directive.diagnostic.sable"],
  ["#error(\"no\") // yet", "// yet", "comment.line.double-slash.sable"],
  ...["#file", "#line", "#column", "#function", "#module", "#expression"].map((name) => /** @type {[string, string, string]} */ ([`let f = g(${name})`, name, "keyword.other.builtin.sable"])),
  ["if #available(macos: \"14\", *) { }", "#available", "keyword.other.builtin.sable"],
  ["let t = #embed(\"a.txt\")", "#embed", "keyword.other.builtin.sable"],
  // A name has the letters of any script, and combining marks.
  ["let größe = 1", "größe", "variable.other.declaration.sable"],
  ["fn größer(_ für: Int, von über: Int) -> Größe { }", "größer", "entity.name.function.sable"],
  ["fn größer(_ für: Int, von über: Int) -> Größe { }", "Größe", "entity.name.type.sable"],
  ["struct Größe { }", "Größe", "entity.name.type.sable"],
  ["extension Demo.Größe { }", "Demo.Größe", "entity.name.type.sable"],
  ["let x = übel(übrig: 1, größer: 2)", "übel", "entity.name.function.call.sable"],
  ["let x = übel(übrig: 1, größer: 2)", "übrig", LABEL],
  ["let x = Ärger.ändern()", "Ärger", "entity.name.type.sable"],
  ["let x = Ärger.ändern()", "ändern", "entity.name.function.call.sable"],
  ["import Demo.Übung", "Demo.Übung", "entity.name.namespace.sable"],
  ["@prüfen", "prüfen", "entity.other.attribute-name.sable"],
  ["let 名前 = 1", "名前", "variable.other.declaration.sable"],
  ["let cafe\u0301 = 1", "cafe\u0301", "variable.other.declaration.sable"],
  ["let x = ifü + üif", "ifü", undefined],
];

/**
 * Lines of source, and what is looked for in them: the line it is on, its
 * text and its scope as above, and one it must not have.
 * @type {[lines: string, checks: [line: number, text: string, scope: string | undefined, not?: string][]][]}
 */
const TEXTS = [
  // What is not finished on its line ends there: a hole, a parenthesis in one, a raw string.
  ['print("a \\(foo(\nlet next = 1', [[1, "let", "storage.type.sable", "string.quoted.double.sable"]]],
  ['print("a \\(foo\nlet next = 1', [[1, "let", "storage.type.sable", "string.quoted.double.sable"]]],
  ['let s = #"abc\nlet next = 1', [[0, "abc", "string.quoted.double.raw.sable"], [1, "let", "storage.type.sable", "string.quoted.double.raw.sable"]]],
  ['let t = """\n    a \\(foo(\n    let\n    """\nlet next = 1', [[2, "    let", "string.quoted.triple.sable", "meta.embedded.interpolation.sable"], [4, "let", "storage.type.sable"]]],
  ['let s = "\\(a /* b\nlet next = 1', [[0, " b", "comment.block.sable"], [1, "let", "storage.type.sable", "comment.block.sable"]]],
  // A '//' in a hole is no comment.
  ['let s = "\\(d:dd//MM) x"\nlet next = 1', [[0, "//", "invalid.illegal.comment.sable"], [0, " x", "string.quoted.double.sable", "meta.embedded.interpolation.sable"], [1, "let", "storage.type.sable"]]],
  // A multi-line string in a hole has more lines.
  ['let s = "\\(f("""\n    let\n    """)) x"\nlet next = 1', [[1, "    let", "string.quoted.triple.sable"], [2, " x", "string.quoted.double.sable", "meta.embedded.interpolation.sable"], [3, "let", "storage.type.sable", "string.quoted.double.sable"]]],
  // A multi-line string ends at a delimiter that is the first text on its line.
  ['let t = """\n    say """ twice\n    """\nlet next = 1', [[1, '    say """ twice', "string.quoted.triple.sable"], [2, '"""', "punctuation.definition.string.end.sable"], [3, "let", "storage.type.sable"]]],
  ['let t = #"""\n    say """# twice\n    """#\nlet next = 1', [[1, '    say """# twice', "string.quoted.triple.raw.sable"], [2, '"""#', "punctuation.definition.string.end.sable"], [3, "let", "storage.type.sable"]]],
  ['let t = """\n    \\(a) """\n"""\nlet next = 1', [[1, ' """', "string.quoted.triple.sable"], [3, "let", "storage.type.sable"]]],
  ['let t = #"""text"""# + a\nlet next = 1', [[0, "+", "keyword.operator.arithmetic.sable"], [1, "let", "storage.type.sable"]]],
  ['let t = "\\(f("""text"""))"\nlet next = 1', [[0, "text", "string.quoted.triple.sable"], [1, "let", "storage.type.sable"]]],
  ['let q = #"""# + ##"a"#"##\nlet next = 1', [[0, "+", "keyword.operator.arithmetic.sable"], [0, 'a"#', "string.quoted.double.raw.sable"], [1, "let", "storage.type.sable"]]],
  // A backslash joins two lines of a multi-line string, and is an error in one of a line.
  ['let t = """\n    one \\\n    two \\q\n    """\nlet next = 1', [[1, "\\", "constant.character.escape.sable", "invalid.illegal.escape.sable"], [2, "\\q", "invalid.illegal.escape.sable"], [4, "let", "storage.type.sable"]]],
  ['let t = "one \\\nlet next = 1', [[0, "\\", "invalid.illegal.escape.sable"], [1, "let", "storage.type.sable", "string.quoted.double.sable"]]],
  // Documentation has three forms, and a line of slashes is none.
  ["/** Doc `x`.\n * - Returns: y /* in */ z\n */\nlet next = 1", [[0, "`x`", "markup.inline.raw.sable"], [0, "`x`", "comment.block.documentation.sable"], [1, " * - Returns", "keyword.other.documentation.sable"], [1, " z", "comment.block.documentation.sable"], [3, "let", "storage.type.sable", "comment.block.documentation.sable"]]],
  ["/**/ let a = 1", [[0, "*/", "comment.block.sable", "comment.block.documentation.sable"], [0, "let", "storage.type.sable"]]],
  ["//! About `x`.\n//////\nlet next = 1", [[0, "`x`", "comment.line.documentation.sable"], [1, "//////", "comment.line.double-slash.sable", "comment.line.documentation.sable"], [2, "let", "storage.type.sable"]]],
  // The example in it is code, and what follows is not in it.
  [
    '/// Adds.\n///\n/// ```sable\n/// #if DEBUG // so\n/// let t = """\n///     a """ b\n///     """\n/// print(t)\n/// #endif\n/// ```\n/// Then `x`.\nlet next = 1',
    [
      [2, " ```sable", "comment.line.documentation.sable"],
      [3, "///", "comment.line.documentation.sable"],
      [3, "#if", "keyword.control.directive.conditional.sable", "comment.line.documentation.sable"],
      [4, "let", "storage.type.sable", "comment.line.documentation.sable"],
      [5, "///", "comment.line.documentation.sable", "string.quoted.triple.sable"],
      [6, '"""', "punctuation.definition.string.end.sable"],
      [7, "print", "entity.name.function.call.sable", "comment.line.documentation.sable"],
      [9, " ```", "comment.line.documentation.sable", "meta.embedded.block.sable"],
      [10, "`x`", "markup.inline.raw.sable", "meta.embedded.block.sable"],
      [11, "let", "storage.type.sable", "meta.embedded.block.sable"],
    ],
  ],
  ["    /// ```sable skip(if: a, \"b\")\n    /// f() /* never closed\n    fn next() { }", [[1, "f", "entity.name.function.call.sable"], [2, "fn", "storage.type.function.sable", "comment.block.sable"]]],
  ['/// ```sable\n/// let t = """\n/// ```\nlet next = 1', [[2, " ```", "comment.line.documentation.sable", "string.quoted.triple.sable"], [3, "let", "storage.type.sable", "string.quoted.triple.sable"]]],
  ["/// ```text\n/// let a\n/// ```\nlet next = 1", [[1, " let a", "comment.line.documentation.sable"], [3, "let", "storage.type.sable"]]],
];

const TEXT = "meta.paragraph.markdown";
const FENCED = "meta.embedded.block.sable";

/** Sable in Markdown, as TEXTS has it: a block is code to its closing fence, and no further. @type {typeof TEXTS} */
const MARKDOWN_TEXTS = [
  ["A let.\n\n```sable\nlet a = 1\n```\n\nThe let.", [[0, "A let.", TEXT], [2, "sable", "fenced_code.block.language.markdown"], [3, "let", "storage.type.sable"], [3, "let", FENCED], [4, "```", "punctuation.definition.markdown", FENCED], [6, "The let.", TEXT, FENCED]]],
  ["- one\n\n  ```sable\n  let a = 1\n  ```\n\n  The let.", [[3, "let", "storage.type.sable"], [6, "The let.", TEXT, FENCED]]],
  ['> ```sable\n> #if DEBUG\n> let a = """\n>     text\n>     """\n> let b = 1\n> ```\n> The let.', [[1, "#if", "keyword.control.directive.conditional.sable"], [2, "let", "storage.type.sable"], [3, "    text", "string.quoted.triple.sable"], [5, "let", "storage.type.sable"], [7, "The let.", TEXT, FENCED]]],
  ["~~~~sb\nlet a = 1\n~~~~\nThe let.", [[1, "let", "storage.type.sable"], [3, "The let.", TEXT, FENCED]]],
  ["```sable ignore\nlet a = 1\n```\nThe let.", [[0, " ignore", "fenced_code.block.language.attributes.markdown"], [1, "let", "storage.type.sable"], [3, "The let.", TEXT, FENCED]]],
  ["```sable\n/* let\n```\nThe let.", [[1, " let", "comment.block.sable"], [3, "The let.", TEXT, "comment.block.sable"]]],
  ['```sable\nlet a = """\n    let\n```\nThe let.', [[2, "    let", "string.quoted.triple.sable"], [4, "The let.", TEXT, "string.quoted.triple.sable"]]],
  ["```swift\nlet a = 1\n```", [[1, "let a = 1", TEXT]]],
];

async function main() {
  const { grammar, markdown } = await load();
  let failures = 0;
  const fail = (/** @type {string[]} */ ...lines) => {
    failures++;
    console.error(lines.join("\n"));
  };

  for (const [line, text, scope] of EXPECTATIONS) {
    const { tokens } = tokenize(grammar, line);
    // A name without a scope of its own is one token with the space beside it.
    const token = tokens.find((t) => (scope ? t.text : t.text.trim()) === text);
    if (!token || !(scope ? token.scopes.includes(scope) : token.scopes.length === 1)) {
      fail(
        `FAIL  ${JSON.stringify(line)}\n      ${JSON.stringify(text)} should be ${scope ?? "without a scope"}; it is ${token ? token.scopes.join(" ") : "not a token"}`,
        `      tokens: ${tokens.map((t) => JSON.stringify(t.text)).join(" ")}`,
      );
    }
  }

  const texts = [...TEXTS.map((text) => ({ of: grammar, text })), ...MARKDOWN_TEXTS.map((text) => ({ of: markdown, text }))];
  for (const { of, text: [lines, checks] } of texts) {
    const { tokens } = tokenize(of, lines);
    for (const [line, text, scope, not] of checks) {
      const token = tokens.find((t) => t.line === line && (scope ? t.text : t.text.trim()) === text);
      if (!token || !(scope ? token.scopes.includes(scope) : token.scopes.length === 1) || (not && token.scopes.includes(not))) {
        fail(
          `FAIL  ${JSON.stringify(lines)}\n      ${JSON.stringify(text)} on line ${line + 1} should be ${scope ?? "without a scope"}${not ? `, not ${not}` : ""}; it is ${token ? token.scopes.join(" ") : "not a token"}`,
          `      tokens: ${tokens.filter((t) => t.line === line).map((t) => JSON.stringify(t.text)).join(" ")}`,
        );
      }
    }
  }

  // A multi-line string closes, and what follows is code again.
  {
    const { tokens } = tokenize(grammar, 'let page = """\n    <p>\\(title)</p>\n    """\nlet after = 1');
    const after = tokens.find((t) => t.text === "after");
    if (!after?.scopes.includes("variable.other.declaration.sable")) {
      fail("FAIL  a multi-line string swallows what follows it");
    }
  }

  // Every source file in the repository ends where it began: at the top
  // level. Test inputs (negative, corpus, fuzz, tests/compiler) may not.
  const repository = path.join(root, "..", "..");
  let files = 0;
  for (const file of walk(repository)) {
    const { stack } = tokenize(grammar, fs.readFileSync(file, "utf8"));
    files++;
    if (stack.depth > 1 && !/negative|corpus|fuzz|tests[\\/]compiler[\\/]/.test(file)) {
      fail(`FAIL  ${path.relative(repository, file)} ends inside a construct (depth ${stack.depth})`);
    }
  }

  console.log(`${EXPECTATIONS.length + TEXTS.length + MARKDOWN_TEXTS.length + 1} expectations, ${files} files tokenized, ${failures} failures`);
  process.exitCode = failures === 0 ? 0 : 1;
}

/**
 * @param {string} directory
 * @returns {Generator<string>}
 */
function* walk(directory) {
  for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
    if (entry.name.startsWith(".") || ["node_modules", "bin", "obj", "target"].includes(entry.name)) {
      continue;
    }

    const full = path.join(directory, entry.name);
    if (entry.isDirectory()) {
      yield* walk(full);
    } else if (entry.name.endsWith(".sb")) {
      yield full;
    }
  }
}

main().catch((error) => {
  console.error(error);
  process.exitCode = 1;
});

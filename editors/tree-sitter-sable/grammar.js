/**
 * @file A tree-sitter grammar for Sable, written by hand from spec/SYNTAX.md
 * and spec/grammar.ebnf.
 *
 * It is for highlighting, folding and selection in editors that read
 * tree-sitter (Helix, Zed, Neovim), not for compiling: the compiler's own
 * parser is the reference. Where the language needs more than a grammar to
 * decide (generic `<` against a comparison, a trailing closure against a
 * block), this one takes the reading an editor most often needs, and
 * error recovery covers the rest.
 *
 * Statements end at a newline or a `;`. Where a newline ends one is
 * src/scanner.c's to say, with the tokens no regular expression has: nested
 * comments, raw strings and the text of strings of several lines.
 *
 * What it leaves out, and reads with an error or as something else:
 * - an `#if` whose branches are not whole statements, members or cases: the
 *   directives are passed over as comments are, and every branch is read;
 * - a comparison written without spaces, `a<b`, before a `>`;
 * - `return` before a line that begins with an operator or a `.`, which goes
 *   on with it here.
 */

/* eslint-disable no-undef */

const PREC = {
  assign: 1,
  try: 2,
  ternary: 3,
  coalesce: 4,
  or: 5,
  and: 6,
  bitor: 7,
  bitxor: 8,
  bitand: 9,
  equality: 10,
  compare: 11,
  range: 12,
  shift: 13,
  add: 14,
  multiply: 15,
  prefix: 16,
  postfix: 17,
  type: 18,
};

/** One or more, a ',' between them; and with a ',' after the last allowed. */
const listOf = (rule) => seq(rule, repeat(seq(",", rule)));
const commaSep1 = (rule) => seq(listOf(rule), optional(","));
const commaSep = (rule) => optional(commaSep1(rule));

/** What is written against the token before it, and binds to it. */
const touching = (text) => alias(token.immediate(text), text);

module.exports = grammar({
  name: "sable",

  word: ($) => $.identifier,

  externals: ($) => [$._newline, $.block_comment, $.raw_string_literal, $.multiline_string_content, $._error_sentinel],

  extras: ($) => [/\s/, $.line_comment, $.block_comment, $.doc_comment, $.directive],

  supertypes: ($) => [$._declaration, $._statement, $._expression, $._type, $._pattern],

  conflicts: ($) => [
    [$.modifier, $._soft_keyword],
    [$.comptime_block, $._soft_keyword],
    [$.accessor, $._soft_keyword],
    [$.modifier, $.async_let_statement],
    [$.qualified_name],
    [$._expression, $.capture],
    [$._expression, $.closure_parameter],
    [$._expression, $.closure_signature],
    [$._expression, $.closure_parameter, $._type_name],
    [$._expression, $._type_name],
    [$._expression, $._type],
    [$._expression, $._self_type],
    [$._type, $._self_type],
    [$._type_name, $._pattern],
    [$._type_name, $.case_pattern],
    [$.tuple_element, $.closure_parameter],
    [$._label, $.closure_parameter],
    [$._label, $.closure_parameter, $.tuple_type_element],
    [$.key_path_expression, $._type_name],
    [$.parenthesized_type, $._type],
    [$.modifier, $.const_declaration],
    [$._type, $.function_type],
    [$.closure_parameters, $.closure_signature],
    [$.closure_parameter, $.tuple_type_element],
    [$.closure_signature, $.tuple_type],
    [$.tuple_expression, $.closure_signature],
    [$.tuple_expression, $.tuple_type],
    [$.argument, $.function_reference],
    [$._expression, $._called],
    [$.call_expression],
  ],

  rules: {
    source_file: ($) => seq(optional($.shebang), optional($._items)),

    shebang: (_) => token(seq("#!", /.*/)),

    // Statements, declarations and imports, each ended by a newline or a ';'.
    _items: ($) => choice(repeat1(";"), seq(repeat(";"), $._item, repeat(seq($._end, $._item)), optional($._end))),
    _item: ($) => choice($.module_declaration, $.import_declaration, $._declaration, $._statement),
    _end: ($) => choice($._newline, repeat1(";")),

    // ---- Comments and directives ------------------------------------------

    line_comment: (_) => token(prec(-1, seq("//", /[^\n]*/))),
    doc_comment: (_) => token(choice(seq("///", /[^\n]*/), seq("//!", /[^\n]*/))),

    directive: ($) =>
      choice(
        seq(field("keyword", alias(/#(if|elseif|error|warning)/, $.directive_keyword)), field("condition", alias(token.immediate(/[^\n]+/), $.directive_text))),
        field("keyword", alias(/#(else|endif)/, $.directive_keyword)),
      ),

    // ---- Modules -----------------------------------------------------------

    module_declaration: ($) => seq(optional($._prefix), "module", field("name", $.qualified_name)),

    import_declaration: ($) =>
      seq(
        optional($._prefix),
        "import",
        field("name", $.qualified_name),
        optional(choice(seq("as", field("alias", $.identifier)), seq(".", "{", commaSep(choice($.import_item, "*")), "}"))),
      ),
    import_item: ($) => seq(field("name", $.identifier), optional(seq("as", field("alias", $.identifier)))),

    qualified_name: ($) => seq($.identifier, repeat(seq(".", $.identifier))),

    // ---- Declarations ------------------------------------------------------

    _declaration: ($) =>
      choice(
        $.function_declaration,
        $.struct_declaration,
        $.class_declaration,
        $.actor_declaration,
        $.protocol_declaration,
        $.union_declaration,
        $.enum_declaration,
        $.extension_declaration,
        $.alias_declaration,
        $.property_declaration,
        $.const_declaration,
        $.init_declaration,
        $.deinit_declaration,
        $.subscript_declaration,
        $.operator_declaration,
        $.associatedtype_declaration,
      ),

    // Its arguments touch its name: '@Sendable (Int) -> Int' is a function type's.
    attribute: ($) => seq("@", field("name", $.qualified_name), optional(alias($._attribute_arguments, $.argument_list))),
    _attribute_arguments: ($) => seq(touching("("), commaSep($.argument), ")"),

    modifier: (_) =>
      choice(
        "static", "mutating", "nonmutating", "consuming", "override", "open", "final",
        "abstract", "required", "convenience", "lazy", "weak", "nonisolated", "prefix", "postfix",
        "unsafe", "unchecked", "comptime", "async", "using", "const",
        seq(choice("public", "internal", "package", "private"), optional(seq("(", "set", ")"))),
        seq("unowned", optional(seq("(", choice("safe", "unsafe"), ")"))),
      ),

    _prefix: ($) => repeat1(choice($.attribute, $.modifier)),

    function_declaration: ($) =>
      seq(
        optional($._prefix),
        "fn",
        repeat(seq(field("protocol", $.identifier), ".")),
        field("name", $.identifier),
        optional($.type_parameters),
        field("parameters", $.parameter_list),
        optional("async"),
        optional($.throws_clause),
        optional(seq("->", field("result", $._type))),
        optional($.where_clause),
        optional($._function_body),
      ),
    _function_body: ($) => choice(field("body", $.block), seq("=>", field("body", $._expression))),

    // One operator, longest first, and no run of symbols: 'operator +<T>' is '+'.
    operator_name: (_) => /\[\]|\(\)|&[+\-*]|<<|>>|[=!<>]=|[+\-*/%&|^<>!~]/,

    throws_clause: ($) => prec.right(seq(choice("throws", "rethrows"), optional(seq("(", $._type, ")")))),

    parameter_list: ($) => seq("(", commaSep($.parameter), ")"),

    // A label may be a keyword, 'fn first(where p: ...)': none is one here.
    parameter: ($) =>
      seq(
        repeat($.attribute),
        optional(field("label", $.identifier)),
        field("name", $.identifier),
        ":",
        optional($.parameter_modifier),
        field("type", $._type),
        optional("..."),
        optional(seq("=", field("default", $._expression))),
      ),

    // A parameter that refers to its argument says so in its type, 'a: Node&'.
    parameter_modifier: (_) => choice("inout", "out", "in", "consuming"),

    type_parameters: ($) => seq("<", commaSep1($.type_parameter), ">"),
    type_parameter: ($) =>
      seq(repeat($.attribute), optional(choice("out", "in", "comptime")), field("name", $.identifier), optional(seq(":", $._type)), optional(seq("=", $._type))),

    where_clause: ($) => prec.right(seq("where", listOf($.where_requirement))),
    where_requirement: ($) => choice(seq($._type, choice(":", "=="), $._type), $._expression),

    inheritance: ($) => seq(":", listOf($._type)),

    // Members, each ended by a newline, a ';' or a ','.
    _type_body: ($) => seq("{", optional(seq($._member, repeat(seq($._member_end, $._member)), optional($._member_end))), "}"),
    _member: ($) => choice($._declaration, $.field_declaration),
    _member_end: ($) => choice($._newline, repeat1(choice(";", ","))),

    // 'x: Int' in a type's body: a field, without a 'let'.
    field_declaration: ($) =>
      seq(optional($._prefix), field("name", $.identifier), ":", field("type", $._type), optional(seq("=", field("value", $._expression))), optional($.accessor_list)),

    struct_declaration: ($) =>
      seq(optional($._prefix), "struct", field("name", $.identifier), optional($.type_parameters), optional($.inheritance), optional($.where_clause), field("body", alias($._type_body, $.type_body))),

    class_declaration: ($) =>
      seq(optional($._prefix), "class", field("name", $.identifier), optional($.type_parameters), optional($.inheritance), optional($.where_clause), field("body", alias($._type_body, $.type_body))),

    actor_declaration: ($) =>
      seq(optional($._prefix), "actor", field("name", $.identifier), optional($.type_parameters), optional($.inheritance), optional($.where_clause), field("body", alias($._type_body, $.type_body))),

    protocol_declaration: ($) =>
      seq(optional($._prefix), "protocol", field("name", $.identifier), optional($.type_parameters), optional($.inheritance), optional($.where_clause), field("body", alias($._type_body, $.type_body))),

    extension_declaration: ($) =>
      seq(optional($._prefix), "extension", optional($.type_parameters), field("type", $._type), optional($.inheritance), optional($.where_clause), field("body", alias($._type_body, $.type_body))),

    union_declaration: ($) =>
      seq(
        optional($._prefix),
        "union",
        field("name", $.identifier),
        optional(".."),
        optional($.type_parameters),
        optional($.inheritance),
        optional($.where_clause),
        field("body", alias($._union_body, $.type_body)),
      ),
    _union_body: ($) =>
      seq("{", optional(seq($._union_member, repeat(seq($._member_end, $._union_member)), optional($._member_end))), "}"),
    _union_member: ($) => choice($.union_case, $._declaration),

    union_case: ($) => seq(optional($._prefix), field("name", $.identifier), optional(seq("(", commaSep($.case_field), ")"))),
    case_field: ($) => seq(optional(seq(field("label", $.identifier), ":")), field("type", $._type)),

    enum_declaration: ($) =>
      seq(optional($._prefix), "enum", field("name", $.identifier), optional($.inheritance), field("body", alias($._enum_body, $.type_body))),
    _enum_body: ($) =>
      seq("{", optional(seq($._enum_member, repeat(seq($._member_end, $._enum_member)), optional($._member_end))), "}"),
    _enum_member: ($) => choice($.enum_case, $._declaration),
    enum_case: ($) => seq(optional($._prefix), field("name", $.identifier), optional(seq("=", field("value", $._expression)))),

    alias_declaration: ($) => seq(optional($._prefix), "alias", field("name", $.identifier), optional($.type_parameters), "=", field("type", $._type)),

    associatedtype_declaration: ($) =>
      seq(optional($._prefix), "associatedtype", field("name", $.identifier), optional(seq(":", field("bound", $._type))), optional(seq("=", $._type)), optional($.where_clause)),

    property_declaration: ($) =>
      seq(
        optional($._prefix),
        choice("let", "var"),
        field("pattern", $._pattern),
        optional(seq(":", field("type", $._type))),
        optional(choice(seq("=>", field("getter", $._expression)), seq(optional(seq("=", field("value", $._expression))), optional($.accessor_list)))),
      ),

    // Before a trailing closure of the value, whose calls accessors look like.
    accessor_list: ($) => prec.dynamic(2, seq("{", repeat1(seq($.accessor, optional($._end))), "}")),
    accessor: ($) =>
      seq(
        optional($._prefix),
        choice("get", "set", "modify", "willSet", "didSet"),
        optional(seq("(", field("name", $.identifier), ")")),
        optional(choice($.block, seq("=>", $._expression))),
      ),

    const_declaration: ($) => seq(optional($._prefix), "const", field("name", $.identifier), optional(seq(":", field("type", $._type))), "=", field("value", $._expression)),

    init_declaration: ($) =>
      seq(optional($._prefix), "init", optional("?"), optional($.type_parameters), field("parameters", $.parameter_list), optional("async"), optional($.throws_clause), optional($.where_clause), optional($._function_body)),

    deinit_declaration: ($) => seq(optional($._prefix), "deinit", $.block),

    subscript_declaration: ($) =>
      seq(
        optional($._prefix),
        "subscript",
        optional($.type_parameters),
        field("parameters", $.parameter_list),
        "->",
        field("result", $._type),
        optional($.where_clause),
        choice($.accessor_list, $._function_body),
      ),

    operator_declaration: ($) =>
      seq(
        optional($._prefix),
        "operator",
        field("name", $.operator_name),
        optional($.type_parameters),
        field("parameters", $.parameter_list),
        optional($.throws_clause),
        optional(seq("->", field("result", $._type))),
        optional($.where_clause),
        optional($._function_body),
      ),

    // ---- Statements --------------------------------------------------------

    block: ($) => prec(1, seq("{", optional($._items), "}")),

    _statement: ($) =>
      choice(
        $.expression_statement,
        $.return_statement,
        $.yield_statement,
        $.break_statement,
        $.continue_statement,
        $.fallthrough_statement,
        $.guard_statement,
        $.while_statement,
        $.repeat_statement,
        $.for_statement,
        $.defer_statement,
        $.do_statement,
        $.region_statement,
        $.comptime_block,
        $.async_let_statement,
        $.labeled_statement,
      ),

    expression_statement: ($) => $._expression,
    return_statement: ($) => prec.right(seq("return", optional($._expression))),
    yield_statement: ($) => seq("yield", $._expression),
    break_statement: ($) => prec.right(seq("break", optional($.identifier))),
    continue_statement: ($) => prec.right(seq("continue", optional($.identifier))),
    fallthrough_statement: (_) => "fallthrough",
    labeled_statement: ($) => seq(field("label", $.identifier), ":", choice($.while_statement, $.for_statement, $.repeat_statement)),

    _condition: ($) => listOf(choice($._expression, $.optional_binding, $.case_condition)),
    optional_binding: ($) => seq(choice("let", "var"), $._pattern, optional(seq(":", field("type", $._type))), optional(seq("=", $._expression))),
    case_condition: ($) => seq("case", $._pattern, "=", $._expression),

    guard_statement: ($) => seq("guard", field("condition", $._condition), "else", $.block),
    while_statement: ($) => seq("while", field("condition", $._condition), field("body", $.block)),
    repeat_statement: ($) => seq("repeat", field("body", $.block), "while", field("condition", $._expression)),
    for_statement: ($) =>
      seq("for", optional("try"), optional("await"), field("pattern", $._pattern), "in", field("sequence", $._expression), optional(seq("where", $._expression)), field("body", $.block)),

    defer_statement: ($) => seq("defer", $.block),
    do_statement: ($) => prec.right(seq("do", $.block, repeat($.catch_clause))),
    catch_clause: ($) => seq("catch", optional(seq($._pattern, optional(seq("where", $._expression)))), $.block),
    region_statement: ($) => seq("region", optional(field("name", $.identifier)), optional(seq("=", field("value", $._expression))), $.block),
    comptime_block: ($) => seq("comptime", $.block),
    async_let_statement: ($) => prec.dynamic(1, seq("async", "let", $._pattern, optional(seq(":", $._type)), "=", $._expression)),

    // ---- Expressions -------------------------------------------------------

    _expression: ($) =>
      choice(
        $.identifier,
        alias($._soft_keyword, $.identifier),
        $.self,
        $.super,
        $.self_type,
        $._literal,
        $.array_literal,
        $.dictionary_literal,
        $.dictionary_type,
        $.record_literal,
        $.tuple_expression,
        $.parenthesized_expression,
        $.parenthesized_type,
        $.implicit_member_expression,
        $.member_expression,
        $.key_path_expression,
        $.call_expression,
        $.function_reference,
        $.index_expression,
        $.generic_expression,
        $.prefix_expression,
        $.postfix_expression,
        $.binary_expression,
        $.range_expression,
        $.assignment_expression,
        $.ternary_expression,
        $.cast_expression,
        $.throw_expression,
        $.try_expression,
        $.await_expression,
        $.move_expression,
        $.closure_expression,
        $.lambda_expression,
        $.shorthand_parameter,
        $.match_expression,
        $.if_expression,
        $.unsafe_expression,
        $.builtin_expression,
      ),

    // Words that begin something where a statement begins, and are names
    // elsewhere (spec/lexical.md §5). The rest are names without a word here.
    _soft_keyword: (_) =>
      choice("abstract", "any", "comptime", "convenience", "final", "lazy", "mutating", "nonisolated", "nonmutating", "open", "override", "package", "postfix", "prefix", "required", "unchecked", "unowned", "weak", "get", "set", "modify", "willSet", "didSet", "associatedtype"),

    self: (_) => "self",
    super: (_) => "super",

    parenthesized_expression: ($) => seq("(", $._expression, ")"),
    // '(any Clock).self'.
    parenthesized_type: ($) => seq("(", choice($.existential_type, $.optional_type, $.function_type), ")"),
    tuple_expression: ($) =>
      choice(seq("(", ")"), seq("(", field("label", $._label), ":", $._expression, ")"), seq("(", $.tuple_element, ",", commaSep($.tuple_element), ")")),
    tuple_element: ($) => seq(optional(seq(field("label", $._label), ":")), choice($._expression, alias("_", $.discard))),

    array_literal: ($) => seq("[", commaSep($._expression), "]"),
    dictionary_literal: ($) => seq("[", choice(":", commaSep1($.dictionary_entry)), "]"),
    dictionary_entry: ($) => seq(field("key", $._expression), ":", field("value", $._expression)),

    // Without a field it is read as a call with a closure, 'run { }'.
    record_literal: ($) => seq(field("type", $._called), "{", commaSep1($.field_initializer), "}"),
    field_initializer: ($) => seq(field("name", $.identifier), ":", field("value", $._expression)),

    implicit_member_expression: ($) => seq(".", field("name", $.identifier)),

    member_expression: ($) => prec(PREC.postfix, seq(field("object", $._expression), choice(".", "?."), field("member", choice($.identifier, $.integer_literal)))),

    // '\Person.home.city', '\.name'.
    key_path_expression: ($) =>
      prec.right(PREC.postfix, seq("\\", optional(choice($._type_name, $.generic_type)), repeat1(seq(choice(".", "?."), field("member", choice($.identifier, $.integer_literal)))))),

    // With no precedence before a '{': whether that begins a closure or a
    // block, 'if ready { ... }', is seen after it, and both are tried.
    call_expression: ($) =>
      choice(
        prec(PREC.postfix, seq(field("function", $._expression), optional(touching("?")), field("arguments", $.argument_list))),
        prec(PREC.postfix, seq(field("function", $._expression), optional(touching("?")), field("arguments", $.argument_list), $.trailing_closure)),
        seq(field("function", $._called), $.trailing_closure),
      ),
    // What a '{' may follow, as a closure to call it with or the fields of it.
    _called: ($) =>
      choice(
        $.identifier,
        alias($._soft_keyword, $.identifier),
        $.self_type,
        $.implicit_member_expression,
        $.member_expression,
        $.generic_expression,
        $.parenthesized_expression,
      ),

    argument_list: ($) => seq("(", commaSep($.argument), ")"),
    argument: ($) => choice(seq(optional(seq(field("label", $._label), ":")), optional("out"), field("value", $._expression)), "*"),
    // Any keyword: those that begin an expression are said, the others are names here.
    _label: ($) =>
      choice(
        $.identifier,
        alias(choice($._soft_keyword, "if", "match", "switch", "throw", "try", "await", "move", "unsafe", "self", "super", "Self", "none", "true", "false", "out", "async"), $.identifier),
      ),

    // 'move(from:to:)': a function, named by its labels.
    function_reference: ($) => prec(PREC.postfix, seq(field("function", $._expression), "(", repeat1(seq(field("label", $._label), ":")), ")")),

    // After the first, more trailing closures, each with its label: '} onFail: {'.
    // A block that may be one is a block: 'if ready { ... }'.
    trailing_closure: ($) =>
      prec.dynamic(-1, prec.right(seq($.closure_expression, repeat(seq(field("label", $.identifier), ":", $.closure_expression))))),

    // 'Int[]' too, whose '.self' or '()' follows.
    index_expression: ($) => prec(PREC.postfix, seq(field("object", $._expression), optional(touching("?")), choice("[", touching("[")), commaSep($.argument), "]")),

    generic_expression: ($) => prec(PREC.postfix, seq($._expression, $.type_arguments)),

    prefix_expression: ($) => prec(PREC.prefix, seq(field("operator", choice("-", "!", "~", "&", "+", "^")), field("operand", $._expression))),
    postfix_expression: ($) => prec(PREC.postfix, seq(field("operand", $._expression), field("operator", touching("!")))),

    binary_expression: ($) => {
      const table = [
        [PREC.coalesce, "??", prec.right],
        [PREC.or, "||", prec.left],
        [PREC.and, "&&", prec.left],
        [PREC.bitor, "|", prec.left],
        [PREC.bitxor, "^", prec.left],
        [PREC.bitand, "&", prec.left],
        [PREC.equality, choice("==", "!=", "===", "!=="), prec.left],
        [PREC.compare, choice("<", "<=", ">", ">="), prec.left],
        [PREC.shift, choice("<<", ">>"), prec.left],
        [PREC.add, choice("+", "-", "&+", "&-"), prec.left],
        [PREC.multiply, choice("*", "/", "%", "&*"), prec.left],
      ];
      return choice(
        ...table.map(([precedence, operator, associate]) =>
          associate(precedence, seq(field("left", $._expression), field("operator", operator), field("right", $._expression))),
        ),
      );
    },

    range_expression: ($) =>
      choice(
        prec.right(PREC.range, seq(field("start", $._expression), field("operator", choice("..<", "...")), field("end", $._expression))),
        prec.right(PREC.range, seq(field("operator", choice("..<", "...")), field("end", $._expression))),
        prec.right(PREC.range, seq(field("start", $._expression), field("operator", "..."))),
      ),

    // A target of "_" drops what it is given.
    assignment_expression: ($) =>
      prec.right(
        PREC.assign,
        seq(
          field("target", choice($._expression, alias("_", $.discard))),
          field("operator", choice("=", "+=", "-=", "*=", "/=", "%=", "&=", "|=", "^=", "<<=", ">>=", "??=", "&+=", "&-=", "&*=")),
          field("value", $._expression),
        ),
      ),

    ternary_expression: ($) => prec.right(PREC.ternary, seq(field("condition", $._expression), "?", field("consequence", $._expression), ":", field("alternative", $._expression))),

    // As tight as a call: '-x as Int' is '-(x as Int)'.
    cast_expression: ($) => prec.left(PREC.postfix, seq(field("value", $._expression), field("operator", choice("as", "as?", "as!", seq("unchecked", "as"), "is")), field("type", $._type))),

    throw_expression: ($) => prec.right(PREC.assign, seq("throw", $._expression)),
    // 'try f() catch fallback': the catch gives the value when f throws.
    try_expression: ($) =>
      prec.right(PREC.try, seq(choice("try", "try?", "try!"), $._expression, optional(seq("catch", choice($.block, $._expression))))),
    await_expression: ($) => prec.right(PREC.prefix, seq("await", $._expression)),
    move_expression: ($) => prec.right(PREC.prefix, seq("move", $._expression)),
    unsafe_expression: ($) => seq("unsafe", $.block),

    // '#file', '#available(macos: "14", *)', '#embed("a.txt")'.
    builtin_expression: ($) => prec.right(PREC.postfix, seq(field("name", $.builtin_name), optional($.argument_list))),
    builtin_name: (_) => /#(file|line|column|function|module|expression|available|embed)/,

    closure_expression: ($) => seq(optional($.capture_list), "{", optional($.closure_header), optional($._items), "}"),
    closure_header: ($) =>
      prec.dynamic(1, seq(optional($.capture_list), optional(choice($.closure_parameters, commaSep1($.closure_parameter))), optional("async"), optional($.throws_clause), optional(seq("->", $._type)), "in")),
    capture_list: ($) => seq("[", commaSep1($.capture), "]"),
    capture: ($) => seq(optional(choice("weak", "unowned", "move")), choice(field("name", $.identifier), $.self), optional(seq("=", $._expression))),
    closure_parameters: ($) => seq("(", commaSep($.closure_parameter), ")"),
    closure_parameter: ($) => seq(field("name", choice($.identifier, "_")), optional(seq(":", optional(choice("inout", "consuming")), field("type", $._type)))),

    // '(x: Int) => x * 2', 'x => x.name', '[weak self] () => { ... }'.
    lambda_expression: ($) =>
      prec.right(PREC.assign, seq(optional($.capture_list), field("signature", $.closure_signature), "=>", field("body", choice($.block, $._expression)))),
    closure_signature: ($) =>
      choice(
        seq("(", commaSep($.closure_parameter), ")", optional("async"), optional($.throws_clause), optional(seq("->", field("result", $._type)))),
        field("name", $.identifier),
      ),

    // '$0', '$1': a brace closure's parameters by position.
    shorthand_parameter: (_) => /\$[0-9]+/,

    match_expression: ($) => seq(choice("match", "switch"), field("subject", $._expression), "{", repeat1($.match_arm), "}"),
    match_arm: ($) =>
      seq(
        choice(seq("case", listOf($._pattern), optional(seq("where", field("guard", $._expression)))), "default"),
        choice(
          seq("=>", field("body", choice($.block, $._expression, $.return_statement, $.break_statement, $.continue_statement)), optional($._member_end)),
          seq(":", optional($._items)),
        ),
      ),

    if_expression: ($) =>
      prec.right(seq("if", field("condition", $._condition), field("consequence", $.block), optional(seq("else", field("alternative", choice($.block, $.if_expression)))))),

    // ---- Literals ----------------------------------------------------------

    _literal: ($) =>
      choice($.integer_literal, $.float_literal, $.string_literal, $.raw_string_literal, $.multiline_string_literal, $.character_literal, $.boolean_literal, $.none),

    integer_literal: (_) => token(choice(/0x[0-9A-Fa-f_]+/, /0o[0-7_]+/, /0b[01_]+/, /[0-9][0-9_]*/)),
    float_literal: (_) =>
      token(choice(/[0-9][0-9_]*\.[0-9][0-9_]*([eE][+-]?[0-9][0-9_]*)?/, /[0-9][0-9_]*[eE][+-]?[0-9][0-9_]*/, /0x[0-9A-Fa-f_]+(\.[0-9A-Fa-f_]+)?[pP][+-]?[0-9][0-9_]*/)),
    boolean_literal: (_) => choice("true", "false"),
    none: (_) => "none",

    string_literal: ($) => seq('"', repeat(choice($.string_content, $.escape_sequence, $.interpolation)), token.immediate('"')),
    multiline_string_literal: ($) => seq('"""', repeat(choice($.multiline_string_content, $.escape_sequence, $.interpolation)), '"""'),
    string_content: (_) => token.immediate(prec(1, /[^"\\\n]+/)),
    // A backslash at a line's end joins the next line of a '"""' string.
    escape_sequence: (_) => token.immediate(seq("\\", choice(/[nrt0\\'"]/, /u\{[0-9A-Fa-f]+\}/, /\r?\n/))),
    interpolation: ($) => seq(token.immediate("\\("), $._expression, optional(seq(":", $.format_specifier)), ")"),
    // '\(x:08x)', '\(price:>10.2f)': raw text up to the ')'.
    format_specifier: (_) => token.immediate(prec(1, /[^()"\\\n]+/)),
    character_literal: (_) => token(seq("'", choice(/[^'\\\n]/, /\\[nrt0\\'"]/, /\\u\{[0-9A-Fa-f]+\}/), "'")),

    // ---- Types -------------------------------------------------------------

    _type: ($) =>
      choice(
        $._type_name,
        $.generic_type,
        $.qualified_type,
        $.optional_type,
        $.reference_type,
        $.array_type,
        $.dictionary_type,
        $.tuple_type,
        $.function_type,
        $.union_type,
        $.composition_type,
        $.existential_type,
        $.noncopyable_type,
        $.attributed_type,
        $.self_type,
      ),

    _type_name: ($) => alias($.identifier, $.type_identifier),
    self_type: (_) => "Self",
    // Of its own, so that 'Self.one' may turn out an expression.
    _self_type: ($) => $.self_type,
    generic_type: ($) => prec(PREC.type, seq(field("name", choice($._type_name, $.qualified_type)), $.type_arguments)),
    // Against the name: '<' after a space compares.
    type_arguments: ($) => seq(touching("<"), commaSep1(choice($._type, $._type_number)), ">"),
    _type_number: ($) => seq(optional("-"), $.integer_literal),
    qualified_type: ($) =>
      prec.left(PREC.type, seq(choice($._type_name, $._self_type, $.generic_type, $.qualified_type, $.optional_type, $.array_type, $.tuple_type, $.dictionary_type), ".", $._type_name)),
    // A suffix touches its type: 'x as Int ? a : b' is a ternary.
    optional_type: ($) => prec(PREC.type, seq($._type, choice(touching("?"), touching("!")))),
    reference_type: ($) => prec.right(PREC.type, seq($._type, touching("&"), optional(seq(touching("<"), $.identifier, optional(seq("in", $.identifier)), ">")))),
    array_type: ($) => prec(PREC.type, seq($._type, touching("["), optional(choice(seq("..", optional($._expression)), ":", $._expression)), "]")),
    dictionary_type: ($) => prec.dynamic(-1, seq("[", $._type, ":", $._type, "]")),
    tuple_type: ($) => seq("(", commaSep($.tuple_type_element), ")"),
    tuple_type_element: ($) => seq(optional(seq(field("label", $.identifier), ":")), optional(choice("inout", "consuming")), $._type, optional("...")),
    function_type: ($) => prec.right(seq(optional("async"), $.tuple_type, optional("async"), optional($.throws_clause), "->", $._type)),
    union_type: ($) => prec.left(1, seq($._type, "|", $._type)),
    composition_type: ($) => prec.left(2, seq($._type, "&", $._type)),
    existential_type: ($) => prec.right(2, seq(choice("any", "some"), $._type)),
    noncopyable_type: ($) => seq("~", $._type_name),
    attributed_type: ($) => prec.right(seq($.attribute, $._type)),

    // ---- Patterns ----------------------------------------------------------

    _pattern: ($) =>
      choice(
        $.identifier,
        $.wildcard_pattern,
        $.binding_pattern,
        $.tuple_pattern,
        $.record_pattern,
        $.array_pattern,
        $.case_pattern,
        $.type_pattern,
        $.optional_pattern,
        $.or_pattern,
        $._literal,
        $.negative_pattern,
        $.range_pattern,
      ),

    wildcard_pattern: (_) => "_",
    binding_pattern: ($) => prec.right(3, seq(choice("let", "var"), $._pattern)),
    tuple_pattern: ($) => seq("(", commaSep(seq(optional(seq(field("label", $.identifier), ":")), $._pattern)), ")"),
    record_pattern: ($) => seq(repeat(seq($._pattern_type, ".")), $._pattern_type, "{", commaSep($.field_pattern), "}"),
    field_pattern: ($) => seq(field("name", $.identifier), optional(seq(":", $._pattern))),
    array_pattern: ($) => seq("[", commaSep(choice($._pattern, $.rest_pattern)), "]"),
    rest_pattern: ($) => prec.right(seq("...", optional(seq("let", $.identifier)))),
    case_pattern: ($) =>
      prec.right(seq(choice(".", repeat1(seq($._pattern_type, "."))), field("case", $.identifier), optional($.tuple_pattern))),
    // A part of the type's name, 'Shape' or 'Outcome<Int, E>'.
    _pattern_type: ($) => choice($._type_name, alias($._pattern_generic_type, $.generic_type)),
    _pattern_generic_type: ($) => seq(field("name", $._type_name), $.type_arguments),
    type_pattern: ($) => prec.right(1, choice(seq("is", $._type), seq($._pattern, "as", $._type))),
    optional_pattern: ($) => prec(4, seq($._pattern, touching("?"))),
    or_pattern: ($) => prec.left(1, seq($._pattern, "|", $._pattern)),
    negative_pattern: ($) => seq("-", choice($.integer_literal, $.float_literal)),
    range_pattern: ($) =>
      prec.right(5, choice(seq($._range_bound, choice("...", "..<"), optional($._range_bound)), seq(choice("...", "..<"), $._range_bound))),
    _range_bound: ($) => choice($._literal, $.negative_pattern, $.identifier, $.case_pattern),

    // '_' alone is the wildcard where one may stand, and a name elsewhere.
    identifier: (_) => /[_\p{XID_Start}][_\p{XID_Continue}]*|`[^`\n]+`/,
  },
});

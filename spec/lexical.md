# Lexical Structure

## 1. Source text

Source files are UTF-8, no BOM. The compiler rejects a BOM rather than skipping
it. Line terminators: `LF`, `CRLF`, or `CR` — all normalized to `LF` by the
lexer, in the value of a multi-line or raw string too, with the original
preserved in trivia and in the token's text so the formatter round-trips.

## 2. Trivia

Everything that is not a token is **trivia**, and trivia is attached to tokens
rather than discarded. This is the Roslyn model and it is why the formatter,
the IDE, and the refactoring engine can all operate on the same tree.

- Leading trivia attaches to the following token.
- Trailing trivia (up to and including the end of line) attaches to the
  preceding token.
- The full text of every token in a tree, its trivia with it (`SyntaxNode.fullText`),
  reproduces the source file byte for byte. This is a tested invariant, not an aspiration.

Trivia kinds: `Whitespace`, `NewLine`, `LineComment`, `BlockComment`,
`DocComment`, `ModuleDocComment` (`//!`), `Shebang` (§10), `DisabledText`
(inactive `#if` regions), `Directive` (§9) and `SkippedTokens` (what the parser
could make nothing of).

## 3. Identifiers

```
Identifier     = IdentStart { IdentContinue }
IdentStart     = Letter | "_"                      (* Unicode XID_Start + '_' *)
IdentContinue  = Letter | Digit | "_"              (* Unicode XID_Continue    *)
```

These are UAX #31's default identifiers, of the Unicode version of the
standard library's tables: a character is read whole, so a combining mark
(`e` + U+0301) continues a name and a letter outside the BMP (`𝑥`, U+1D465)
is one character. Identifiers are compared after NFC normalization, so
`café` spelled with U+00E9 or with `e` + U+0301 is one name. A leading `_` is
conventional for "unused" but carries no special meaning except that `_`
alone is the wildcard and is not an identifier.

Escaped identifiers for keyword collisions: `` `class` ``, `` `match` ``. The
backticks are not part of the name: `` `size` `` and `size` are one name,
wherever it is declared or used (a type, a function, a case, a variable, a
property, a parameter, a label), and a message and `sable doc` write them only
where the name needs them.

## 4. Statement terminators (the newline rule)

Sable does not require semicolons. A newline ends a statement **unless** the
line cannot yet be a complete statement. Concretely, the lexer suppresses the
statement terminator when:

1. The last token on the line is one of:
   `( [ { , . ?. : = => -> | & ^ && || + - * / % &+ &- &* << == != === !== < <= >= ?? .. ..< as is where`
   or any assignment operator, or any keyword that must be followed by more
   (`return` on its own line *does* terminate — see below). `>`, `>>`, `?`,
   `!` and `...` are deliberately absent. The first three close a type, `!`
   follows a value, and `...` may have nothing after it (`5...`), so they can
   end a statement. So can the `&` of a type, `T&`: one that touches the type
   before it and ends its line is the reference's mark, and the next line is
   another statement or member. In an expression, or with a space before it,
   `&` goes on.
2. The first token on the next line is one of:
   `. ?. ? : => -> , ) ]`, `else`, `catch`, `where`, or a binary operator — or
   `while` directly after a `}`, which continues `repeat { }`. A `while`
   anywhere else starts a loop of its own.
   A `++` or `--` written against a name continues nothing: Sable has neither,
   and says so there (S1021).
3. The lexer is inside unbalanced `(` or `[`. A `{` inside them opens a body of
   statements, where newlines end statements again until its `}`.

`return`, `break`, `continue`, `throw` and `fallthrough` always terminate at the
newline — a value must be on the same line. This avoids JavaScript's ASI hazard.

A soft keyword (§5) is a name wherever it is not in its keyword position, so
it ends a statement at a newline as a name does: `open` alone on a line in a
body is an expression, and a declaration on the next line is one of its own.
`final` and `abstract`, which a local class may have, still mark a class or a
function on the next line. Where only a declaration can follow (at the
top level, among members), the parser reads past the newline, so `open` then
`class C` there is one declaration.

Three consequences are deliberate and worth stating:

- **`}` is not a continuation token.** A closing brace ends the statement before
  it, so `let x = 1` inside a block terminates at its own newline. `}` *can*
  itself end a statement (`fn f() { }` followed by a newline terminates).
- **`{` must be on the same line as its header.** An opening brace that starts a
  line would be ambiguous with a trailing closure, so Sable takes Go's rule
  rather than Swift's and rejects Allman style. The diagnostic says so.
- **`>`, `>>`, `?` and `...` can end a statement**, so that `var xs: List<Int>`,
  `List<List<Int>>` and `var x: Int?` terminate at the newline. The cost is
  that a multi-line expression may not end a line on `>`, `>>`, `?` or `...`;
  parenthesize it instead.

A `;` may be written explicitly to put several statements on one line. The
formatter puts each on a line of its own and removes redundant ones. It keeps
one that a newline could not stand for: `a; -b` is two statements, and `-b` on
the next line would go on with the first, and one between two statements in a
string's interpolation, which is one line (§6). A `;` with no statement before it
(after a block's `}`, or a second `;`) is an empty statement, in a body and at
the top level of a file alike. It is as if it were not
written: `{ f(); ; }` is a closure of one expression, which it returns. Among
declarations, a type's members or those of a file, it separates them as it does
statements, and one that follows none is as if it were not written too.

## 5. Keywords

### Reserved

```
actor      alias      as         async      await      borrowing  break
case       catch      class      const      consuming  continue   default
defer      deinit     do         else       enum       extension  fallthrough
false      fn         for        guard      if         import     in
init       inout      internal   is         let        match      module
move       none       operator   out        private    protocol   public
ref        region     repeat     rethrows   return     self       Self
some       static     struct     subscript  super      switch     throw
throws     true       try        typealias  union      unsafe     using
var        where      while      yield
```

`typealias` declares nothing: Sable spells it `alias`, which also gives a
protocol's `associatedtype` its type in a conforming one. It is reserved so
that code written in Swift's spelling is told so (S1012).

`ref` and `borrowing` declare nothing either: a reference is written after
its type, `T&`, as a parameter's (`a: Node&`), a result's (`-> Node&`) or a
variable's. They are reserved so that code written in either spelling is
told so, and pointed at `T&` (S1013).

A reserved keyword is a name only in backticks (`` `class` ``, §3), after `.`
(a member's), and as a method's own name or a parameter's external label. A
free function, at the top level or in a body, is called by its name alone,
where a keyword is the keyword, so its name takes the backticks:
`` fn `none`() ``, called `` `none`() ``, or `Words.none()` through its
module. `move` needs none, as `move(x)` calls a function of that name where
there is one.
Written where another name is wanted, or in an expression before what can only
follow a name (`return class + 1`, `f(default)`, `"\(match)"`), it is refused
with a message that says it is a keyword (S1017).

Each is reserved because it begins a declaration, a statement, an expression
or a type (`actor`, `alias`, `module`, `operator`, `region`, `repeat`,
`using`, `async let`, `async () -> T`, `move x`), or marks a parameter
(`inout`, `out`, `in`, and `consuming`, which marks a method too). `public`, `private`, `internal` and
`static` are reserved as in Swift.

`sealed` is no keyword: a class with no subclasses is `final`. Written before
`class`, as C# and Kotlin have it, it is refused with a fix that writes
`final` (S1019); everywhere else it is an ordinary identifier.

### Soft

A soft keyword is a keyword only in the position that gives it its meaning,
and a name everywhere else, as Swift's contextual keywords are:

```
abstract   any        associatedtype  comptime     convenience  didSet
final      get        lazy        mutating     nonisolated  nonmutating
open       override   package     postfix      prefix       required
set        unchecked  unowned     weak         willSet
```

Its keyword positions:

- `get`, `set`, `willSet`, `didSet` first in an accessor of a property's or a
  subscript's block, and `set` in `private(set)`;
- `open`, `package`, `final`, `abstract`, `override`, `required`,
  `convenience`, `mutating`, `nonmutating`, `nonisolated`, `lazy`, `weak` and
  `unowned` among a declaration's modifiers, before the declaration (a line
  break after one in a body ends the statement, §4), and `mutating` and
  `nonmutating` before an accessor;
- `weak` and `unowned` before the name in an item of a capture list (`[weak
  self]`; `[weak]`, `[weak, n]` and `[weak = x]` capture what is named
  `weak`);
- `prefix` and `postfix` before `operator`;
- `any` before a type where a type is written (`let x: any P`, `as any P`,
  `Box<any P>`): there it is the existential;
- `associatedtype` first in a member of a protocol, and `comptime` before a
  block (`comptime { … }`);
- `unchecked` before `as` (`x unchecked as I32`).

Where a declaration begins, at the top level and among members, a first soft
keyword that may begin one is the keyword, except:

- before a `:`, where it is a field's name (`lazy: Bool`);
- at the top level of a file, before what follows a name in an expression
  (`lazy = 3`, `final(1)`, `weak.count`), or at the end of its line where no
  declaration is on the next;
- in an enum's or a union's body, before what follows a case's name (`,`, `=`,
  `(`, `}`) or at the end of its line, where it names a case. So a modifier
  there is on the line of what it modifies.

Everywhere else each one is a name, so it may be any of these: a `let` or
`var`, local, global or a property's, and its uses (`self.open`, `x.any`);
a pattern's binding (`case let open`, `if let any = …`, `let (get, set) =
pair`, `for open in xs`); a parameter, its external label, or a closure's
(`{ any in any + 1 }`); a function's or a method's name and its calls; an enum's
or a union's case; an argument's label (`f(open: 1)`). `let any: Int` is a
name and `let x: any P` the existential: what decides is whether a type is
wanted where the word stands.

`newValue` and `oldValue` are ordinary identifiers that a property's `set`,
`willSet` and `didSet` bodies have implicitly bound; they are not keywords.

### Reserved for future use

```
trait  impl  where_clause  become  do_notation  effect  handler
```

Each is an ordinary name today, and a warning where a name is declared (S0031).

## 6. Literals

### Integer

```
IntegerLiteral = DecimalLit | HexLit | OctalLit | BinaryLit
DecimalLit     = Digit { [ "_" ] Digit }
HexLit         = ( "0x" | "0X" ) HexDigits
HexDigits      = HexDigit { [ "_" ] HexDigit }
OctalLit       = ( "0o" | "0O" ) OctalDigit { [ "_" ] OctalDigit }
BinaryLit      = ( "0b" | "0B" ) BinDigit { [ "_" ] BinDigit }
```

An underscore is a separator and stands between two digits, in the fraction and
the exponent of a float too: one that leads a run of digits or stands next to
another is an error (S0012), as is one that ends a run (S0013).

Default type is `Int`; the type is adjusted by context (`let x: U8 = 200`). A
literal that does not fit its inferred type is a compile error, not a wrap.

Suffixes are **not** supported — use a type annotation or `as`.

### Floating point

```
FloatLiteral   = DecimalLit "." DecimalLit [ Exponent ]
               | DecimalLit Exponent
               | HexLit [ "." HexDigits ] ( "p" | "P" ) [ Sign ] DecimalLit
Exponent       = ( "e" | "E" ) [ "+" | "-" ] DecimalLit
```

Default type `F64`. `1.` and `.5` are **not** valid — a digit is required on
both sides, so that `1..<5` and `x.0` lex unambiguously. A hexadecimal one
always has its binary exponent: `0x1.8p3`, `0x1p-1075`. After one, a `.` and
letters with no exponent after them are a member, `0xFF.byteSwapped`; a `.` and
a decimal digit start a fraction, whose exponent is missing (S0016).

A literal is rounded to its type's nearest value, to zero where that is nearest
(`1e-400`). One so large that it would round to an infinity is a compile error
(S3200), as an integer literal that does not fit is: `1e400`, or `1e39` as an
`F32`. An infinity is written `F64.infinity`. A hexadecimal one is rounded
once, however many digits it has, a subnormal as any other: of two values as
near, the one whose last bit is 0.

### Character

```
CharLiteral = "'" ( SourceChar | EscapeSeq ) "'"
```

A `Char` is one Unicode scalar value (not a UTF-16 code unit, not a grapheme
cluster). `'\u{1F600}'` is a single `Char`.

### String

Four forms:

```sable
"simple, with \n escapes and \(interpolation)"

"""
multi-line. The indentation of the closing delimiter is stripped from
every line. A trailing backslash joins lines. \(interpolation) works.
"""

#"raw: \n is two characters, \(x) is literal, " needs no escape"#
##"raw with more hashes, so "# can appear literally"##

#"""
raw and multi-line: \n is two characters, and the lines are those of """.
"""#
```

The text of a multi-line string, raw or not, starts on the line after its
opening `"""` (S0023), and the closing one is the first text of its line.
Neither line break is in the value, and the closing delimiter's indentation is
taken off every line; one that is not blank and has less of it is an error
(S0024). Only the source's own white space counts: what an escape writes, `\t`
or `\n`, and the spaces before a `\` that joins the last line stay. A raw one, `#"""` with any number of `#`, takes the backslash and
`\(` as they are, so nothing in it joins lines. `#"""#` is not its beginning
but the raw string of one `"`.

Escapes: `\0 \\ \t \n \r \" \' \u{...}` and `\(expr)` for interpolation.
Interpolation nests: a hole ends at the `)` that closes it, past the strings
in it and their own holes, so `"\("x\("a)b")")"` is one string, and past its
`/* */` comments, which end on their line: `"\(a /* ) */)"`. It is on one line,
in a multi-line string too: only a multi-line string in it has more. A `//` comment in
a hole would run over the `)`, and is an error (S0021). Each hole is a
level of the 256 that a file's text may nest (S1009). The lexer
keeps the whole string as one token. The parser then takes that token apart so
that each hole is an ordinary expression in the tree, slicing the original
characters so the pieces tile the token exactly. A colon after a hole's
expression, `\(x:08x)`, starts its format spec (SYNTAX.md §16), which is kept
as one token of raw text up to the closing paren.

Strings are UTF-8. `String` indexing is by `String.Index`, not by integer —
byte offsets are available through `.utf8`, scalars through `.scalars`, and
grapheme clusters through `.characters`.

### Array, dictionary, tuple, record

Not lexical — see the grammar. Note `[:]` lexes as three tokens and means the
empty dictionary in expression position.

## 7. Operators and punctuation

```
( ) [ ] { }
. ?. .. ..< ...
, : ; ?
-> =>
= += -= *= /= %= &= |= ^= <<= >>= ??= &+= &-= &*=
+ - * / %   &+ &- &*
& | ^ ~ << >>
== != === !== < <= > >=
&& || !
?? @ # $ _ \
```

`$` begins a closure's unnamed parameter, `$0` (SYNTAX.md §17).

`&` is overloaded three ways and resolved by position: binary bitwise-and,
prefix address-of (which, before a call's argument, marks one the call may
write: `inc(&n)`), and postfix reference-type marker. The parser disambiguates
by whether it is in type or expression position. An `&` immediately followed
by `+`, `-` or `*` is not one of these: the lexer takes the pair (with an `=`
after, the three) as a wrapping operator, `&+ &- &*` (`&+= &-= &*=`), longest
match first, so `a&-b` is `a &- b` and a bitwise-and with a negated operand
needs the space, `a & -b`.

`<` and `>` are overloaded as comparison and as generic brackets. Resolution is
parser-directed: on seeing `<` immediately after a type-position identifier with
no intervening whitespace, the parser speculatively scans for a matching `>` not
crossing a statement terminator. This is the C# rule and it has the same
pathological cases, which are accepted as the cost of familiar syntax. A
negative number is an argument as another number is, `Buf<-1>()`; but two
comparisons are what `f(a<-1, b>(c))` reads as, where a list with a negative
number and a `,` is followed by what `b` could be compared with: `(c)`, `[c]`
or `.c`. A call's `()` and `.self` cannot be.

## 8. Comments

```sable
// line
/* block /* nested */ still in the block */
/// doc comment for the following declaration
/** block doc comment */
//! module-level doc comment (first thing in a file)
```

Block comments nest. An unterminated block comment is an error reported at the
opening delimiter, not at EOF.

## 9. Compiler directives

```
#if #elseif #else #endif
#file #line #column #function #module #expression #available(...) #embed(...)
#error("message") #warning("message")
```

`#if` regions that are not taken are lexed into `DisabledText` trivia — they are
not parsed, but they are preserved in the tree so the IDE can offer to switch
configurations. `#else` and `#endif` take nothing: only a comment that ends on
the line may follow them (S0033), and a branch with a condition is `#elseif`,
one word. `#else` is the last branch: an `#elseif` or another `#else` after it
is an error (S0026), in text that is not taken too.

The formatter reads the file once for each branch, whatever the
conditions say, so `sable fmt` writes the same on every machine; it leaves a
branch that does not parse as it is, and says so. A file is refused only where
it parses with no choice of its branches, and an `#error` refuses none. The directive lines
themselves are `Directive` trivia.

A directive must be the first thing on its line, which is what separates it
from the `#file`-style builtins — those eight names are read as builtins
wherever they appear, and any other `#name` at the start of a line is a
directive, reported as unknown if it is not one of the directives above. `#available(macos: "14", *)` asks whether the running system is at least that version (SYNTAX.md §22.1), and `#embed("file.txt")` is a file's text, read as the program is compiled (SYNTAX.md §21.1). The condition after `#if` and `#elseif` may
use identifiers, `true`, `false`, `os(...)`, `arch(...)`, `feature(...)`, `!`,
`&&`, `||` and parentheses, and nothing else: it is evaluated before any
semantic analysis exists. It nests 256 levels deep at most, as expressions
do. A malformed condition disables its region and reports
a diagnostic rather than derailing the parse. A name in `os(...)` or `arch(...)`
that no target has is a warning (S0032), and false.
The message of `#error` and `#warning` is one string literal in parentheses, raw
or not, its escapes read and nothing interpolated, and only comments may follow
it (S0034).
The systems are `macos`, `ios`, `linux`, `android`, `windows`, `wasi` and
`browser`, the architectures `arm64`, `x86_64` and `wasm32`.

Which symbols are defined is part of the parse configuration, so two parses of
one file can produce different trees. Both round-trip.

## 10. Shebang

A file may begin with `#!...` on line 1. It is trivia. This exists so that
`sable run script.sb` can be used with `#!/usr/bin/env sable` for single-file
scripts.

" Vim syntax file
" Language: Sable
" Files:    *.sb
"
" The same classes of token as the VS Code grammar
" (editors/vscode/syntaxes/sable.tmLanguage.json): editors/test checks that
" every keyword there is a keyword here too.

if exists("b:current_syntax")
  finish
endif

let s:cpo_save = &cpo
set cpo&vim

syn case match

" A name has the letters of any script (spec/lexical.md §3): '\k', not the ASCII
" '\w'.
syn iskeyword @,48-57,_,192-255

" Keywords, as the VS Code grammar groups them.
syn keyword sableConditional if else guard match switch case default fallthrough
syn keyword sableRepeat      while repeat for in break continue
syn keyword sableFlow        return throw yield try catch await defer do where
syn keyword sableStorage     let var const init deinit subscript operator region
syn keyword sableStorage     fn nextgroup=sableFunction skipwhite
syn keyword sableStorage     struct class actor union enum protocol extension alias associatedtype nextgroup=sableTypeDecl skipwhite
syn keyword sableInclude     module import
syn keyword sableModifier    public private internal package static mutating nonmutating override open final abstract
syn keyword sableModifier    required convenience lazy weak unowned async throws rethrows inout out consuming
syn keyword sableModifier    move unsafe unchecked comptime some any nonisolated prefix postfix using
syn keyword sableBoolean     true false
syn keyword sableNone        none
syn keyword sableSelf        self Self super
syn keyword sableOperatorWord is as
syn keyword sableReserved    typealias ref borrowing
syn keyword sableReserved    trait impl become effect handler where_clause do_notation
syn keyword sableBuiltinType Int UInt I8 I16 I32 I64 I128 U8 U16 U32 U64 U128 F16 F32 F64 Bool Char String Never Void

" Where a keyword is a name (spec/lexical.md §5): after a '.', in backticks and
" as a label. A keyword wins over a match that begins where it does, so each
" begins before the name: at the '.', the backtick, or the '(' or ',' of a label.
syn match sableMember    "\.\@1<!\.\%(\%(init\|self\|none\)\>\)\@![[:upper:][:digit:]]\@!\k\+"
syn match sableQuoted    "`[^`]\+`"
syn match sableLabelName contained "\<[[:upper:][:digit:]]\@!\k\+"
syn match sableLabel     "[(,]\s*\%(\%(true\|false\)\>\)\@![[:upper:][:digit:]]\@!\k\+\ze\s*:" contains=sableLabelName
syn match sableLabel     "[(,]\s*\%(\%(let\|var\|case\|_\)\>\)\@![[:upper:][:digit:]]\@!\k\+\ze\s\+[[:upper:][:digit:]]\@!\k\+\s*:" contains=sableLabelName

" Declared names, each looked for after its keyword alone.
syn match sableFunction contained "`\d\@!\k\+`\|\d\@!\k\+"
syn match sableTypeDecl contained "\d\@!\k\%(\k\|\.\)*"
syn match sableType     "\<[[:upper:]]\k*\>"
syn match sableAccessor "\<\(get\|set\|willSet\|didSet\)\>\ze\s*\((\s*\w\+\s*)\s*\)\=\({\|=>\)"
syn match sableShorthand "\$\d\+"

" Attributes and directives.
syn match sableAttribute "@\d\@!\k\+"
syn match sableDirective "^\s*#\(if\|elseif\|else\|endif\|error\|warning\)\>"
syn match sableBuiltin   "#\(file\|line\|column\|function\|module\|expression\|available\|embed\)\>"
syn match sableShebang   "\%^#!.*$"

" Numbers: hex, binary, octal, decimal and floats, '_' between digits. A hex
" float has its exponent: '0x1.8p3'.
syn match sableNumber "\<0[xX]\x[0-9A-Fa-f_]*\>"
syn match sableNumber "\<0[xX]\x[0-9A-Fa-f_]*\(\.\x[0-9A-Fa-f_]*\)\=[pP][+-]\=\d[0-9_]*\>"
syn match sableNumber "\<0[bB][01][01_]*\>"
syn match sableNumber "\<0[oO]\o[0-7_]*\>"
syn match sableNumber "\<\d[0-9_]*\(\.\d[0-9_]*\)\=\([eE][+-]\=\d[0-9_]*\)\=\>"

" Strings: escapes and \( interpolation \) in plain ones; raw ones
" (#"…"#, #"""…"""#) take neither. An interpolation has one line, even in a
" string of several; only such a string in it has more. The groups named after
" TOP are those left out of it, so the parentheses in one, which are balanced,
" say themselves what they are in.
syn match  sableEscape        contained "\\\([nrt0\\\"']\|u{\x\+}\)"
syn region sableInterpolation contained matchgroup=sableInterpolationDelimiter start="\\(.\@=" end=")" end="$"me=e-1 contains=TOP
syn region sableInterpolationParens contained containedin=sableInterpolation,sableInterpolationParens transparent start="(.\@=" end=")" end="$"me=e-1 contains=TOP
syn region sableString        start=+"+ skip=+\\\\\|\\"+ end=+"+ end=+$+ oneline contains=sableEscape,sableInterpolation,@Spell
syn region sableRawString     start=+\z(#\+\)"+ end=+"\z1+ end=+$+ oneline
" After the one-line forms: of two regions that start at a place, the last wins.
" A string of several lines ends at a '"""' that is the first text on its line;
" a raw one with text on its opening line, an error, at any. '#"""#' is the raw
" string of one quote.
syn region sableString        start=+"""+ end=+^\s*"""+ contains=sableEscape,sableInterpolation,@Spell
syn region sableRawString     start=+\z(#\+\)"""#\@!+ end=+^\s*"""\z1+
syn region sableRawString     start=+\z(#\+\)"""\(\s*[^#[:space:]]\)\@=+ end=+"""\z1+
syn match  sableChar          "'\([^'\\]\|\\.\|\\u{\x\+}\)'"

" Comments: '///', '//!' and '/** */' are documentation, '////' and '/**/' are
" not; block comments nest, and a '//' in one is nothing, so they are a group
" of their own.
syn keyword sableTodo contained TODO FIXME XXX NOTE
syn match   sableDocKeyword contained "\(//[/!]\s*-\s*\|^\s*\*\=\s*-\s*\)\@<=\([Pp]arameters\=\|[Rr]eturns\|[Tt]hrows\|[Nn]ote\|[Ww]arning\|[Pp]recondition\|[Cc]omplexity\)\>"
syn match   sableDocCode    contained "`[^`]*`"
syn match   sableComment    "//.*$" contains=sableTodo,@Spell
syn match   sableDocComment "//\(!\|//\@!\).*$" contains=sableTodo,sableDocKeyword,sableDocCode,@Spell
syn region  sableBlockComment start="/\*" end="\*/" contains=sableBlockComment,sableTodo,@Spell
syn region  sableDocComment matchgroup=sableDocComment start="/\*\*/\@!" end="\*/" contains=sableBlockComment,sableTodo,sableDocKeyword,sableDocCode,@Spell

syn sync minlines=200

hi def link sableConditional           Conditional
hi def link sableRepeat                Repeat
hi def link sableFlow                  Statement
hi def link sableStorage               StorageClass
hi def link sableInclude               Include
hi def link sableModifier              StorageClass
hi def link sableBoolean               Boolean
hi def link sableNone                  Constant
hi def link sableSelf                  Identifier
hi def link sableShorthand             Identifier
hi def link sableOperatorWord          Operator
hi def link sableReserved              Error
hi def link sableBuiltinType           Type
hi def link sableType                  Type
hi def link sableTypeDecl              Typedef
hi def link sableFunction              Function
hi def link sableAccessor              StorageClass
hi def link sableLabelName             Identifier
hi def link sableAttribute             PreProc
hi def link sableDirective             PreCondit
hi def link sableBuiltin               Macro
hi def link sableShebang               Comment
hi def link sableNumber                Number
hi def link sableString                String
hi def link sableRawString             String
hi def link sableChar                  Character
hi def link sableEscape                SpecialChar
hi def link sableInterpolationDelimiter Delimiter
hi def link sableTodo                  Todo
hi def link sableComment               Comment
hi def link sableBlockComment          Comment
hi def link sableDocComment            SpecialComment
hi def link sableDocKeyword            SpecialComment
hi def link sableDocCode               SpecialComment

let b:current_syntax = "sable"

let &cpo = s:cpo_save
unlet s:cpo_save

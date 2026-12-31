" Sable indentation, as `sable fmt` lays a file out: one level for the
" brackets opened on a line, whatever their number; one for a statement's
" continued lines; `case` one level in from its `match` or `switch`, and the
" statements after a `case …:` one more. The lines of a string or a block
" comment are left alone: their indentation is their text.
"
" The lines above are read once, by a small lexer of its own, so that it does
" not matter whether the buffer is highlighted, or by what. What they are made
" of is kept in b:sable_indent and read on from there.
"
" editors/emacs/sable-mode.el has the same rules, in the same order.
if exists("b:did_indent")
  finish
endif
let b:did_indent = 1

setlocal nocindent nosmartindent
setlocal indentexpr=SableIndent(v:lnum)
setlocal indentkeys=0{,0},0),0],0.,0?,!^F,o,O,e,0=case,0=default,0=catch,0=where

let b:undo_indent = "setlocal cindent< smartindent< indentexpr< indentkeys< | unlet! b:sable_indent"

if exists("*SableIndent")
  finish
endif

let s:cpo_save = &cpo
set cpo&vim

" What may stand before the keyword of a statement: a label, attributes, modifiers.
let s:before = '^\%(\h\w*:\s\+\)\=\%(@[0-9A-Za-z_.]\+\%(([^()]*)\)\=\s*\|\%(public\|private\|internal\|package\|static\|mutating\|nonmutating\|consuming\|override\|open\|final\|abstract\|required\|convenience\|unsafe\|async\|nonisolated\|prefix\|postfix\|const\|comptime\)\%((\w\+)\)\=\s\+\)*'
" A statement whose '{' opens its own body, from its first line's indentation.
let s:header = s:before . '\%(if\|guard\|while\|for\|switch\|match\|case\|do\|repeat\|region\|fn\|init\|subscript\|operator\|struct\|class\|actor\|protocol\|extension\|union\|enum\)\>'
" A token that no statement ends with, and one that none begins with
" (spec/lexical.md §4). A type's '&' touches its name.
let s:goes_on = '\%(=>\|->\|&&\|\s&\|[<>=!]=\|??\|<<\|[=:|+*/%<^-]\|\.\@<!\.\|\<\%(as\|is\|where\|in\|try\|await\)\)$'
let s:continues = '^\%([.?:=,+*/%&|^<>-]\|!=\|\%(as\|is\|where\|else\|catch\|unchecked\s\+as\)\>\)'

" How often the lexer's state is kept, to go on from after a change.
let s:every = 50

" An open bracket, or the file. 'base' is the line its closer is indented as,
" 'at' the line that has the indentation of where the text now is in it, and
" 'statement' the first line of the statement now in it.
function! s:Bracket(open, base) abort
  return {'open': a:open, 'base': a:base, 'at': a:base, 'statement': 0, 'first': '', 'arm': 0, 'end': ''}
endfunction

" Reads the line into 'scan', and gives what it is and where it goes: nowhere,
" if it has no code or begins in a string or a comment.
function! s:Read(scan, lnum, text) abort
  let stack = a:scan.stack
  let top = stack[-1]
  if top.open !=# '"' && top.open !=# '/'
    " Most lines: nothing, a comment, or code without a bracket or a string.
    let plain = matchstr(a:text, '^\s*\zs[^][(){}"''#/`]*')
    let rest = strpart(a:text, matchend(a:text, '^\s*') + strlen(plain), 2)
    if rest ==# '' || rest ==# '//'
      let line = {'code': substitute(plain, '\s\+$', '', ''), 'kind': ''}
      if line.code !=# ''
        call s:Begin(a:scan, line, a:lnum, line.code, '')
        let a:scan.last = line.code
      endif
      return line
    endif
  endif

  let line = {'inside': top.open ==# '"' || top.open ==# '/', 'code': '', 'kind': ''}
  let text = a:text
  let end = strlen(text)
  let i = line.inside ? 0 : matchend(text, '^\s*')
  let code = ''
  let placed = 0

  if text =~# '^\s*#\%(if\|elseif\|else\|endif\|error\|warning\)\>' && !line.inside
    let line.kind = '#'
    let line.place = s:Place(top, 0)
    return line
  endif

  while i < end
    let top = stack[-1]
    if top.open ==# '/'
      let at = match(text, '/\*\|\*/', i)
      if at < 0
        break
      endif
      let i = at + 2
      if text[at] ==# '/'
        call add(stack, {'open': '/'})
      else
        call remove(stack, -1)
      endif
      continue
    endif

    if top.open ==# '"'
      let at = match(text, top.stops, i)
      if at < 0
        if top.oneLine
          call remove(stack, -1)
        endif
        break
      endif
      if text[at] ==# '\'
        let i = at + 2
        if text[at + 1] ==# '('
          call add(stack, s:Bracket('(', a:lnum))
        endif
      elseif !top.oneLine && strpart(text, 0, at) !~# '^\s*$'
        " One of several lines ends at the first text of a line.
        let i = at + 1
      else
        let i = at + strlen(top.close)
        let code .= '"'
        call remove(stack, -1)
      endif
      continue
    endif

    let at = match(text, '[][(){}"''#/`]', i)
    if at < 0
      let at = end
    endif
    let code .= strpart(text, i, at - i)
    let i = at
    if at >= end
      break
    endif

    let char = text[at]
    if char ==# '/'
      if text[at + 1] ==# '/'
        break
      elseif text[at + 1] ==# '*'
        call add(stack, {'open': '/'})
        let i += 2
        continue
      endif
    endif

    " The first code of the line: where it stands is known by now.
    if !placed && !line.inside
      let placed = 1
      call s:Begin(a:scan, line, a:lnum, code, strpart(text, at))
    endif

    if char ==# '"' || char ==# '#'
      let quote = matchstr(text, '^#*"\%(""\)\=', at)
      if quote ==# ''
        let code .= char
        let i += 1
        continue
      endif
      let hashes = matchstr(quote, '^#*')
      let quotes = strpart(quote, strlen(hashes))
      if hashes !=# '' && strpart(text, at + strlen(quote), strlen(hashes)) ==# hashes
        " '#"""#' is the raw string of one quote.
        let quotes = '"'
        let quote = hashes . quotes
      endif
      let close = quotes . hashes
      call add(stack, {'open': '"', 'close': close, 'oneLine': quotes ==# '"', 'stops': hashes ==# '' ? '\\\|' . close : close})
      let code .= '"'
      let i += strlen(quote)
    elseif char ==# "'"
      let quoted = matchstr(text, '^''\%(\\u{\x*}\|\\.\|[^''\\]\)''', at)
      let code .= quoted ==# '' ? char : '"'
      let i += quoted ==# '' ? 1 : strlen(quoted)
    elseif char ==# '`'
      let quoted = matchstr(text, '^`[^`]*`', at)
      let code .= quoted ==# '' ? char : 'x'
      let i += quoted ==# '' ? 1 : strlen(quoted)
    elseif char ==# '/'
      let code .= char
      let i += 1
    elseif char =~# '[([{]'
      let top = stack[-1]
      let own = char ==# '{' && top.open !=# '(' && top.first =~# s:header && (top.statement == a:lnum || top.first !~# '=>')
      let opened = s:Bracket(char ==# '[' ? '(' : char, own ? top.statement : top.at)
      let opened.fields = char ==# '{' && !own && code =~# '\%(\<\u\w*\|>\)\s*$'
      call add(stack, opened)
      let code .= char
      let i += 1
    else
      if len(stack) > 1
        call remove(stack, -1)
      endif
      let code .= char
      let i += 1
    endif
  endwhile

  let code = substitute(code, '\s\+$', '', '')
  if !placed && code !=# '' && !line.inside
    call s:Begin(a:scan, line, a:lnum, code, '')
  endif

  let line.code = code
  if has_key(line, 'begins')
    let line.begins.first = substitute(code, '([^()]*)', '()', 'g')
    unlet line.begins
  endif
  if code !=# ''
    let a:scan.last = code
  endif
  return line
endfunction

" Where a line that begins in the bracket goes: as the closer of it, or some
" levels in from that.
function! s:Place(bracket, more) abort
  return [a:bracket.base, (a:bracket.base == 0 ? 0 : 1) + a:bracket.arm + a:more]
endfunction

" The first code of a line: what it is to the bracket it begins in.
function! s:Begin(scan, line, lnum, code, rest) abort
  let bracket = a:scan.stack[-1]
  let code = a:code . a:rest
  if code =~# '^[])}]'
    let a:line.kind = '}'
    let a:line.place = [bracket.base, 0]
    return
  endif

  if bracket.statement == 0 && get(bracket, 'fields', 0) && code =~# '^\h\w*:\%(\s\|$\)'
    let bracket.open = '('
  endif

  if bracket.open ==# '('
    let bracket.statement = a:lnum
    let bracket.at = a:lnum
    let a:line.place = s:Place(bracket, 0)
    return
  endif

  let last = a:scan.last
  " A 'case' after a comma is one more condition of an 'if' or a 'while'.
  let isCase = code =~# '^\%(case\|default\)\>' && !(last =~# ',$' && bracket.first =~# s:header && bracket.first !~# '^case\>')
  let more = 0
  if bracket.statement != 0 && !isCase
    " The statements of a 'case …:' go in from its first line.
    let label = bracket.first =~# '^\%(case\|default\)\>' && bracket.first !~# '=>' && last =~# ':$'
    if label || bracket.first =~# '^\%(case\|default\)\>[^:]*:\s' && bracket.first !~# '=>'
      let bracket.arm = 1
    elseif last =~# '}$' && (code =~# '^\%(else\|catch\)\>' || code =~# '^while\>' && bracket.first =~# '^\%(\h\w*:\s*\)\=repeat\>')
      let a:line.place = s:Place(bracket, 0)
      return
    elseif code =~# s:continues || last =~# s:goes_on || last =~# ',$' && bracket.first =~# s:header && bracket.first !~# '=>'
      let more = 1
    endif
  endif

  if isCase
    let bracket.arm = 0
    let a:line.kind = 'case'
  endif

  if !more
    let bracket.statement = a:lnum
    let bracket.first = code
    let a:line.begins = bracket
  endif
  let bracket.at = a:lnum
  let a:line.place = s:Place(bracket, more)
endfunction

" Reads the lines before 'lnum', on from those that are read and unchanged.
function! s:Scan(lnum) abort
  if !exists('b:sable_indent')
    let b:sable_indent = {'text': [], 'stack': [s:Bracket('{', 0)], 'last': '', 'saved': [], 'tick': 0}
  endif

  let scan = b:sable_indent
  let known = len(scan.text)
  if known > 0
    " Line by line, as '=' goes, nothing changed but the last line's
    " indentation; else the lines are compared.
    let text = getline(known)
    let changes = text ==# scan.text[-1] ? 0 : 1
    let same = substitute(text, '^\s*', '', '') ==# substitute(scan.text[-1], '^\s*', '', '')
    if known < a:lnum && same && b:changedtick == scan.tick + changes
      let scan.text[-1] = text
    elseif known >= a:lnum || getline(1, known) !=# scan.text
      " Back to the last stop before the first line that differs.
      let stop = min([known, a:lnum - 1]) / s:every
      while stop > 0 && (stop >= len(scan.saved) || getline(1, stop * s:every) !=# scan.text[: stop * s:every - 1])
        let stop -= 1
      endwhile
      let known = stop * s:every
      let scan.text = known == 0 ? [] : scan.text[: known - 1]
      let [scan.stack, scan.last] = deepcopy(scan.saved[stop])
      let scan.saved = scan.saved[: stop]
    endif
  endif

  while known < a:lnum - 1
    if known == len(scan.saved) * s:every
      call add(scan.saved, deepcopy([scan.stack, scan.last]))
    endif
    let known += 1
    call add(scan.text, getline(known))
    call s:Read(scan, known, scan.text[-1])
  endwhile
  let scan.tick = b:changedtick
  return scan
endfunction

function! SableIndent(lnum) abort
  let scan = s:Scan(a:lnum)
  let top = scan.stack[-1]
  if top.open ==# '"' || top.open ==# '/'
    return -1
  endif

  " The line itself; a comment goes where the code after it does.
  let ahead = {'stack': deepcopy(scan.stack), 'last': scan.last}
  let line = {}
  let lnum = a:lnum
  if getline(lnum) =~# '^\s*$'
    call s:Begin(ahead, line, lnum, '', '')
    let lnum = line('$') + 1
  endif
  while lnum <= line('$') && lnum < a:lnum + 200
    let line = s:Read(ahead, a:lnum, getline(lnum))
    if has_key(line, 'place')
      break
    endif
    let lnum += 1
  endwhile

  let place = has_key(line, 'place') ? line.place : s:Place(ahead.stack[-1], 0)
  if lnum != a:lnum && get(line, 'kind', '') ==# '}'
    " A comment before a '}' is in its body, and past the last case's.
    let place = [top.base, top.base == 0 ? 0 : 1]
  endif
  return (place[0] == 0 ? 0 : indent(place[0])) + place[1] * shiftwidth()
endfunction

let &cpo = s:cpo_save
unlet s:cpo_save

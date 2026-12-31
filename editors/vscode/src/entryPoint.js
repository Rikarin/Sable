// @ts-check
// Where a file's program starts, for the Run | Debug lens: the function of
// its module marked `@main`, else the one called `main`, as the compiler
// takes them. The text alone says it, so that the lens is there with the
// language server off, too.
"use strict";

/**
 * A place past a string that begins at `at`, with its hashes: past its closing
 * quotes, or the end of a line it may not go over (spec/lexical.md §6).
 * @param {string} text
 * @param {number} at
 */
function pastString(text, at) {
  const hashes = /#*/y;
  hashes.lastIndex = at;
  const raw = hashes.exec(text)?.[0] ?? "";
  let i = at + raw.length;
  // '#"""#' is the raw string of one quote.
  const isLong = text.startsWith('"""', i) && !(raw && text.startsWith(`"""${raw}`, i));
  const close = (isLong ? '"""' : '"') + raw;
  i += isLong ? 3 : 1;
  while (i < text.length) {
    if (text.startsWith(close, i) && (!isLong || /(^|[\r\n])[ \t]*$/.test(text.slice(text.lastIndexOf("\n", i - 1) + 1, i)))) {
      return i + close.length;
    }

    if (!isLong && /[\r\n]/.test(text[i])) {
      return i;
    }

    if (!raw && text[i] === "\\") {
      i = text[i + 1] === "(" ? pastHole(text, i + 2) : /[\r\n]/.test(text[i + 1] ?? "") ? i + 1 : i + 2;
    } else {
      i++;
    }
  }

  return text.length;
}

/**
 * A place past the `)` of a hole whose text begins at `at`, or the end of its line.
 * @param {string} text
 * @param {number} at
 */
function pastHole(text, at) {
  let depth = 1;
  let i = at;
  while (i < text.length && !/[\r\n]/.test(text[i])) {
    const past = pastText(text, i);
    if (past > i) {
      i = past;
      continue;
    }

    depth += text[i] === "(" ? 1 : text[i] === ")" ? -1 : 0;
    i++;
    if (depth === 0) {
      return i;
    }
  }

  return i;
}

/**
 * A place past the block comment, the string, the character or the quoted
 * name that begins at `at`; `at` where none does.
 * @param {string} text
 * @param {number} at
 */
function pastText(text, at) {
  if (text.startsWith("/*", at)) {
    let depth = 1;
    let i = at + 2;
    while (i < text.length && depth > 0) {
      const two = text.slice(i, i + 2);
      depth += two === "/*" ? 1 : two === "*/" ? -1 : 0;
      i += two === "/*" || two === "*/" ? 2 : 1;
    }

    return i;
  }

  if (text[at] === "'") {
    const character = /'(?:\\.|[^'\\\r\n])*'?/y;
    character.lastIndex = at;
    return at + (character.exec(text)?.[0].length ?? 0);
  }

  return /["#]/.test(text[at]) && /^#*"/.test(text.slice(at, at + 64)) ? pastString(text, at) : at;
}

/**
 * The line, counted from 0, of the function a file's program starts in;
 * undefined for a file of no program.
 * @param {string} text
 * @returns {number | undefined}
 */
function entryPoint(text) {
  let depth = 0;
  let line = 0;
  /** Whether an `@main` is before the declaration read now. */
  let marked = false;
  /** @type {number | undefined} */
  let named;
  const token = /@main(?![\p{L}\p{M}\p{N}_])|(?<![\p{L}\p{M}\p{N}_.`])(?:(fn)\s+`?([\p{L}_][\p{L}\p{M}\p{N}_]*)|let|var|const|struct|class|actor|union|enum|protocol|extension|alias|operator|import|module)(?![\p{L}\p{M}\p{N}_])/uy;
  let i = 0;
  while (i < text.length) {
    let past = text.startsWith("//", i) ? text.slice(i).search(/[\r\n]|$/) + i : pastText(text, i);
    if (past === i && depth === 0) {
      token.lastIndex = i;
      const found = token.exec(text);
      if (found) {
        past = token.lastIndex;
        if (found[0] === "@main") {
          marked = true;
        } else if (found[1] && marked) {
          return line;
        } else {
          marked = false;
          named ??= found[2] === "main" ? line : undefined;
        }
      }
    }

    if (past === i) {
      depth = Math.max(0, depth + ("([{".includes(text[i]) ? 1 : ")]}".includes(text[i]) ? -1 : 0));
      past = i + 1;
    }

    for (; i < past; i++) {
      line += text[i] === "\n" ? 1 : 0;
    }
  }

  return named;
}

module.exports = { entryPoint };

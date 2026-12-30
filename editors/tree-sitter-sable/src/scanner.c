/**
 * What of Sable a tree-sitter grammar cannot say by itself (spec/lexical.md):
 * the end of a statement at a newline (§4), a block comment, which nests
 * (§8), a raw string, closed by as many '#' as open it, and the text of a
 * string of several lines (§6). It keeps no state.
 */
#include "tree_sitter/parser.h"

enum TokenType {
  NEWLINE,
  BLOCK_COMMENT,
  RAW_STRING_LITERAL,
  MULTILINE_STRING_CONTENT,
  /* Never in a rule: valid only while the parser recovers from an error. */
  ERROR_SENTINEL,
};

void *tree_sitter_sable_external_scanner_create(void) { return NULL; }
void tree_sitter_sable_external_scanner_destroy(void *payload) { (void)payload; }
unsigned tree_sitter_sable_external_scanner_serialize(void *payload, char *buffer) {
  (void)payload;
  (void)buffer;
  return 0;
}
void tree_sitter_sable_external_scanner_deserialize(void *payload, const char *buffer, unsigned length) {
  (void)payload;
  (void)buffer;
  (void)length;
}

static void advance(TSLexer *lexer) { lexer->advance(lexer, false); }
static void skip(TSLexer *lexer) { lexer->advance(lexer, true); }

static bool is_space(int32_t c) { return c == ' ' || c == '\t' || c == '\n' || c == '\r' || c == '\f' || c == '\v' || c == 0xA0; }

static bool is_name_start(int32_t c) { return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_' || c == '`' || c > 0x7F; }

static bool is_name(int32_t c) { return is_name_start(c) || (c >= '0' && c <= '9'); }

/** The rest of a block comment, after its first slash and star; false where it has no end. */
static bool block_comment(TSLexer *lexer) {
  unsigned depth = 1;
  while (depth > 0) {
    if (lexer->eof(lexer)) {
      return false;
    }

    int32_t c = lexer->lookahead;
    advance(lexer);
    if (c == '/' && lexer->lookahead == '*') {
      advance(lexer);
      depth++;
    } else if (c == '*' && lexer->lookahead == '/') {
      advance(lexer);
      depth--;
    }
  }

  return true;
}

/** Whether what is ahead is this word, whole. */
static bool at_word(TSLexer *lexer, const char *word) {
  for (; *word != '\0'; word++) {
    if (lexer->lookahead != *word) {
      return false;
    }

    advance(lexer);
  }

  return !is_name(lexer->lookahead);
}

/**
 * Whether a line that begins with what is ahead goes on with the statement
 * before it: with '.', '?', ':', '->', '=>', ',', ')', ']', a binary operator,
 * 'else', 'catch' or 'where'. ('}' and ';' end a statement by themselves.)
 */
static bool continues(TSLexer *lexer) {
  int32_t c = lexer->lookahead;
  switch (c) {
    case '.': case '?': case ':': case ',': case ';': case ')': case ']': case '}':
    case '*': case '/': case '%': case '&': case '|': case '^': case '<': case '>': case '=':
      return true;
    case '!':
      advance(lexer);
      return lexer->lookahead == '=';
    case '+': case '-':
      // '++' or '--' against a name: Sable has neither, and it goes on with nothing.
      advance(lexer);
      if (lexer->lookahead != c) {
        return true;
      }

      advance(lexer);
      return !is_name_start(lexer->lookahead);
    case 'c':
      return at_word(lexer, "catch");
    case 'e':
      return at_word(lexer, "else");
    case 'w':
      return at_word(lexer, "where");
    default:
      return false;
  }
}

/** A raw string from its first '#', on one line or on several. */
static bool raw_string(TSLexer *lexer) {
  unsigned hashes = 0;
  while (lexer->lookahead == '#') {
    advance(lexer);
    hashes++;
  }

  if (lexer->lookahead != '"') {
    return false; // A directive, or a builtin.
  }

  advance(lexer);
  unsigned quotes = 1;
  while (quotes < 3 && lexer->lookahead == '"') {
    advance(lexer);
    quotes++;
  }

  // '#"""#' is the raw string of one quote, and '#""#' the empty one.
  unsigned closing = 0;
  while (quotes > 1 && closing < hashes && lexer->lookahead == '#') {
    advance(lexer);
    closing++;
  }

  if (closing == hashes) {
    lexer->mark_end(lexer);
    lexer->result_symbol = RAW_STRING_LITERAL;
    return true;
  }

  // The quotes that close it: three, or one. Two that open it are one and a quote of its text.
  unsigned wanted = quotes == 3 ? 3 : 1;
  unsigned run = 0;
  while (!lexer->eof(lexer)) {
    if (lexer->lookahead == '"') {
      advance(lexer);
      run++;
      continue;
    }

    if (lexer->lookahead == '#' && run >= wanted) {
      closing = 0;
      while (closing < hashes && lexer->lookahead == '#') {
        advance(lexer);
        closing++;
      }

      if (closing == hashes) {
        lexer->mark_end(lexer);
        lexer->result_symbol = RAW_STRING_LITERAL;
        return true;
      }
    } else if (wanted == 1 && lexer->lookahead == '\n') {
      return false;
    } else {
      advance(lexer);
    }

    run = 0;
  }

  return false;
}

/** The text of a string of several lines, up to an escape, an interpolation or its end. */
static bool multiline_text(TSLexer *lexer) {
  bool any = false;
  lexer->result_symbol = MULTILINE_STRING_CONTENT;
  while (!lexer->eof(lexer) && lexer->lookahead != '\\') {
    if (lexer->lookahead == '"') {
      lexer->mark_end(lexer);
      unsigned quotes = 0;
      while (quotes < 3 && lexer->lookahead == '"') {
        advance(lexer);
        quotes++;
      }

      if (quotes == 3) {
        return any;
      }
    } else {
      advance(lexer);
    }

    any = true;
    lexer->mark_end(lexer);
  }

  return any;
}

bool tree_sitter_sable_external_scanner_scan(void *payload, TSLexer *lexer, const bool *valid) {
  (void)payload;
  if (valid[ERROR_SENTINEL]) {
    // Every token is said to be valid: only those that begin as nothing else does.
    while (is_space(lexer->lookahead)) {
      skip(lexer);
    }

    if (lexer->lookahead == '#') {
      return raw_string(lexer);
    }

    if (lexer->lookahead == '/') {
      advance(lexer);
      if (lexer->lookahead == '*') {
        advance(lexer);
        lexer->result_symbol = BLOCK_COMMENT;
        return block_comment(lexer);
      }
    }

    return false;
  }

  if (valid[MULTILINE_STRING_CONTENT]) {
    return multiline_text(lexer);
  }

  // A newline ends the statement if what is on the next line does not go on
  // with it. It is a token of no text, so that the comments between are read
  // after it, as they are elsewhere.
  bool broken = false;
  lexer->mark_end(lexer);
  while (is_space(lexer->lookahead)) {
    broken = broken || lexer->lookahead == '\n' || lexer->lookahead == '\r';
    skip(lexer);
  }

  if (lexer->lookahead == '/') {
    advance(lexer);
    if (lexer->lookahead == '*') {
      advance(lexer);
      if (!broken || !valid[NEWLINE]) {
        bool closed = block_comment(lexer);
        lexer->mark_end(lexer);
        lexer->result_symbol = BLOCK_COMMENT;
        return closed;
      }

      if (!block_comment(lexer)) {
        return false;
      }
    } else if (lexer->lookahead == '/' && valid[NEWLINE]) {
      while (!lexer->eof(lexer) && lexer->lookahead != '\n') {
        advance(lexer);
      }
    } else {
      return false; // A division.
    }

    if (!valid[NEWLINE]) {
      return false;
    }

    // More comments, up to what the next line begins with.
    for (;;) {
      while (is_space(lexer->lookahead)) {
        broken = broken || lexer->lookahead == '\n' || lexer->lookahead == '\r';
        advance(lexer);
      }

      if (lexer->lookahead != '/') {
        break;
      }

      advance(lexer);
      if (lexer->lookahead == '/') {
        while (!lexer->eof(lexer) && lexer->lookahead != '\n') {
          advance(lexer);
        }
      } else if (lexer->lookahead == '*') {
        advance(lexer);
        if (!block_comment(lexer)) {
          return false;
        }
      } else {
        return false; // A line that begins with '/' goes on.
      }
    }
  } else if (lexer->lookahead == '#' && valid[RAW_STRING_LITERAL] && !(broken && valid[NEWLINE])) {
    return raw_string(lexer);
  }

  if (!broken || !valid[NEWLINE] || lexer->eof(lexer) || continues(lexer)) {
    return false;
  }

  lexer->result_symbol = NEWLINE;
  return true;
}

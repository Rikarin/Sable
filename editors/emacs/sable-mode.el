;;; sable-mode.el --- Major mode for the Sable language -*- lexical-binding: t; -*-

;; Version: 0.1.0
;; Package-Requires: ((emacs "29.1"))
;; Keywords: languages
;; URL: https://github.com/Rikarin/Sable

;;; Commentary:

;; Highlighting, indentation and comments for Sable (`.sb' files), and the
;; language server, `sable lsp', through Eglot:
;;
;;   (add-to-list 'load-path "/path/to/sable/editors/emacs")
;;   (require 'sable-mode)
;;   (add-hook 'sable-mode-hook #'eglot-ensure)   ; optional
;;
;; The keywords are those of the VS Code grammar
;; (editors/vscode/syntaxes/sable.tmLanguage.json); editors/test checks
;; that every keyword there is one here too.

;;; Code:

(require 'cl-lib)
(require 'rx)
(require 'subr-x)

(defgroup sable nil
  "The Sable programming language."
  :group 'languages
  :prefix "sable-")

(defcustom sable-indent-offset 4
  "Columns per level of indentation: four, as `sable fmt' writes."
  :type 'integer
  :safe #'integerp)

(defcustom sable-program "sable"
  "The `sable' binary, which serves the editor as `sable lsp'."
  :type 'string)

(defcustom sable-lsp-initialization-options
  '(:inlayHints (:enable t) :lints (:enable t))
  "What the language server is started with: inlay hints and lints, on or off.
Use `:json-false' for off."
  :type 'sexp)

(defconst sable--keywords
  '(;; Control flow.
    "if" "else" "guard" "match" "switch" "case" "default" "fallthrough"
    "while" "repeat" "for" "in" "break" "continue"
    "return" "throw" "yield" "try" "catch" "await" "defer" "do" "where"
    ;; Declarations.
    "fn" "let" "var" "const" "struct" "class" "actor" "union" "enum" "protocol"
    "extension" "alias" "associatedtype" "init" "deinit" "subscript" "operator"
    "region" "module" "import"
    ;; Modifiers.
    "public" "private" "internal" "package" "static" "mutating" "nonmutating"
    "override" "open" "final" "abstract" "required" "convenience" "lazy" "weak"
    "unowned" "async" "throws" "rethrows" "inout" "out" "consuming"
    "move" "unsafe" "unchecked" "comptime" "some" "any"
    "nonisolated" "prefix" "postfix" "using"
    ;; Operators spelled as words.
    "is" "as")
  "Sable's keywords.")

(defconst sable--constants '("true" "false" "none" "self" "Self" "super")
  "Words that name a value.")

(defconst sable--reserved
  '("typealias" "ref" "borrowing"
    "trait" "impl" "become" "effect" "handler" "where_clause" "do_notation")
  "Words reserved so that they are refused, or for later (spec/lexical.md §5).")

(defconst sable--builtin-types
  '("Int" "UInt" "I8" "I16" "I32" "I64" "I128" "U8" "U16" "U32" "U64" "U128"
    "F16" "F32" "F64"
    "Bool" "Char" "String" "Never" "Void")
  "The built-in types.")

(defun sable--name-p (word begin end)
  "Whether WORD, from BEGIN to END, is a name there though a keyword elsewhere.
It is one in backticks, after a `.' and as a label (spec/lexical.md §5), by the
rules of `names' in the VS Code grammar."
  (save-excursion
    (goto-char begin)
    (cond
     ((eq (char-before) ?`) (eq (char-after end) ?`))
     ((equal word "Self") nil)
     ((eq (char-before) ?.)
      (not (or (eq (char-before (1- begin)) ?.)
               (member word '("init" "self" "none")))))
     (t
      (skip-chars-backward " \t")
      (let ((starts (bolp))
            (listed (memq (char-before) '(?\( ?,))))
        (goto-char end)
        (skip-chars-forward " \t")
        (cond
         ((eq (char-after) ?:)
          (if starts
              (not (equal word "default"))
            (and listed (not (member word '("true" "false"))))))
         ;; A parameter's label before its name: `in place: Int'.
         ((and listed (> (point) end) (not (member word '("let" "var" "case"))))
          (skip-chars-forward "A-Za-z0-9_")
          (skip-chars-forward " \t")
          (eq (char-after) ?:))))))))

(defun sable--word-matcher (regexp)
  "A font-lock matcher of REGEXP, whose first group is a word that is no name."
  (lambda (limit)
    (let ((found nil))
      (while (and (not found) (re-search-forward regexp limit t))
        (setq found (not (sable--name-p (match-string-no-properties 1) (match-beginning 1) (match-end 1)))))
      found)))

(defconst sable--font-lock-keywords
  `((,(rx bol (* space) "#" (or "if" "elseif" "else" "endif" "error" "warning") word-end) . font-lock-preprocessor-face)
    (,(rx "@" (any alpha "_") (* (any alnum "_"))) . font-lock-preprocessor-face)
    (,(rx "///" (* space) "-" (* space)
          (group (or (seq (any "Pp") "arameter" (? "s"))
                     (seq (any "Rr") "eturns") (seq (any "Tt") "hrows") (seq (any "Nn") "ote")
                     (seq (any "Ww") "arning") (seq (any "Pp") "recondition") (seq (any "Cc") "omplexity")))
          symbol-end)
     1 'font-lock-doc-markup-face prepend)
    ;; Before the keywords: `fn default()' declares a name.
    (,(rx symbol-start "fn" (+ space) (group (? "`") (any alpha "_") (* (any alnum "_")) (? "`")))
     1 font-lock-function-name-face)
    (,(sable--word-matcher (regexp-opt sable--reserved 'symbols)) . font-lock-warning-face)
    (,(sable--word-matcher (regexp-opt sable--keywords 'symbols)) . font-lock-keyword-face)
    (,(sable--word-matcher (regexp-opt sable--constants 'symbols)) . font-lock-constant-face)
    (,(regexp-opt sable--builtin-types 'symbols) . font-lock-type-face)
    ;; An accessor's name, where an accessor begins: `get {', `set(v) {', `get =>'.
    (,(sable--word-matcher
       (rx symbol-start (group (or "get" "set" "willSet" "didSet")) symbol-end (* space)
           (? "(" (* space) (+ (any alnum "_")) (* space) ")" (* space)) (or "{" "=>")))
     1 font-lock-keyword-face)
    ;; A closure's parameters by position: `$0', `$1'.
    (,(rx "$" (+ digit)) . font-lock-variable-name-face)
    (,(rx symbol-start (or "struct" "class" "actor" "union" "enum" "protocol" "alias" "associatedtype" "extension")
          (+ space) (group (any alpha "_") (* (any alnum "_" "."))))
     1 font-lock-type-face)
    (,(rx symbol-start (or "let" "var" "const") (+ space) (group (any lower "_") (* (any alnum "_"))))
     1 font-lock-variable-name-face)
    (,(rx symbol-start (or (seq "0x" (any hex) (* (any hex "_"))
                                (? (? "." (any hex) (* (any hex "_")))
                                   (any "pP") (? (any "+-")) digit (* (any digit "_"))))
                           (seq "0b" (any "01") (* (any "01_")))
                           (seq "0o" (any "0-7") (* (any "0-7_")))
                           (seq digit (* (any digit "_"))
                                (? "." digit (* (any digit "_")))
                                (? (any "eE") (? (any "+-")) digit (* (any digit "_")))))
          symbol-end)
     . font-lock-constant-face)
    (,(rx symbol-start upper (* (any alnum "_")) symbol-end) . font-lock-type-face))
  "What `sable-mode' highlights, beyond strings and comments.")

(defvar sable-mode-syntax-table
  (let ((table (make-syntax-table)))
    ;; `//' to the end of the line, and `/* */', which nests.
    (modify-syntax-entry ?/ ". 124b" table)
    (modify-syntax-entry ?* ". 23n" table)
    (modify-syntax-entry ?\n "> b" table)
    (modify-syntax-entry ?\" "\"" table)
    (modify-syntax-entry ?' "\"" table)
    (modify-syntax-entry ?\\ "\\" table)
    (modify-syntax-entry ?_ "_" table)
    (dolist (char '(?+ ?- ?= ?< ?> ?& ?| ?! ?% ?^ ?~ ??))
      (modify-syntax-entry char "." table))
    (modify-syntax-entry ?@ "'" table)
    (modify-syntax-entry ?# "'" table)
    table)
  "Syntax table for `sable-mode'.")

;; ---- Strings --------------------------------------------------------------
;;
;; A syntax table has `"' alone.  Of a `"""' string and a raw one, `#"…"#' and
;; `#"""…"""#', the first and the last character are string fences: a `"'
;; between two fences is text.

(defconst sable--string-start (rx (group (* "#")) (or (group "\"\"\"") "\""))
  "What begins a string: its hashes, group 1, and three quotes, group 2.")

(defun sable--propertize-string (begin from limit)
  "Give the string that begins at BEGIN its syntax, from FROM to LIMIT at most.
Point is left after its end, or at LIMIT where that is in it."
  (goto-char begin)
  (looking-at sable--string-start)
  (let* ((hashes (match-string-no-properties 1))
         (raw (not (string-empty-p hashes)))
         ;; `#"""#' is the raw string of one `"'.
         (long (and (match-beginning 2)
                    (not (and raw (eq (char-after (match-end 0)) ?#)
                              (save-excursion
                                (goto-char (match-end 0))
                                (looking-at-p hashes))))))
         (from (max from (+ (match-end 1) (if long 3 1))))
         (stop (if long limit (min limit (line-end-position))))
         (end nil))
    (goto-char from)
    (if (not raw)
        ;; A backslash and what it escapes are passed over together.
        (while (and (not end) (re-search-forward "\\\\\\(?:.\\|\n\\)\\|\"\"\"" limit t))
          (unless (eq (char-after (match-beginning 0)) ?\\)
            (setq end (point))))
      (setq end (search-forward (concat (if long "\"\"\"" "\"") hashes) stop t))
      ;; One without an end ends with its line.
      (when (and (not end) (not long) (< stop limit))
        (setq end (1+ stop)))
      ;; A backslash escapes nothing.
      (goto-char from)
      (while (search-forward "\\" (or end limit) t)
        (put-text-property (1- (point)) (point) 'syntax-table (string-to-syntax "."))))
    (when end
      (put-text-property (1- end) end 'syntax-table (string-to-syntax "|")))
    (goto-char (or end limit))))

(defun sable--syntax-propertize (start end)
  "Give the raw and the multi-line strings from START to END their syntax."
  (let ((state (syntax-ppss start)))
    (goto-char start)
    ;; START is the beginning of a line, perhaps in such a string.
    (when (eq (nth 3 state) t)
      (sable--propertize-string (nth 8 state) start end))
    (while (re-search-forward sable--string-start end t)
      (let* ((begin (match-beginning 0))
             (fenced (or (match-beginning 2) (> (match-end 1) begin)))
             (state (save-excursion (syntax-ppss begin))))
        (cond
         ((or (nth 3 state) (nth 4 state)) (goto-char (1+ begin)))
         (fenced
          (put-text-property begin (1+ begin) 'syntax-table (string-to-syntax "|"))
          (sable--propertize-string begin begin end)))))))

(defun sable--doc-comment-face (state)
  "The face of a comment or string at STATE: `///' is documentation."
  (if (and (nth 4 state)
           (save-excursion
             (goto-char (nth 8 state))
             (looking-at-p "///")))
      font-lock-doc-face
    (if (nth 3 state) font-lock-string-face font-lock-comment-face)))

;; ---- Indentation ----------------------------------------------------------
;;
;; As `sable fmt' lays a file out: one level for the brackets opened on a line,
;; whatever their number; one for a statement's continued lines; `case' one
;; level in from its `match' or `switch', and the statements after a `case …:'
;; one more.  The lines of a string or a block comment are left alone: their
;; indentation is their text.
;;
;; A small lexer reads the lines above, since a syntax table has no `"""' and
;; no raw strings.  editors/vim/indent/sable.vim has the same rules, in the
;; same order.

(defconst sable--before
  (concat "\\`\\(?:[A-Za-z_][A-Za-z0-9_]*:[ \t]+\\)?"
          "\\(?:@[A-Za-z0-9_.]+\\(?:([^()]*)\\)?[ \t]*"
          "\\|\\(?:public\\|private\\|internal\\|package\\|static\\|mutating\\|nonmutating"
          "\\|consuming\\|override\\|open\\|final\\|abstract\\|required\\|convenience"
          "\\|unsafe\\|async\\|nonisolated\\|prefix\\|postfix\\|const\\|comptime\\)"
          "\\(?:([a-z]+)\\)?[ \t]+\\)*")
  "What may stand before a statement's keyword: a label, attributes, modifiers.")

(defconst sable--header
  (concat sable--before
          "\\(?:if\\|guard\\|while\\|for\\|switch\\|match\\|case\\|do\\|repeat\\|region"
          "\\|fn\\|init\\|subscript\\|operator\\|struct\\|class\\|actor\\|protocol"
          "\\|extension\\|union\\|enum\\)\\>")
  "A statement whose `{' opens its own body, from its first line's indentation.")

;; spec/lexical.md, section 4.  A type's `&' touches its name.
(defconst sable--goes-on
  (concat "\\(?:=>\\|->\\|&&\\|[ \t]&\\|[<>=!]=\\|\\?\\?\\|[=:|+*/%<^-]"
          "\\|\\(?:\\`\\|[^.]\\)\\.\\|\\<\\(?:as\\|is\\|where\\|in\\|try\\|await\\)\\)\\'")
  "A token that no statement ends with.")

(defconst sable--continues
  "\\`\\(?:[.?:=,+*/%&|^<>-]\\|!=\\|\\(?:as\\|is\\|where\\|else\\|catch\\|unchecked[ \t]+as\\)\\>\\)"
  "A token that no statement begins with.")

(defconst sable--case "\\`\\(?:case\\|default\\)\\>"
  "The first line of a case.")

;; An open bracket, or the file; or a string or a comment that is open, whose
;; OPEN is a `"' or a `/', with the text that CLOSE it.  BASE is the line the
;; closer is indented as, AT the line that has the indentation of where the
;; text now is in it, STATEMENT the first line of the statement now in it,
;; FIRST the code of that, ARM the levels a case adds, and FIELDS whether it
;; may be a value's, `Point { x: 1 }'.
(cl-defstruct (sable--bracket (:copier sable--copy-bracket))
  open (base 0) (at 0) (statement 0) (first "") (arm 0) fields close)

;; What the lines so far are made of: the brackets open after them, innermost
;; first, the last code there was, and the indentation of each line.
(cl-defstruct sable--scan
  (stack (list (make-sable--bracket :open ?{))) (last "") (columns (make-hash-table)))

(defun sable--place (bracket more)
  "Where a line in BRACKET goes, MORE levels in: a line, and levels from it."
  (cons (sable--bracket-base bracket)
        (+ (if (zerop (sable--bracket-base bracket)) 0 1) (sable--bracket-arm bracket) more)))

(defun sable--begin (scan number code)
  "The place of the line NUMBER of SCAN, whose first code is CODE.
A closing bracket's has no levels."
  (let* ((bracket (car (sable--scan-stack scan)))
         (statement (sable--bracket-statement bracket))
         (first (sable--bracket-first bracket))
         (last (sable--scan-last scan))
         (more 0))
    (cond
     ((string-match-p "\\`[])}]" code)
      (cons (sable--bracket-base bracket) 'closes))
     ((progn
        (when (and (zerop statement) (sable--bracket-fields bracket)
                   (string-match-p "\\`[A-Za-z_][A-Za-z0-9_]*:\\(?:[ \t]\\|\\'\\)" code))
          (setf (sable--bracket-open bracket) ?\())
        (eq (sable--bracket-open bracket) ?\())
      (setf (sable--bracket-statement bracket) number
            (sable--bracket-at bracket) number)
      (sable--place bracket 0))
     ((and (string-suffix-p "}" last)
           (not (zerop statement))
           (or (string-match-p "\\`\\(?:else\\|catch\\)\\>" code)
               (and (string-match-p "\\`while\\>" code)
                    (string-match-p "\\`\\(?:[A-Za-z_][A-Za-z0-9_]*:[ \t]*\\)?repeat\\>" first))))
      (sable--place bracket 0))
     (t
      (cond
       ;; A `case' after a comma is one more condition of an `if' or a `while'.
       ((and (string-match-p sable--case code)
             (not (and (string-suffix-p "," last)
                       (string-match-p sable--header first)
                       (not (string-match-p sable--case first)))))
        (setf (sable--bracket-arm bracket) 0))
       ((zerop statement))
       ;; The statements of a `case …:' go in from its first line.
       ((and (string-match-p sable--case first)
             (not (string-match-p "=>" first))
             (or (string-suffix-p ":" last)
                 (string-match-p "\\`\\(?:case\\|default\\)\\>[^:]*:[ \t]" first)))
        (setf (sable--bracket-arm bracket) 1))
       ((or (string-match-p sable--continues code)
            (string-match-p sable--goes-on last)
            (and (string-suffix-p "," last)
                 (string-match-p sable--header first)
                 (not (string-match-p "=>" first))))
        (setq more 1)))
      (when (zerop more)
        (setf (sable--bracket-statement bracket) number
              (sable--bracket-first bracket) code))
      (setf (sable--bracket-at bracket) number)
      (sable--place bracket more)))))

(defun sable--at (regexp text index)
  "What REGEXP matches in TEXT at INDEX, or nil."
  (and (eq (string-match regexp text index) index) (match-string 0 text)))

(defun sable--read (scan number text)
  "Read TEXT, the line NUMBER, into SCAN, and return its place.
It is nil for a line without code, and for one that begins in a string or a
comment."
  (let* ((case-fold-search nil)
         (indentation (string-match "[^ \t]\\|\\'" text))
         (inside (memq (sable--bracket-open (car (sable--scan-stack scan))) '(?\" ?/)))
         (index (if inside 0 indentation))
         (end (length text))
         (code "")
         (place nil))
    (puthash number indentation (sable--scan-columns scan))
    (if (and (not inside)
             (sable--at "#\\(?:if\\|elseif\\|else\\|endif\\|error\\|warning\\)\\>" text index))
        (sable--place (car (sable--scan-stack scan)) 0)
      (while (< index end)
        (let* ((top (car (sable--scan-stack scan)))
               (open (sable--bracket-open top)))
          (cond
           ((eq open ?/)
            (let ((at (string-match "/\\*\\|\\*/" text index)))
              (setq index (if at (+ at 2) end))
              (cond ((not at))
                    ((eq (aref text at) ?/) (push (make-sable--bracket :open ?/) (sable--scan-stack scan)))
                    (t (pop (sable--scan-stack scan))))))
           ((eq open ?\")
            (let* ((close (sable--bracket-close top))
                   (raw (string-suffix-p "#" close))
                   (at (string-match (if raw close (concat "\\\\\\|" close)) text index)))
              (cond
               ((not at)
                ;; A string on one line ends with it, closed or not.
                (unless (string-prefix-p "\"\"\"" close)
                  (pop (sable--scan-stack scan)))
                (setq index end))
               ((eq (aref text at) ?\\)
                (setq index (+ at 2))
                (when (and (< (1+ at) end) (eq (aref text (1+ at)) ?\())
                  (push (make-sable--bracket :open ?\( :base number :at number) (sable--scan-stack scan))))
               (t
                (setq index (+ at (length close))
                      code (concat code "\""))
                (pop (sable--scan-stack scan))))))
           (t
            (let* ((at (or (string-match "[][(){}\"'#/`]" text index) end))
                   (char (and (< at end) (aref text at)))
                   (next (and (< (1+ at) end) (aref text (1+ at))))
                   (quoted nil))
              (setq code (concat code (substring text index at))
                    index at)
              (cond
               ((null char))
               ((and (eq char ?/) (eq next ?/)) (setq index end))
               ((and (eq char ?/) (eq next ?*))
                (push (make-sable--bracket :open ?/) (sable--scan-stack scan))
                (setq index (+ at 2)))
               (t
                ;; The first code of the line: where it stands is known by now.
                (unless (or place inside)
                  (setq place (sable--begin scan number (concat code (substring text at)))))
                (setq index (1+ at))
                (cond
                 ((and (memq char '(?\" ?#)) (setq quoted (sable--at "#*\"\\(?:\"\"\\)?" text at)))
                  (let ((quotes (string-trim-left quoted "#+")))
                    (push (make-sable--bracket
                           :open ?\"
                           :close (concat quotes (make-string (- (length quoted) (length quotes)) ?#)))
                          (sable--scan-stack scan)))
                  (setq index (+ at (length quoted))
                        code (concat code "\"")))
                 ((and (eq char ?') (setq quoted (sable--at "'\\(?:\\\\u{[0-9A-Fa-f]*}\\|\\\\.\\|[^'\\]\\)'" text at)))
                  (setq index (+ at (length quoted))
                        code (concat code "\"")))
                 ((and (eq char ?`) (setq quoted (sable--at "`[^`]*`" text at)))
                  (setq index (+ at (length quoted))
                        code (concat code "x")))
                 ((memq char '(?\( ?\[ ?{))
                  (let* ((top (car (sable--scan-stack scan)))
                         (own (and (eq char ?{)
                                   (not (eq (sable--bracket-open top) ?\())
                                   (string-match-p sable--header (sable--bracket-first top))
                                   (or (= (sable--bracket-statement top) number)
                                       (not (string-match-p "=>" (sable--bracket-first top))))))
                         (base (if own (sable--bracket-statement top) (sable--bracket-at top))))
                    (push (make-sable--bracket
                           :open (if (eq char ?{) ?{ ?\()
                           :base base :at base
                           :fields (and (eq char ?{) (not own)
                                        (string-match-p "\\(?:\\<[A-Z][A-Za-z0-9_]*\\|>\\)[ \t]*\\'" code)))
                          (sable--scan-stack scan)))
                  (setq code (concat code (string char))))
                 (t
                  (when (and (memq char '(?\) ?\] ?})) (cdr (sable--scan-stack scan)))
                    (pop (sable--scan-stack scan)))
                  (setq code (concat code (string char))))))))))))
      (setq code (string-trim-right code))
      (unless (string-empty-p code)
        (unless (or place inside)
          (setq place (sable--begin scan number code)))
        ;; The statement's code, now without its comments and the text of its strings.
        (dolist (bracket (sable--scan-stack scan))
          (when (= (sable--bracket-statement bracket) number)
            (setf (sable--bracket-first bracket)
                  (replace-regexp-in-string "([^()]*)" "()" code))))
        (setf (sable--scan-last scan) code))
      place)))

(defun sable--line ()
  "The text of the line at point."
  (buffer-substring-no-properties (line-beginning-position) (line-end-position)))

(defun sable--scan-before ()
  "What the lines before the one at point are made of."
  (let ((scan (make-sable--scan))
        (end (line-beginning-position))
        (number 0))
    (save-excursion
      (goto-char (point-min))
      (while (< (point) end)
        (setq number (1+ number))
        (sable--read scan number (sable--line))
        (forward-line)))
    scan))

(defun sable--indentation (scan number)
  "The column for the line at point, NUMBER, after the lines of SCAN.
It is nil in a string or a comment, whose lines stay as they are."
  (let* ((case-fold-search nil)
         (top (car (sable--scan-stack scan)))
         (ahead (make-sable--scan :stack (mapcar #'sable--copy-bracket (sable--scan-stack scan))
                                  :last (sable--scan-last scan)))
         (lines 0)
         (place nil))
    (unless (memq (sable--bracket-open top) '(?\" ?/))
      (if (string-blank-p (sable--line))
          (setq place (sable--begin ahead number ""))
        ;; A comment goes where the code after it does.
        (save-excursion
          (while (and (not (setq place (sable--read ahead number (sable--line))))
                      (< (setq lines (1+ lines)) 200)
                      (zerop (forward-line))
                      (not (eobp))))))
      (setq place (or place (sable--place (car (sable--scan-stack ahead)) 0)))
      (when (eq (cdr place) 'closes)
        ;; A comment before a `}' is in its body, and past the last case's.
        (setq place (if (zerop lines)
                        (cons (car place) 0)
                      (cons (sable--bracket-base top) (if (zerop (sable--bracket-base top)) 0 1)))))
      (+ (gethash (car place) (sable--scan-columns scan) 0)
         (* sable-indent-offset (cdr place))))))

(defun sable-indent-line ()
  "Indent the line as `sable fmt' does; leave one in a string or a comment."
  (interactive)
  (let ((column (save-excursion
                  (beginning-of-line)
                  (sable--indentation (sable--scan-before) (line-number-at-pos))))
        (offset (- (current-column) (current-indentation))))
    (if (null column)
        'noindent
      (indent-line-to column)
      (when (> offset 0)
        (move-to-column (+ column offset))))))

(defun sable-indent-region (start end)
  "Indent the lines from START to END, reading the lines before them once."
  (save-excursion
    (goto-char start)
    (beginning-of-line)
    (let ((scan (sable--scan-before))
          (number (line-number-at-pos))
          (end (copy-marker end)))
      (while (and (< (point) end) (not (eobp)))
        (let ((column (sable--indentation scan number)))
          (when column
            (if (string-blank-p (sable--line))
                (delete-region (line-beginning-position) (line-end-position))
              (indent-line-to column)
              (beginning-of-line))))
        (sable--read scan number (sable--line))
        (setq number (1+ number))
        (forward-line))
      (set-marker end nil))))

;;;###autoload
(define-derived-mode sable-mode prog-mode "Sable"
  "Major mode for editing Sable source."
  :syntax-table sable-mode-syntax-table
  (setq-local comment-start "// ")
  (setq-local comment-end "")
  (setq-local comment-start-skip (rx (or (seq "/" (+ "/")) (seq "/" (+ "*"))) (* space)))
  (setq-local indent-tabs-mode nil)
  (setq-local tab-width sable-indent-offset)
  (setq-local indent-line-function #'sable-indent-line)
  (setq-local indent-region-function #'sable-indent-region)
  (setq-local electric-indent-chars (append "{}()[]" electric-indent-chars))
  (setq-local syntax-propertize-function #'sable--syntax-propertize)
  (setq-local font-lock-defaults
              (list sable--font-lock-keywords nil nil nil nil
                    (cons 'font-lock-syntactic-face-function #'sable--doc-comment-face))))

;;;###autoload
(add-to-list 'auto-mode-alist '("\\.sb\\'" . sable-mode))

;;;###autoload
(add-to-list 'interpreter-mode-alist '("sable" . sable-mode))

;; The language server, for Eglot (built into Emacs 29).
(with-eval-after-load 'eglot
  (defvar eglot-server-programs)
  (add-to-list 'eglot-server-programs
               `(sable-mode . (,sable-program "lsp" :initializationOptions ,sable-lsp-initialization-options))))

(provide 'sable-mode)

;;; sable-mode.el ends here

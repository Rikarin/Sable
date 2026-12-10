// @ts-check
// Typing `///` above a declaration inserts a doc comment's skeleton: the
// server's `sable/onAutoInsert` answers the third `/` with a snippet, which
// places the cursor on the summary, as vscode-csharp's onAutoInsert does.
// (Enter inside a `///` block continues it by language-configuration.json.)
"use strict";

const vscode = require("vscode");

/** The characters the server is asked about. */
const triggers = ["/"];

/** @param {vscode.ExtensionContext} context */
function register(context) {
  context.subscriptions.push(vscode.workspace.onDidChangeTextDocument((event) => onChange(event)));
}

/**
 * A character typed into the active editor's Sable file: what the server
 * inserts for it, if anything.
 * @param {vscode.TextDocumentChangeEvent} event
 */
async function onChange(event) {
  const document = event.document;
  const editor = vscode.window.activeTextEditor;
  if (document.languageId !== "sable" || editor?.document !== document || event.contentChanges.length !== 1) {
    return;
  }

  // An undo or a redo puts back text, not a character typed: a redone '/'
  // would otherwise bring back the skeleton the undo took away.
  if (event.reason === vscode.TextDocumentChangeReason.Undo || event.reason === vscode.TextDocumentChangeReason.Redo) {
    return;
  }

  const change = event.contentChanges[0];
  if (change.rangeLength !== 0 || !triggers.includes(change.text)) {
    return;
  }

  const client = require("./client").running();
  if (!client) {
    return;
  }

  const version = document.version;
  const position = { line: change.range.start.line, character: change.range.start.character + change.text.length };
  /** @type {{ textEdit: { range: { start: { line: number, character: number }, end: { line: number, character: number } }, newText: string }, textEditFormat: number } | null} */
  let answer = null;
  try {
    answer = await client.sendRequest("sable/onAutoInsert", { textDocument: { uri: document.uri.toString() }, position, character: change.text });
  } catch {
    return;
  }

  // Typed on meanwhile: the answer is for text that is gone.
  if (!answer || document.version !== version || vscode.window.activeTextEditor !== editor) {
    return;
  }

  const { start, end } = answer.textEdit.range;
  const range = new vscode.Range(start.line, start.character, end.line, end.character);
  if (answer.textEditFormat === 2) {
    await editor.insertSnippet(new vscode.SnippetString(answer.textEdit.newText), range, { undoStopBefore: false, undoStopAfter: true });
  } else {
    await editor.edit((builder) => builder.replace(range, answer.textEdit.newText), { undoStopBefore: false, undoStopAfter: true });
  }
}

module.exports = { register, onChange };

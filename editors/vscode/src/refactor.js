// @ts-check
// The refactorings that need to be told something no place says: a
// function's new signature, and where a declaration is moved to. The
// server offers each as a code action whose command is here; what the user
// answers goes back as the server's own command, `sable.refactor`, which
// makes the edit or says why it cannot.
"use strict";

const vscode = require("vscode");
const path = require("path");
const sable = require("./sable");

/**
 * What the server's action says: the place, and which refactoring.
 * @typedef {{ uri: string, range: unknown, id: string, parameters?: string }} Asked
 */

/** @param {vscode.ExtensionContext} context */
function register(context) {
  context.subscriptions.push(
    vscode.commands.registerCommand("sable.changeSignature", (/** @type {Asked} */ asked) => changeSignature(asked)),
    vscode.commands.registerCommand("sable.moveDeclaration", (/** @type {Asked} */ asked) => moveDeclaration(asked)),
  );
}

/**
 * Has the server make the refactoring, with what the user said.
 * @param {Asked} asked
 * @param {Record<string, unknown>} options
 */
function apply(asked, options) {
  return vscode.commands.executeCommand("sable.refactor", { uri: asked.uri, range: asked.range, id: asked.id, options });
}

/**
 * The names of a parameter list's parameters, and which have a default.
 * @param {string} list
 */
function parametersOf(list) {
  /** @type {string[]} */
  const parts = [];
  let depth = 0;
  let quoted = false;
  let current = "";
  for (let i = 0; i < list.length; i++) {
    const c = list[i];
    if (quoted) {
      quoted = c !== '"';
      if (c === "\\") {
        current += c + (list[++i] ?? "");
        continue;
      }
    } else if (c === '"') {
      quoted = true;
    } else if ("([{<".includes(c)) {
      depth++;
    } else if (")]}".includes(c) || (c === ">" && !"-=".includes(list[i - 1] ?? ""))) {
      depth--;
    } else if (c === "," && depth === 0) {
      parts.push(current);
      current = "";
      continue;
    }

    current += c;
  }

  parts.push(current);
  return parts
    .filter((part) => part.trim())
    .map((part) => ({
      name: part.slice(0, part.indexOf(":")).trim().split(/\s+/).pop() ?? "",
      hasDefault: /[^=!<>]=[^=>]/.test(part),
    }));
}

/** @param {Asked} asked */
async function changeSignature(asked) {
  const title = "Change the signature";
  const before = asked.parameters ?? "";
  const parameters = await vscode.window.showInputBox({
    title,
    prompt: "The parameters it has after: reordered, added, removed, renamed, with other labels or defaults",
    value: before,
  });
  if (parameters === undefined || parameters === before) {
    return;
  }

  // A name that was not there is a new parameter, or one of those that are
  // gone under another name.
  const old = parametersOf(before).map((p) => p.name);
  const now = parametersOf(parameters);
  let gone = old.filter((name) => !now.some((p) => p.name === name));
  /** @type {Record<string, string>} */
  const renames = {};
  /** @type {Record<string, string>} */
  const values = {};
  for (const { name, hasDefault } of now.filter((p) => !old.includes(p.name))) {
    if (gone.length > 0) {
      const isNew = `${name} is a new parameter`;
      const choice = await vscode.window.showQuickPick([...gone.map((g) => `${name} was ${g}`), isNew], { title });
      if (choice === undefined) {
        return;
      }

      const was = gone.find((g) => choice === `${name} was ${g}`);
      if (was !== undefined) {
        renames[name] = was;
        gone = gone.filter((g) => g !== was);
        continue;
      }
    }

    const value = await vscode.window.showInputBox({
      title,
      prompt: hasDefault ? `What the calls pass for ${name} (empty: its default)` : `What the calls pass for ${name}`,
      validateInput: (text) => (hasDefault || text.trim() ? undefined : "the calls there are need a value"),
    });
    if (value === undefined) {
      return;
    }

    if (value.trim()) {
      values[name] = value.trim();
    }
  }

  await apply(asked, { parameters, renames, values });
}

/** @param {Asked} asked */
async function moveDeclaration(asked) {
  const title = "Move the declaration";
  const from = vscode.Uri.parse(asked.uri);
  const isManifest = (/** @type {vscode.Uri} */ file) => ["package.sb", "workspace.sb"].includes(path.basename(file.fsPath));
  const files = (await vscode.workspace.findFiles("**/*.sb", sable.EXCLUDE_GLOB)).filter((file) => file.fsPath !== from.fsPath && !isManifest(file));
  const isNew = "A new file…";
  const choice = await vscode.window.showQuickPick(
    [{ label: isNew, file: "" }, ...files.map((file) => ({ label: vscode.workspace.asRelativePath(file), file: file.fsPath })).sort((a, b) => (a.label < b.label ? -1 : 1))],
    { title, placeHolder: "The file it goes to" },
  );
  if (!choice) {
    return;
  }

  let to = choice.file;
  if (!to) {
    const name = await vscode.window.showInputBox({
      title,
      prompt: `The new file, from ${path.basename(path.dirname(from.fsPath))}/`,
      validateInput: (text) => (text.trim().endsWith(".sb") ? undefined : "a file named .sb"),
    });
    if (!name) {
      return;
    }

    to = path.resolve(path.dirname(from.fsPath), name.trim());
  }

  await apply(asked, { to });
}

module.exports = { register, changeSignature, moveDeclaration, parametersOf };

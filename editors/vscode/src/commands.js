// @ts-check
// Commands, the Run | Debug code lens over `main`, and the "Explain" quick
// fix on every diagnostic that has a code.
"use strict";

const vscode = require("vscode");
const path = require("path");
const sable = require("./sable");
const client = require("./client");
const tasks = require("./tasks");
const { entryPoint } = require("./entryPoint");

/** The scheme of the pages Explain opens: `sable-explain:S3004.md`. */
const PAGES = "sable-explain";

/** The pages read from sable, by code. @type {Map<string, string>} */
const pages = new Map();

/** @param {vscode.ExtensionContext} context */
function register(context) {
  const command = (/** @type {string} */ id, /** @type {(...args: any[]) => any} */ handler) =>
    context.subscriptions.push(vscode.commands.registerCommand(id, handler));

  command("sable.restartServer", () => client.restart(context));
  command("sable.showOutput", () => sable.channel().show());
  command("sable.run", (/** @type {vscode.Uri | undefined} */ uri) => runTask("run", uri));
  command("sable.build", (/** @type {vscode.Uri | undefined} */ uri) => runTask("build", uri));
  command("sable.check", (/** @type {vscode.Uri | undefined} */ uri) => runTask("check", uri));
  command("sable.test", (/** @type {vscode.Uri | undefined} */ uri) => runTask("test", uri));
  command("sable.bench", (/** @type {vscode.Uri | undefined} */ uri) => runTask("bench", uri));
  command("sable.debug", (/** @type {vscode.Uri | undefined} */ uri) => debug(uri));
  command("sable.explain", (/** @type {string | undefined} */ code) => explain(code));
  command("sable.newPackage", () => newPackage());
  command("sable.showReferences", (/** @type {string} */ uri, /** @type {any} */ position, /** @type {any[]} */ locations) =>
    showReferences(uri, position, locations));

  context.subscriptions.push(
    vscode.workspace.registerTextDocumentContentProvider(PAGES, {
      // A preview that VS Code opens again in a new session is read again.
      provideTextDocumentContent: async (uri) => {
        const code = path.basename(uri.path, ".md");
        return pages.get(code) ?? (await page(code)).text;
      },
    }),
    vscode.languages.registerCodeLensProvider({ language: "sable" }, new MainLens()),
    vscode.languages.registerCodeActionsProvider({ language: "sable" }, new ExplainAction(), {
      providedCodeActionKinds: [vscode.CodeActionKind.QuickFix],
    }),
  );
}

/**
 * The language server's references lens: it gives the protocol's URI,
 * position and locations, which VS Code's own references view takes as its
 * own types.
 * @param {string} uri
 * @param {{ line: number, character: number }} position
 * @param {{ uri: string, range: { start: { line: number, character: number }, end: { line: number, character: number } } }[]} locations
 */
function showReferences(uri, position, locations) {
  const places = (locations ?? []).map(
    (l) =>
      new vscode.Location(
        vscode.Uri.parse(l.uri),
        new vscode.Range(l.range.start.line, l.range.start.character, l.range.end.line, l.range.end.character),
      ),
  );
  return vscode.commands.executeCommand(
    "editor.action.showReferences",
    vscode.Uri.parse(uri),
    new vscode.Position(position.line, position.character),
    places,
  );
}

/**
 * The file a command is about: the one it was invoked on, else the active editor's.
 * @param {vscode.Uri | undefined} uri
 */
function target(uri) {
  const file = uri instanceof vscode.Uri ? uri : vscode.window.activeTextEditor?.document.uri;
  if (!file || file.scheme !== "file") {
    vscode.window.showWarningMessage("Sable: open a .sb file first.");
    return undefined;
  }

  return file;
}

/**
 * Runs a sable command as a task in the terminal: over the package the file
 * is in, or over the file alone when it is in none. Run, on the entry file
 * of one of a package's several programs, runs that one.
 * @param {string} name
 * @param {vscode.Uri | undefined} uri
 */
async function runTask(name, uri) {
  const file = target(uri);
  if (!file) {
    return;
  }

  // An unsaved file would be built as it is on disk.
  await vscode.workspace.saveAll(false);
  const root = sable.packageRoot(file);
  const scope = vscode.workspace.getWorkspaceFolder(file) ?? vscode.TaskScope.Workspace;
  const loose = [path.basename(file.fsPath)];
  const binary = root && name === "run" ? await sable.binaryFor(root, file.fsPath) : {};
  if (!binary) {
    return;
  }

  const created = root
    ? tasks.task(name, binary.bin ? ["--bin", binary.bin] : [], root, scope)
    : tasks.task(name, loose, path.dirname(file.fsPath), scope);
  if (name === "run" || name === "test" || name === "bench") {
    created.presentationOptions = { reveal: vscode.TaskRevealKind.Always, focus: false, clear: true };
  } else {
    created.presentationOptions = { reveal: vscode.TaskRevealKind.Silent, clear: true };
  }

  await vscode.tasks.executeTask(created);
}

/** @param {vscode.Uri | undefined} uri */
async function debug(uri) {
  const file = target(uri);
  if (!file) {
    return;
  }

  await vscode.workspace.saveAll(false);
  const root = sable.packageRoot(file);
  const folder = vscode.workspace.getWorkspaceFolder(file);
  const binary = root ? await sable.binaryFor(root, file.fsPath) : {};
  if (!binary) {
    return;
  }

  await vscode.debug.startDebugging(folder, root
    ? { type: "sable", request: "launch", name: binary.bin ? `Debug ${binary.bin}` : "Debug the package", package: root, cwd: root, ...binary }
    : { type: "sable", request: "launch", name: `Debug ${path.basename(file.fsPath)}`, program: file.fsPath, cwd: path.dirname(file.fsPath) });
}

/**
 * What `sable explain <code>` prints: the code's page, or why there is none.
 * @param {string} code
 */
async function page(code) {
  const { code: exit, stdout, stderr } = await sable.run(["explain", code]);
  if (exit !== 0) {
    return { found: false, text: (stderr || stdout).trim() || `no page for ${code}` };
  }

  pages.set(code, stdout);
  return { found: true, text: stdout };
}

/**
 * Shows `sable explain <code>`'s page as rendered Markdown, a document that
 * is only read: there is nothing to save, and one page for each code.
 * @param {string | undefined} code
 */
async function explain(code) {
  code ??= await vscode.window.showInputBox({
    title: "Explain a diagnostic",
    prompt: "A diagnostic code, like S3004",
    validateInput: (value) => (/^\s*[sS]?\d{4}\s*$/.test(value) ? undefined : "codes look like S3004"),
  });
  if (!code) {
    return;
  }

  try {
    const known = `S${code.trim().replace(/^[sS]/, "")}`;
    const { found, text } = await page(known);
    if (!found) {
      vscode.window.showWarningMessage(`Sable: ${text}`);
      return;
    }

    await vscode.commands.executeCommand("markdown.showPreview", vscode.Uri.parse(`${PAGES}:${known}.md`));
  } catch (error) {
    vscode.window.showErrorMessage(`Sable: ${error instanceof Error ? error.message : String(error)}`);
  }
}

async function newPackage() {
  const kind = await vscode.window.showQuickPick(
    [
      { label: "Binary", description: "a program, with src/main.sb", flag: "--bin" },
      { label: "Library", description: "a library, with src/lib.sb", flag: "--lib" },
    ],
    { title: "New Sable package" },
  );
  if (!kind) {
    return;
  }

  const name = await vscode.window.showInputBox({
    title: "New Sable package",
    prompt: "The package's name, or 'org/name'",
    validateInput: (value) => (/^([a-z][a-z0-9_-]*\/)?[a-z][a-z0-9_-]*$/.test(value) ? undefined : "lower-case letters, digits, '-' and '_', starting with a letter, optionally 'org/name'"),
  });
  if (!name) {
    return;
  }

  const parent = await vscode.window.showOpenDialog({
    canSelectFiles: false,
    canSelectFolders: true,
    openLabel: "Create Here",
    defaultUri: sable.folderOf()?.uri,
  });
  if (!parent?.[0]) {
    return;
  }

  try {
    const result = await sable.run(["new", name, kind.flag], { cwd: parent[0].fsPath });
    if (result.code !== 0) {
      vscode.window.showErrorMessage(`Sable: ${(result.stderr || result.stdout).trim()}`);
      return;
    }

    // The directory of 'org/name' is 'name'.
    const created = vscode.Uri.joinPath(parent[0], name.split("/").at(-1) ?? name);
    const inWorkspace = vscode.workspace.getWorkspaceFolder(created);
    if (inWorkspace) {
      const main = vscode.Uri.joinPath(created, "src", kind.flag === "--lib" ? "lib.sb" : "main.sb");
      await vscode.window.showTextDocument(main);
    } else {
      await vscode.commands.executeCommand("vscode.openFolder", created, { forceNewWindow: false });
    }
  } catch (error) {
    vscode.window.showErrorMessage(`Sable: ${error instanceof Error ? error.message : String(error)}`);
  }
}

/** "Run | Debug" over the function a file's program starts in (entryPoint.js). */
/** @implements {vscode.CodeLensProvider} */
class MainLens {
  /** @param {vscode.TextDocument} document */
  provideCodeLenses(document) {
    if (!vscode.workspace.getConfiguration("sable", document).get("codeLens.enable", true)) {
      return [];
    }

    const line = entryPoint(document.getText());
    if (line === undefined) {
      return [];
    }

    const range = new vscode.Range(line, 0, line, 0);
    return [
      new vscode.CodeLens(range, { title: "▶ Run", command: "sable.run", arguments: [document.uri] }),
      new vscode.CodeLens(range, { title: "Debug", command: "sable.debug", arguments: [document.uri] }),
    ];
  }
}

/** A quick fix on each coded diagnostic: open its page from `sable explain`. */
/** @implements {vscode.CodeActionProvider} */
class ExplainAction {
  /**
   * @param {vscode.TextDocument} _document
   * @param {vscode.Range} _range
   * @param {vscode.CodeActionContext} context
   */
  provideCodeActions(_document, _range, context) {
    const codes = new Set();
    for (const diagnostic of context.diagnostics) {
      const code = typeof diagnostic.code === "object" ? diagnostic.code.value : diagnostic.code;
      if (diagnostic.source === "sable" && typeof code === "string" && /^S\d{4}$/.test(code)) {
        codes.add(code);
      }
    }

    return [...codes].map((code) => {
      const action = new vscode.CodeAction(`Explain ${code}`, vscode.CodeActionKind.QuickFix);
      action.command = { title: `Explain ${code}`, command: "sable.explain", arguments: [code] };
      action.isPreferred = false;
      return action;
    });
  }
}

module.exports = { register };

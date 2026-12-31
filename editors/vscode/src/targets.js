// @ts-check
// What a package is analyzed for: the system, the architecture and the
// `#if` conditions the language server parses its files with. A language
// status item (`{}` in the status bar) shows the active file's; choosing
// another makes the server parse the package again, so the branches of
// `#if` swap: the one not taken is dimmed (an `excludedCode` token). Each
// package's choice is its own, kept in the workspace's state, and given to
// the server as its `targets` setting when it starts and when it changes.
"use strict";

const vscode = require("vscode");

/** The workspace state's key. */
const key = "sable.targets";

/** @type {vscode.ExtensionContext | undefined} */
let saved;

/** @type {vscode.LanguageStatusItem | undefined} */
let item;

/** How often the server was asked: only the last answer is of the file now active. */
let asked = 0;

/**
 * @typedef {{ os?: string, arch?: string, symbols?: string[], features?: string[] }} Target
 * @typedef {{ package: string, name: string | null, os: string, arch: string, symbols: string[], features: string[],
 *   conditions: { symbols: string[], features: string[] }, systems?: { os: string, architectures: string[] }[] }} Analyzed
 */

/**
 * Each package's target, by its directory's URI (`""` for the files in no
 * package), as the server's `targets` setting takes them.
 * @param {vscode.ExtensionContext | undefined} context
 * @returns {Record<string, Target>}
 */
function stored(context) {
  return context?.workspaceState?.get(key, {}) ?? {};
}

/** @param {vscode.ExtensionContext} context */
function register(context) {
  saved = context;
  item = vscode.languages.createLanguageStatusItem("sable.target", { language: "sable" });
  item.name = "Sable target";
  item.text = "$(sync~spin) target";

  item.command = { command: "sable.chooseTarget", title: "Choose…" };
  context.subscriptions.push(
    item,
    vscode.commands.registerCommand("sable.chooseTarget", () => choose()),
    vscode.window.onDidChangeActiveTextEditor(() => show()),
  );
}

/**
 * What the server analyzes the active file for, or undefined without one.
 * @returns {Promise<Analyzed | undefined>}
 */
async function analyzed() {
  const document = vscode.window.activeTextEditor?.document;
  const client = require("./client").running();
  if (!client || document?.languageId !== "sable") {
    return undefined;
  }

  try {
    return await client.sendRequest("sable/target", { textDocument: { uri: document.uri.toString() } });
  } catch {
    return undefined;
  }
}

/**
 * The status item says what the active file is analyzed for; or, without a
 * server to say it, that nothing is.
 */
async function show() {
  const turn = ++asked;
  const isRunning = require("./client").running() !== undefined;
  const found = await analyzed();
  if (!item || turn !== asked) {
    return;
  }

  const { state } = require("./status").shown();
  if (found) {
    item.text = describe(found);
    item.detail = found.name ? `package ${found.name}` : "files in no package";
  } else if (!isRunning && (state === "starting" || state === "running")) {
    // One that says it runs is asked in a moment.
    item.text = "$(sync~spin) target";
    item.detail = "the language server is starting";
  } else {
    item.text = "no target";
    item.detail = isRunning ? "the language server names none for this file" : "the language server is not running";
  }
}

/** @param {Analyzed} found */
function describe(found) {
  const conditions = [...found.symbols, ...found.features.map((f) => `feature(${f})`)];
  return `${found.os} ${found.arch}${conditions.length > 0 ? ` · ${conditions.join(", ")}` : ""}`;
}

/**
 * Asks which target the active file's package is analyzed for, and keeps it.
 * The systems and their architectures are those the server names; one that
 * names none has this machine's to offer alone.
 */
async function choose() {
  const found = await analyzed();
  if (!found) {
    vscode.window.showInformationMessage("Sable: open a Sable file, with the language server running, to choose what it is analyzed for.");
    return;
  }

  const isChosen = stored(saved)[found.package] !== undefined;
  const systems = found.systems ?? [{ os: found.os, architectures: [found.arch] }];
  /** @type {{ label: string, description?: string, architectures?: string[] }[]} */
  const offeredSystems = [
    { label: "This machine (the default)", description: isChosen ? undefined : "current" },
    ...systems.map((s) => ({ label: s.os, description: isChosen && s.os === found.os ? "current" : undefined, architectures: s.architectures })),
  ];
  const os = await vscode.window.showQuickPick(offeredSystems, { title: `Analyze ${found.name ?? "the files in no package"} for which system?` });
  if (!os) {
    return;
  }

  if (!os.architectures) {
    await set(found.package, undefined);
    await show();
    return;
  }

  // One that has a single architecture is not asked about.
  const arch = os.architectures.length === 1
    ? { label: os.architectures[0] }
    : await vscode.window.showQuickPick(
        os.architectures.map((label) => ({ label, description: label === found.arch ? "current" : undefined })),
        { title: "For which architecture?" },
      );
  if (!arch) {
    return;
  }

  /** @type {Target} */
  const target = { os: os.label, arch: arch.label };
  const offered = [
    ...found.conditions.symbols.map((name) => ({ label: name, description: "symbol", picked: found.symbols.includes(name) })),
    ...found.conditions.features.map((name) => ({ label: name, description: "feature", picked: found.features.includes(name) })),
  ];
  if (offered.length > 0) {
    const on = await vscode.window.showQuickPick(offered, { title: "Which of the package's #if conditions are on?", canPickMany: true });
    if (!on) {
      return;
    }

    target.symbols = on.filter((c) => c.description === "symbol").map((c) => c.label);
    target.features = on.filter((c) => c.description === "feature").map((c) => c.label);
  }

  await set(found.package, target);
  await show();
}

/**
 * Keeps a package's target, or forgets it, and tells the server.
 * @param {string} directory the package's directory's URI, `""` for the files in no package
 * @param {Target | undefined} target undefined for the default
 */
async function set(directory, target) {
  const targets = { ...stored(saved) };
  delete targets[directory];
  if (target) {
    targets[directory] = target;
  }

  await saved?.workspaceState.update(key, targets);
  const client = require("./client").running();
  await client?.sendNotification("workspace/didChangeConfiguration", { settings: { sable: { targets } } });
}

module.exports = { register, stored, show, choose, set, describe };

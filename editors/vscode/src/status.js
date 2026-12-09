// @ts-check
// How the language server is doing, and which package the active file is
// in (#701): a language status item, in the `{}` indicator by the language's
// name, where VS Code puts a language's state. A status-bar item is shown
// only while the server is down, so that an error is seen.
"use strict";

const vscode = require("vscode");
const path = require("path");
const sable = require("./sable");

/** @type {vscode.LanguageStatusItem | undefined} */
let item;

/** @type {vscode.StatusBarItem | undefined} */
let failed;

/** @typedef {"starting" | "running" | "stopped" | "failed" | "off"} ServerState */

/** @type {{ state: ServerState, detail: string }} */
let current = { state: "starting", detail: "The language server is starting" };

/** @param {vscode.ExtensionContext} context */
function register(context) {
  if (item) {
    return;
  }

  item = vscode.languages.createLanguageStatusItem("sable.server", { language: "sable" });
  item.name = "Sable";
  failed = vscode.window.createStatusBarItem("sable.status", vscode.StatusBarAlignment.Left, 0);
  failed.name = "Sable";
  context.subscriptions.push(item, failed, vscode.window.onDidChangeActiveTextEditor(() => show()));
  show();
}

/**
 * The server is in this state now.
 * @param {ServerState} state
 * @param {string} detail
 */
function set(state, detail) {
  current = { state, detail };
  show();
}

/** The package the active file is in, as the item names it. */
function packageLabel() {
  const document = vscode.window.activeTextEditor?.document;
  if (!document || document.uri.scheme !== "file") {
    return "no package";
  }

  const root = sable.packageRoot(document.uri);
  return root ? `$(package) ${sable.packageName(root) ?? path.basename(root)}` : "no package";
}

function show() {
  if (!item || !failed) {
    return;
  }

  const down = current.state === "stopped" || current.state === "failed";
  item.text = packageLabel();
  item.detail = current.detail;
  item.busy = current.state === "starting";
  item.severity = down ? vscode.LanguageStatusSeverity.Error : vscode.LanguageStatusSeverity.Information;
  item.command =
    current.state === "off"
      ? { title: "Settings", command: "workbench.action.openSettings", arguments: ["sable.server.enable"] }
      : { title: down ? "Restart" : "Restart the server", command: "sable.restartServer" };

  if (down) {
    failed.text = "$(error) Sable";
    failed.tooltip = current.detail;
    failed.command = "sable.restartServer";
    failed.show();
  } else {
    failed.hide();
  }
}

/** What the items show now, for tests. */
function shown() {
  return { item, failed, state: current.state };
}

module.exports = { register, set, shown };

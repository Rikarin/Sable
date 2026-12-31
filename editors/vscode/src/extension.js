// @ts-check
// The Sable extension: the language server, commands, tasks, the Test
// Explorer, the Sable Packages view and debugging. Each lives in a module of its own.
"use strict";

const vscode = require("vscode");
const client = require("./client");
const commands = require("./commands");
const tasks = require("./tasks");
const testing = require("./testing");
const debug = require("./debug");
const autoInsert = require("./autoInsert");
const refactor = require("./refactor");
const targets = require("./targets");
const build = require("./build");
const logs = require("./logs");
const packages = require("./packages");

/** @param {vscode.ExtensionContext} context */
function activate(context) {
  commands.register(context);
  tasks.register(context);
  testing.register(context);
  debug.register(context);
  autoInsert.register(context);
  refactor.register(context);
  targets.register(context);
  build.register(context);
  logs.register(context);
  packages.register(context);

  context.subscriptions.push(
    vscode.workspace.onDidChangeConfiguration(async (event) => {
      if (event.affectsConfiguration("sable.path") || event.affectsConfiguration("sable.server.enable")) {
        const choice = await vscode.window.showInformationMessage("Sable: restart the language server to use the new setting?", "Restart");
        if (choice === "Restart") {
          await client.restart(context);
        }
      }
    }),
  );

  // Not waited for: VS Code runs no command of the extension before this
  // returns, and the server may be slow to start, or not start at all.
  void client.start(context);
}

function deactivate() {
  return client.stop();
}

module.exports = { activate, deactivate };

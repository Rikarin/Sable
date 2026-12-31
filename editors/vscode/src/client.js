// @ts-check
// The language client: `sable lsp` over stdio. How it is doing is shown by
// status.js.
"use strict";

const vscode = require("vscode");
const { LanguageClient, TransportKind, State } = require("vscode-languageclient/node");
const sable = require("./sable");
const targets = require("./targets");
const build = require("./build");
const status = require("./status");

/** @type {LanguageClient | undefined} */
let client;

/** @param {vscode.ExtensionContext} context */
async function start(context) {
  status.register(context);
  if (!vscode.workspace.getConfiguration("sable").get("server.enable", true)) {
    status.set("off", "The language server is off ('sable.server.enable')");
    return;
  }

  const command = sable.binary();
  const server = { command, args: ["lsp"], transport: TransportKind.stdio };
  client = new LanguageClient(
    "sable",
    "Sable Language Server",
    { run: server, debug: server },
    {
      documentSelector: [
        { scheme: "file", language: "sable" },
        { scheme: "untitled", language: "sable" },
      ],
      // What the server starts with; a change is sent as the "sable"
      // section of workspace/didChangeConfiguration, which it reads the same.
      initializationOptions: serverSettings(context),
      synchronize: {
        // Sources, and what decides how they are compiled: a manifest
        // (package.sb, workspace.sb) or the lock file changing makes the
        // server read the packages again. Of a folder that is deleted or
        // renamed, VS Code says that alone, so whatever is made or goes is
        // told, and of the rest only what changes.
        fileEvents: [
          vscode.workspace.createFileSystemWatcher("**/{*.sb,sable.lock}", true, false, true),
          vscode.workspace.createFileSystemWatcher("**/*", false, true, false),
        ],
        // The server's settings ('sable.diagnostics.*', hints and lints),
        // sent again whenever they change.
        configurationSection: "sable",
      },
      outputChannel: sable.channel(),
      markdown: { isTrusted: false, supportHtml: false },
    },
  );

  client.onDidChangeState(({ newState }) => {
    switch (newState) {
      case State.Starting:
        status.set("starting", "The language server is starting");
        break;
      case State.Running:
        status.set("running", `The language server is running: ${command} lsp`);
        // The client is not running yet as the state changes.
        setImmediate(() => {
          targets.show();
          if (client) {
            build.learn(client);
          }
        });
        break;
      case State.Stopped:
        status.set("stopped", "The language server stopped. Click to restart it.");
        break;
    }
  });

  try {
    await client.start();
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error);
    status.set("failed", `The language server did not start: ${message}`);
    void offerHelp(command);
  }
}

/**
 * Says that the server did not start, and does what is chosen of the message.
 * @param {string} command
 */
async function offerHelp(command) {
  const choice = await vscode.window.showErrorMessage(
    `Sable: could not start '${command} lsp'. Install sable, or set 'sable.path' to it.`,
    "Open Settings",
    "Show Output",
  );
  if (choice === "Open Settings") {
    vscode.commands.executeCommand("workbench.action.openSettings", "sable.path");
  } else if (choice === "Show Output") {
    sable.channel().show();
  }
}

/**
 * The settings the server takes: inlay hints and lints, on or off; and what
 * each package is analyzed for, kept in the workspace's state, so that a
 * choice outlives the server.
 * @param {vscode.ExtensionContext} context
 */
function serverSettings(context) {
  const configuration = vscode.workspace.getConfiguration("sable");
  return {
    inlayHints: {
      enable: configuration.get("inlayHints.enable", true),
      types: configuration.get("inlayHints.types", true),
      closureTypes: configuration.get("inlayHints.closureTypes", true),
      parameterNames: configuration.get("inlayHints.parameterNames", true),
      roots: configuration.get("inlayHints.roots", true),
    },
    lints: { enable: configuration.get("lints.enable", true) },
    diagnostics: { workspace: configuration.get("diagnostics.workspace", true) },
    targets: targets.stored(context),
    // refactor.js has the commands that ask what a refactoring needs.
    prompts: true,
    // commands.js has 'sable.showReferences', which a references lens runs.
    references: true,
  };
}

async function stop() {
  const stopping = client;
  client = undefined;
  if (stopping?.isRunning()) {
    await stopping.stop();
  }
}

/** @param {vscode.ExtensionContext} context */
async function restart(context) {
  await stop();
  await start(context);
}

/** The language client while the server runs. */
function running() {
  return client?.isRunning() ? client : undefined;
}

module.exports = { start, stop, restart, serverSettings, running };

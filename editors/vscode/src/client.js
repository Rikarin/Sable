// @ts-check
// The language client: `sable lsp` over stdio. How it is doing is shown by
// status.js.
"use strict";

const vscode = require("vscode");
const { LanguageClient, TransportKind, State } = require("vscode-languageclient/node");
const sable = require("./sable");
const freshness = require("./freshness");
const targets = require("./targets");
const build = require("./build");
const status = require("./status");

/** @type {LanguageClient | undefined} */
let client;

/** The check, after the server started, that its sable is not older than the workspace's compiler sources. */
let checked = Promise.resolve();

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
        // (package.sb, or sable.toml) or the lock file changing makes the
        // server read the packages again.
        fileEvents: vscode.workspace.createFileSystemWatcher("**/{*.sb,sable.toml,sable.lock}"),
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
    // Not waited for: the server is up, and the check runs `sable --version`.
    checked = freshness.warnIfStale(command).catch((error) => sable.channel().appendLine(`checking the server's build failed: ${error}`));
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error);
    status.set("failed", `The language server did not start: ${message}`);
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
}

/**
 * The settings the server takes: inlay hints and lints, on or off; and what
 * each package is analysed for, kept in the workspace's state, so that a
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

/** The latest check of the server's build, for what waits for it. */
function whenChecked() {
  return checked;
}

/** The language client while the server runs. */
function running() {
  return client?.isRunning() ? client : undefined;
}

module.exports = { start, stop, restart, serverSettings, whenChecked, running };

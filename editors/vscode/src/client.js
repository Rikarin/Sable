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

/** The start of `client`, ended or not, however it ends. */
let started = Promise.resolve();

/** The end of every client stopped so far. */
let ended = Promise.resolve();

/** How often the client was told to stop. */
let stops = 0;

/**
 * The watchers of the files, made once: a client listens to them and does
 * not dispose them.
 * @type {vscode.FileSystemWatcher[] | undefined}
 */
let watchers;

/**
 * Sources, and what decides how they are compiled: a manifest (package.sb,
 * workspace.sb) or the lock file changing makes the server read the
 * packages again. Of a folder that is deleted or renamed, VS Code says that
 * alone, so whatever is made or goes is told, and of the rest only what
 * changes.
 * @param {vscode.ExtensionContext} context
 */
function fileEvents(context) {
  if (!watchers) {
    watchers = [
      vscode.workspace.createFileSystemWatcher("**/{*.sb,sable.lock}", true, false, true),
      vscode.workspace.createFileSystemWatcher("**/*", false, true, false),
    ];
    context.subscriptions.push(...watchers);
  }

  return watchers;
}

/**
 * Shows how the server is doing, and what is known of the target with it.
 * @param {import("./status").ServerState} state
 * @param {string} detail
 */
function say(state, detail) {
  status.set(state, detail);
  void targets.show();
}

/** @param {vscode.ExtensionContext} context */
async function start(context) {
  status.register(context);
  if (!vscode.workspace.getConfiguration("sable").get("server.enable", true)) {
    say("off", "The language server is off ('sable.server.enable')");
    return;
  }

  const command = sable.binary();
  const server = { command, args: ["lsp"], transport: TransportKind.stdio };
  const made = new LanguageClient(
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
        fileEvents: fileEvents(context),
        // The server's settings ('sable.diagnostics.*', hints and lints),
        // sent again whenever they change.
        configurationSection: "sable",
      },
      outputChannel: sable.channel(),
      markdown: { isTrusted: false, supportHtml: false },
    },
  );

  client = made;
  made.onDidChangeState(({ newState }) => {
    // One told to stop says no more than that it has, and that only while
    // no other is in its place.
    if (client !== made && (client || newState !== State.Stopped)) {
      return;
    }

    switch (newState) {
      case State.Starting:
        say("starting", "The language server is starting");
        break;
      case State.Running:
        say("running", `The language server is running: ${command} lsp`);
        // The client is not running yet as the state changes.
        setImmediate(() => {
          targets.show();
          if (client === made) {
            build.learn(made);
          }
        });
        break;
      case State.Stopped:
        say("stopped", "The language server stopped. Click to restart it.");
        break;
    }
  });

  const starting = made.start();
  started = starting.catch(() => {});
  try {
    await starting;
  } catch (error) {
    if (client !== made) {
      return;
    }

    const message = error instanceof Error ? error.message : String(error);
    say("failed", `The language server did not start: ${message}`);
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

/**
 * Stops the server. One that is still starting cannot be stopped before it
 * runs, so its start is waited for.
 */
function stop() {
  stops += 1;
  const stopping = client;
  const start = started;
  client = undefined;
  if (stopping) {
    ended = ended.then(async () => {
      await start;
      if (stopping.state === State.Starting) {
        // The client starts one that crashed again by itself.
        await new Promise((resolve) => stopping.onDidChangeState(({ newState }) => newState !== State.Starting && setImmediate(() => resolve(undefined))));
      }

      if (stopping.isRunning()) {
        await stopping.stop();
      }
    }).catch((error) => sable.channel().appendLine(`stopping the language server failed: ${error instanceof Error ? error.message : String(error)}`));
  }

  return ended;
}

/**
 * Of several restarts at once the last one starts the server.
 * @param {vscode.ExtensionContext} context
 */
async function restart(context) {
  const stopped = stop();
  const mine = stops;
  await stopped;
  if (mine === stops) {
    await start(context);
  }
}

/** The language client while the server runs. */
function running() {
  return client?.isRunning() ? client : undefined;
}

module.exports = { start, stop, restart, serverSettings, running };

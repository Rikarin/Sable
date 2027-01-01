// @ts-check
// Sable: Collect Logs (#701). The language server's messages are traced
// while the problem is shown again, then one file is written to attach to
// an issue: the versions (sable's, VS Code's, the extension's), the
// system, the Sable settings, and everything the Sable output channel
// showed, the trace among it. The folder the file is in is then opened.
"use strict";

const vscode = require("vscode");
const cp = require("child_process");
const fs = require("fs");
const path = require("path");
const sable = require("./sable");

/** @param {vscode.ExtensionContext} context */
function register(context) {
  context.subscriptions.push(vscode.commands.registerCommand("sable.collectLogs", () => collect(context)));
}

/**
 * @param {vscode.ExtensionContext} context
 * @returns {Promise<string | undefined>} the file written, none when canceled
 */
async function collect(context) {
  const client = require("./client").running();
  const traced = client && typeof client.setTrace === "function";
  if (traced) {
    await client.setTrace(traceOf("verbose"));
  }

  let choice;
  try {
    choice = await vscode.window.showInformationMessage(
      client
        ? "Sable: the language server's messages are being recorded. Do again what went wrong, then choose Done."
        : "Sable: the language server is not running; the logs will hold what the extension showed. Choose Done to write them.",
      "Done",
      "Cancel",
    );
  } finally {
    if (traced) {
      await client.setTrace(traceOf(vscode.workspace.getConfiguration("sable").get("trace.server", "off")));
    }
  }

  if (choice !== "Done") {
    return undefined;
  }

  const folder = (context.logUri ?? context.globalStorageUri).fsPath;
  fs.mkdirSync(folder, { recursive: true });
  const stamp = new Date().toISOString().replace(/[:.]/g, "-");
  const file = path.join(folder, `sable-logs-${stamp}.txt`);
  fs.writeFileSync(file, await report(context));
  await vscode.commands.executeCommand("revealFileInOS", vscode.Uri.file(file));
  return file;
}

/**
 * The file's text: what each part is, under a heading of its own.
 * @param {vscode.ExtensionContext} context
 */
async function report(context) {
  const binary = sable.binary();
  const settings = vscode.workspace.getConfiguration("sable");
  /** @type {Record<string, unknown>} */
  const shown = {};
  // Every setting there is, as the manifest declares them.
  for (const name of Object.keys(context.extension?.packageJSON?.contributes?.configuration?.properties ?? {})) {
    shown[name] = settings.get(name.replace(/^sable\./, "")) ?? null;
  }

  const sections = [
    ["Versions", [`sable: ${(await versionOf(binary)) ?? `'${binary} --version' did not answer`} (${binary})`, `VS Code: ${vscode.version}`, `extension: ${context.extension?.packageJSON?.version ?? "unknown"}`].join("\n")],
    ["System", `${process.platform} ${process.arch}, node ${process.version}`],
    ["Settings", JSON.stringify(shown, null, 2)],
    ["Analysis targets", JSON.stringify(require("./targets").stored(context), null, 2)],
    ["The Sable output channel, with the language server's trace", sable.logged() || "(nothing)"],
  ];
  return sections.map(([title, text]) => `## ${title}\n\n${text}\n`).join("\n");
}

/** @param {string} binary */
function versionOf(binary) {
  return new Promise((done) => {
    cp.execFile(binary, ["--version"], { timeout: 10000 }, (error, stdout) => done(error ? undefined : stdout.trim() || undefined));
  });
}

/**
 * The language client's Trace for a `sable.trace.server` value.
 * @param {string} value
 * @returns {any}
 */
function traceOf(value) {
  const { Trace } = require("vscode-languageclient/node");
  return Trace?.fromString ? Trace.fromString(value) : value;
}

module.exports = { register, collect, report };

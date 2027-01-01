// @ts-check
// A task's diagnostics, listed once (#700). The language server reports a
// file's errors as you type; a `sable build`, `check`, `test` or `bench`
// task reports them again. Such a task runs in a terminal of the
// extension's own, which reads what sable prints as the `$sable` problem
// matcher would, and lists in Problems (as "sable build") only what the
// server does not: the codes only a build reports (code generation's and
// linking's, which the server names through `sable/buildOnlyDiagnosticCodes`),
// diagnostics without a code, every diagnostic of a file the server
// does not diagnose, and, with `sable.lints.enable` off, the lints.
"use strict";

const vscode = require("vscode");
const cp = require("child_process");
const fs = require("fs");
const path = require("path");
const sable = require("./sable");

/** @typedef {{ file: string, line: number, column: number, severity: string, code: string | undefined, message: string }} Found */

/** @type {vscode.DiagnosticCollection | undefined} */
let collection;

/** What each task's last run listed, by its directory and command, then by file: the next run replaces it, and no other task's. */
/** @type {Map<string, Map<string, vscode.Diagnostic[]>>} */
const listed = new Map();

/** The codes only a build reports, as the server last said, or undefined before it has. */
/** @type {Set<string> | undefined} */
let buildOnly;

/** The lints' codes, as `sable lint --list` names them, or undefined before it was asked or where it did not say. */
/** @type {Set<string> | undefined} */
let lints;

/** @param {vscode.ExtensionContext} context */
function register(context) {
  collection = vscode.languages.createDiagnosticCollection("sable build");
  context.subscriptions.push(collection);
}

/**
 * Asks the server which codes only a build reports. Without an answer,
 * the ranges the compiler gives them: S7000-S8999, code generation and
 * linking.
 * @param {{ sendRequest(method: string, params?: unknown): Promise<any> }} client
 */
async function learn(client) {
  // Another sable may run now.
  lints = undefined;
  try {
    const answer = await client.sendRequest("sable/buildOnlyDiagnosticCodes");
    buildOnly = Array.isArray(answer?.codes) ? new Set(answer.codes.map(String)) : undefined;
  } catch {
    buildOnly = undefined;
  }
}

/** Whether the server reports lints as one types (`sable.lints.enable`). */
function serverLints() {
  return vscode.workspace.getConfiguration("sable").get("lints.enable", true);
}

/**
 * Asks the server's sable which codes are lints, once, and only where it
 * matters: with the server's lints off.
 */
async function learnLints() {
  if (lints || serverLints()) {
    return;
  }

  try {
    // Of each its name, its default level, its code and what it finds.
    const { code, stdout } = await sable.run(["lint", "--list"]);
    const codes = stdout.split(/\r?\n/).flatMap((line) => /^\S+\s+\S+\s+(S\d+)\s/.exec(line)?.[1] ?? []);
    lints = code === 0 && codes.length > 0 ? new Set(codes) : undefined;
  } catch {
    lints = undefined;
  }
}

/**
 * Whether a code is a lint's. Without sable's list, the range the compiler
 * gives them: S3300-S3399.
 * @param {string} code
 */
function isLint(code) {
  const n = Number(code.slice(1));
  return lints ? lints.has(code) : n >= 3300 && n < 3400;
}

/** @param {string} code */
function isBuildOnly(code) {
  if (buildOnly) {
    return buildOnly.has(code);
  }

  const n = Number(code.slice(1));
  return n >= 7000 && n < 9000;
}

/**
 * The diagnostics in what sable printed: a `severity[S####]: message` line,
 * then its ` --> file:line:column` (what `$sable` matches), the file
 * resolved against `base`, the directory they are named from. A diagnostic without a code is
 * read too, where one has a place.
 * @param {string} output
 * @param {string} base
 * @returns {Found[]}
 */
function parse(output, base) {
  const found = [];
  /** @type {{ severity: string, code: string | undefined, message: string } | undefined} */
  let pending;
  for (const line of output.split(/\r?\n/)) {
    const head = /^(error|warning|info|hint)(?:\[(S\d+)\])?: (.*)$/.exec(line);
    if (head) {
      pending = { severity: head[1], code: head[2], message: head[3] };
      continue;
    }

    const place = /^\s*--> (.+):(\d+):(\d+)$/.exec(line);
    if (place && pending) {
      found.push({ ...pending, file: path.resolve(base, place[1]), line: Number(place[2]), column: Number(place[3]) });
      pending = undefined;
    }
  }

  return found;
}

/**
 * The directory a command's diagnostics name files from: where it runs for
 * one given a file or a directory, else the package's or its workspace's.
 * @param {string[]} args
 * @param {string} cwd
 * @returns {Promise<string>}
 */
async function baseOf(args, cwd) {
  const isDirectory = (/** @type {string} */ given) => fs.statSync(path.resolve(cwd, given), { throwIfNoEntry: false })?.isDirectory() === true;
  // What follows an option may be its value: '-p app' is no directory.
  const loose = args.some((arg, i) => i > 0 && !arg.startsWith("-") && (arg.endsWith(".sb") || (!args[i - 1].startsWith("-") && isDirectory(arg))));
  return loose ? cwd : sable.pathRoot(cwd);
}

/**
 * Whether the language server lists a diagnostic already: it is running,
 * it diagnoses the file (an open one, or any with
 * `sable.diagnostics.workspace`), and the code is one it reports: not a
 * build's own, nor a lint's while its lints are off.
 * @param {Found} found
 */
function coveredByServer(found) {
  if (!require("./client").running() || !found.code || isBuildOnly(found.code)) {
    return false;
  }

  if (!serverLints() && isLint(found.code)) {
    return false;
  }

  // An open file; or, with 'sable.diagnostics.workspace', any in a folder
  // of the workspace (not a dependency's from elsewhere).
  if ((vscode.workspace.textDocuments ?? []).some((d) => d.uri.fsPath === found.file)) {
    return true;
  }

  const workspace = vscode.workspace.getConfiguration("sable").get("diagnostics.workspace", true);
  return workspace && vscode.workspace.getWorkspaceFolder(vscode.Uri.file(found.file)) !== undefined;
}

/**
 * Lists what a task's run found and the server does not, in place of what
 * the task's previous run listed. A file that several tasks have something
 * on shows what each has.
 * @param {string} key
 * @param {Found[]} found
 */
function publish(key, found) {
  /** @type {Map<string, vscode.Diagnostic[]>} */
  const byFile = new Map();
  for (const each of found) {
    if (coveredByServer(each)) {
      continue;
    }

    const at = new vscode.Position(Math.max(each.line - 1, 0), Math.max(each.column - 1, 0));
    const diagnostic = new vscode.Diagnostic(new vscode.Range(at.line, at.character, at.line, at.character), each.message, severityOf(each.severity));
    diagnostic.source = "sable";
    if (each.code) {
      diagnostic.code = each.code;
    }

    byFile.set(each.file, [...(byFile.get(each.file) ?? []), diagnostic]);
  }

  const files = new Set([...(listed.get(key)?.keys() ?? []), ...byFile.keys()]);
  listed.set(key, byFile);
  for (const file of files) {
    const diagnostics = together(file);
    if (diagnostics.length > 0) {
      collection?.set(vscode.Uri.file(file), diagnostics);
    } else {
      collection?.delete(vscode.Uri.file(file));
    }
  }
}

/**
 * What every task has on a file, each problem once: a build and a test run
 * both compile the package.
 * @param {string} file
 */
function together(file) {
  /** @type {Map<string, vscode.Diagnostic>} */
  const once = new Map();
  for (const byFile of listed.values()) {
    for (const diagnostic of byFile.get(file) ?? []) {
      const { start } = diagnostic.range;
      once.set(JSON.stringify([start.line, start.character, diagnostic.severity, diagnostic.code, diagnostic.message]), diagnostic);
    }
  }

  return [...once.values()];
}

/** @param {string} severity */
function severityOf(severity) {
  return severity === "error"
    ? vscode.DiagnosticSeverity.Error
    : severity === "warning"
      ? vscode.DiagnosticSeverity.Warning
      : severity === "info"
        ? vscode.DiagnosticSeverity.Information
        : vscode.DiagnosticSeverity.Hint;
}

/**
 * How a task runs `sable <args>` in `cwd`: in a terminal of the
 * extension's own, which lists its diagnostics as above when it ends. The
 * command is on it as a ProcessExecution has it (`process`, `args`,
 * `options.cwd`), for what looks. What it runs is what `resolve` makes of
 * the task's definition as VS Code gives it then, its variables
 * (`${input:filter}`) replaced.
 * @param {string} binary
 * @param {string[]} args
 * @param {string} cwd
 * @param {(definition: vscode.TaskDefinition) => { args: string[], cwd: string }} [resolve]
 */
function execution(binary, args, cwd, resolve = () => ({ args, cwd })) {
  const created = new vscode.CustomExecution(async (definition) => {
    const resolved = resolve(definition);
    return terminal(binary, resolved.args, resolved.cwd);
  });
  return Object.assign(created, { process: binary, args, options: { cwd } });
}

/**
 * @param {string} binary
 * @param {string[]} args
 * @param {string} cwd
 * @returns {vscode.Pseudoterminal}
 */
function terminal(binary, args, cwd) {
  const written = new vscode.EventEmitter();
  const closed = new vscode.EventEmitter();
  /** @type {cp.ChildProcess | undefined} */
  let child;
  return {
    onDidWrite: written.event,
    onDidClose: closed.event,
    open() {
      let output = "";
      const show = (/** @type {string} */ text) => {
        output += text;
        written.fire(text.replace(/\r?\n/g, "\r\n"));
      };
      written.fire(`> ${[binary, ...args].join(" ")}\r\n`);
      child = cp.spawn(binary, args, { cwd, env: process.env });
      // Each stream is decoded as a whole: a read may end inside a character.
      child.stdout?.setEncoding("utf8").on("data", show);
      child.stderr?.setEncoding("utf8").on("data", show);
      child.on("error", (error) => {
        written.fire(`${sable.notFound(error, cwd).message}\r\n`);
        closed.fire(1);
      });
      child.on("close", async (code) => {
        await learnLints();
        publish(`${cwd}\n${args[0]}`, parse(output, await baseOf(args, cwd)));
        closed.fire(code ?? 1);
      });
    },
    close() {
      child?.kill();
    },
  };
}

module.exports = { register, learn, parse, publish, execution, isBuildOnly, isLint };

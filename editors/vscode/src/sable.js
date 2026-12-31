// @ts-check
// Finding the sable binary, running it, and finding the package a file is in.
"use strict";

const vscode = require("vscode");
const cp = require("child_process");
const fs = require("fs");
const path = require("path");

/** @type {vscode.OutputChannel | undefined} */
let output;

/** What the channel has shown, its latest part and at times more, for Collect Logs (logs.js). */
let kept = "";
const KEPT = 4 * 1024 * 1024;

/**
 * Cutting copies the text, so it is done once for every 4 MB, not for every line.
 * @param {string} text
 */
function keep(text) {
  kept += text;
  if (kept.length > 2 * KEPT) {
    kept = kept.slice(-KEPT);
  }
}

/**
 * The channel the extension's own messages, the commands it runs and the
 * language server's log and trace go to. What it shows is kept, too.
 * @returns {vscode.OutputChannel}
 */
function channel() {
  if (!output) {
    const shown = vscode.window.createOutputChannel("Sable");
    output = {
      get name() {
        return shown.name;
      },
      append(value) {
        keep(value);
        shown.append(value);
      },
      appendLine(value) {
        keep(`${value}\n`);
        shown.appendLine(value);
      },
      replace(value) {
        kept = value;
        shown.replace(value);
      },
      clear() {
        kept = "";
        shown.clear();
      },
      show(...args) {
        /** @type {any} */ (shown).show(...args);
      },
      hide() {
        shown.hide();
      },
      dispose() {
        shown.dispose();
      },
    };
  }

  return output;
}

/** What the channel has shown since the extension started (its latest 4 MB). */
function logged() {
  return kept.slice(-KEPT);
}

/**
 * The sable binary: the `sable.path` setting, with `${workspaceFolder}` and
 * `~` expanded. Left at its default, the installed toolchain (installed()),
 * or, when there is none, `sable` on the PATH. A compiler built in the
 * workspace is never used unless the setting names it.
 *
 * In a workspace of several folders, the setting and `${workspaceFolder}`
 * are those of the folder the work is in: `resource`'s.
 * @param {vscode.Uri | vscode.WorkspaceFolder | string} [resource] a file, a directory or a folder
 * @returns {string}
 */
function binary(resource) {
  const folder = folderOf(resource);
  const configured = vscode.workspace.getConfiguration("sable", folder?.uri).get("path", "sable") || "sable";
  // What a variable or '~' stands for is joined to the rest with the
  // system's separator, as a path built here is ('${workspaceFolder}/x' is
  // 'C:\w\x' on Windows); a path written out whole is left as it is.
  const variable = "${workspaceFolder}";
  let expanded = configured;
  if (expanded.startsWith(variable) && folder) {
    expanded = path.join(folder.uri.fsPath, expanded.slice(variable.length));
  } else if (expanded.startsWith("~/") || (process.platform === "win32" && expanded.startsWith("~\\"))) {
    expanded = path.join(require("os").homedir(), expanded.slice(2));
  }

  expanded = expanded.split(variable).join(folder?.uri.fsPath ?? "");

  return expanded === "sable" ? (installed() ?? expanded) : expanded;
}

/**
 * The installed toolchain's sable: what `$SABLE_HOME/bin/sable` runs
 * (docs/05 §5.1). On Windows that is a script, which cannot be spawned
 * without a shell, so it is the executable of the toolchain that
 * `default-toolchain` names.
 * @returns {string | undefined}
 */
function installed() {
  const home = process.env.SABLE_HOME || path.join(require("os").homedir(), ".sable");
  if (process.platform !== "win32") {
    const link = path.join(home, "bin", "sable");
    return fs.existsSync(link) ? link : undefined;
  }

  try {
    const version = fs.readFileSync(path.join(home, "default-toolchain"), "utf8").trim();
    const executable = path.join(home, "toolchains", version, "sable.exe");
    return version && fs.existsSync(executable) ? executable : undefined;
  } catch {
    return undefined;
  }
}

/**
 * The workspace folder some work is in: the one holding `resource`, or,
 * without one, the active editor's file's, or else the first.
 * @param {vscode.Uri | vscode.WorkspaceFolder | string} [resource]
 * @returns {vscode.WorkspaceFolder | undefined}
 */
function folderOf(resource) {
  if (typeof resource === "string") {
    resource = vscode.Uri.file(resource);
  }

  if (resource && "index" in resource && "name" in resource) {
    return resource;
  }

  const uri = resource instanceof vscode.Uri ? resource : vscode.window.activeTextEditor?.document.uri;
  return (uri && vscode.workspace.getWorkspaceFolder(uri)) || vscode.workspace.workspaceFolders?.[0];
}

/**
 * Runs sable to completion.
 * @param {string[]} args
 * @param {{ cwd?: string, token?: vscode.CancellationToken, input?: string }} [options]
 * @returns {Promise<{ code: number | null, stdout: string, stderr: string }>}
 */
function run(args, options = {}) {
  return new Promise((resolve, reject) => {
    const child = cp.spawn(binary(options.cwd), args, { cwd: options.cwd, env: process.env });
    let stdout = "";
    let stderr = "";
    child.stdout.setEncoding("utf8").on("data", (chunk) => (stdout += chunk));
    child.stderr.setEncoding("utf8").on("data", (chunk) => (stderr += chunk));
    child.on("error", (error) => reject(notFound(error, options.cwd)));
    child.on("close", (code) => resolve({ code, stdout, stderr }));
    const stop = options.token?.onCancellationRequested(() => child.kill());
    child.on("close", () => stop?.dispose());
    if (options.input !== undefined) {
      child.stdin.end(options.input);
    } else {
      child.stdin.end();
    }
  });
}

/**
 * Runs sable, streaming what it writes to `onOutput` as it comes.
 * @param {string[]} args
 * @param {{ cwd?: string, token?: vscode.CancellationToken, onOutput: (text: string) => void }} options
 * @returns {Promise<number | null>}
 */
function stream(args, options) {
  return new Promise((resolve, reject) => {
    const child = cp.spawn(binary(options.cwd), args, { cwd: options.cwd, env: process.env });
    child.stdout.setEncoding("utf8").on("data", options.onOutput);
    child.stderr.setEncoding("utf8").on("data", options.onOutput);
    child.on("error", (error) => reject(notFound(error, options.cwd)));
    child.on("close", resolve);
    const stop = options.token?.onCancellationRequested(() => child.kill());
    child.on("close", () => stop?.dispose());
  });
}

/**
 * Why sable could not be started, as every command says it. Node's error is
 * the same for a program and for a directory that is not there.
 * @param {Error & { code?: string }} error
 * @param {string} [cwd]
 */
function notFound(error, cwd) {
  if (error.code !== "ENOENT") {
    return error;
  }

  return cwd !== undefined && !fs.existsSync(cwd)
    ? new Error(`cannot run sable in '${cwd}': there is no such directory`)
    : new Error(`cannot run '${binary(cwd)}': install sable, or set 'sable.path' to it`);
}

/** The file a package's manifest is in (docs/05 §5.2). */
const MANIFESTS = ["package.sb"];

/** A glob for every package manifest in the workspace. */
const MANIFEST_GLOB = "**/package.sb";

/** A glob for what is no source of the workspace's: what is built, and other people's packages. */
const EXCLUDE_GLOB = "**/{target,vendor,node_modules,.git}/**";

/**
 * The package manifest in a directory, if it has one.
 * @param {string} directory
 * @returns {string | undefined}
 */
function manifestIn(directory) {
  for (const name of MANIFESTS) {
    const manifest = path.join(directory, name);
    if (fs.existsSync(manifest) && isPackage(manifest)) {
      return manifest;
    }
  }

  return undefined;
}

/**
 * The directory of the nearest package manifest, at or above the file,
 * inside the workspace; undefined for a loose file.
 * @param {vscode.Uri} uri
 * @returns {string | undefined}
 */
function packageRoot(uri) {
  const folder = vscode.workspace.getWorkspaceFolder(uri)?.uri.fsPath;
  let directory = path.dirname(uri.fsPath);
  for (;;) {
    if (manifestIn(directory)) {
      return directory;
    }

    const parent = path.dirname(directory);
    if (parent === directory || (folder !== undefined && !parent.startsWith(folder))) {
      return undefined;
    }

    directory = parent;
  }
}

/**
 * What `sable tree --json` says of the packages a directory is of, or
 * undefined where it fails.
 * @param {string} directory
 * @param {{ locked?: boolean }} [options] locked: leave the lock file alone, and fail if it is out of date
 * @returns {Promise<import("./packages").Tree | undefined>}
 */
async function tree(directory, options = {}) {
  try {
    const { code, stdout } = await run(["tree", "--json", ...(options.locked ? ["--locked"] : [])], { cwd: directory });
    return code === 0 ? JSON.parse(stdout) : undefined;
  } catch {
    return undefined;
  }
}

/**
 * Whether two paths name one place: on Windows, whatever their case (VS
 * Code writes a drive's letter small).
 * @param {string} a
 * @param {string} b
 */
function samePath(a, b) {
  const [left, right] = [path.resolve(a), path.resolve(b)];
  return process.platform === "win32" ? left.toLowerCase() === right.toLowerCase() : left === right;
}

/**
 * The `bin` to run or debug for a file of the package at `root`: of a
 * package with several programs, the one whose entry file it is, or, for
 * another file, the one the user picks. No `bin` where there is no choice;
 * undefined when the user picks none.
 * @param {string} root
 * @param {string} file
 * @returns {Promise<{ bin?: string } | undefined>}
 */
async function binaryFor(root, file) {
  const member = (await tree(root))?.members.find((m) => samePath(m.directory, root));
  const binaries = member?.targets.filter((t) => t.kind === "binary") ?? [];
  if (binaries.length < 2) {
    return {};
  }

  const entry = binaries.find((t) => samePath(t.path, file));
  if (entry) {
    return { bin: entry.name };
  }

  const picked = await vscode.window.showQuickPick(
    binaries.map((t) => ({ label: t.name, description: path.relative(root, t.path) })),
    { title: `Which program of ${member?.name}?` },
  );
  return picked && { bin: picked.label };
}

/**
 * The directory the files are named from in what `sable` prints of the
 * package `directory` is in: the root of the workspace the package is a
 * member of, else the package's own. A `workspace.sb` above need not have
 * the package as a member, so where there is one, sable is asked.
 * @param {string} directory
 * @returns {Promise<string>}
 */
async function pathRoot(directory) {
  const above = [];
  for (let next = path.resolve(directory); ; next = path.dirname(next)) {
    above.push(next);
    if (path.dirname(next) === next) {
      break;
    }
  }

  const has = (/** @type {string} */ at, /** @type {string} */ name) => fs.existsSync(path.join(at, name));
  const nearest = above.findIndex((d) => has(d, "package.sb") || has(d, "workspace.sb"));
  if (nearest < 0) {
    return directory;
  }

  const workspace = above.slice(nearest).find((d) => has(d, "workspace.sb"));
  if (!workspace || workspace === above[nearest]) {
    return above[nearest];
  }

  const root = (await tree(directory, { locked: true }))?.root;
  return root === undefined ? workspace : above.find((d) => samePath(d, root)) ?? root;
}

/**
 * Whether a manifest describes a package: every package.sb does; a
 * workspace.sb does not.
 * @param {string} manifest
 */
function isPackage(manifest) {
  return path.basename(manifest) === "package.sb";
}

/**
 * The package's name as its manifest declares it, an organization's
 * (`org/name`) whole.
 * @param {string} root
 * @returns {string | undefined}
 */
function declaredName(root) {
  const manifest = manifestIn(root);
  if (!manifest) {
    return undefined;
  }

  try {
    const text = fs.readFileSync(manifest, "utf8");
    if (path.basename(manifest) === "package.sb") {
      // `name: "..."` in the Package { } record.
      return text.match(/Package\s*\{[\s\S]*?\bname\s*:\s*"([^"]+)"/)?.[1];
    }

    const table = text.split(/^\s*\[/m).find((section) => section.startsWith("package]"));
    return table?.match(/^\s*name\s*=\s*"([^"]+)"/m)?.[1];
  } catch {
    return undefined;
  }
}

/**
 * The package's name, from its manifest: what `sable build` calls its binary.
 * @param {string} root
 * @returns {string | undefined}
 */
function packageName(root) {
  return declaredName(root)?.split("/").pop();
}

module.exports = { binary, notFound, folderOf, channel, logged, run, stream, packageRoot, packageName, declaredName, isPackage, manifestIn, tree, samePath, binaryFor, pathRoot, MANIFEST_GLOB, EXCLUDE_GLOB };

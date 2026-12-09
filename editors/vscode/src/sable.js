// @ts-check
// Finding the sable binary, running it, and finding the package a file is in.
"use strict";

const vscode = require("vscode");
const cp = require("child_process");
const fs = require("fs");
const path = require("path");

/** @type {vscode.OutputChannel | undefined} */
let output;

/** What the channel has shown, its latest part, for Collect Logs (logs.js). */
let kept = "";
const KEPT = 4 * 1024 * 1024;

/** @param {string} text */
function keep(text) {
  kept += text;
  if (kept.length > KEPT) {
    kept = kept.slice(kept.length - KEPT);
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
  return kept;
}

/**
 * The sable binary: the `sable.path` setting, with `${workspaceFolder}` and
 * `~` expanded. Left at its default, `sable` on the PATH — or, when there is
 * none and the workspace is the compiler's own repository, the compiler
 * built there (compiler/target/release, else dev), so that the compiler's
 * developers need not install it.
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

  if (expanded !== "sable" || onPath("sable")) {
    return expanded;
  }

  // The folder's own build first, then any other folder's.
  for (const workspace of [...(folder ? [folder] : []), ...(vscode.workspace.workspaceFolders ?? [])]) {
    for (const profile of ["release", "dev"]) {
      const built = path.join(workspace.uri.fsPath, "compiler", "target", profile, process.platform === "win32" ? "sable.exe" : "sable");
      if (fs.existsSync(built)) {
        return built;
      }
    }
  }

  return expanded;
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

/** @param {string} name */
function onPath(name) {
  const extensions = process.platform === "win32" ? (process.env.PATHEXT ?? ".EXE").split(";") : [""];
  for (const directory of (process.env.PATH ?? "").split(path.delimiter)) {
    for (const extension of extensions) {
      if (directory && fs.existsSync(path.join(directory, name + extension))) {
        return true;
      }
    }
  }

  return false;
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
    options.token?.onCancellationRequested(() => child.kill());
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
    options.token?.onCancellationRequested(() => child.kill());
  });
}

/**
 * @param {Error & { code?: string }} error
 * @param {string} [cwd]
 */
function notFound(error, cwd) {
  return error.code === "ENOENT"
    ? new Error(`cannot run '${binary(cwd)}': install sable, or set 'sable.path' to it`)
    : error;
}

/** The files a package's manifest may be in: Sable first (docs/05 §5.2), then the canonical TOML. */
const MANIFESTS = ["package.sb", "sable.toml"];

/** A glob for every package manifest in the workspace. */
const MANIFEST_GLOB = "**/{package.sb,sable.toml}";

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
 * Whether a manifest describes a package: every package.sb does; a
 * sable.toml when it has a [package] table (a workspace root's may not).
 * @param {string} manifest
 */
function isPackage(manifest) {
  if (path.basename(manifest) === "package.sb") {
    return true;
  }

  try {
    return /^\s*\[package\]\s*$/m.test(fs.readFileSync(manifest, "utf8"));
  } catch {
    return false;
  }
}

/**
 * The package's name as its manifest declares it, an organisation's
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

module.exports = { binary, folderOf, channel, logged, run, stream, packageRoot, packageName, declaredName, isPackage, manifestIn, MANIFEST_GLOB };

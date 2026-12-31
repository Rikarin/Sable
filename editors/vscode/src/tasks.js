// @ts-check
// Tasks: `sable build`, `run`, `test`, `check`, `bench`, `fmt` and `clean`
// for every package in the workspace. Build, check, test and bench list
// their diagnostics in Problems through build.js, leaving out what the
// language server lists already (#700); run's are matched by `$sable`.
"use strict";

const vscode = require("vscode");
const path = require("path");
const sable = require("./sable");
const build = require("./build");

const TYPE = "sable";

// How each lists diagnostics: "listed" through build.js, "matcher" by
// `$sable` (run, whose program may read its terminal), "none".
/** @type {{ command: string, group?: vscode.TaskGroup, diagnostics: "listed" | "matcher" | "none", detail: string }[]} */
const COMMANDS = [
  { command: "build", group: vscode.TaskGroup.Build, diagnostics: "listed", detail: "compile the package" },
  { command: "check", group: vscode.TaskGroup.Build, diagnostics: "listed", detail: "type-check and lint, without generating code" },
  { command: "run", diagnostics: "matcher", detail: "compile and run" },
  { command: "test", group: vscode.TaskGroup.Test, diagnostics: "listed", detail: "run the @test functions" },
  { command: "bench", diagnostics: "listed", detail: "run the @bench functions" },
  { command: "fmt", diagnostics: "none", detail: "format every source file" },
  { command: "clean", group: vscode.TaskGroup.Clean, diagnostics: "none", detail: "remove target/" },
];

/**
 * The directory a task's `cwd` names, from its workspace folder. One that
 * begins with another variable is left for VS Code to replace.
 * @param {unknown} cwd
 * @param {string} folder
 */
function directory(cwd, folder) {
  if (typeof cwd !== "string") {
    return folder;
  }

  const written = cwd.replace(/\$\{workspaceFolder\}/g, () => folder);
  return written.startsWith("${") ? written : path.resolve(folder, written);
}

/**
 * @param {string} command
 * @param {string[]} args
 * @param {string} cwd
 * @param {vscode.WorkspaceFolder | vscode.TaskScope} scope
 * @param {Record<string, unknown>} [definition]
 * @param {string} [folder] what the definition's `cwd` is from
 */
function task(command, args, cwd, scope, definition, folder = typeof scope === "object" ? scope.uri.fsPath : cwd) {
  const known = COMMANDS.find((c) => c.command === command);
  const name = args.length > 0 ? `${command} ${args.join(" ")}` : command;
  // A command the extension does not know is matched by `$sable`, as run is.
  const diagnostics = known?.diagnostics ?? "matcher";
  const binary = sable.binary(cwd);
  const resolve = (/** @type {vscode.TaskDefinition} */ given) => ({
    args: [command, ...(Array.isArray(given.args) ? given.args.map(String) : args)],
    cwd: given.cwd === undefined ? cwd : directory(given.cwd, folder),
  });
  const created = new vscode.Task(
    /** @type {vscode.TaskDefinition} */ (definition ?? { type: TYPE, command, args, cwd }),
    scope,
    name,
    "sable",
    diagnostics === "listed" ? build.execution(binary, [command, ...args], cwd, resolve) : new vscode.ProcessExecution(binary, [command, ...args], { cwd }),
    diagnostics === "matcher" ? ["$sable"] : [],
  );
  if (known) {
    created.detail = known.detail;
    if (known.group) {
      created.group = known.group;
    }
  }

  return created;
}

/** @type {vscode.TaskProvider} */
const provider = {
  async provideTasks() {
    const manifests = await vscode.workspace.findFiles(sable.MANIFEST_GLOB, "**/{target,vendor,node_modules,.git}/**");
    const tasks = [];
    for (const manifest of manifests) {
      if (!sable.isPackage(manifest.fsPath)) {
        continue;
      }

      const folder = vscode.workspace.getWorkspaceFolder(manifest);
      if (!folder) {
        continue;
      }

      const root = path.dirname(manifest.fsPath);
      const relative = path.relative(folder.uri.fsPath, root);
      for (const { command } of COMMANDS) {
        const created = task(command, [], root, folder, { type: TYPE, command, cwd: relative ? `\${workspaceFolder}/${relative}` : "${workspaceFolder}" });
        if (relative) {
          created.name = `${command} (${relative})`;
        }

        tasks.push(created);
      }
    }

    return tasks;
  },

  resolveTask(resolved) {
    const definition = resolved.definition;
    if (typeof definition.command !== "string") {
      return undefined;
    }

    const scope = resolved.scope ?? vscode.TaskScope.Workspace;
    const folder = typeof scope === "object" ? scope.uri.fsPath : sable.folderOf()?.uri.fsPath ?? process.cwd();
    const cwd = directory(definition.cwd, folder);
    const args = Array.isArray(definition.args) ? definition.args.map(String) : [];
    return task(definition.command, args, cwd, scope, definition, folder);
  },
};

/** @param {vscode.ExtensionContext} context */
function register(context) {
  context.subscriptions.push(vscode.tasks.registerTaskProvider(TYPE, provider));
}

module.exports = { register, task };

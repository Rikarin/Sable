// @ts-check
// The Sable Packages view (#702): each package of the workspace with its
// targets, its library's modules and its dependencies, read from
// `sable tree --json`; build, run, test, bench and debug from it; and
// dependencies added (`sable add`, the registry searched with
// `sable search --json`), updated and removed. A manifest saved with its
// lock file out of date is resolved again (`sable.dependencies.resolveOnSave`).
"use strict";

const vscode = require("vscode");
const fs = require("fs");
const path = require("path");
const sable = require("./sable");
const tasks = require("./tasks");

/**
 * What `sable tree --json` prints.
 * @typedef {{ kind: "library" | "binary" | "tests" | "benches", name: string, path: string }} Target
 * @typedef {{ name: string, kind: "normal" | "dev" | "build" | "tool", requirement: string | null, version: string, source: string, directory: string }} Dependency
 * @typedef {{ name: string, imports: string[] }} Module
 * @typedef {{ file: string, line: number | null, column: number | null, code: string | null, message: string }} MemberError
 * @typedef {{ name: string, version: string | null, directory: string, manifest: string, targets: Target[], modules: (string | Module)[], dependencies: Dependency[], error?: MemberError }} Member
 * @typedef {{ name: string, version: string, source: string, directory: string, manifest: string, git?: string, features: string[], dependencies: string[] }} Resolved
 * @typedef {{ root: string, lock: string, members: Member[], packages: Resolved[] }} Tree
 */

/**
 * A node of the view.
 * @typedef {{ type: "workspace", tree: Tree }
 *   | { type: "package", tree: Tree, member: Member }
 *   | { type: "target", member: Member, target: Target }
 *   | { type: "modules", member: Member }
 *   | { type: "module", name: string, imports: string[] }
 *   | { type: "dependencies", tree: Tree, member: Member }
 *   | { type: "dependency", tree: Tree, member: Member | undefined, resolved: Resolved, dependency?: Dependency }
 *   | { type: "stale", directory: string }
 *   | { type: "error", directory: string, message: string }} Node
 */

/** The manifests whose directories hold a package or a workspace. */
const ROOT_GLOB = "**/{package.sb,workspace.sb}";
const EXCLUDE = "**/{target,vendor,node_modules,.git}/**";
const MANIFEST_NAMES = ["package.sb", "workspace.sb"];

/** @type {Node[]} */
let roots = [];
const changed = new vscode.EventEmitter();
/** @type {Promise<void> | undefined} */
let refreshing;
/** @type {NodeJS.Timeout | undefined} */
let pending;

/** @type {vscode.TreeDataProvider<Node>} */
const provider = {
  onDidChangeTreeData: changed.event,
  getChildren: (node) => children(node),
  getTreeItem: (node) => item(node),
};

/** @param {vscode.ExtensionContext} context */
function register(context) {
  const command = (/** @type {string} */ id, /** @type {(...args: any[]) => any} */ handler) =>
    context.subscriptions.push(vscode.commands.registerCommand(id, handler));

  context.subscriptions.push(vscode.window.registerTreeDataProvider("sable.packages", provider));
  command("sable.packages.refresh", () => refresh());
  command("sable.packages.build", (/** @type {Node} */ node) => runTask("build", node));
  command("sable.packages.run", (/** @type {Node} */ node) => runTask("run", node));
  command("sable.packages.test", (/** @type {Node} */ node) => runTask("test", node));
  command("sable.packages.bench", (/** @type {Node} */ node) => runTask("bench", node));
  command("sable.packages.debug", (/** @type {Node} */ node) => debug(node));
  command("sable.packages.openManifest", (/** @type {Node} */ node) => openManifest(node));
  command("sable.packages.goToSource", (/** @type {Node} */ node) => goToSource(node));
  command("sable.packages.addDependency", (/** @type {Node} */ node) => addDependency(node));
  command("sable.packages.updateDependencies", (/** @type {Node} */ node) => updateDependencies(node));
  command("sable.packages.update", (/** @type {Node} */ node) => update(node));
  command("sable.packages.remove", (/** @type {Node} */ node) => remove(node));
  command("sable.packages.resolve", (/** @type {Node} */ node) => resolve(node));

  const watcher = vscode.workspace.createFileSystemWatcher("**/{package.sb,workspace.sb,sable.lock}");
  const later = () => scheduleRefresh();
  context.subscriptions.push(
    watcher,
    watcher.onDidChange(later),
    watcher.onDidCreate(later),
    watcher.onDidDelete(later),
    vscode.workspace.onDidChangeWorkspaceFolders(later),
    vscode.workspace.onDidSaveTextDocument((document) => saved(document)),
  );

  void quietly(refresh());
}

/**
 * A refresh no one waits for: its failure goes to the Sable output.
 * @param {Promise<void>} refreshed
 */
function quietly(refreshed) {
  return refreshed.catch((error) => sable.channel().appendLine(`reading the packages failed: ${error instanceof Error ? error.message : String(error)}`));
}

/** Reads the packages again soon: several changes at once are read once. */
function scheduleRefresh() {
  if (pending) {
    clearTimeout(pending);
  }

  pending = setTimeout(() => {
    pending = undefined;
    void quietly(refresh());
  }, 300);
}

/**
 * Reads every package of the workspace again: `sable tree --json --locked`
 * in each directory with a manifest that no workspace read before it holds,
 * the shallowest first, so a workspace's root lists its members.
 * @returns {Promise<void>}
 */
function refresh() {
  const run = (refreshing ?? Promise.resolve()).then(async () => {
    const manifests = await vscode.workspace.findFiles(ROOT_GLOB, EXCLUDE);
    const directories = [...new Set(manifests.map((m) => path.dirname(m.fsPath)))].sort(
      (a, b) => a.split(path.sep).length - b.split(path.sep).length || a.localeCompare(b),
    );
    /** @type {Set<string>} */
    const covered = new Set();
    /** @type {Node[]} */
    const found = [];
    for (const directory of directories) {
      if (covered.has(directory)) {
        continue;
      }

      const node = await read(directory);
      const at = found.findIndex((other) => "tree" in other && "tree" in node && same(other.tree.root, node.tree.root));
      if (at < 0) {
        found.push(node);
      } else {
        found[at] = joined(found[at], node);
      }

      covered.add(directory);
      if (node.type === "workspace" || node.type === "package") {
        covered.add(node.tree.root);
        node.tree.members.forEach((m) => covered.add(m.directory));
      }
    }

    roots = found;
    await vscode.commands.executeCommand("setContext", "sable.hasPackages", found.length > 0);
    changed.fire(undefined);
  });
  refreshing = run.catch(() => {});
  return run;
}

/**
 * The node for the packages a directory's `sable tree --json --locked` lists.
 * @param {string} directory
 * @returns {Promise<Node>}
 */
async function read(directory) {
  let result;
  try {
    result = await sable.run(["tree", "--json", "--locked"], { cwd: directory });
  } catch (error) {
    return { type: "error", directory, message: error instanceof Error ? error.message : String(error) };
  }

  if (result.code !== 0) {
    if (/--locked forbids it/.test(result.stderr)) {
      return { type: "stale", directory };
    }

    return { type: "error", directory, message: firstError(result.stderr || result.stdout) };
  }

  /** @type {Tree} */
  let tree;
  try {
    tree = JSON.parse(result.stdout);
  } catch (error) {
    return { type: "error", directory, message: `could not read 'sable tree --json': ${error instanceof Error ? error.message : String(error)}` };
  }

  // A lone package is shown as itself; a workspace as its members.
  const alone = tree.members.length === 1 && same(tree.members[0].directory, tree.root);
  return alone ? { type: "package", tree, member: tree.members[0] } : { type: "workspace", tree };
}

/**
 * Two nodes of one workspace as one. Where a workspace's root is itself a
 * package, `sable tree` lists that package alone there, and of each other
 * member itself.
 * @param {Node} first
 * @param {Node} second
 * @returns {Node}
 */
function joined(first, second) {
  if (!("tree" in first) || !("tree" in second)) {
    return first;
  }

  const [a, b] = [first.tree, second.tree];
  const members = b.members.filter((m) => !a.members.some((known) => same(known.directory, m.directory)));
  const packages = b.packages.filter((p) => !a.packages.some((known) => known.name === p.name));
  return { type: "workspace", tree: { ...a, members: [...a.members, ...members], packages: [...a.packages, ...packages] } };
}

/**
 * @param {string} a
 * @param {string} b
 */
function same(a, b) {
  return path.resolve(a) === path.resolve(b);
}

/**
 * The first error a command reported, without its `error: `.
 * @param {string} text
 */
function firstError(text) {
  const line = text.split(/\r?\n/).find((l) => l.startsWith("error")) ?? text.split(/\r?\n/).find((l) => l.trim()) ?? "failed";
  return line.replace(/^error(\[\w+\])?:\s*/, "");
}

/**
 * @param {Node | undefined} node
 * @returns {Node[]}
 */
function children(node) {
  if (!node) {
    return roots;
  }

  switch (node.type) {
    case "workspace":
      return node.tree.members.map((member) => ({ type: "package", tree: node.tree, member }));
    case "package": {
      /** @type {Node[]} */
      const list = node.member.targets.map((target) => ({ type: "target", member: node.member, target }));
      if (node.member.modules.length > 0) {
        list.push({ type: "modules", member: node.member });
      }

      if (node.member.dependencies.length > 0) {
        list.push({ type: "dependencies", tree: node.tree, member: node.member });
      }

      return list;
    }
    case "modules":
      // A toolchain up to 0.24 gives a module as its name alone.
      return node.member.modules.map((m) => (typeof m === "string" ? { type: "module", name: m, imports: [] } : { type: "module", name: m.name, imports: m.imports }));
    case "dependencies":
      return node.member.dependencies.flatMap((dependency) => {
        const resolved = node.tree.packages.find((p) => p.name === dependency.name);
        return resolved ? [{ type: "dependency", tree: node.tree, member: node.member, resolved, dependency }] : [];
      });
    case "dependency":
      return node.resolved.dependencies.flatMap((name) => {
        const resolved = node.tree.packages.find((p) => p.name === name);
        return resolved ? [{ type: "dependency", tree: node.tree, member: undefined, resolved }] : [];
      });
    default:
      return [];
  }
}

/**
 * @param {Node} node
 * @returns {vscode.TreeItem}
 */
function item(node) {
  const { Collapsed, Expanded, None } = vscode.TreeItemCollapsibleState;
  switch (node.type) {
    case "workspace": {
      const item = new vscode.TreeItem(path.basename(node.tree.root), Expanded);
      item.description = "workspace";
      item.tooltip = node.tree.root;
      item.iconPath = new vscode.ThemeIcon("folder-library");
      item.contextValue = "sable.workspace";
      return item;
    }
    case "package": {
      // One no command can work on, for an error of its manifest or of one
      // it depends on, or because it is not there: opened at the error.
      const { error } = node.member;
      if (error) {
        const item = new vscode.TreeItem(node.member.name, node.member.targets.length > 0 ? Collapsed : None);
        item.description = error.message;
        item.tooltip = `${error.file}${error.line ? `:${error.line}:${error.column ?? 1}` : ""}: ${error.message}`;
        item.iconPath = new vscode.ThemeIcon("error");
        item.contextValue = "sable.error";
        const [line, column] = [(error.line ?? 1) - 1, (error.column ?? 1) - 1];
        item.command = { title: "Open", command: "vscode.open", arguments: [vscode.Uri.file(error.file), { selection: new vscode.Range(line, column, line, column) }] };
        return item;
      }

      const item = new vscode.TreeItem(node.member.name, Expanded);
      item.description = node.member.version ?? undefined;
      item.tooltip = node.member.directory;
      item.iconPath = new vscode.ThemeIcon("package");
      const runnable = node.member.targets.some((t) => t.kind === "binary");
      item.contextValue = runnable ? "sable.package.runnable" : "sable.package";
      return item;
    }
    case "target": {
      const { kind, name } = node.target;
      const item = new vscode.TreeItem(name, None);
      item.description = kind === "binary" ? "binary" : kind === "library" ? "library" : kind;
      item.tooltip = node.target.path;
      item.iconPath = new vscode.ThemeIcon(kind === "binary" ? "terminal" : kind === "library" ? "library" : kind === "tests" ? "beaker" : "dashboard");
      item.contextValue = `sable.target.${kind}`;
      item.resourceUri = vscode.Uri.file(node.target.path);
      if (kind === "binary" || kind === "library") {
        item.command = { title: "Open", command: "vscode.open", arguments: [vscode.Uri.file(node.target.path)] };
      }

      return item;
    }
    case "modules": {
      const item = new vscode.TreeItem("Modules", Collapsed);
      item.iconPath = new vscode.ThemeIcon("symbol-namespace");
      item.contextValue = "sable.modules";
      return item;
    }
    case "module": {
      const item = new vscode.TreeItem(node.name, None);
      item.tooltip = node.imports.length > 0 ? `imports ${node.imports.join(", ")}` : undefined;
      item.iconPath = new vscode.ThemeIcon("symbol-module");
      return item;
    }
    case "dependencies": {
      const item = new vscode.TreeItem("Dependencies", Collapsed);
      item.iconPath = new vscode.ThemeIcon("references");
      item.contextValue = "sable.dependencies";
      return item;
    }
    case "dependency": {
      const { resolved, dependency } = node;
      const item = new vscode.TreeItem(resolved.name, resolved.dependencies.length > 0 ? Collapsed : None);
      item.description = describe(resolved, dependency);
      item.tooltip = new vscode.MarkdownString().appendText(
        [`${resolved.name} ${resolved.version}`, dependency?.requirement ? `requires ${dependency.requirement}` : "", resolved.git ?? "", resolved.directory].filter(Boolean).join("\n"),
      );
      item.iconPath = new vscode.ThemeIcon(resolved.source === "registry" ? "package" : resolved.source === "git" ? "git-branch" : "folder");
      item.contextValue = dependency ? "sable.dependency" : "sable.dependency.transitive";
      return item;
    }
    case "stale": {
      const item = new vscode.TreeItem(path.basename(node.directory), None);
      item.description = "sable.lock is out of date";
      item.tooltip = `${node.directory}: the lock file does not match the manifest. Resolve the dependencies again ('sable tree').`;
      item.iconPath = new vscode.ThemeIcon("warning");
      item.contextValue = "sable.stale";
      item.command = { title: "Resolve", command: "sable.packages.resolve", arguments: [node] };
      return item;
    }
    case "error": {
      const item = new vscode.TreeItem(path.basename(node.directory), None);
      item.description = node.message;
      item.tooltip = `${node.directory}: ${node.message}`;
      item.iconPath = new vscode.ThemeIcon("error");
      item.contextValue = "sable.error";
      return item;
    }
  }
}

/**
 * A dependency's description: the version chosen, what the manifest
 * requires, where it comes from and of what kind it is.
 * @param {Resolved} resolved
 * @param {Dependency | undefined} dependency
 */
function describe(resolved, dependency) {
  const parts = [resolved.version];
  if (dependency?.requirement) {
    parts.push(`(${dependency.requirement})`);
  }

  if (resolved.source !== "registry") {
    parts.push(resolved.source === "member" ? "member" : resolved.source);
  }

  if (dependency && dependency.kind !== "normal") {
    parts.push(dependency.kind);
  }

  return parts.join(" · ");
}

/**
 * The member a node is of.
 * @param {Node} node
 * @returns {Member | undefined}
 */
function memberOf(node) {
  return node && "member" in node ? node.member : undefined;
}

/**
 * Runs a task on the package or the target: `--bin <name>` for a binary.
 * @param {string} command
 * @param {Node} node
 */
async function runTask(command, node) {
  const member = memberOf(node);
  if (!member) {
    return;
  }

  await vscode.workspace.saveAll(false);
  const args = node.type === "target" && node.target.kind === "binary" ? ["--bin", node.target.name] : [];
  const scope = vscode.workspace.getWorkspaceFolder(vscode.Uri.file(member.directory)) ?? vscode.TaskScope.Workspace;
  const created = tasks.task(command, args, member.directory, scope);
  created.presentationOptions = command === "build"
    ? { reveal: vscode.TaskRevealKind.Silent, clear: true }
    : { reveal: vscode.TaskRevealKind.Always, focus: false, clear: true };
  await vscode.tasks.executeTask(created);
}

/**
 * Debugs the package's binary, or the binary chosen: the `sable` debug
 * configuration, as F5 starts it.
 * @param {Node} node
 */
async function debug(node) {
  const member = memberOf(node);
  if (!member) {
    return;
  }

  await vscode.workspace.saveAll(false);
  const bin = node.type === "target" && node.target.kind === "binary" ? node.target.name : undefined;
  await vscode.debug.startDebugging(vscode.workspace.getWorkspaceFolder(vscode.Uri.file(member.directory)), {
    type: "sable",
    request: "launch",
    name: `Debug ${bin ?? member.name}`,
    package: member.directory,
    cwd: member.directory,
    ...(bin ? { bin } : {}),
  });
}

/** @param {Node} node */
async function openManifest(node) {
  const manifest = node.type === "dependency" ? node.resolved.manifest : node.type === "package" ? node.member.manifest : undefined;
  if (manifest) {
    await vscode.window.showTextDocument(vscode.Uri.file(manifest));
  }
}

/**
 * Opens a dependency's library: the file its source starts at, else its manifest.
 * @param {Node} node
 */
async function goToSource(node) {
  if (node.type !== "dependency") {
    return;
  }

  const library = path.join(node.resolved.directory, "src", "lib.sb");
  await vscode.window.showTextDocument(vscode.Uri.file(fs.existsSync(library) ? library : node.resolved.manifest));
}

/**
 * Runs a sable command that changes the manifest or the lock file, its
 * output to the Sable output, an error as a notification; then reads the
 * packages again.
 * @param {string[]} args
 * @param {string} cwd
 * @param {string} title
 * @returns {Promise<boolean>} whether it succeeded
 */
async function change(args, cwd, title) {
  const output = sable.channel();
  output.appendLine(`> sable ${args.join(" ")}    (in ${cwd})`);
  let result;
  try {
    result = await vscode.window.withProgress({ location: vscode.ProgressLocation.Notification, title: `Sable: ${title}` }, () => sable.run(args, { cwd }));
  } catch (error) {
    vscode.window.showErrorMessage(`Sable: ${error instanceof Error ? error.message : String(error)}`);
    return false;
  }

  output.append(result.stdout);
  output.append(result.stderr);
  await refresh();
  if (result.code !== 0) {
    const choice = await vscode.window.showErrorMessage(`Sable: ${firstError(result.stderr || result.stdout)}`, "Show Output");
    if (choice === "Show Output") {
      output.show(true);
    }

    return false;
  }

  return true;
}

/**
 * Add Dependency…: a package of the registry, searched as you type, or one
 * on disk; then its requirement and whether it is a dev-dependency.
 * @param {Node} node
 */
async function addDependency(node) {
  const member = memberOf(node);
  if (!member) {
    return;
  }

  const chosen = await choosePackage(member);
  if (!chosen) {
    return;
  }

  /** @type {string[]} */
  const args = ["add"];
  if (chosen.path) {
    const name = sable.declaredName(chosen.path);
    if (!name) {
      vscode.window.showErrorMessage(`Sable: there is no package in '${chosen.path}'.`);
      return;
    }

    args.push(name, "--path", path.relative(member.directory, chosen.path).split(path.sep).join("/") || ".");
  } else {
    const requirement = await vscode.window.showInputBox({
      title: `Add ${chosen.name} to ${member.name}`,
      prompt: "The version requirement: empty for the newest version's (^), or like 1.2, ^0.4.1, =2.0.0",
      placeHolder: chosen.version ? `^${chosen.version}` : "the newest",
    });
    if (requirement === undefined) {
      return;
    }

    const name = /** @type {string} */ (chosen.name);
    args.push(requirement.trim() ? `${name}@${requirement.trim()}` : name);
  }

  const kind = await vscode.window.showQuickPick(
    [
      { label: "Dependency", description: "for the package's code", dev: false },
      { label: "Dev-dependency", description: "for its tests and benchmarks only", dev: true },
    ],
    { title: `Add ${args[1]} to ${member.name} as` },
  );
  if (!kind) {
    return;
  }

  if (kind.dev) {
    args.push("--dev");
  }

  args.push("-p", member.name);
  await change(args, member.directory, `adding ${args[1]} to ${member.name}`);
}

/**
 * A quick pick of the registry's packages, `sable search --json` as you
 * type, and "a package on disk": the registry's package, or the directory.
 * @param {Member} member
 * @returns {Promise<{ name: string, version?: string, path?: undefined } | { path: string, name?: undefined, version?: undefined } | undefined>}
 */
function choosePackage(member) {
  const onDisk = { label: "$(folder) A package on disk…", alwaysShow: true, description: "a path dependency" };
  /** @type {vscode.QuickPick<any>} */
  const pick = vscode.window.createQuickPick();
  pick.title = `Add a dependency to ${member.name}`;
  pick.placeholder = "Search the registry";
  pick.matchOnDescription = true;
  pick.items = [onDisk];
  let asked = 0;
  /** @type {NodeJS.Timeout | undefined} */
  let timer;
  const search = (/** @type {string} */ query) => {
    const mine = ++asked;
    if (!query.trim()) {
      pick.busy = false;
      pick.items = [onDisk];
      return;
    }

    pick.busy = true;
    sable.run(["search", ...query.trim().split(/\s+/), "--json"], { cwd: member.directory }).then(
      (result) => {
        if (mine !== asked) {
          return;
        }

        pick.busy = false;
        if (result.code !== 0) {
          // No network, no registry: say so, rather than show nothing.
          pick.items = [onDisk, { label: `$(warning) ${firstError(result.stderr || result.stdout)}`, alwaysShow: true, unavailable: true }];
          return;
        }

        /** @type {{ name: string, version: string, description: string | null }[]} */
        const hits = result.stdout.split("\n").filter((line) => line.trim()).map((line) => JSON.parse(line)).filter((hit) => hit.type === "searchResult");
        pick.items = hits.length > 0
          ? [onDisk, ...hits.map((h) => ({ label: h.name, description: h.version, detail: h.description ?? undefined, alwaysShow: true, hit: h }))]
          : [onDisk, { label: `No package matches '${query.trim()}'`, alwaysShow: true, unavailable: true }];
      },
      (error) => {
        if (mine === asked) {
          pick.busy = false;
          pick.items = [onDisk, { label: `$(warning) ${error instanceof Error ? error.message : String(error)}`, alwaysShow: true, unavailable: true }];
        }
      },
    );
  };

  return new Promise((done) => {
    let settled = false;
    const finish = (/** @type {any} */ value) => {
      if (!settled) {
        settled = true;
        done(value);
        pick.dispose();
      }
    };

    pick.onDidChangeValue((value) => {
      if (timer) {
        clearTimeout(timer);
      }

      timer = setTimeout(() => search(value), 250);
    });
    pick.onDidAccept(async () => {
      const selected = /** @type {any} */ (pick.selectedItems[0]);
      if (!selected || selected.unavailable) {
        return;
      }

      if (selected === onDisk) {
        pick.hide();
        const folder = await vscode.window.showOpenDialog({
          canSelectFiles: false,
          canSelectFolders: true,
          openLabel: "Add This Package",
          defaultUri: vscode.Uri.file(path.dirname(member.directory)),
        });
        finish(folder?.[0] ? { path: folder[0].fsPath } : undefined);
        return;
      }

      finish({ name: selected.hit.name, version: selected.hit.version });
    });
    pick.onDidHide(() => {
      // Hidden for the folder dialog, the choice is still to come.
      if (pick.selectedItems[0] !== onDisk) {
        finish(undefined);
      }
    });
    pick.show();
  });
}

/**
 * Updates the package's dependencies of the registry and of git, within
 * their requirements.
 * @param {Node} node
 */
async function updateDependencies(node) {
  const member = memberOf(node);
  if (!member) {
    return;
  }

  const names = member.dependencies.filter((d) => d.source === "registry" || d.source === "git").map((d) => d.name);
  if (names.length === 0) {
    vscode.window.showInformationMessage(`Sable: ${member.name} has no dependency of the registry or of git to update.`);
    return;
  }

  await change(["update", ...names], member.directory, `updating ${member.name}'s dependencies`);
}

/** @param {Node} node */
async function update(node) {
  if (node.type !== "dependency" || !node.member) {
    return;
  }

  await change(["update", node.resolved.name], node.member.directory, `updating ${node.resolved.name}`);
}

/** @param {Node} node */
async function remove(node) {
  if (node.type !== "dependency" || !node.member) {
    return;
  }

  const choice = await vscode.window.showWarningMessage(`Remove ${node.resolved.name} from ${node.member.name}?`, { modal: true }, "Remove");
  if (choice !== "Remove") {
    return;
  }

  await change(["remove", node.resolved.name, "-p", node.member.name], node.member.directory, `removing ${node.resolved.name}`);
}

/**
 * Resolves the dependencies again, writing the lock file: `sable tree`.
 * @param {Node | string} node the stale node, or a directory
 */
async function resolve(node) {
  const directory = typeof node === "string" ? node : node.type === "stale" || node.type === "error" ? node.directory : undefined;
  if (directory) {
    await change(["tree"], directory, "resolving the dependencies");
  }
}

/**
 * A manifest saved: its lock file resolved again when it is out of date
 * and `sable.dependencies.resolveOnSave` is on (the language server reads
 * the new lock file as it changes), and the view read again.
 * @param {vscode.TextDocument} document
 */
async function saved(document) {
  if (document.uri.scheme !== "file" || !MANIFEST_NAMES.includes(path.basename(document.uri.fsPath))) {
    return;
  }

  const directory = path.dirname(document.uri.fsPath);
  if (vscode.workspace.getConfiguration("sable", document.uri).get("dependencies.resolveOnSave", true)) {
    const node = await read(directory);
    if (node.type === "stale") {
      await change(["tree"], directory, "resolving the dependencies again");
      return;
    }
  }

  await refresh();
}

/** What the view shows at its top, for tests. */
function shown() {
  return roots;
}

module.exports = { register, refresh, provider, shown, saved, resolve, ROOT_GLOB };

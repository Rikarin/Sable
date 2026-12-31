// @ts-check
// Debugging: a `sable` launch configuration builds the program with debug
// information, then hands it to an lldb debug adapter — LLVM's lldb-dap
// extension or CodeLLDB, whichever is installed — with Sable's formatters
// loaded, so that a String shows its text and a union its case.
"use strict";

const vscode = require("vscode");
const fs = require("fs");
const path = require("path");
const sable = require("./sable");

/** The debug adapters we can hand a program to, in order of preference. */
const ADAPTERS = [
  { extension: "llvm-vs-code-extensions.lldb-dap", type: "lldb-dap" },
  { extension: "vadimcn.vscode-lldb", type: "lldb" },
];

/** What the plugin knows a condition in Sable by (tools/lldb/sable_lldb.py, SABLE_CONDITION). */
const CONDITION = "1 // sable: ";

/** @param {vscode.ExtensionContext} context */
function register(context) {
  context.subscriptions.push(
    vscode.debug.registerDebugConfigurationProvider("sable", new Provider(context)),
    vscode.debug.registerDebugConfigurationProvider("sable", {
      provideDebugConfigurations: (folder) => initialConfigurations(folder),
    }, vscode.DebugConfigurationProviderTriggerKind.Initial),
    ...ADAPTERS.map(({ type }) => vscode.debug.registerDebugAdapterTrackerFactory(type, {
      createDebugAdapterTracker: (session) => (loadsPlugin(session.configuration) ? { onWillReceiveMessage: (message) => markConditions(message, type) } : undefined),
    })),
  );
}

/**
 * Whether a session has Sable's plugin, which alone reads a condition that is marked.
 * @param {vscode.DebugConfiguration} configuration
 */
function loadsPlugin(configuration) {
  const commands = configuration.initCommands;
  return Array.isArray(commands) && commands.some((c) => typeof c === "string" && /^command script import .*sable_lldb\.py"$/.test(c));
}

/**
 * Has each breakpoint's condition read as Sable alone: lldb reads one as C first, whose `a == b`
 * of two Strings compares where they are and never holds. The plugin reads what follows the mark,
 * and C a 1. The message is changed in place, on its way to the adapter: what the editor shows is
 * what was typed.
 * @param {any} message
 * @param {string} type
 */
function markConditions(message, type) {
  if (message?.type !== "request" || !/^set(Function|Data|Instruction)?Breakpoints$/.test(message.command)) {
    return;
  }

  for (const breakpoint of message.arguments?.breakpoints ?? []) {
    const condition = typeof breakpoint.condition === "string" ? breakpoint.condition.trim() : "";
    // CodeLLDB reads '/py ...', '/se ...' and '/nat ...' in its own languages, the last lldb's.
    if (condition && !condition.startsWith(CONDITION) && !(type === "lldb" && /^\/(py|se|nat)\s/.test(condition))) {
      breakpoint.condition = (type === "lldb" ? "/nat " : "") + CONDITION + condition.replace(/\s*\n\s*/g, " ");
    }
  }
}

/** @param {vscode.WorkspaceFolder | undefined} folder */
function initialConfigurations(folder) {
  const hasPackage = folder ? sable.manifestIn(folder.uri.fsPath) !== undefined : false;
  return [
    hasPackage
      ? { type: "sable", request: "launch", name: "Debug the package", args: [], cwd: "${workspaceFolder}" }
      : { type: "sable", request: "launch", name: "Debug this file", program: "${file}", args: [], cwd: "${fileDirname}" },
  ];
}

/** @implements {vscode.DebugConfigurationProvider} */
class Provider {
  /** @param {vscode.ExtensionContext} context */
  constructor(context) {
    this.context = context;
  }

  /**
   * F5 with no launch.json: debug the package the active file is in (of
   * several programs, the file's), or the file.
   * @param {vscode.WorkspaceFolder | undefined} _folder
   * @param {vscode.DebugConfiguration} configuration
   */
  async resolveDebugConfiguration(_folder, configuration) {
    if (!configuration.type && !configuration.request && !configuration.name) {
      const editor = vscode.window.activeTextEditor;
      if (editor?.document.languageId !== "sable") {
        return undefined;
      }

      const root = sable.packageRoot(editor.document.uri);
      if (!root) {
        return { type: "sable", request: "launch", name: "Debug this file", program: editor.document.uri.fsPath };
      }

      const binary = await sable.binaryFor(root, editor.document.uri.fsPath);
      return binary && { type: "sable", request: "launch", name: binary.bin ? `Debug ${binary.bin}` : "Debug the package", cwd: root, package: root, ...binary };
    }

    return configuration;
  }

  /**
   * Builds, then becomes the adapter's own configuration.
   * @param {vscode.WorkspaceFolder | undefined} folder
   * @param {vscode.DebugConfiguration} configuration
   * @param {vscode.CancellationToken} [token]
   */
  async resolveDebugConfigurationWithSubstitutedVariables(folder, configuration, token) {
    const adapter = ADAPTERS.find((a) => vscode.extensions.getExtension(a.extension));
    if (!adapter) {
      const choice = await vscode.window.showErrorMessage(
        "Sable: debugging needs an lldb debug adapter: install LLVM's 'LLDB DAP' extension or CodeLLDB.",
        "Find LLDB DAP",
        "Find CodeLLDB",
      );
      if (choice) {
        vscode.commands.executeCommand("workbench.extensions.search", choice === "Find LLDB DAP" ? ADAPTERS[0].extension : ADAPTERS[1].extension);
      }

      return undefined;
    }

    let executable;
    try {
      executable = await build(this.context, folder, configuration, token);
    } catch (error) {
      vscode.window.showErrorMessage(`Sable: ${error instanceof Error ? error.message : String(error)}`);
      return undefined;
    }

    if (!executable) {
      return undefined;
    }

    const plugin = path.join(this.context.globalStorageUri.fsPath, "sable_lldb.py");
    const written = await sable.run(["debug", "--write-plugin", "--output", plugin]);
    const initCommands = [
      // A macOS .dSYM carries the same plugin; it is loaded here instead, and once.
      "settings set target.load-script-from-symbol-file false",
      ...(written.code === 0 ? [`command script import "${plugin}"`] : []),
      ...(Array.isArray(configuration.initCommands) ? configuration.initCommands : []),
    ];

    const { package: _package, ...rest } = configuration;
    return {
      ...rest,
      type: adapter.type,
      request: "launch",
      program: executable,
      args: Array.isArray(configuration.args) ? configuration.args : [],
      cwd: configuration.cwd ?? (configuration.package || path.dirname(executable)),
      initCommands,
      ...(adapter.type === "lldb" ? { sourceLanguages: ["sable"] } : {}),
    };
  }
}

/**
 * Builds what the configuration names with debug information: a .sb file
 * on its own, or a package (dev builds carry debug information).
 * @param {vscode.ExtensionContext} context
 * @param {vscode.WorkspaceFolder | undefined} folder
 * @param {vscode.DebugConfiguration} configuration
 * @param {vscode.CancellationToken} [token]
 * @returns {Promise<string | undefined>} the executable, or undefined when the build failed
 */
async function build(context, folder, configuration, token) {
  const program = typeof configuration.program === "string" ? configuration.program : undefined;
  if (program && !program.endsWith(".sb")) {
    return program; // Already built, by a preLaunchTask or by hand.
  }

  const buildArgs = Array.isArray(configuration.buildArgs) ? configuration.buildArgs.map(String) : [];
  /** @type {string[]} */
  let args;
  let cwd;
  /** Where the program will be; of a package, the build says. @type {string | undefined} */
  let executable;
  /** @type {string | undefined} */
  let root;
  if (program) {
    const storage = context.storageUri?.fsPath ?? context.globalStorageUri.fsPath;
    const directory = path.join(storage, "debug");
    fs.mkdirSync(directory, { recursive: true });
    executable = path.join(directory, path.basename(program, ".sb") + (process.platform === "win32" ? ".exe" : ""));
    args = ["build", program, "-g", ...buildArgs, "-o", executable];
    cwd = path.dirname(program);
  } else {
    root = typeof configuration.package === "string" ? configuration.package
      : typeof configuration.cwd === "string" && sable.manifestIn(configuration.cwd) ? configuration.cwd
        : folder?.uri.fsPath;
    if (!root || !sable.manifestIn(root)) {
      throw new Error("no package to debug: set 'program' to a .sb file, or 'package' to a directory with a package.sb");
    }

    args = [
      "build",
      ...(typeof configuration.bin === "string" ? ["--bin", configuration.bin] : []),
      ...buildArgs,
      "--message-format",
      "json",
    ];
    cwd = root;
  }

  const output = sable.channel();
  output.appendLine(`> sable ${args.join(" ")}`);
  const result = await vscode.window.withProgress(
    { location: vscode.ProgressLocation.Window, title: "Sable: building for the debugger" },
    () => sable.run(args, { cwd, token }),
  );
  const messages = root ? messagesIn(result.stdout) : [];
  output.append(root ? messages.map(shown).join("") : result.stdout);
  output.append(result.stderr);
  if (token?.isCancellationRequested) {
    return undefined; // Stopped by the user: the build did not fail.
  }

  if (result.code !== 0) {
    output.show(true);
    vscode.window.showErrorMessage("Sable: the build failed; the output says why.");
    return undefined;
  }

  return root ? chooseBuilt(root, messages, configuration.bin) : executable;
}

/**
 * A line of `sable build --message-format json`: an executable built is an
 * `artifact`; a diagnostic has its text as `rendered`, a message as `text`.
 * @typedef {{ type: string, kind?: string, package?: string, name?: string, path?: string, text?: string, rendered?: string }} BuildMessage
 */

/**
 * @param {string} printed
 * @returns {BuildMessage[]}
 */
function messagesIn(printed) {
  return printed.split(/\r?\n/).flatMap((line) => {
    try {
      return line.startsWith("{") ? [JSON.parse(line)] : [];
    } catch {
      return [];
    }
  });
}

/**
 * What a message of a build says to a person: nothing, for its progress.
 * @param {BuildMessage} message
 */
function shown(message) {
  const text = message.rendered ?? (message.type === "message" ? message.text : undefined);
  return text === undefined ? "" : `${text}\n`;
}

/**
 * The executable to debug among those a build of the package at `root` says
 * it made: the one asked for, the only one, or the one the user picks.
 * @param {string} root
 * @param {BuildMessage[]} messages
 * @param {unknown} bin
 * @returns {Promise<string | undefined>}
 */
async function chooseBuilt(root, messages, bin) {
  const built = messages.filter((m) => m.type === "artifact" && m.kind === "executable" && m.path && (typeof bin !== "string" || m.name === bin));
  if (built.length === 0) {
    throw new Error(`the build of '${root}' made no ${typeof bin === "string" ? `program '${bin}'` : "program"} to debug`);
  }

  const chosen = built.length === 1
    ? built[0].path
    : (await vscode.window.showQuickPick(built.map((m) => ({ label: m.name ?? "", description: m.path })), { title: "Debug which program?" }))?.description;
  if (chosen && !fs.existsSync(chosen)) {
    throw new Error(`the build says it made '${chosen}', which is not there`);
  }

  return chosen;
}

module.exports = { register };

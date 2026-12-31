// @ts-nocheck
// A stand-in for the `vscode` module and for `vscode-languageclient/node`,
// enough of each for the extension's modules to load and run under plain
// node: what they register, run and show is recorded, so a test can look.
// VS Code's own test host needs a display and a download of VS Code; this
// needs neither, and runs wherever `npm test` does.
"use strict";

const fs = require("fs");
const path = require("path");
const Module = require("module");

class Disposable {
  constructor(dispose = () => {}) {
    this.dispose = dispose;
  }
}

class EventEmitter {
  constructor() {
    this.listeners = [];
    this.event = (listener) => {
      this.listeners.push(listener);
      return new Disposable(() => (this.listeners = this.listeners.filter((l) => l !== listener)));
    };
  }

  fire(value) {
    return Promise.all(this.listeners.map((l) => l(value)));
  }
}

class Uri {
  constructor(scheme, fsPath) {
    this.scheme = scheme;
    this.fsPath = fsPath;
    this.path = fsPath;
  }

  static file(file) {
    return new Uri("file", path.resolve(file));
  }

  static parse(text) {
    const url = new URL(text);
    if (process.platform === "win32" && /^file:\/\/\/[a-z]:/i.test(text)) {
      return Uri.file(require("url").fileURLToPath(url));
    }

    return new Uri(url.protocol.replace(/:$/, ""), decodeURIComponent(url.pathname));
  }

  static joinPath(base, ...parts) {
    return new Uri(base.scheme, path.join(base.fsPath, ...parts));
  }

  toString() {
    return `${this.scheme}://${this.fsPath}`;
  }
}

class Position {
  constructor(line, character) {
    this.line = line;
    this.character = character;
  }
}

class Range {
  constructor(startLine, startCharacter, endLine, endCharacter) {
    this.start = new Position(startLine, startCharacter);
    this.end = new Position(endLine, endCharacter);
  }
}

const TextDocumentChangeReason = { Undo: 1, Redo: 2 };

class SnippetString {
  constructor(value) {
    this.value = value;
  }
}

class Location {
  constructor(uri, range) {
    this.uri = uri;
    this.range = range;
  }
}

class CodeLens {
  constructor(range, command) {
    this.range = range;
    this.command = command;
  }
}

class CodeActionKind {
  constructor(value) {
    this.value = value;
  }
}
CodeActionKind.QuickFix = new CodeActionKind("quickfix");

class CodeAction {
  constructor(title, kind) {
    this.title = title;
    this.kind = kind;
  }
}

class MarkdownString {
  constructor(value = "") {
    this.value = value;
  }

  appendText(text) {
    this.value += text;
    return this;
  }

  appendCodeblock(code, language) {
    this.value += `\n\`\`\`${language}\n${code}\n\`\`\`\n`;
    return this;
  }
}

class TestTag {
  constructor(id) {
    this.id = id;
  }
}

class TestMessage {
  constructor(message) {
    this.message = message;
  }
}

// Test coverage, as VS Code 1.88 has it.
class TestCoverageCount {
  constructor(covered, total) {
    this.covered = covered;
    this.total = total;
  }
}

class FileCoverage {
  constructor(uri, statementCoverage, branchCoverage, declarationCoverage) {
    Object.assign(this, { uri, statementCoverage, branchCoverage, declarationCoverage });
  }
}

class StatementCoverage {
  constructor(executed, location, branches = []) {
    Object.assign(this, { executed, location, branches });
  }
}

class BranchCoverage {
  constructor(executed, location, label) {
    Object.assign(this, { executed, location, label });
  }
}

class ProcessExecution {
  constructor(process, args, options) {
    this.process = process;
    this.args = args;
    this.options = options;
  }
}

class CustomExecution {
  constructor(callback) {
    this.callback = callback;
  }
}

class Diagnostic {
  constructor(range, message, severity) {
    Object.assign(this, { range, message, severity });
  }
}
const DiagnosticSeverity = { Error: 0, Warning: 1, Information: 2, Hint: 3 };

class TreeItem {
  constructor(label, collapsibleState = 0) {
    this.label = label;
    this.collapsibleState = collapsibleState;
  }
}
const TreeItemCollapsibleState = { None: 0, Collapsed: 1, Expanded: 2 };

class ThemeIcon {
  constructor(id) {
    this.id = id;
  }
}

class Task {
  constructor(definition, scope, name, source, execution, problemMatchers) {
    Object.assign(this, { definition, scope, name, source, execution, problemMatchers });
  }
}

const TaskGroup = { Build: { id: "build" }, Test: { id: "test" }, Clean: { id: "clean" } };
const TaskScope = { Global: 1, Workspace: 2 };
const TaskRevealKind = { Always: 1, Silent: 2, Never: 3 };
const StatusBarAlignment = { Left: 1, Right: 2 };
const LanguageStatusSeverity = { Information: 0, Warning: 1, Error: 2 };
const ProgressLocation = { SourceControl: 1, Window: 10, Notification: 15 };
const DebugConfigurationProviderTriggerKind = { Initial: 1, Dynamic: 2 };
const TestRunProfileKind = { Run: 1, Debug: 2, Coverage: 3 };

/** A test controller that keeps its items and records each run. */
function createTestController(id, label) {
  const items = new Map();
  const collection = (owner) => {
    const children = new Map();
    return {
      add: (item) => children.set(item.id, item),
      delete: (id) => children.delete(id),
      get: (id) => children.get(id),
      replace: (list) => {
        children.clear();
        list.forEach((item) => children.set(item.id, item));
      },
      forEach: (f) => [...children.values()].forEach((item) => f(item, owner)),
      get size() {
        return children.size;
      },
    };
  };
  const controller = {
    id,
    label,
    items: collection(undefined),
    profiles: [],
    runs: [],
    createTestItem(id, label, uri) {
      const item = { id, label, uri, busy: false, error: undefined };
      item.children = collection(item);
      items.set(id, item);
      return item;
    },
    createRunProfile(label, kind, handler, isDefault) {
      const profile = { label, kind, handler, isDefault };
      controller.profiles.push(profile);
      return profile;
    },
    createTestRun(request) {
      const run = { request, events: [], output: "", ended: false, coverage: [] };
      for (const event of ["enqueued", "started", "passed", "failed", "errored", "skipped"]) {
        run[event] = (item, ...rest) => run.events.push({ event, id: item.id, rest });
      }

      run.appendOutput = (text) => (run.output += text);
      run.addCoverage = (coverage) => run.coverage.push(coverage);
      run.end = () => (run.ended = true);
      controller.runs.push(run);
      return run;
    },
    dispose() {},
  };
  return controller;
}

/** Whether a watcher's glob, any directory's names or every file, has a file. */
function globHas(glob, file) {
  const names = glob.replace(/^\*\*\//, "").replace(/^\{(.*)\}$/, "$1").split(",");
  return names.some((name) => new RegExp(`^${name.replaceAll(".", "\\.").replaceAll("*", ".*")}$`).test(path.basename(file)));
}

/**
 * A fresh `vscode` with folders, settings and an active editor as given.
 * @param {{ folders?: string[], settings?: Record<string, unknown>, folderSettings?: Record<string, Record<string, unknown>>, extensions?: string[], answer?: (text: string, choices: string[]) => string | undefined }} [world]
 */
function create(world = {}) {
  /** @type {Set<(session: { configuration: unknown }) => void>} */
  const terminated = new Set();
  const sessionStarts = new EventEmitter();
  const recorded = {
    commands: new Map(),
    executed: [],
    taskProviders: new Map(),
    executedTasks: [],
    debugProviders: [],
    debugTrackers: new Map(),
    started: [],
    // Debug sessions stopped, and how many listen for one's end.
    stopped: [],
    debugListeners: () => terminated.size + sessionStarts.listeners.length,
    codeLensProviders: [],
    codeActionProviders: [],
    messages: [],
    controllers: [],
    clients: [],
    configurationListeners: new EventEmitter(),
    saveListeners: new EventEmitter(),
    changeListeners: new EventEmitter(),
    editorListeners: new EventEmitter(),
    folderListeners: new EventEmitter(),
    trustListeners: new EventEmitter(),
    // The user trusts the workspace, which `world.untrusted` says they do not yet.
    trust: () => {
      workspace.isTrusted = true;
      return recorded.trustListeners.fire();
    },
    // Opens or closes folders, as the user does, and says so.
    setFolders: (paths) => {
      folders.splice(0, folders.length, ...paths.map(folderAt));
      workspace.workspaceFolders = folders.length > 0 ? folders : undefined;
      return recorded.folderListeners.fire({});
    },
    // Tells the watchers of the workspace of a file: each whose glob has it, and that takes the kind.
    onDisk: (kind, file) =>
      recorded.watchers
        .filter((w) => !w.disposed && !w.ignored[["create", "change", "delete"].indexOf(kind)] && globHas(w.glob, file))
        .forEach((w) => w.fire(kind, Uri.file(file))),
    statusItems: [],
    statusBarItems: [],
    // Tree views' data providers, by view id; quick picks, as each was shown.
    treeProviders: new Map(),
    quickPicks: [],
    // Documents made without a file, and what gives those of a scheme of the extension's own.
    untitled: [],
    contentProviders: new Map(),
    // What was shown in an editor: each Uri.
    shown: [],
    // File system watchers: each has `fire(kind, uri)`, kind "change", "create" or "delete".
    watchers: [],
    // The language client's trace, each time it is set.
    traces: [],
    // Diagnostic collections, by name: each a Map of a file's path to its diagnostics.
    diagnostics: new Map(),
    // What the language client sent the server: requests and notifications.
    sent: [],
  };

  const folderAt = (folder, index) => ({ uri: Uri.file(folder), name: path.basename(folder), index });
  const folders = (world.folders ?? []).map(folderAt);
  const settings = { ...(world.settings ?? {}) };
  const folderSettings = world.folderSettings ?? {};

  const workspace = {
    workspaceFolders: folders.length > 0 ? folders : undefined,
    isTrusted: !world.untrusted,
    onDidGrantWorkspaceTrust: recorded.trustListeners.event,
    getWorkspaceFolder(uri) {
      // The deepest folder holding it, as VS Code answers.
      return folders
        .filter((f) => uri.fsPath === f.uri.fsPath || uri.fsPath.startsWith(f.uri.fsPath + path.sep))
        .sort((a, b) => b.uri.fsPath.length - a.uri.fsPath.length)[0];
    },
    getConfiguration(section, scope) {
      // A scope is a Uri, a folder or a document: VS Code takes each.
      const uri = scope && (scope.fsPath !== undefined ? scope : scope.uri);
      const folder = uri ? workspace.getWorkspaceFolder(uri) : undefined;
      const own = folder ? folderSettings[folder.uri.fsPath] ?? {} : {};
      return {
        get(key, fallback) {
          const full = `${section}.${key}`;
          return full in own ? own[full] : full in settings ? settings[full] : fallback;
        },
      };
    },
    asRelativePath: (uri) => path.basename(uri.fsPath ?? uri),
    async findFiles(glob, exclude) {
      // Only the globs the extension uses: every package manifest, and with workspace.sb; every source.
      const all = glob === "**/*.sb";
      const names = all ? [] : { "**/package.sb": ["package.sb"], "**/{package.sb,workspace.sb}": ["package.sb", "workspace.sb"] }[glob];
      const excluded = /^\*\*\/\{?([^{}/]+)\}?\/\*\*$/.exec(exclude)?.[1].split(",");
      if (!names || !excluded) {
        throw new Error(`the mock does not know the glob ${glob}`);
      }

      const found = [];
      const walk = (directory) => {
        for (const entry of fs.readdirSync(directory, { withFileTypes: true })) {
          const full = path.join(directory, entry.name);
          if (entry.isDirectory()) {
            if (!excluded.includes(entry.name)) {
              walk(full);
            }
          } else if (names.includes(entry.name) || (all && entry.name.endsWith(".sb"))) {
            found.push(Uri.file(full));
          }
        }
      };
      folders.forEach((f) => walk(f.uri.fsPath));
      return found;
    },
    onDidChangeConfiguration: recorded.configurationListeners.event,
    onDidSaveTextDocument: recorded.saveListeners.event,
    onDidChangeTextDocument: recorded.changeListeners.event,
    textDocuments: world.documents ?? [],
    onDidChangeWorkspaceFolders: recorded.folderListeners.event,
    createFileSystemWatcher: (glob, ...ignored) => {
      const events = { change: new EventEmitter(), create: new EventEmitter(), delete: new EventEmitter() };
      const watcher = {
        glob,
        // Whether it leaves out what is made, changed and deleted.
        ignored: ignored.map(Boolean),
        disposed: false,
        onDidChange: events.change.event,
        onDidCreate: events.create.event,
        onDidDelete: events.delete.event,
        fire: (kind, uri) => events[kind].fire(uri),
        dispose() {
          watcher.disposed = true;
        },
      };
      recorded.watchers.push(watcher);
      return watcher;
    },
    saveAll: async () => true,
    openTextDocument: async (options) => {
      const document = { uri: new Uri("untitled", "/Untitled-1"), ...options };
      recorded.untitled.push(document);
      return document;
    },
    registerTextDocumentContentProvider: (scheme, provider) => (recorded.contentProviders.set(scheme, provider), new Disposable(() => recorded.contentProviders.delete(scheme))),
  };

  // The user's answer to a message: `world.answer`'s, or none, as when it is dismissed.
  const message = (level) => async (text, ...choices) => {
    recorded.messages.push({ level, text, choices });
    return world.answer?.(text, choices);
  };

  const window = {
    activeTextEditor: world.editor,
    onDidChangeActiveTextEditor: recorded.editorListeners.event,
    createOutputChannel: (name) => ({ name, text: "", append(t) { this.text += t; }, appendLine(t) { this.text += `${t}\n`; }, clear() { this.text = ""; }, show() {}, dispose() {} }),
    createStatusBarItem: (id) => {
      const item = { id, visible: false, show() { this.visible = true; }, hide() { this.visible = false; }, dispose() {} };
      recorded.statusBarItems.push(item);
      return item;
    },
    showInformationMessage: message("info"),
    showWarningMessage: message("warning"),
    showErrorMessage: message("error"),
    // What the user types: `world.input(options)`'s, or none, as when it is dismissed.
    showInputBox: async (options) => world.input?.(options),
    // The user's choice: `world.pick(items, options)`'s, or none, as when it is dismissed.
    showQuickPick: async (items, options) => world.pick?.(await items, options),
    // The folder chosen: `world.openDialog(options)`'s, or none.
    showOpenDialog: async (options) => world.openDialog?.(options),
    // A quick pick a test drives: `world.quickPick(pick)` is called as it is shown,
    // and may set `value` (`pick.type(text)`) and accept an item (`pick.accept(item)`).
    createQuickPick: () => {
      const changed = new EventEmitter();
      const accepted = new EventEmitter();
      const hidden = new EventEmitter();
      const pick = {
        items: [],
        selectedItems: [],
        value: "",
        busy: false,
        disposed: false,
        onDidChangeValue: changed.event,
        onDidAccept: accepted.event,
        onDidHide: hidden.event,
        show() {
          setImmediate(() => world.quickPick?.(pick));
        },
        hide() {
          hidden.fire();
        },
        dispose() {
          pick.disposed = true;
        },
        type(text) {
          pick.value = text;
          return changed.fire(text);
        },
        accept(item) {
          pick.selectedItems = [item];
          return accepted.fire();
        },
      };
      recorded.quickPicks.push(pick);
      return pick;
    },
    registerTreeDataProvider: (id, provider) => (recorded.treeProviders.set(id, provider), new Disposable()),
    showTextDocument: async (shown) => (recorded.shown.push(shown), undefined),
    withProgress: (_options, task) => task(),
  };

  const vscode = {
    version: "1.99.0-mock",
    LanguageStatusSeverity,
    Disposable,
    EventEmitter,
    Uri,
    Position,
    Range,
    Location,
    SnippetString,
    TextDocumentChangeReason,
    CodeLens,
    CodeAction,
    CodeActionKind,
    MarkdownString,
    TestMessage,
    TestTag,
    TestCoverageCount,
    FileCoverage,
    StatementCoverage,
    BranchCoverage,
    Task,
    TreeItem,
    TreeItemCollapsibleState,
    ThemeIcon,
    ProcessExecution,
    CustomExecution,
    Diagnostic,
    DiagnosticSeverity,
    TaskGroup,
    TaskScope,
    TaskRevealKind,
    StatusBarAlignment,
    ProgressLocation,
    DebugConfigurationProviderTriggerKind,
    TestRunProfileKind,
    workspace,
    window,
    commands: {
      registerCommand(id, handler) {
        if (recorded.commands.has(id)) {
          throw new Error(`command '${id}' already exists`);
        }

        recorded.commands.set(id, handler);
        return new Disposable(() => recorded.commands.delete(id));
      },
      executeCommand: async (id, ...args) => recorded.executed.push({ id, args }),
    },
    languages: {
      registerCodeLensProvider: (selector, provider) => (recorded.codeLensProviders.push({ selector, provider }), new Disposable()),
      registerCodeActionsProvider: (selector, provider, metadata) => (recorded.codeActionProviders.push({ selector, provider, metadata }), new Disposable()),
      createDiagnosticCollection: (name) => {
        const files = new Map();
        recorded.diagnostics.set(name, files);
        return { name, set: (uri, list) => files.set(uri.fsPath, list), delete: (uri) => files.delete(uri.fsPath), dispose() {} };
      },
      createLanguageStatusItem: (id, selector) => {
        const item = { id, selector, dispose() {} };
        recorded.statusItems.push(item);
        return item;
      },
    },
    tasks: {
      registerTaskProvider: (type, provider) => (recorded.taskProviders.set(type, provider), new Disposable()),
      executeTask: async (task) => recorded.executedTasks.push(task),
    },
    tests: {
      createTestController: (id, label) => {
        const controller = createTestController(id, label);
        recorded.controllers.push(controller);
        return controller;
      },
    },
    debug: {
      registerDebugConfigurationProvider: (type, provider, trigger) => (recorded.debugProviders.push({ type, provider, trigger }), new Disposable()),
      registerDebugAdapterTrackerFactory: (type, factory) => (recorded.debugTrackers.set(type, factory), new Disposable(() => recorded.debugTrackers.delete(type))),
      // A session ends as soon as it starts, unless `world.debugging(session)` is there: that
      // answers whether it started, and the session ends when it is stopped. What was started is recorded.
      startDebugging: async (folder, configuration) => {
        recorded.started.push({ folder, configuration });
        const session = { configuration };
        if (world.debugging) {
          return world.debugging(session, () => sessionStarts.fire(session));
        }

        sessionStarts.fire(session);
        setImmediate(() => terminated.forEach((listener) => listener(session)));
        return true;
      },
      stopDebugging: async (session) => {
        recorded.stopped.push(session);
        terminated.forEach((listener) => listener(session));
      },
      onDidStartDebugSession: sessionStarts.event,
      onDidTerminateDebugSession: (listener) => {
        terminated.add(listener);
        return new Disposable(() => terminated.delete(listener));
      },
    },
    extensions: {
      getExtension: (id) => ((world.extensions ?? []).includes(id) ? { id } : undefined),
    },
  };

  const languageclient = {
    TransportKind: { stdio: 0, ipc: 1, pipe: 2, socket: 3 },
    State: { Stopped: 1, Starting: 3, Running: 2 },
    LanguageClient: class {
      constructor(id, name, serverOptions, clientOptions) {
        Object.assign(this, { id, name, serverOptions, clientOptions, running: false, stateListeners: [] });
        recorded.clients.push(this);
      }

      onDidChangeState(listener) {
        this.stateListeners.push(listener);
        return new Disposable(() => (this.stateListeners = this.stateListeners.filter((l) => l !== listener)));
      }

      // `world.start(client)` may throw, as where the program is not there.
      async start() {
        this.stateListeners.forEach((l) => l({ oldState: 1, newState: 3 }));
        try {
          await world.start?.(this);
        } catch (error) {
          this.stateListeners.forEach((l) => l({ oldState: 3, newState: 1 }));
          throw error;
        }
        this.running = true;
        this.stateListeners.forEach((l) => l({ oldState: 3, newState: 2 }));
      }

      isRunning() {
        return this.running;
      }

      // The server's answer: `world.answers[method](params)`'s, or null.
      async sendRequest(method, params) {
        recorded.sent.push({ method, params });
        return world.answers?.[method]?.(params) ?? null;
      }

      async setTrace(trace) {
        recorded.traces.push(trace);
      }

      async sendNotification(method, params) {
        recorded.sent.push({ method, params });
      }

      async stop() {
        this.running = false;
        this.stateListeners.forEach((l) => l({ oldState: 2, newState: 1 }));
      }
    },
  };

  return { vscode, languageclient, recorded };
}

const source = path.join(__dirname, "..", "src");
const originalLoad = Module._load;

/**
 * Loads the extension's modules afresh against a new mock: `require` of
 * `vscode` and of the language client gets the mock's.
 * @param {Parameters<typeof create>[0]} [world]
 */
function load(world) {
  const mock = create(world);
  for (const key of Object.keys(require.cache)) {
    if (key.startsWith(source + path.sep)) {
      delete require.cache[key];
    }
  }

  Module._load = function (request, parent, isMain) {
    if (request === "vscode") {
      return mock.vscode;
    }

    if (request === "vscode-languageclient/node") {
      return mock.languageclient;
    }

    return originalLoad.call(this, request, parent, isMain);
  };

  const modules = {};
  for (const name of ["sable", "targets", "client", "commands", "tasks", "coverage", "testing", "debug", "autoInsert", "refactor", "build", "status", "logs", "packages", "extension"]) {
    modules[name] = require(path.join(source, name));
  }

  return { ...mock, modules };
}

/** A context as VS Code passes `activate`. */
function context(storage, state = {}) {
  return {
    subscriptions: [],
    // The workspace's state, kept in `state`, which a test may give again
    // as the next session's.
    workspaceState: {
      get: (name, fallback) => (name in state ? state[name] : fallback),
      update: async (name, value) => {
        state[name] = value;
      },
    },
    globalStorageUri: Uri.file(path.join(storage, "global")),
    storageUri: Uri.file(path.join(storage, "workspace")),
    logUri: Uri.file(path.join(storage, "logs")),
    extensionUri: Uri.file(path.join(__dirname, "..")),
    extension: { packageJSON: JSON.parse(fs.readFileSync(path.join(__dirname, "..", "package.json"), "utf8")) },
  };
}

module.exports = { load, context, Uri };

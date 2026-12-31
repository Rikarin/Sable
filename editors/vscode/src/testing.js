// @ts-check
// The Test Explorer: each package's tests, under their suites — a module, or
// a @suite type — as `sable test --list --json` describes them, run by
// `sable test <names> --exact --json`, whose events say how each went,
// debugged one at a time in the harness `sable test -g --output` builds,
// or run with `--coverage` to show what of the package they ran (coverage.js).
"use strict";

const vscode = require("vscode");
const fs = require("fs");
const os = require("os");
const path = require("path");
const sable = require("./sable");
const coverage = require("./coverage");

/**
 * A test, as a line of `sable test --list --json` describes it. What it
 * holds besides is passed over.
 * @typedef {{ name: string, file: string, line: number, suite: string, tags: string[], function?: string, skip?: string }} Described
 */

/**
 * Something that happened in a run, a line of `sable test --json`.
 * @typedef {{ type: string, name: string, outcome?: string, milliseconds?: number, message?: string, output?: string, reason?: string, attempts?: number, attachments?: string[] }} Happened
 */

/** How many packages are listed at once: each is a compiler, of some 600 MB where nothing is built. */
const LISTED_AT_ONCE = 2;

/**
 * Runs what it is given, at most `limit` at once, the rest in turn.
 * @param {number} limit
 * @returns {(work: () => Promise<void>) => Promise<void>}
 */
function atMost(limit) {
  let running = 0;
  /** @type {(() => void)[]} */
  const waiting = [];
  return async (work) => {
    if (running >= limit) {
      // Whoever ends hands its place on, so 'running' stays.
      await new Promise((resolve) => waiting.push(() => resolve(undefined)));
    } else {
      running++;
    }

    try {
      await work();
    } finally {
      const next = waiting.shift();
      if (next) {
        next();
      } else {
        running--;
      }
    }
  };
}

/**
 * The JSON object a line is; undefined for a line of anything else.
 * @param {string} line
 */
function objectIn(line) {
  if (!line.startsWith("{")) {
    return undefined;
  }

  try {
    return JSON.parse(line);
  } catch {
    return undefined;
  }
}

/**
 * The tests there are to run in an item: itself, or, of a
 * `@test(arguments:)` test or a package, each of those under it.
 * @param {vscode.TestItem} item
 * @param {Set<string>} excluded The items left out, by id.
 * @returns {vscode.TestItem[]}
 */
function leaves(item, excluded) {
  if (excluded.has(item.id)) {
    return [];
  }

  // A package with no tests is none itself.
  if (item.children.size === 0) {
    return item.id.includes("::") && !item.id.includes("::suite ") ? [item] : [];
  }

  /** @type {vscode.TestItem[]} */
  const all = [];
  item.children.forEach((child) => {
    all.push(...leaves(child, excluded));
  });
  return all;
}

/** @param {vscode.ExtensionContext} context */
function register(context) {
  const controller = vscode.tests.createTestController("sable", "Sable");
  context.subscriptions.push(controller);

  /** Package root → its item: the tests are its children. */
  const packages = new Map();

  /** Whether the packages were looked for: from then on they are kept up to date. */
  let listed = false;

  const inTurn = atMost(LISTED_AT_ONCE);

  /**
   * Lists one package's tests, when its turn comes; its item is there, and
   * busy, before.
   * @param {string} root
   */
  function discover(root) {
    const name = sable.packageName(root) ?? path.basename(root);
    /** @type {vscode.TestItem} */
    let item = packages.get(root);
    if (!item) {
      item = controller.createTestItem(root, name, vscode.Uri.file(sable.manifestIn(root) ?? path.join(root, "package.sb")));
      packages.set(root, item);
      controller.items.add(item);
    }

    item.busy = true;
    return inTurn(() => list(root, item));
  }

  /**
   * @param {string} root
   * @param {vscode.TestItem} item the package's
   */
  async function list(root, item) {
    try {
      const { code, stdout, stderr } = await sable.run(["test", "--list", "--json"], { cwd: root });
      if (code !== 0) {
        item.error = new vscode.MarkdownString().appendText("sable test --list failed:\n").appendCodeblock(stderr || stdout, "text");
        return;
      }

      const base = await sable.pathRoot(root);
      item.error = undefined;
      /** Suite → its item. @type {Map<string, vscode.TestItem>} */
      const suites = new Map();
      /** A function with arguments → its item: its cases are its children. */
      const functions = new Map();
      for (const line of stdout.split(/\r?\n/)) {
        /** @type {Described | undefined} */
        const described = objectIn(line);
        if (!described?.name) {
          continue;
        }

        const { name: id, file, line: lineNumber, skip } = described;
        // A case says its function, of which it is one: a name may have
        // parentheses and dots of its own.
        const name = described.function ?? id;
        const suiteName = described.suite || name.slice(0, Math.max(0, name.lastIndexOf(".")));
        const at = Number(lineNumber) - 1;
        /** @param {string} id @param {string} label */
        const create = (id, label) => {
          const test = controller.createTestItem(`${root}::${id}`, label, vscode.Uri.file(path.resolve(base, file)));
          test.range = new vscode.Range(at, 0, at, 0);
          test.tags = (described.tags ?? []).map((tag) => new vscode.TestTag(tag));
          if (skip !== undefined) {
            test.description = `skipped: ${skip}`;
          }

          return test;
        };

        let suite = suites.get(suiteName);
        if (!suite) {
          suite = controller.createTestItem(`${root}::suite ${suiteName}`, suiteName, vscode.Uri.file(path.resolve(base, file)));
          suites.set(suiteName, suite);
        }

        let test = functions.get(name);
        if (!test) {
          test = create(name, name.startsWith(`${suiteName}.`) ? name.slice(suiteName.length + 1) : name);
          suite.children.add(test);
          functions.set(name, test);
        }

        if (id !== name) {
          test.children.add(create(id, id.slice(name.length)));
        }
      }

      item.children.replace([...suites.values()]);
    } catch (error) {
      item.error = error instanceof Error ? error.message : String(error);
    } finally {
      item.busy = false;
    }
  }

  /** @param {{ onlyNew?: boolean }} [options] onlyNew: list only the packages that were not there */
  async function discoverAll(options = {}) {
    listed = true;
    const manifests = await vscode.workspace.findFiles(sable.MANIFEST_GLOB, sable.EXCLUDE_GLOB);
    const roots = manifests.map((m) => path.dirname(m.fsPath));
    for (const [root, item] of packages) {
      if (!roots.includes(root)) {
        controller.items.delete(item.id);
        packages.delete(root);
      }
    }

    await Promise.all(roots.filter((root) => !options.onlyNew || !packages.has(root)).map(discover));
  }

  controller.resolveHandler = async (item) => {
    if (!item) {
      await discoverAll();
    }
  };

  controller.refreshHandler = () => discoverAll();

  // What is saved, or changes on disk, may add, remove or move a test: the
  // package is listed again, or, with a manifest or a directory made or gone,
  // the packages are looked for again; once for all that changes together.
  /** @type {Map<string, NodeJS.Timeout>} */
  const pending = new Map();
  /** @param {string} what a name for the action, of which one waits @param {() => unknown} action */
  const later = (what, action) => {
    // Nothing is listed before someone looks.
    if (!listed) {
      return;
    }

    clearTimeout(pending.get(what));
    pending.set(what, setTimeout(() => {
      pending.delete(what);
      void action();
    }, 500));
  };
  const allAgain = () => later("every package", () => discoverAll());

  const isManifest = (/** @type {vscode.Uri} */ uri) => ["package.sb", "workspace.sb"].includes(path.basename(uri.fsPath));
  /** Of a file or a directory that is there. */
  const changed = (/** @type {vscode.Uri} */ uri) => {
    const root = sable.packageRoot(uri);
    if (root && packages.has(root)) {
      later(root, () => packages.has(root) && discover(root));
    } else if (isManifest(uri)) {
      allAgain();
    }
  };

  const changes = vscode.workspace.createFileSystemWatcher("**/*.sb", true, false, true);
  // Of a directory that is renamed or deleted, VS Code says that alone.
  const comings = vscode.workspace.createFileSystemWatcher("**/*", false, true, false);
  context.subscriptions.push(
    vscode.workspace.onDidSaveTextDocument((document) => {
      if (document.languageId === "sable" || isManifest(document.uri)) {
        changed(document.uri);
      }
    }),
    changes,
    changes.onDidChange((uri) => {
      if (!sable.isExcluded(uri)) {
        changed(uri);
      }
    }),
    comings,
    comings.onDidCreate((uri) => {
      if (sable.isExcluded(uri)) {
        return;
      }

      if (uri.fsPath.endsWith(".sb")) {
        changed(uri);
      } else if (fs.statSync(uri.fsPath, { throwIfNoEntry: false })?.isDirectory()) {
        // With tests of the package it is in, or with packages.
        changed(vscode.Uri.joinPath(uri, "new.sb"));
        later("new packages", () => discoverAll({ onlyNew: true }));
      }
    }),
    comings.onDidDelete((uri) => {
      if (sable.isExcluded(uri)) {
        return;
      }

      const gone = uri.fsPath;
      if (isManifest(uri) || [...packages.keys()].some((root) => root === gone || root.startsWith(gone + path.sep))) {
        allAgain();
      } else if (gone.endsWith(".sb") || path.extname(gone) === "") {
        changed(uri);
      }
    }),
    vscode.workspace.onDidChangeWorkspaceFolders(allAgain),
  );

  controller.createRunProfile("Run", vscode.TestRunProfileKind.Run, (request, token) => runTests(controller, packages, request, token), true);
  controller.createRunProfile("Debug", vscode.TestRunProfileKind.Debug, (request, token) => debugTests(controller, packages, request, token), true);

  // Coverage needs VS Code 1.88's API; an older one has the other two profiles.
  if (coverage.isSupported()) {
    /** @type {any} */
    const profile = controller.createRunProfile("Coverage", vscode.TestRunProfileKind.Coverage, (request, token) => runTests(controller, packages, request, token, true), true);
    profile.loadDetailedCoverage = async (/** @type {unknown} */ _run, /** @type {unknown} */ file) => coverage.details(file);
  }
}

/**
 * The tests a request names, by package root: a package stands for each of its tests.
 * @param {Map<string, vscode.TestItem>} packages
 * @param {vscode.TestRunRequest} request
 * @returns {Map<string, vscode.TestItem[]>}
 */
function selectedTests(packages, request) {
  const excluded = new Set(request.exclude?.map((t) => t.id) ?? []);
  /** @type {Map<string, vscode.TestItem[]>} */
  const plan = new Map();
  const roots = [...packages.keys()];
  for (const item of request.include ?? [...packages.values()]) {
    const root = roots.find((r) => item.id === r || item.id.startsWith(`${r}::`));
    if (!root || excluded.has(item.id)) {
      continue;
    }

    plan.set(root, [...(plan.get(root) ?? []), ...leaves(item, excluded)]);
  }

  return plan;
}

/**
 * Debugs the selected tests: each package's harness is built once with
 * debug information, and each test is started in it under the debugger,
 * one after the other (`<harness> --run-test <name>`, as `sable test` runs it).
 * @param {vscode.TestController} controller
 * @param {Map<string, vscode.TestItem>} packages
 * @param {vscode.TestRunRequest} request
 * @param {vscode.CancellationToken} token
 */
async function debugTests(controller, packages, request, token) {
  const run = controller.createTestRun(request);
  /** Where the harnesses are. @type {string[]} */
  const directories = [];
  try {
    for (const [root, tests] of selectedTests(packages, request)) {
      if (token.isCancellationRequested) {
        break;
      }

      if (tests.length === 0) {
        continue;
      }

      const directory = fs.mkdtempSync(path.join(os.tmpdir(), "sable-debug-"));
      directories.push(directory);
      const harness = path.join(directory, "harness");
      run.appendOutput(`Building the tests of ${root} with debug information...\r\n`);
      const built = await sable.run(["test", "-g", "--output", harness], { cwd: root, token });
      if (token.isCancellationRequested) {
        // Stopped: the build did not fail, whatever its exit code.
        tests.forEach((test) => run.skipped(test));
        break;
      }

      if (built.code !== 0) {
        const message = new vscode.TestMessage((built.stderr || built.stdout).trim() || `sable test exited with ${built.code}`);
        tests.forEach((test) => run.errored(test, message));
        continue;
      }

      const folder = vscode.workspace.getWorkspaceFolder(vscode.Uri.file(root));
      for (const test of tests) {
        if (token.isCancellationRequested) {
          break;
        }

        run.started(test);
        if (!(await debugTest(folder, test.id, harness, test.id.slice(root.length + 2), root, token))) {
          run.errored(test, new vscode.TestMessage("the debugger did not start"));
          continue;
        }

        // Whether it passed is the debugger's to show; the run only says it ran.
        run.skipped(test);
      }
    }
  } finally {
    run.end();
    await Promise.all(directories.map(discard));
  }
}

/**
 * Removes a directory of ours. Windows holds a program's file for a moment
 * after it has ended, so it is tried again for some seconds, then left.
 * @param {string} directory
 */
async function discard(directory) {
  try {
    await fs.promises.rm(directory, { recursive: true, force: true, maxRetries: 5, retryDelay: 200 });
  } catch (error) {
    sable.channel().appendLine(`'${directory}' was not removed: ${error instanceof Error ? error.message : String(error)}`);
  }
}

/**
 * Debugs one test in the harness, until its session ends, or the run is
 * stopped, which stops the session.
 * @param {vscode.WorkspaceFolder | undefined} folder
 * @param {string} id The test's item's, by which its session is known.
 * @param {string} harness
 * @param {string} name
 * @param {string} cwd
 * @param {vscode.CancellationToken} token
 * @returns {Promise<boolean>} Whether the debugger started, or was stopped before it could.
 */
async function debugTest(folder, id, harness, name, cwd, token) {
  /** @type {vscode.DebugSession | undefined} */
  let session;
  /** @type {() => void} */
  let end = () => {};
  /** @type {Promise<void>} */
  const ended = new Promise((resolve) => (end = resolve));
  // A session may be there only after Stop was pressed: it is stopped then.
  const stopIfAsked = () => {
    if (session && token.isCancellationRequested) {
      vscode.debug.stopDebugging(session);
      end();
    }
  };
  const watches = [
    vscode.debug.onDidStartDebugSession((started) => {
      if (started.configuration?.sableTest === id) {
        session = started;
        stopIfAsked();
      }
    }),
    vscode.debug.onDidTerminateDebugSession((terminated) => {
      if (terminated.configuration?.sableTest === id) {
        end();
      }
    }),
    token.onCancellationRequested(stopIfAsked),
  ];
  try {
    const started = await vscode.debug.startDebugging(folder, {
      type: "sable",
      request: "launch",
      name: `Debug ${name}`,
      program: harness,
      args: ["--run-test", name],
      cwd,
      sableTest: id,
    });
    if (started) {
      await ended;
    }

    return started || token.isCancellationRequested;
  } finally {
    watches.forEach((watch) => watch.dispose());
  }
}

/** What the tests' names may take of a command line, of which Windows has 32,767 characters. */
const COMMAND_LINE = 30000;

/**
 * Tests by name, in as many parts as command lines are needed to name them.
 * @template T
 * @param {Map<string, T>} byName
 * @returns {Map<string, T>[]}
 */
function commandLines(byName) {
  /** @type {Map<string, T>[]} */
  const parts = [];
  let room = 0;
  for (const [name, test] of byName) {
    // In quotes, after a space, and with each quote and backslash escaped.
    const size = name.length + 3 + (name.match(/["\\]/g)?.length ?? 0);
    if (parts.length === 0 || size > room) {
      parts.push(new Map());
      room = COMMAND_LINE;
    }

    parts[parts.length - 1].set(name, test);
    room -= size;
  }

  return parts;
}

/**
 * Runs the selected tests, each package's in one `sable test`, or in several
 * where their names are too long for one command line; measuring
 * coverage, it then reports the files of the package the tests ran.
 * @param {vscode.TestController} controller
 * @param {Map<string, vscode.TestItem>} packages
 * @param {vscode.TestRunRequest} request
 * @param {vscode.CancellationToken} token
 * @param {boolean} [measure] Run with `--coverage`, and report it.
 */
async function runTests(controller, packages, request, token, measure = false) {
  const run = controller.createTestRun(request);
  const excluded = new Set(request.exclude?.map((t) => t.id) ?? []);

  // Package root → the tests to run in it, or "all" to run every one.
  /** @type {Map<string, vscode.TestItem[] | "all">} */
  const plan = new Map();
  const roots = [...packages.keys()];
  const requested = request.include ?? [...packages.values()];
  for (const item of requested) {
    const root = roots.find((r) => item.id === r || item.id.startsWith(`${r}::`));
    if (!root) {
      continue;
    }

    if (item.id === root) {
      plan.set(root, excluded.size === 0 ? "all" : leaves(item, excluded));
    } else if (plan.get(root) !== "all" && !excluded.has(item.id)) {
      plan.set(root, [.../** @type {vscode.TestItem[]} */ (plan.get(root) ?? []), ...leaves(item, excluded)]);
    }
  }

  try {
    for (const [root, selection] of plan) {
      if (token.isCancellationRequested) {
        break;
      }

      const item = /** @type {vscode.TestItem} */ (packages.get(root));
      /** @type {Map<string, vscode.TestItem>} */
      const byName = new Map();
      const all = selection === "all";
      const tests = [];
      if (all) {
        tests.push(...leaves(item, excluded));
      } else {
        tests.push(...selection);
      }

      for (const test of tests) {
        byName.set(test.id.slice(root.length + 2), test);
        run.enqueued(test);
      }

      if (tests.length === 0) {
        continue;
      }

      /** What each run covered. @type {coverage.LcovRecord[]} */
      const covered = [];
      for (const part of all ? [byName] : commandLines(byName)) {
        if (token.isCancellationRequested) {
          part.forEach((test) => run.skipped(test));
          continue;
        }

        const args = all ? ["test", "--json"] : ["test", ...part.keys(), "--exact", "--json"];
        const output = await runPackage(run, root, measure ? [...args, "--coverage"] : args, part, token);
        covered.push(...(measure ? coverage.read(root, output) : []));
      }

      if (measure && !token.isCancellationRequested) {
        coverage.report(run, await sable.pathRoot(root), covered);
      }
    }
  } finally {
    run.end();
  }
}

/**
 * Says how a test went.
 * @param {vscode.TestRun} run
 * @param {vscode.TestItem} test
 * @param {Happened} happened
 */
function report(run, test, happened) {
  const duration = happened.milliseconds;
  const location = test.uri && test.range ? new vscode.Location(test.uri, test.range) : undefined;
  /** @param {string} text */
  const write = (text) => run.appendOutput(text.replace(/\r?\n/g, "\r\n"), location, test);
  const tries = (happened.attempts ?? 1) > 1 ? `, on try ${happened.attempts}` : "";
  write(`test ${happened.name} ... ${happened.outcome}${tries}${happened.reason ? `: ${happened.reason}` : ""}\n`);
  if (happened.output) {
    write(happened.output.endsWith("\n") ? happened.output : `${happened.output}\n`);
  }

  for (const file of happened.attachments ?? []) {
    write(`attached ${file}\n`);
  }

  if (happened.outcome === "passed") {
    run.passed(test, duration);
    return;
  }

  if (happened.outcome === "skipped") {
    run.skipped(test);
    return;
  }

  const text = (happened.message ?? "").replace(/\s+$/, "") || "the test failed";
  write(`${text}\n`);
  const message = new vscode.TestMessage(text);
  const expected = /^\s*right: (.*)$/m.exec(text)?.[1];
  const actual = /^\s*left: (.*)$/m.exec(text)?.[1];
  if (expected !== undefined && actual !== undefined) {
    message.expectedOutput = expected;
    message.actualOutput = actual;
  }

  // Where an expectation failed, when that is in the test's file.
  const said = /\((\S+\.sb):(\d+)\)$/m.exec(text);
  if (said && test.uri && path.basename(test.uri.fsPath) === path.basename(said[1])) {
    const line = Number(said[2]) - 1;
    message.location = new vscode.Location(test.uri, new vscode.Range(line, 0, line, 0));
  } else {
    message.location = location;
  }

  // One whose run was stopped, or whose process was ended from outside.
  if (happened.outcome === "unfinished") {
    run.errored(test, message, duration);
    return;
  }

  run.failed(test, message, duration);
}

/**
 * Runs one package's tests and reports each result as it is printed.
 * @param {vscode.TestRun} run
 * @param {string} root
 * @param {string[]} args
 * @param {Map<string, vscode.TestItem>} byName
 * @param {vscode.CancellationToken} token
 * @returns {Promise<string>} What it printed besides its events.
 */
async function runPackage(run, root, args, byName, token) {
  const reported = new Set();
  let buffer = "";
  let transcript = "";

  /** @param {string} line */
  function consume(line) {
    /** @type {Happened | undefined} */
    const happened = objectIn(line);
    if (!happened?.type) {
      // A diagnostic of the build, or the coverage's summary.
      transcript += `${line}\n`;
      run.appendOutput(`${line}\r\n`);
      return;
    }

    const test = byName.get(happened.name);
    if (happened.type === "testRunEnded") {
      const { passed, failed, skipped } = /** @type {any} */ (happened);
      run.appendOutput(`test result: ${failed > 0 ? "FAILED" : "ok"}. ${passed} passed; ${failed} failed; ${skipped} skipped\r\n`);
    }

    if (!test) {
      return;
    }

    if (happened.type === "testStarted") {
      run.started(test);
    } else if (happened.type === "testFinished") {
      reported.add(happened.name);
      report(run, test, happened);
    }
  }

  let code;
  try {
    code = await sable.stream(args, {
      cwd: root,
      token,
      onOutput: (text) => {
        buffer += text;
        const lines = buffer.split(/\r?\n/);
        buffer = lines.pop() ?? "";
        lines.forEach(consume);
      },
    });
  } catch (error) {
    const message = new vscode.TestMessage(error instanceof Error ? error.message : String(error));
    byName.forEach((test) => run.errored(test, message));
    return transcript;
  }

  if (buffer) {
    consume(buffer);
  }

  // A build that failed reports no test at all: its diagnostics say why.
  for (const [name, test] of byName) {
    if (reported.has(name)) {
      continue;
    }

    if (token.isCancellationRequested) {
      run.skipped(test);
    } else {
      const why = code === 0 ? "the test did not run" : transcript.trim() || `sable test exited with ${code}`;
      run.errored(test, new vscode.TestMessage(why));
    }
  }

  return transcript;
}

module.exports = { register };

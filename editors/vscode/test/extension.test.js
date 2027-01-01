// @ts-nocheck
// The extension's own code, run under plain node against a stand-in for
// VS Code (test/vscode-mock.js): what activation registers and starts, the
// manifest it must agree with, multi-root folders, tasks, code lenses,
// quick fixes, debug configurations, and the Test Explorer reading a
// `sable` that prints what the real one does. (Type-checking is off here:
// the mock is not the `vscode` the types describe.)
"use strict";

const test = require("node:test");
const assert = require("node:assert/strict");
const fs = require("fs");
const os = require("os");
const path = require("path");
const { load, context, Uri } = require("./vscode-mock");

const manifest = JSON.parse(fs.readFileSync(path.join(__dirname, "..", "package.json"), "utf8"));
const posix = process.platform !== "win32";

const made = [];
process.on("exit", () => {
  for (const directory of made) {
    fs.rmSync(directory, { recursive: true, force: true, maxRetries: 3 });
  }
});

/** An empty directory, removed when the tests end. */
function scratch(prefix) {
  const directory = fs.realpathSync(fs.mkdtempSync(path.join(os.tmpdir(), prefix)));
  made.push(directory);
  return directory;
}

/** A directory of files, made fresh: `{ "a/b.sb": "text" }`. */
function tree(files) {
  const root = scratch("sable-vscode-");
  for (const [file, text] of Object.entries(files)) {
    fs.mkdirSync(path.dirname(path.join(root, file)), { recursive: true });
    fs.writeFileSync(path.join(root, file), text);
  }

  return root;
}

const PACKAGE = 'Package {\n    name: "demo"\n}\n';
const MAIN = "module Demo\n\nfn main() {\n    print(1)\n}\n";

/**
 * A `sable` that answers as the real one does to what the extension asks:
 * `test --list`, a test run with one pass and one failure, the rest a success.
 */
function fakeSable(directory) {
  const script = path.join(directory, "fake-sable");
  fs.writeFileSync(script, `#!/bin/sh
if [ "$1" = "test" ] && [ "$2" = "--list" ]; then
  printf '%s\\n' '{"type":"test","name":"Demo.adds","file":"src/main.sb","line":3,"suite":"Demo","tags":["fast"]}'
  printf '%s\\n' '{"type":"test","name":"Demo.fails","file":"src/main.sb","line":7,"suite":"Demo","tags":[]}'
  printf '%s\\n' '{"type":"test","name":"Demo.Orders.places","file":"src/main.sb","line":9,"suite":"Demo.Orders","tags":[],"skip":"no database"}'
  printf '%s\\n' '{"type":"testList","filteredOut":0}'
  exit 0
fi
if [ "$1" = "test" ] && [ "$2" = "-g" ] && [ "$3" = "--output" ]; then
  echo "harness" > "$4"
  exit 0
fi
if [ "$1" = "test" ]; then
  case " $* " in
    *" --coverage "*) coverage=1 ;;
    *) coverage= ;;
  esac
  printf '%s\\n' '{"type":"testRun","count":3}'
  printf '%s\\n' '{"type":"testFinished","name":"Demo.Orders.places","outcome":"skipped","milliseconds":0,"reason":"no database"}'
  printf '%s\\n' '{"type":"testStarted","name":"Demo.adds"}'
  printf '%s\\n' '{"type":"testFinished","name":"Demo.adds","outcome":"passed","milliseconds":1.5,"output":"two lines\\nof it","attempts":2,"attachments":["/t/log.txt"]}'
  printf '%s\\n' '{"type":"testStarted","name":"Demo.fails"}'
  printf '%s\\n' '{"type":"testFinished","name":"Demo.fails","outcome":"failed","milliseconds":0.002,"message":"  expectation failed: a == b (main.sb:8)\\n    the values differ\\n      left: 3\\n     right: 4"}'
  printf '%s\\n' '{"type":"testRunEnded","passed":1,"failed":1,"skipped":1,"filteredOut":0,"milliseconds":100}'
  if [ -n "$coverage" ]; then
    mkdir -p target/coverage
    printf 'SF:src/main.sb\nDA:3,2\nDA:4,2\nDA:7,0\nLF:3\nLH:2\nBRDA:3,0,0,2\nBRDA:3,0,1,0\nBRF:2\nBRH:1\nend_of_record\n' > target/coverage/lcov.info
    echo ""
    echo "coverage: 66.7% of lines (2 of 3), 50% of branches (1 of 2); target/coverage/lcov.info"
  fi
  exit 1
fi
exit 0
`);
  fs.chmodSync(script, 0o755);
  return script;
}

function document(file, text) {
  const lines = text.split("\n");
  return {
    uri: Uri.file(file),
    fileName: file,
    languageId: "sable",
    lineCount: lines.length,
    lineAt: (line) => ({ text: lines[line] }),
    getText: () => text,
  };
}

test("activation registers every command the manifest declares, and nothing else", async () => {
  const { modules, recorded } = load({ folders: [tree({})] });
  await modules.extension.activate(context(os.tmpdir()));

  const declared = manifest.contributes.commands.map((c) => c.command).sort();
  assert.deepEqual([...recorded.commands.keys()].sort(), declared);
  assert.ok(recorded.taskProviders.has("sable"), "a task provider for the 'sable' task type");
  assert.equal(recorded.debugProviders.filter((p) => p.type === "sable").length, 2);
  assert.deepEqual(recorded.codeLensProviders.map((p) => p.selector), [{ language: "sable" }]);
  assert.deepEqual(recorded.codeActionProviders.map((p) => p.selector), [{ language: "sable" }]);
  assert.equal(recorded.controllers.length, 1);
  assert.ok(recorded.controllers[0].profiles.some((p) => p.kind === 1 && p.isDefault), "a default Run profile");
});

test("the server's references lens opens VS Code's references view", async () => {
  const { modules, recorded } = load({ folders: [tree({})] });
  await modules.extension.activate(context(os.tmpdir()));

  const range = { start: { line: 3, character: 4 }, end: { line: 3, character: 9 } };
  await recorded.commands.get("sable.showReferences")("file:///w/a.sb", { line: 1, character: 2 }, [{ uri: "file:///w/b.sb", range }]);
  const shown = recorded.executed.find((e) => e.id === "editor.action.showReferences");
  assert.ok(shown, "editor.action.showReferences was run");
  const [uri, position, locations] = shown.args;
  assert.equal(uri.fsPath, "/w/a.sb");
  assert.deepEqual([position.line, position.character], [1, 2]);
  assert.equal(locations[0].uri.fsPath, "/w/b.sb");
  assert.deepEqual([locations[0].range.start.line, locations[0].range.end.character], [3, 9]);
});

test("the manifest's types and settings are the ones the code uses", () => {
  assert.ok(manifest.contributes.taskDefinitions.some((t) => t.type === "sable"));
  assert.ok(manifest.contributes.debuggers.some((d) => d.type === "sable"));
  const settings = Object.keys(manifest.contributes.configuration.properties);
  const source = fs.readdirSync(path.join(__dirname, "..", "src")).map((f) => fs.readFileSync(path.join(__dirname, "..", "src", f), "utf8")).join("\n");
  const used = [...source.matchAll(/\.get\("([\w.]+)",/g)].map((m) => `sable.${m[1]}`);
  assert.ok(used.length >= 5, "found the settings the code reads");
  for (const setting of used) {
    assert.ok(settings.includes(setting), `${setting} is read but not declared in package.json`);
  }

  // The language client reads this one itself, by the client's id.
  assert.ok(settings.includes("sable.trace.server"));
});

test("the language server is started as 'sable lsp' with the editor's settings", async () => {
  const { modules, recorded } = load({ folders: [tree({})], settings: { "sable.path": "/opt/sable/bin/sable" } });
  await modules.extension.activate(context(os.tmpdir()));

  assert.equal(recorded.clients.length, 1);
  const client = recorded.clients[0];
  assert.equal(client.serverOptions.run.command, "/opt/sable/bin/sable");
  assert.deepEqual(client.serverOptions.run.args, ["lsp"]);
  assert.deepEqual(client.clientOptions.initializationOptions, { inlayHints: { enable: true, types: true, closureTypes: true, parameterNames: true, roots: true }, lints: { enable: true }, diagnostics: { workspace: true }, targets: {}, prompts: true, references: true });
  assert.equal(client.clientOptions.synchronize.configurationSection, "sable");
  assert.ok(client.isRunning());
});

test("activation is done though the server does not start, and its message is not answered", async () => {
  const { modules, recorded, vscode, languageclient } = load({ folders: [tree({})] });
  languageclient.LanguageClient.prototype.start = async () => {
    throw new Error("spawn sable ENOENT");
  };
  const chosen = [];
  vscode.window.showErrorMessage = (text) => {
    recorded.messages.push({ text });
    return new Promise((resolve) => chosen.push(resolve));
  };
  await modules.extension.activate(context(os.tmpdir()));
  await until(() => recorded.messages.length > 0);
  assert.match(recorded.messages[0].text, /could not start '.* lsp'/);
  assert.equal(modules.status.shown().state, "failed");
  // Answered later, it does what was chosen.
  chosen[0]("Open Settings");
  await until(() => recorded.executed.some((e) => e.id === "workbench.action.openSettings"));

  // Nor is a server waited for that never says it is there.
  const slow = load({ folders: [tree({})] });
  slow.languageclient.LanguageClient.prototype.start = () => new Promise(() => {});
  await slow.modules.extension.activate(context(os.tmpdir()));
  assert.ok(slow.recorded.commands.has("sable.restartServer"));
});

test("restarts, during a start and at once, end with one server and the same watchers", async () => {
  const { modules, recorded, languageclient } = load({ folders: [tree({})] });
  // Each start is held until the test lets it go.
  const held = [];
  const { start, stop } = languageclient.LanguageClient.prototype;
  languageclient.LanguageClient.prototype.start = function () {
    return new Promise((resolve, reject) => held.push({ go: () => resolve(start.call(this)), fail: reject }));
  };
  // As the real client: one that does not run cannot be stopped.
  languageclient.LanguageClient.prototype.stop = async function () {
    assert.ok(this.isRunning(), "stopped while it does not run");
    await stop.call(this);
  };
  const running = () => recorded.clients.filter((c) => c.isRunning());
  const watchers = () => recorded.watchers.filter((w) => w.glob !== "**/{package.sb,workspace.sb,sable.lock}").length;
  const ctx = context(os.tmpdir());
  await modules.extension.activate(ctx);
  await until(() => held.length === 1);
  const before = watchers();

  // Restarted while it starts: it is stopped once it runs, and another started.
  const restarted = modules.client.restart(ctx);
  assert.equal(recorded.clients.length, 1);
  held[0].go();
  await until(() => held.length === 2);
  assert.equal(running().length, 0);
  held[1].go();
  await restarted;
  assert.deepEqual(running(), [recorded.clients[1]]);
  assert.equal(modules.client.running(), recorded.clients[1]);
  assert.equal(modules.status.shown().state, "running");

  // Three at once: one server more.
  const all = Promise.all([modules.client.restart(ctx), modules.client.restart(ctx), modules.client.restart(ctx)]);
  await until(() => held.length === 3);
  held[2].go();
  await all;
  assert.equal(recorded.clients.length, 3);
  assert.deepEqual(running(), [recorded.clients[2]]);

  // One that crashed is started again by the client itself: that start is waited for too.
  const crashed = recorded.clients[2];
  Object.assign(crashed, { running: false, state: 3 });
  const over = modules.client.restart(ctx);
  await new Promise((resolve) => setTimeout(resolve, 0));
  assert.equal(recorded.clients.length, 3);
  crashed.state = 2;
  crashed.stateListeners.forEach((l) => l({ oldState: 3, newState: 2 }));
  crashed.running = true;
  await until(() => held.length === 4);
  held[3].go();
  await over;
  assert.deepEqual(running(), [recorded.clients[3]]);

  // A start that fails after it was told to stop says nothing.
  const again = modules.client.restart(ctx);
  await until(() => held.length === 5);
  const ending = modules.extension.deactivate();
  held[4].fail(new Error("gone"));
  await Promise.all([again, ending]);
  assert.deepEqual(running(), []);
  assert.deepEqual(recorded.messages, []);
  assert.equal(watchers(), before);
});

test("inlay hints and lints can be turned off, and the server turned off", async () => {
  const off = load({
    folders: [tree({})],
    settings: { "sable.inlayHints.enable": false, "sable.inlayHints.roots": false, "sable.lints.enable": false, "sable.diagnostics.workspace": false },
  });
  await off.modules.extension.activate(context(os.tmpdir()));
  assert.deepEqual(off.recorded.clients[0].clientOptions.initializationOptions, {
    inlayHints: { enable: false, types: true, closureTypes: true, parameterNames: true, roots: false },
    lints: { enable: false },
    diagnostics: { workspace: false },
    targets: {},
    prompts: true,
    references: true,
  });

  const none = load({ folders: [tree({})], settings: { "sable.server.enable": false } });
  await none.modules.extension.activate(context(os.tmpdir()));
  assert.equal(none.recorded.clients.length, 0);
});

test("a new signature is asked for, with what a new name was or is given, and sent to the server", async () => {
  /** @type {any} */
  const world = { folders: [tree({})] };
  const { modules, recorded } = load(world);
  await modules.extension.activate(context(os.tmpdir()));
  const range = { start: { line: 3, character: 4 }, end: { line: 3, character: 4 } };
  const asked = { uri: "file:///w/a.sb", range, id: "change-signature", parameters: "_ a: Int, by b: Dictionary<String, Int>, c: Int = 1" };
  const answers = ["_ a: Int, by d: Dictionary<String, Int>, e: String, f: Int = 2", ' "x, y" ', ""];
  world.input = async () => answers.shift();
  world.pick = async (items) => items.find((i) => i === "d was b" || i === "e is a new parameter" || i === "f is a new parameter");
  await recorded.commands.get("sable.changeSignature")(asked);
  const sent = recorded.executed.find((e) => e.id === "sable.refactor");
  assert.deepEqual(sent.args, [{ uri: "file:///w/a.sb", range, id: "change-signature", options: {
    parameters: "_ a: Int, by d: Dictionary<String, Int>, e: String, f: Int = 2", renames: { d: "b" }, values: { e: '"x, y"' },
  } }]);

  // Left as it was, or put away: nothing is sent.
  recorded.executed.length = 0;
  world.input = async (options) => options.value;
  await recorded.commands.get("sable.changeSignature")(asked);
  world.input = async () => undefined;
  await recorded.commands.get("sable.changeSignature")(asked);
  assert.equal(recorded.executed.filter((e) => e.id === "sable.refactor").length, 0);

  assert.deepEqual(modules.refactor.parametersOf('f: (Int, Int) -> Int = { $0 + $1 }, _ s: String = "a,\\"b", t: inout [Int]'), [
    { name: "f", hasDefault: true }, { name: "s", hasDefault: true }, { name: "t", hasDefault: false },
  ]);
});

test("where a declaration is moved to is asked for: a file there is, or a new one", async () => {
  const folder = tree({
    "package.sb": PACKAGE, "workspace.sb": "", "src/a.sb": "module A", "src/b.sb": "module A",
    "target/made.sb": "", "vendor/x/src/lib.sb": "", "node_modules/y/z.sb": "",
  });
  /** @type {any} */
  const world = { folders: [folder] };
  const { modules, recorded } = load(world);
  await modules.extension.activate(context(os.tmpdir()));
  const a = path.join(folder, "src", "a.sb");
  const asked = { uri: require("url").pathToFileURL(a).toString(), range: {}, id: "move" };
  world.pick = async (items) => {
    assert.deepEqual(items.map((i) => i.file), ["", path.join(folder, "src", "b.sb")], "no manifest, and nothing that is built or another's");
    return items.find((i) => i.label.endsWith("b.sb"));
  };
  await recorded.commands.get("sable.moveDeclaration")(asked);
  world.pick = async (items) => items.find((i) => i.file === "");
  world.input = async () => "c.sb";
  await recorded.commands.get("sable.moveDeclaration")(asked);
  const sent = recorded.executed.filter((e) => e.id === "sable.refactor").map((e) => path.basename(e.args[0].options.to));
  assert.deepEqual(sent, ["b.sb", "c.sb"]);
});

test("changing the binary offers a restart; changing a server setting does not", async () => {
  const { modules, recorded } = load({ folders: [tree({})] });
  await modules.extension.activate(context(os.tmpdir()));
  await recorded.configurationListeners.fire({ affectsConfiguration: (s) => s === "sable.lints.enable" });
  assert.equal(recorded.messages.length, 0);
  await recorded.configurationListeners.fire({ affectsConfiguration: (s) => s === "sable.path" });
  assert.match(recorded.messages[0].text, /restart the language server/);
});

/** An editor of a document, which records the snippets inserted into it. */
function editor(file, text, version = 1) {
  return {
    document: { ...document(file, text), version },
    inserted: [],
    async insertSnippet(snippet, range, options) {
      this.inserted.push({ snippet: snippet.value, range, options });
      return true;
    },
  };
}

test("a third '/' typed asks the server, and its skeleton is inserted as a snippet", async () => {
  const skeleton = "/// ${1}\n///\n/// ```sable\n/// $0\n/// ```";
  const active = editor(path.join(os.tmpdir(), "docs.sb"), "module App\n\n///\nfn f() { }\n", 4);
  const { modules, recorded, vscode } = load({
    folders: [tree({})],
    editor: active,
    answers: {
      "sable/onAutoInsert": () => ({ textEdit: { range: { start: { line: 2, character: 0 }, end: { line: 2, character: 3 } }, newText: skeleton }, textEditFormat: 2 }),
    },
  });
  await modules.extension.activate(context(os.tmpdir()));

  const typed = (text, at = 2) => ({ document: active.document, contentChanges: [{ range: new vscode.Range(2, at, 2, at), rangeLength: 0, text }] });
  await recorded.changeListeners.fire(typed("/"));
  const asked = recorded.sent.filter((s) => s.method === "sable/onAutoInsert");
  assert.equal(asked.length, 1);
  assert.deepEqual(asked[0].params.position, { line: 2, character: 3 });
  assert.equal(asked[0].params.character, "/");
  assert.equal(active.inserted.length, 1);
  assert.equal(active.inserted[0].snippet, skeleton);
  assert.deepEqual([active.inserted[0].range.start.line, active.inserted[0].range.start.character, active.inserted[0].range.end.character], [2, 0, 3]);

  // Another character, or one typed into a file of another language: the server is not asked.
  await recorded.changeListeners.fire(typed("a"));
  await recorded.changeListeners.fire({ ...typed("/"), document: { ...active.document, languageId: "plaintext" } });
  assert.equal(recorded.sent.filter((s) => s.method === "sable/onAutoInsert").length, 1);

  // A '/' an undo or a redo puts back was not typed: the skeleton is not brought back.
  await recorded.changeListeners.fire({ ...typed("/"), reason: vscode.TextDocumentChangeReason.Undo });
  await recorded.changeListeners.fire({ ...typed("/"), reason: vscode.TextDocumentChangeReason.Redo });
  assert.equal(recorded.sent.filter((s) => s.method === "sable/onAutoInsert").length, 1);
  assert.equal(active.inserted.length, 1);
});

test("an answer for text typed on since is not inserted", async () => {
  const active = editor(path.join(os.tmpdir(), "docs.sb"), "///\nfn f() { }\n", 1);
  const { modules, recorded, vscode } = load({
    folders: [tree({})],
    editor: active,
    answers: {
      "sable/onAutoInsert": () => {
        active.document.version += 1;
        return { textEdit: { range: { start: { line: 0, character: 0 }, end: { line: 0, character: 3 } }, newText: "/// $0" }, textEditFormat: 2 };
      },
    },
  });
  await modules.extension.activate(context(os.tmpdir()));
  await recorded.changeListeners.fire({ document: active.document, contentChanges: [{ range: new vscode.Range(0, 2, 0, 2), rangeLength: 0, text: "/" }] });
  assert.equal(active.inserted.length, 0);
});

test("the target a package is analyzed for is chosen, kept in the workspace's state, and given to the next server", async () => {
  const analyzed = {
    package: "file:///w/app",
    name: "app",
    os: "macos",
    arch: "arm64",
    symbols: [],
    features: ["default"],
    conditions: { symbols: ["TRACING"], features: ["quiet"] },
    systems: [
      { os: "macos", architectures: ["arm64", "x86_64"] },
      { os: "windows", architectures: ["arm64", "x86_64"] },
      { os: "browser", architectures: ["wasm32"] },
    ],
  };
  const state = {};
  const picks = [];
  const offers = [];
  let wanted = ["windows", "x86_64"];
  const { modules, recorded } = load({
    folders: [tree({})],
    editor: editor(path.join(os.tmpdir(), "main.sb"), MAIN),
    answers: { "sable/target": () => analyzed },
    pick: (items, options) => {
      picks.push(options.title);
      offers.push(items.map((i) => i.label));
      if (options.canPickMany) {
        return items.filter((i) => i.label === "TRACING");
      }

      return items.find((i) => wanted.includes(i.label));
    },
  });
  await modules.extension.activate(context(os.tmpdir(), state));
  assert.deepEqual(recorded.statusItems.find((i) => i.id === "sable.target").selector, { language: "sable" });

  await recorded.commands.get("sable.chooseTarget")();
  assert.equal(picks.length, 3);
  const chosen = { "file:///w/app": { os: "windows", arch: "x86_64", symbols: ["TRACING"], features: [] } };
  assert.deepEqual(state["sable.targets"], chosen);
  const told = recorded.sent.find((s) => s.method === "workspace/didChangeConfiguration");
  assert.deepEqual(told.params, { settings: { sable: { targets: chosen } } });
  const target = recorded.statusItems.find((i) => i.id === "sable.target");
  assert.equal(target.text, "macos arm64 · feature(default)");
  assert.equal(target.detail, "package app");

  // The systems are the server's, each with its own architectures; one that has one is not asked about.
  assert.deepEqual(offers.slice(0, 2), [["This machine (the default)", "macos", "windows", "browser"], ["arm64", "x86_64"]]);
  wanted = ["browser"];
  picks.length = 0;
  await recorded.commands.get("sable.chooseTarget")();
  assert.equal(picks.length, 2);
  assert.deepEqual(state["sable.targets"]["file:///w/app"], { os: "browser", arch: "wasm32", symbols: ["TRACING"], features: [] });

  // The default forgets the package's entry, and no other's.
  state["sable.targets"]["file:///w/other"] = { os: "linux" };
  wanted = ["This machine (the default)"];
  picks.length = 0;
  await recorded.commands.get("sable.chooseTarget")();
  assert.equal(picks.length, 1);
  assert.deepEqual(state["sable.targets"], { "file:///w/other": { os: "linux" } });
  assert.deepEqual(recorded.sent.findLast((s) => s.method === "workspace/didChangeConfiguration").params, { settings: { sable: { targets: state["sable.targets"] } } });

  // The next session's server starts with it.
  const next = load({ folders: [tree({})] });
  await next.modules.extension.activate(context(os.tmpdir(), state));
  assert.deepEqual(next.recorded.clients[0].clientOptions.initializationOptions.targets, state["sable.targets"]);
});

test("the excluded-code token type is declared, dimmed as a comment", () => {
  const type = manifest.contributes.semanticTokenTypes.find((t) => t.id === "excludedCode");
  assert.equal(type?.superType, "comment");
  const scopes = manifest.contributes.semanticTokenScopes.find((s) => s.language === "sable");
  assert.match(scopes.scopes.excludedCode[0], /^comment\./);
});

const CHECKED = [
  "error[S3004]: cannot convert 'Int' to 'String'",
  "  --> src/main.sb:4:21",
  "",
  "error[S7003]: instantiating 'f' never ends",
  "  --> src/main.sb:9:5",
  "",
  "warning[S3300]: constant 'x' is never read",
  "   --> ../elsewhere/lib.sb:2:9",
  "",
  "error: could not check the package: it has errors",
].join("\n");

test("a task's output is read as $sable reads it, a diagnostic without a code too", () => {
  const { modules } = load({ folders: [] });
  const found = modules.build.parse(CHECKED + "\nerror: linking failed\n  --> src/main.sb:1:1\n", "/w/app");
  assert.deepEqual(
    found.map((f) => [f.severity, f.code, path.relative("/w", f.file).split(path.sep).join("/"), f.line, f.column]),
    [
      ["error", "S3004", "app/src/main.sb", 4, 21],
      ["error", "S7003", "app/src/main.sb", 9, 5],
      ["warning", "S3300", "elsewhere/lib.sb", 2, 9],
      ["error", undefined, "app/src/main.sb", 1, 1],
    ],
  );
});

test("a task lists what the server does not: a build's own codes, and files it does not diagnose", async () => {
  const root = tree({ "package.sb": PACKAGE, "src/main.sb": MAIN });
  const { modules, recorded } = load({ folders: [root], answers: { "sable/buildOnlyDiagnosticCodes": () => ({ codes: ["S7003"] }) } });
  await modules.extension.activate(context(os.tmpdir()));
  await modules.build.learn(modules.client.running());
  const listed = recorded.diagnostics.get("sable build");

  modules.build.publish("check", modules.build.parse(CHECKED, root));
  const main = listed.get(path.join(root, "src", "main.sb"));
  assert.deepEqual(main.map((d) => [d.code, d.range.start.line, d.range.start.character]), [["S7003", 8, 4]], "S3004 is the server's to list");
  assert.deepEqual(listed.get(path.resolve(root, "..", "elsewhere", "lib.sb")).map((d) => d.code), ["S3300"], "a file outside the workspace");

  // The next run replaces it; with the server stopped, everything is listed.
  await modules.client.stop();
  modules.build.publish("check", modules.build.parse(CHECKED.split("\n").slice(0, 2).join("\n"), root));
  assert.deepEqual(listed.get(path.join(root, "src", "main.sb")).map((d) => d.code), ["S3004"]);
  assert.equal(listed.get(path.resolve(root, "..", "elsewhere", "lib.sb")), undefined);
});

test("without the server's answer, S7000-S8999 are a build's own", () => {
  const { modules } = load({ folders: [] });
  assert.ok(modules.build.isBuildOnly("S7000") && modules.build.isBuildOnly("S8999"));
  assert.ok(!modules.build.isBuildOnly("S3004") && !modules.build.isBuildOnly("S9000"));
});

test("a listed task runs sable in a terminal of its own, shows what it prints, and lists it when it ends", async () => {
  const root = tree({ "fake.js": `console.log(${JSON.stringify(CHECKED)}); process.exit(1);\n` });
  const { modules, recorded } = load({ folders: [] });
  modules.build.register(context(os.tmpdir()));
  const execution = modules.build.execution(process.execPath, [path.join(root, "fake.js")], root);
  const terminal = await execution.callback();
  let shown = "";
  terminal.onDidWrite((text) => (shown += text));
  const code = await new Promise((resolve) => {
    terminal.onDidClose(resolve);
    terminal.open();
  });
  assert.equal(code, 1);
  assert.match(shown, /error\[S3004\]: cannot convert 'Int' to 'String'\r\n/);
  // No server: all three are listed.
  const listed = recorded.diagnostics.get("sable build");
  assert.deepEqual(listed.get(path.join(root, "src", "main.sb")).map((d) => d.code), ["S3004", "S7003"]);
});

test("a listed task runs with the variables VS Code replaced, in a directory of its folder", async () => {
  const root = tree({
    "sub/test": 'process.stdout.write(JSON.stringify({ cwd: process.cwd(), args: process.argv.slice(2) }));',
  });
  const { modules, recorded, vscode } = load({ folders: [root], settings: { "sable.path": process.execPath } });
  modules.tasks.register(context(os.tmpdir()));
  const scope = vscode.workspace.workspaceFolders[0];
  const provider = recorded.taskProviders.get("sable");
  // What the terminal of a task shows, and the status it ends with.
  const run = async (definition, given) => {
    const terminal = await provider.resolveTask({ definition, scope }).execution.callback({ ...definition, ...given });
    let shown = "";
    terminal.onDidWrite((text) => (shown += text));
    const code = await new Promise((resolve) => {
      terminal.onDidClose(resolve);
      terminal.open();
    });
    return { shown, code };
  };

  const definition = { type: "sable", command: "test", args: ["--filter", "${input:filter}"], cwd: "${input:where}" };
  const filtered = await run(definition, { args: ["--filter", "tag:fast"], cwd: "sub" });
  assert.equal(filtered.code, 0, filtered.shown);
  assert.deepEqual(JSON.parse(filtered.shown.split("\r\n")[1]), { cwd: path.join(root, "sub"), args: ["--filter", "tag:fast"] });

  // A program that is not there, and a directory that is not.
  const gone = await run({ type: "sable", command: "check", cwd: "gone" }, {});
  assert.match(gone.shown, /cannot run sable in '.*gone': there is no such directory/);
  assert.equal(gone.code, 1);
  const missing = load({ folders: [root], settings: { "sable.path": path.join(root, "no-sable") } });
  missing.modules.tasks.register(context(os.tmpdir()));
  const terminal = await missing.recorded.taskProviders.get("sable").resolveTask({ definition: { type: "sable", command: "check" }, scope: missing.vscode.workspace.workspaceFolders[0] }).execution.callback({ type: "sable", command: "check" });
  let shown = "";
  terminal.onDidWrite((text) => (shown += text));
  await new Promise((resolve) => {
    terminal.onDidClose(resolve);
    terminal.open();
  });
  assert.match(shown, /cannot run '.*no-sable': install sable, or set 'sable\.path' to it/);

  // 'run' is started by VS Code, which takes a directory that is whole, or begins with a variable.
  const started = (cwd) => provider.resolveTask({ definition: { type: "sable", command: "run", cwd }, scope }).execution.options.cwd;
  assert.equal(started("sub"), path.join(root, "sub"));
  assert.equal(started("${env:HOME}/x"), "${env:HOME}/x");
});

test("the language status item shows the file's package and the server's state; the status bar only an error", async () => {
  const root = tree({ "package.sb": PACKAGE, "src/main.sb": MAIN });
  const { modules, recorded, vscode } = load({ folders: [root], editor: editor(path.join(root, "src", "main.sb"), MAIN) });
  await modules.extension.activate(context(os.tmpdir()));

  const item = recorded.statusItems.find((i) => i.id === "sable.server");
  assert.deepEqual(item.selector, { language: "sable" });
  assert.equal(item.text, "$(package) demo");
  assert.match(item.detail, /running/);
  assert.equal(item.command.command, "sable.restartServer");
  const bar = recorded.statusBarItems.find((i) => i.id === "sable.status");
  assert.equal(bar.visible, false);

  // A file in no package.
  vscode.window.activeTextEditor = editor(path.join(os.tmpdir(), "loose.sb"), MAIN);
  await recorded.editorListeners.fire(vscode.window.activeTextEditor);
  assert.equal(item.text, "no package");

  // The server stops: an error, in the item and in the status bar.
  await recorded.clients[0].stop();
  assert.equal(item.severity, vscode.LanguageStatusSeverity.Error);
  assert.equal(bar.visible, true);
  assert.equal(bar.command, "sable.restartServer");
});

test("Collect Logs traces the server while asked, then writes one file and opens its folder", async () => {
  const storage = scratch("sable-logs-");
  const { modules, recorded } = load({
    folders: [tree({})],
    settings: { "sable.lints.enable": false },
    answer: (text) => (/being recorded/.test(text) ? "Done" : undefined),
  });
  await modules.extension.activate(context(storage));
  modules.sable.channel().appendLine("[Trace] Sending request 'textDocument/hover'");

  const file = await recorded.commands.get("sable.collectLogs")();
  assert.deepEqual(recorded.traces, ["verbose", "off"], "verbose while asked, then the setting's");
  assert.equal(path.dirname(file), path.join(storage, "logs"));
  const text = fs.readFileSync(file, "utf8");
  for (const heading of ["## Versions", "## System", "## Settings", "## Analysis targets", "## The Sable output channel"]) {
    assert.ok(text.includes(heading), heading);
  }

  assert.match(text, /VS Code: 1\.99\.0-mock/);
  assert.match(text, /\[Trace\] Sending request 'textDocument\/hover'/);
  const settings = JSON.parse(/## Settings\n\n(\{[^]*?\n\})\n/.exec(text)[1]);
  assert.equal(settings["sable.lints.enable"], false);
  assert.deepEqual(Object.keys(settings), Object.keys(manifest.contributes.configuration.properties), "every setting of the manifest");
  assert.ok(text.includes(`extension: ${manifest.version}`));
  const revealed = recorded.executed.find((e) => e.id === "revealFileInOS");
  assert.equal(revealed.args[0].fsPath, file);

  // Canceled: nothing written.
  const canceled = load({ folders: [tree({})] });
  await canceled.modules.extension.activate(context(scratch("sable-logs-")));
  assert.equal(await canceled.recorded.commands.get("sable.collectLogs")(), undefined);
});

/**
 * A workspace of two members, app and util, and a `sable` that is node
 * running a script named for the command (`sable tree ...` runs `./tree`):
 * it answers `tree --json` with what the real one prints for such a
 * workspace, `search` with one package, and records every call. It runs
 * wherever node does, Windows too.
 */
function packagesWorkspace() {
  const root = tree({ "workspace.sb": "Workspace {\n}\n", "app/package.sb": PACKAGE, "app/src/main.sb": MAIN, "util/package.sb": PACKAGE });
  const home = tree({ "numbers/package.sb": PACKAGE, "numbers/src/lib.sb": "module Numbers\n", "digits/package.sb": PACKAGE });
  const at = (...parts) => path.join(root, ...parts);
  const numbers = { name: "numbers", version: "1.2.0", source: "registry", directory: path.join(home, "numbers"), manifest: path.join(home, "numbers", "package.sb"), features: ["default"], dependencies: ["digits"] };
  const digits = { name: "digits", version: "0.1.0", source: "registry", directory: path.join(home, "digits"), manifest: path.join(home, "digits", "package.sb"), features: [], dependencies: [] };
  const printed = {
    root,
    lock: at("sable.lock"),
    members: [
      {
        name: "app",
        version: "1.0.0",
        directory: at("app"),
        manifest: at("app", "package.sb"),
        targets: [
          { kind: "library", name: "app", path: at("app", "src", "lib.sb") },
          { kind: "binary", name: "app", path: at("app", "src", "main.sb") },
          { kind: "tests", name: "tests", path: at("app", "tests") },
        ],
        modules: [{ name: "App", imports: ["Util"] }],
        dependencies: [
          { name: "util", kind: "normal", requirement: null, version: "0.3.0", source: "member", directory: at("util") },
          { name: "numbers", kind: "dev", requirement: "^1", version: "1.2.0", source: "registry", directory: numbers.directory },
        ],
      },
      { name: "util", version: "0.3.0", directory: at("util"), manifest: at("util", "package.sb"), targets: [{ kind: "library", name: "util", path: at("util", "src", "lib.sb") }], modules: ["Util"], dependencies: [] },
    ],
    packages: [
      { name: "app", version: "1.0.0", source: "member", directory: at("app"), manifest: at("app", "package.sb"), features: [], dependencies: ["util"] },
      digits,
      numbers,
      { name: "util", version: "0.3.0", source: "member", directory: at("util"), manifest: at("util", "package.sb"), features: [], dependencies: [] },
    ],
  };
  fs.writeFileSync(at("tree.json"), JSON.stringify(printed));
  const script = `"use strict";
const fs = require("fs");
const path = require("path");
const root = ${JSON.stringify(root)};
const command = path.basename(process.argv[1]);
const args = process.argv.slice(2);
fs.appendFileSync(path.join(root, "calls.log"), JSON.stringify({ cwd: process.cwd(), args: [command, ...args] }) + "\\n");
const stale = path.join(root, "stale");
if (command === "tree") {
  if (args.includes("--locked") && fs.existsSync(stale)) {
    process.stderr.write("error: sable.lock needs to change, and --locked forbids it: run 'sable update' or build without --locked\\n");
    process.exit(1);
  }
  if (!args.includes("--json")) {
    fs.rmSync(stale, { force: true });
    process.exit(0);
  }
  process.stdout.write(fs.readFileSync(path.join(root, "tree.json"), "utf8"));
  process.exit(0);
}
if (command === "search") {
  if (args.includes("offline")) {
    process.stderr.write("error: the registry at https://registry.invalid cannot be reached\\n");
    process.exit(1);
  }
  process.stdout.write(args.includes("nothing") ? "" : JSON.stringify({ type: "searchResult", name: "numbers", version: "1.2.0", description: "Integer helpers" }) + "\\n");
  process.exit(0);
}
if (command === "add" && args[0] === "missing") {
  process.stderr.write("error: the registry has no package called 'missing'\\n");
  process.exit(1);
}
process.exit(0);
`;
  for (const directory of [root, at("app"), at("util")]) {
    for (const command of ["tree", "search", "add", "remove", "update"]) {
      fs.writeFileSync(path.join(directory, command), script);
    }
  }

  const calls = () =>
    fs.existsSync(at("calls.log"))
      ? fs.readFileSync(at("calls.log"), "utf8").trim().split("\n").map((line) => JSON.parse(line))
      : [];
  return { root, home, at, calls, settings: { "sable.path": process.execPath } };
}

/** Waits for what another process does, a bounded number of times. */
async function until(condition) {
  for (let i = 0; i < 300 && !condition(); i++) {
    await new Promise((resolve) => setTimeout(resolve, 10));
  }

  assert.ok(condition(), "the condition was not met");
}

/** The view's items, as VS Code shows them: label and description, below a node. */
function shownBelow(view, node) {
  return view.getChildren(node).map((child) => [view.getTreeItem(child).label, view.getTreeItem(child).description ?? ""]);
}

test("the Sable Packages view lists each member's targets, modules and dependencies, from 'sable tree --json'", async () => {
  const w = packagesWorkspace();
  const { modules, recorded } = load({ folders: [w.root], settings: w.settings });
  await modules.extension.activate(context(os.tmpdir()));
  await modules.packages.refresh();
  const view = recorded.treeProviders.get("sable.packages");

  // One workspace, read once at its root: its members' manifests are its.
  const [workspace] = view.getChildren(undefined);
  assert.equal(view.getChildren(undefined).length, 1);
  assert.deepEqual([view.getTreeItem(workspace).label, view.getTreeItem(workspace).description], [path.basename(w.root), "workspace"]);
  const reads = w.calls().filter((c) => c.args[0] === "tree");
  assert.ok(reads.length > 0);
  assert.deepEqual(new Set(reads.map((c) => JSON.stringify(c))), new Set([JSON.stringify({ cwd: w.root, args: ["tree", "--json", "--locked"] })]));
  assert.ok(recorded.executed.some((e) => e.id === "setContext" && e.args[0] === "sable.hasPackages" && e.args[1] === true));

  const [app, util] = view.getChildren(workspace);
  assert.deepEqual(shownBelow(view, workspace), [["app", "1.0.0"], ["util", "0.3.0"]]);
  assert.equal(view.getTreeItem(app).contextValue, "sable.package.runnable");
  assert.equal(view.getTreeItem(util).contextValue, "sable.package");

  const below = view.getChildren(app);
  assert.deepEqual(shownBelow(view, app), [["app", "library"], ["app", "binary"], ["tests", "tests"], ["Modules", ""], ["Dependencies", ""]]);
  assert.deepEqual(below.slice(0, 3).map((n) => view.getTreeItem(n).contextValue), ["sable.target.library", "sable.target.binary", "sable.target.tests"]);
  assert.equal(view.getTreeItem(below[1]).command.arguments[0].fsPath, w.at("app", "src", "main.sb"));
  assert.deepEqual(shownBelow(view, below[3]), [["App", ""]]);

  const dependencies = view.getChildren(below[4]);
  assert.deepEqual(shownBelow(view, below[4]), [["util", "0.3.0 · member"], ["numbers", "1.2.0 · (^1) · dev"]]);
  assert.equal(view.getTreeItem(dependencies[1]).contextValue, "sable.dependency");
  // A dependency expands into its own, which are not the member's to remove.
  const [digits] = view.getChildren(dependencies[1]);
  assert.deepEqual(shownBelow(view, dependencies[1]), [["digits", "0.1.0"]]);
  assert.equal(view.getTreeItem(digits).contextValue, "sable.dependency.transitive");

  // Go to Source opens the library a dependency starts at, else its manifest.
  await recorded.commands.get("sable.packages.goToSource")(dependencies[1]);
  await recorded.commands.get("sable.packages.goToSource")(digits);
  await recorded.commands.get("sable.packages.openManifest")(app);
  assert.deepEqual(recorded.shown.map((u) => u.fsPath), [path.join(w.home, "numbers", "src", "lib.sb"), path.join(w.home, "digits", "package.sb"), w.at("app", "package.sb")]);
});

test("a workspace whose root is a package too is one node, with every member", async () => {
  // As 'sable tree --json' does there: each directory lists its own package.
  const root = tree({ "workspace.sb": "", "package.sb": PACKAGE, "crates/app/package.sb": PACKAGE, "crates/lib/package.sb": PACKAGE, "apart/package.sb": PACKAGE });
  const at = (...parts) => path.join(root, ...parts);
  const listing = (name, directory, top = root) => {
    const dependencies = name === "app" ? [{ name: "lib", kind: "normal", requirement: null, version: "0.1.0", source: "member", directory: at("crates", "lib") }] : [];
    const resolved = (each, where) => ({ name: each, version: "0.1.0", source: "member", directory: where, manifest: path.join(where, "package.sb"), features: [], dependencies: [] });
    const member = { name, version: "0.1.0", directory, manifest: path.join(directory, "package.sb"), targets: [], modules: [], dependencies };
    const packages = [resolved(name, directory), ...dependencies.map((d) => resolved(d.name, d.directory))];
    fs.writeFileSync(path.join(directory, "tree"), `process.stdout.write(${JSON.stringify(JSON.stringify({ root: top, lock: path.join(top, "sable.lock"), members: [member], packages }))});`);
  };
  listing("wk", root);
  listing("app", at("crates", "app"));
  listing("lib", at("crates", "lib"));
  listing("apart", at("apart"), at("apart"));

  const { modules, recorded } = load({ folders: [root], settings: { "sable.path": process.execPath } });
  await modules.extension.activate(context(os.tmpdir()));
  await modules.packages.refresh();
  const view = recorded.treeProviders.get("sable.packages");
  assert.deepEqual(shownBelow(view, undefined), [[path.basename(root), "workspace"], ["apart", "0.1.0"]]);
  const [workspace] = view.getChildren(undefined);
  assert.deepEqual(shownBelow(view, workspace), [["wk", "0.1.0"], ["app", "0.1.0"], ["lib", "0.1.0"]]);
  const [dependencies] = view.getChildren(view.getChildren(workspace)[1]);
  assert.deepEqual(shownBelow(view, dependencies), [["lib", "0.1.0 · member"]]);
});

test("a member with an error is shown with it, in its place among the others", async () => {
  const w = packagesWorkspace();
  const printed = JSON.parse(fs.readFileSync(w.at("tree.json"), "utf8"));
  const none = { targets: [], modules: [], dependencies: [] };
  const broken = { file: w.at("ui", "package.sb"), line: 10, column: 5, code: "S1002", message: "expected an expression but found 'end of file'" };
  const missing = { file: w.at("workspace.sb"), line: null, column: null, code: null, message: 'member "gone" of workspace.sb has no package.sb' };
  printed.members.splice(1, 0, { name: "ui", version: null, directory: w.at("ui"), manifest: w.at("ui", "package.sb"), ...none, error: broken });
  printed.members.push({ name: "gone", version: null, directory: w.at("gone"), manifest: w.at("gone", "package.sb"), ...none, error: missing });
  fs.writeFileSync(w.at("tree.json"), JSON.stringify(printed));
  const { modules, recorded } = load({ folders: [w.root], settings: w.settings });
  await modules.extension.activate(context(os.tmpdir()));
  await modules.packages.refresh();
  const view = recorded.treeProviders.get("sable.packages");
  const [workspace] = view.getChildren(undefined);
  assert.deepEqual(shownBelow(view, workspace), [["app", "1.0.0"], ["ui", broken.message], ["util", "0.3.0"], ["gone", missing.message]]);
  const [, ui, , gone] = view.getChildren(workspace).map((node) => view.getTreeItem(node));
  assert.deepEqual([ui.contextValue, gone.contextValue], ["sable.error", "sable.error"]);
  const [file, { selection }] = ui.command.arguments;
  assert.deepEqual([file.fsPath, selection.start.line, selection.start.character], [broken.file, 9, 4]);
  assert.equal(gone.command.arguments[1].selection.start.line, 0);
});

test("the view's packages and targets build, run, test and debug through the tasks and the debug configuration", async () => {
  const w = packagesWorkspace();
  const { modules, recorded } = load({ folders: [w.root], settings: w.settings, extensions: ["llvm-vs-code-extensions.lldb-dap"] });
  await modules.extension.activate(context(os.tmpdir()));
  await modules.packages.refresh();
  const view = recorded.treeProviders.get("sable.packages");
  const [app] = view.getChildren(view.getChildren(undefined)[0]);
  const [library, binary, tests] = view.getChildren(app);

  await recorded.commands.get("sable.packages.build")(library);
  await recorded.commands.get("sable.packages.run")(binary);
  await recorded.commands.get("sable.packages.test")(tests);
  await recorded.commands.get("sable.packages.bench")(app);
  assert.deepEqual(
    recorded.executedTasks.map((t) => [t.definition.command, t.definition.args, t.definition.cwd]),
    [["build", [], w.at("app")], ["run", ["--bin", "app"], w.at("app")], ["test", [], w.at("app")], ["bench", [], w.at("app")]],
  );

  await recorded.commands.get("sable.packages.debug")(binary);
  assert.deepEqual(recorded.started[0].configuration, { type: "sable", request: "launch", name: "Debug app", package: w.at("app"), cwd: w.at("app"), bin: "app" });
});

test("a dependency is added from the registry, searched as it is typed, or from disk, and removed and updated, by sable", async () => {
  const w = packagesWorkspace();
  const other = tree({ "text/package.sb": 'Package {\n    name: "acme/text"\n}\n' });
  let driving = async () => {};
  const { modules, recorded } = load({
    folders: [w.root],
    settings: w.settings,
    quickPick: (pick) => driving(pick),
    input: () => "1.2",
    pick: (items) => items.find((i) => i.dev),
    openDialog: () => [Uri.file(path.join(other, "text"))],
    answer: (text, choices) => (choices.includes("Remove") ? "Remove" : undefined),
  });
  await modules.extension.activate(context(os.tmpdir()));
  await modules.packages.refresh();
  const view = recorded.treeProviders.get("sable.packages");
  const [app] = view.getChildren(view.getChildren(undefined)[0]);
  const dependencies = view.getChildren(view.getChildren(app)[4]);

  // From the registry: what is typed is searched; the package chosen, its requirement, dev.
  let offered;
  driving = async (pick) => {
    await pick.type("integer helpers");
    await until(() => pick.items.length > 1);
    offered = pick.items.map((i) => [i.label, i.description ?? ""]);
    await pick.accept(pick.items[1]);
  };
  await recorded.commands.get("sable.packages.addDependency")(app);
  assert.deepEqual(offered, [["$(folder) A package on disk…", "a path dependency"], ["numbers", "1.2.0"]]);
  const search = w.calls().find((c) => c.args[0] === "search");
  assert.deepEqual(search, { cwd: w.at("app"), args: ["search", "integer", "helpers", "--json"] });
  assert.deepEqual(w.calls().filter((c) => c.args[0] === "add").at(-1), { cwd: w.at("app"), args: ["add", "numbers@1.2", "--dev", "-p", "app"] });

  // From disk: the folder's package, by the path from the member.
  driving = async (pick) => pick.accept(pick.items[0]);
  await recorded.commands.get("sable.packages.addDependency")(app);
  const relative = path.relative(w.at("app"), path.join(other, "text")).split(path.sep).join("/");
  assert.deepEqual(w.calls().filter((c) => c.args[0] === "add").at(-1).args, ["add", "acme/text", "--path", relative, "--dev", "-p", "app"]);

  // No registry: the search says so, rather than show an empty list; nothing is added.
  const adds = w.calls().filter((c) => c.args[0] === "add").length;
  driving = async (pick) => {
    await pick.type("offline");
    await until(() => pick.items.length > 1);
    offered = pick.items.map((i) => i.label);
    await pick.accept(pick.items[1]);
    pick.hide();
  };
  await recorded.commands.get("sable.packages.addDependency")(app);
  assert.deepEqual(offered, ["$(folder) A package on disk…", "$(warning) the registry at https://registry.invalid cannot be reached"]);
  driving = async (pick) => {
    await pick.type("nothing");
    await until(() => pick.items.length > 1);
    offered = pick.items.map((i) => i.label);
    pick.hide();
  };
  await recorded.commands.get("sable.packages.addDependency")(app);
  assert.deepEqual(offered, ["$(folder) A package on disk…", "No package matches 'nothing'"]);
  assert.equal(w.calls().filter((c) => c.args[0] === "add").length, adds);

  // Remove (once confirmed) and update a dependency; update the package's: those of the registry.
  await recorded.commands.get("sable.packages.remove")(dependencies[1]);
  await recorded.commands.get("sable.packages.update")(dependencies[1]);
  await recorded.commands.get("sable.packages.updateDependencies")(app);
  assert.deepEqual(
    w.calls().filter((c) => ["remove", "update"].includes(c.args[0])).map((c) => [c.cwd, c.args]),
    [[w.at("app"), ["remove", "numbers", "-p", "app"]], [w.at("app"), ["update", "numbers"]], [w.at("app"), ["update", "numbers"]]],
  );
  assert.match(modules.sable.logged(), /> sable remove numbers -p app/);
});

test("a change the CLI refuses is said in a notification, its output in the Sable output", async () => {
  const w = packagesWorkspace();
  const { modules, recorded } = load({
    folders: [w.root],
    settings: w.settings,
    quickPick: async (pick) => {
      await pick.type("numbers");
      await until(() => pick.items.length > 1);
      pick.items[1].hit.name = "missing";
      await pick.accept(pick.items[1]);
    },
    input: () => "",
    pick: (items) => items[0],
  });
  await modules.extension.activate(context(os.tmpdir()));
  await modules.packages.refresh();
  const view = recorded.treeProviders.get("sable.packages");
  const [app] = view.getChildren(view.getChildren(undefined)[0]);

  await recorded.commands.get("sable.packages.addDependency")(app);
  assert.deepEqual(w.calls().find((c) => c.args[0] === "add").args, ["add", "missing", "-p", "app"]);
  const error = recorded.messages.find((m) => m.level === "error");
  assert.equal(error.text, "Sable: the registry has no package called 'missing'");
  assert.match(modules.sable.logged(), /error: the registry has no package called 'missing'/);
});

test("a manifest saved with its lock out of date is resolved again, unless sable.dependencies.resolveOnSave is off", async () => {
  for (const on of [true, false]) {
    const w = packagesWorkspace();
    fs.writeFileSync(w.at("stale"), "");
    const { modules, recorded } = load({ folders: [w.root], settings: { ...w.settings, "sable.dependencies.resolveOnSave": on } });
    await modules.extension.activate(context(os.tmpdir()));
    await modules.packages.refresh();
    const view = recorded.treeProviders.get("sable.packages");
    const [stale] = view.getChildren(undefined);
    assert.equal(view.getTreeItem(stale).description, "sable.lock is out of date");
    assert.equal(view.getTreeItem(stale).command.command, "sable.packages.resolve");

    await recorded.saveListeners.fire({ uri: Uri.file(w.at("app", "package.sb")), fileName: w.at("app", "package.sb"), languageId: "sable" });
    const resolved = w.calls().filter((c) => c.args.length === 1 && c.args[0] === "tree");
    if (on) {
      assert.deepEqual(resolved, [{ cwd: w.at("app"), args: ["tree"] }]);
      assert.equal(view.getTreeItem(view.getChildren(undefined)[0]).description, "workspace");
    } else {
      assert.deepEqual(resolved, []);
      assert.equal(view.getTreeItem(view.getChildren(undefined)[0]).description, "sable.lock is out of date");
    }
  }
});

test("the view is read again as a manifest or the lock file changes", async () => {
  const w = packagesWorkspace();
  const { modules, recorded } = load({ folders: [w.root], settings: w.settings });
  await modules.extension.activate(context(os.tmpdir()));
  await modules.packages.refresh();
  const watcher = recorded.watchers.find((x) => x.glob === "**/{package.sb,workspace.sb,sable.lock}");
  const before = w.calls().length;
  await watcher.fire("change", Uri.file(w.at("sable.lock")));
  await watcher.fire("change", Uri.file(w.at("app", "package.sb")));
  // Both changes are read once.
  await until(() => w.calls().length > before);
  await modules.packages.refresh();
  assert.equal(w.calls().length, before + 2);
});

test("in a workspace of several folders, each folder's sable.path is its own", () => {
  const first = tree({ "src/a.sb": MAIN });
  const second = tree({ "src/b.sb": MAIN });
  const { modules, vscode } = load({
    folders: [first, second],
    settings: { "sable.path": "${workspaceFolder}/tools/sable" },
    folderSettings: { [second]: { "sable.path": "~/other/sable" } },
  });
  const { sable } = modules;

  assert.equal(sable.binary(Uri.file(path.join(first, "src", "a.sb"))), path.join(first, "tools", "sable"));
  assert.equal(sable.binary(path.join(second, "src")), path.join(os.homedir(), "other", "sable"));
  assert.equal(sable.folderOf(path.join(second, "src", "b.sb")).uri.fsPath, second);

  // With nothing to go by: the active editor's folder, else the first.
  assert.equal(sable.folderOf().uri.fsPath, first);
  vscode.window.activeTextEditor = { document: document(path.join(second, "src", "b.sb"), MAIN) };
  assert.equal(sable.folderOf().uri.fsPath, second);
});

test("a file's package is the nearest manifest inside its folder", () => {
  const root = tree({
    "package.sb": PACKAGE,
    "src/main.sb": MAIN,
    "nested/package.sb": 'import Sable.Build\n\nlet manifest = Package { name: "inner/nested", version: "0.1.0" }\n',
    "nested/src/lib.sb": MAIN,
    "ws/workspace.sb": 'import Sable.Build\n\nlet workspace = Workspace { members: ["a"] }\n',
    "ws/loose.sb": MAIN,
  });
  const { modules } = load({ folders: [path.join(root, "nested"), path.join(root, "ws")] });
  const { sable } = modules;

  assert.equal(sable.packageRoot(Uri.file(path.join(root, "nested", "src", "lib.sb"))), path.join(root, "nested"));
  // A workspace root's workspace.sb is no package, and the search stops at the folder.
  assert.equal(sable.packageRoot(Uri.file(path.join(root, "ws", "loose.sb"))), undefined);
  assert.equal(sable.packageName(root), "demo");
  assert.equal(sable.packageName(path.join(root, "nested")), "nested");
  assert.equal(sable.manifestIn(path.join(root, "ws")), undefined);
});

test("tasks are offered for every package of every folder", async () => {
  const first = tree({ "package.sb": PACKAGE, "src/main.sb": MAIN, "target/dev/package.sb": PACKAGE });
  const second = tree({ "tools/gen/package.sb": PACKAGE, "tools/gen/src/main.sb": MAIN });
  const { modules, recorded, vscode } = load({
    folders: [first, second],
    folderSettings: { [second]: { "sable.path": "/second/sable" } },
  });
  modules.tasks.register(context(os.tmpdir()));
  const provider = recorded.taskProviders.get("sable");
  const tasks = await provider.provideTasks();

  const names = tasks.map((t) => `${t.scope.name}:${t.name}`);
  for (const command of ["build", "check", "run", "test", "bench", "fmt", "clean"]) {
    assert.ok(names.includes(`${path.basename(first)}:${command}`), `${command} in the first folder`);
    assert.ok(names.includes(`${path.basename(second)}:${command} (${path.join("tools", "gen")})`), `${command} in the second`);
  }

  assert.equal(tasks.length, 14, "nothing from target/");
  const build = tasks.find((t) => t.scope.uri.fsPath === second && t.definition.command === "build");
  assert.equal(build.execution.process, "/second/sable");
  assert.deepEqual(build.execution.args, ["build"]);
  assert.equal(build.execution.options.cwd, path.join(second, "tools", "gen"));
  // Build lists its diagnostics itself, leaving out the server's (#700); run is matched by $sable.
  assert.deepEqual(build.problemMatchers, []);
  assert.ok(build.execution instanceof vscode.CustomExecution);
  assert.deepEqual(tasks.find((t) => t.definition.command === "run").problemMatchers, ["$sable"]);
  assert.deepEqual(tasks.find((t) => t.definition.command === "fmt").problemMatchers, []);

  // A tasks.json entry is resolved against its own folder.
  const resolved = provider.resolveTask({ definition: { type: "sable", command: "test", args: ["--exact", "x"], cwd: "${workspaceFolder}/tools/gen" }, scope: vscode.workspace.workspaceFolders[1] });
  assert.equal(resolved.execution.options.cwd, path.join(second, "tools", "gen"));
  assert.deepEqual(resolved.execution.args, ["test", "--exact", "x"]);
  assert.equal(resolved.name, "test --exact x");
});

test("Run builds the package a file is in, or the file alone", async () => {
  const root = tree({ "package.sb": PACKAGE, "src/main.sb": MAIN, "scratch/one.sb": MAIN });
  const loose = tree({ "two.sb": MAIN });
  const { modules, recorded } = load({ folders: [root, loose], settings: { "sable.path": process.execPath } });
  await modules.extension.activate(context(os.tmpdir()));

  await recorded.commands.get("sable.run")(Uri.file(path.join(root, "src", "main.sb")));
  const inPackage = recorded.executedTasks.pop();
  assert.equal(inPackage.execution.options.cwd, root);
  assert.deepEqual(inPackage.execution.args, ["run"]);
  assert.equal(inPackage.scope.uri.fsPath, root);

  await recorded.commands.get("sable.check")(Uri.file(path.join(loose, "two.sb")));
  const alone = recorded.executedTasks.pop();
  assert.equal(alone.execution.options.cwd, loose);
  assert.deepEqual(alone.execution.args, ["check", "two.sb"]);
  assert.equal(alone.scope.uri.fsPath, loose);

  await recorded.commands.get("sable.debug")(Uri.file(path.join(root, "src", "main.sb")));
  assert.deepEqual(recorded.started.pop().configuration, { type: "sable", request: "launch", name: "Debug the package", package: root, cwd: root });

  // With no file at all: a warning, and nothing run.
  await recorded.commands.get("sable.build")();
  assert.equal(recorded.executedTasks.length, 0);
  assert.match(recorded.messages.pop().text, /open a \.sb file/);
});

test("Run and Debug lenses sit over main, or over an @main function", async () => {
  const { modules, recorded } = load({ folders: [tree({})] });
  await modules.extension.activate(context(os.tmpdir()));
  const lenses = recorded.codeLensProviders[0].provider;

  const plain = lenses.provideCodeLenses(document("/x/main.sb", MAIN));
  assert.deepEqual(plain.map((l) => [l.range.start.line, l.command.command]), [[2, "sable.run"], [2, "sable.debug"]]);

  const marked = lenses.provideCodeLenses(document("/x/app.sb", "module App\n\n@main\n/// Starts.\nfn start() {\n}\n"));
  assert.deepEqual(marked.map((l) => l.range.start.line), [4, 4]);

  assert.deepEqual(lenses.provideCodeLenses(document("/x/lib.sb", "module Lib\n\nfn helper() {\n}\n")), []);

  // The function a program starts in is the module's, wherever else the words are.
  const line = (text) => lenses.provideCodeLenses(document("/x/a.sb", text)).map((l) => l.range.start.line);
  assert.deepEqual(line("@main fn start() {\n    print(1)\n}"), [0, 0]);
  assert.deepEqual(line("@main fn start() => print(1)\n\nfn helper() {\n}"), [0, 0]);
  assert.deepEqual(line("/*\nfn main() {\n}\n*/"), []);
  assert.deepEqual(line("class A {\n    fn main() {\n    }\n}"), []);
  assert.deepEqual(line("fn main() { }\n\n@main\npublic async fn start() { }"), [3, 3], "an '@main' one wins");
  assert.deepEqual(line("@main\nlet x = 1\nfn helper() { }\nfn `main`() { }"), [3, 3]);
  assert.deepEqual(line("@mainly fn a() { }\nfn mainly() { }\n// fn main() { }"), []);
  const strings = 'let a = """\n    { say """ twice \\(f("}", "{"))\n    fn main() { }\n    """\nlet b = #"{ "\\"#\nlet c = \'{\'\nlet d = "{ \\("\\("{")")"\nlet e = #"""#\nlet f = "\\\\"\n/* { /* { */ */ fn main() { }\n';
  assert.deepEqual(line(strings), [9, 9], "past strings, characters and comments");
  assert.deepEqual(line('let a = "{ never closed\nlet b = "\\(never(\nlet c = #"{ nor this\nfn main() { }\n'), [3, 3]);
});

test("the code lens follows its setting", async () => {
  const { modules, recorded } = load({ folders: [tree({})], settings: { "sable.codeLens.enable": false } });
  await modules.extension.activate(context(os.tmpdir()));
  assert.deepEqual(recorded.codeLensProviders[0].provider.provideCodeLenses(document("/x/main.sb", MAIN)), []);
});

test("each coded sable diagnostic gets an Explain quick fix, once", async () => {
  const { modules, recorded } = load({ folders: [tree({})] });
  await modules.extension.activate(context(os.tmpdir()));
  const provider = recorded.codeActionProviders[0].provider;
  const actions = provider.provideCodeActions(undefined, undefined, {
    diagnostics: [
      { source: "sable", code: "S3004" },
      { source: "sable", code: { value: "S3300", target: undefined } },
      { source: "sable", code: "S3004" },
      { source: "other", code: "S1234" },
      { source: "sable", code: "E42" },
    ],
  });
  assert.deepEqual(actions.map((a) => a.title), ["Explain S3004", "Explain S3300"]);
  assert.deepEqual(actions[0].command.arguments, ["S3004"]);
});

test("debug configurations: the first one, and F5 without a launch.json", async () => {
  const root = tree({ "package.sb": PACKAGE, "src/main.sb": MAIN });
  const loose = tree({ "one.sb": MAIN });
  const { modules, recorded, vscode } = load({ folders: [root, loose], settings: { "sable.path": process.execPath } });
  modules.debug.register(context(os.tmpdir()));
  const [resolver, initial] = recorded.debugProviders.map((p) => p.provider);

  assert.equal(initial.provideDebugConfigurations(vscode.workspace.workspaceFolders[0])[0].name, "Debug the package");
  assert.equal(initial.provideDebugConfigurations(vscode.workspace.workspaceFolders[1])[0].program, "${file}");

  // No editor on a Sable file: nothing to debug.
  assert.equal(await resolver.resolveDebugConfiguration(undefined, {}), undefined);
  vscode.window.activeTextEditor = { document: document(path.join(loose, "one.sb"), MAIN) };
  assert.deepEqual(await resolver.resolveDebugConfiguration(undefined, {}), { type: "sable", request: "launch", name: "Debug this file", program: path.join(loose, "one.sb") });
  vscode.window.activeTextEditor = { document: document(path.join(root, "src", "main.sb"), MAIN) };
  assert.equal((await resolver.resolveDebugConfiguration(undefined, {})).package, root);

  // A configuration that says what it wants is left as it is.
  const given = { type: "sable", request: "launch", name: "mine", program: "/bin/true" };
  assert.equal(await resolver.resolveDebugConfiguration(undefined, given), given);
});

test("debugging without an lldb adapter says which to install", async () => {
  const { modules, recorded } = load({ folders: [tree({})] });
  modules.debug.register(context(os.tmpdir()));
  const resolver = recorded.debugProviders[0].provider;
  const result = await resolver.resolveDebugConfigurationWithSubstitutedVariables(undefined, { type: "sable", request: "launch", name: "x", program: "/bin/true" });
  assert.equal(result, undefined);
  assert.match(recorded.messages[0].text, /lldb debug adapter/);
  assert.deepEqual(recorded.messages[0].choices, ["Find LLDB DAP", "Find CodeLLDB"]);
});

test("a built program becomes lldb-dap's configuration, with the formatters", { skip: !posix && "needs a shell script for sable" }, async () => {
  const storage = tree({});
  const sablePath = fakeSable(storage);
  const { modules, recorded } = load({ folders: [storage], settings: { "sable.path": sablePath }, extensions: ["llvm-vs-code-extensions.lldb-dap", "vadimcn.vscode-lldb"] });
  modules.debug.register(context(storage));
  const resolver = recorded.debugProviders[0].provider;
  const result = await resolver.resolveDebugConfigurationWithSubstitutedVariables(undefined, {
    type: "sable", request: "launch", name: "x", program: "/bin/true", args: ["a"], initCommands: ["mine"],
  });
  assert.equal(result.type, "lldb-dap", "LLVM's adapter is preferred");
  assert.equal(result.program, "/bin/true");
  assert.deepEqual(result.args, ["a"]);
  assert.equal(result.initCommands[0], "settings set target.load-script-from-symbol-file false");
  assert.match(result.initCommands[1], /^command script import ".*sable_lldb\.py"$/);
  assert.equal(result.initCommands[2], "mine");
});

test("a breakpoint's condition in a Sable session is marked as Sable's", () => {
  const { modules, recorded } = load({ folders: [tree({})] });
  modules.debug.register(context(os.tmpdir()));
  const initCommands = ["settings set target.load-script-from-symbol-file false", 'command script import "/tmp/sable_lldb.py"'];
  const sent = (type, command, conditions) => {
    const message = { type: "request", command, arguments: { breakpoints: conditions.map((condition) => ({ line: 1, condition })) } };
    recorded.debugTrackers.get(type).createDebugAdapterTracker({ configuration: { type, initCommands } }).onWillReceiveMessage(message);
    return message.arguments.breakpoints.map((b) => b.condition);
  };
  assert.deepEqual(sent("lldb-dap", "setBreakpoints", ["a == b", undefined, "", "1 // sable: a", "a\n  && b"]), ["1 // sable: a == b", undefined, "", "1 // sable: a", "1 // sable: a && b"]);
  assert.deepEqual(sent("lldb-dap", "setFunctionBreakpoints", ["n > 2"]), ["1 // sable: n > 2"]);
  assert.deepEqual(sent("lldb", "setBreakpoints", ["a == b", "/py $a"]), ["/nat 1 // sable: a == b", "/py $a"]);
  assert.deepEqual(sent("lldb-dap", "evaluate", ["a == b"]), ["a == b"]);

  // Another program's session, or one without the plugin, to which the mark would be a condition that always holds.
  assert.equal(recorded.debugTrackers.get("lldb-dap").createDebugAdapterTracker({ configuration: { type: "lldb-dap", initCommands: [] } }), undefined);
  assert.equal(recorded.debugTrackers.get("lldb").createDebugAdapterTracker({ configuration: { type: "lldb" } }), undefined);
});

test("a package without a manifest cannot be debugged, and says so", async () => {
  const empty = tree({});
  const { modules, recorded } = load({ folders: [empty], extensions: ["vadimcn.vscode-lldb"] });
  modules.debug.register(context(empty));
  const result = await recorded.debugProviders[0].provider.resolveDebugConfigurationWithSubstitutedVariables(
    { uri: Uri.file(empty), name: "e", index: 0 }, { type: "sable", request: "launch", name: "x" });
  assert.equal(result, undefined);
  assert.match(recorded.messages[0].text, /no package to debug/);
});

test("the Test Explorer lists a package's tests and reports a run", { skip: !posix && "needs a shell script for sable" }, async () => {
  const root = tree({ "package.sb": PACKAGE, "src/main.sb": MAIN });
  const sablePath = fakeSable(root);
  const { modules, recorded } = load({ folders: [root], settings: { "sable.path": sablePath } });
  modules.testing.register(context(root));
  const controller = recorded.controllers[0];

  await controller.resolveHandler(undefined);
  const packages = [];
  controller.items.forEach((item) => packages.push(item));
  assert.deepEqual(packages.map((p) => p.label), ["demo"]);
  const suites = [];
  packages[0].children.forEach((item) => suites.push(item));
  assert.deepEqual(suites.map((s) => s.label), ["Demo", "Demo.Orders"]);
  const tests = [];
  suites.forEach((suite) => suite.children.forEach((item) => tests.push(item)));
  assert.deepEqual(tests.map((t) => [t.label, t.description, t.range.start.line, t.uri.fsPath]), [
    ["adds", undefined, 2, path.join(root, "src", "main.sb")],
    ["fails", undefined, 6, path.join(root, "src", "main.sb")],
    ["places", "skipped: no database", 8, path.join(root, "src", "main.sb")],
  ]);
  assert.deepEqual(tests[0].tags.map((t) => t.id), ["fast"]);

  const profile = controller.profiles.find((p) => p.isDefault);
  await profile.handler({ include: undefined, exclude: [] }, cancellation().token);
  const run = controller.runs[0];
  assert.ok(run.ended);
  const outcome = (id) => run.events.filter((e) => e.id === `${root}::${id}` && !["enqueued", "started"].includes(e.event)).map((e) => e.event);
  assert.deepEqual(outcome("Demo.adds"), ["passed"]);
  assert.deepEqual(outcome("Demo.fails"), ["failed"]);
  assert.deepEqual(outcome("Demo.Orders.places"), ["skipped"]);

  const passed = run.events.find((e) => e.event === "passed");
  assert.equal(passed.rest[0], 1.5);
  const failed = run.events.find((e) => e.event === "failed");
  const [message, duration] = failed.rest;
  assert.equal(duration, 0.002);
  assert.equal(message.expectedOutput, "4");
  assert.equal(message.actualOutput, "3");
  assert.match(message.message, /expectation failed/);
  // Where the expectation is, not where the test is.
  assert.equal(message.location.range.start.line, 7);
  assert.match(run.output, /test result: FAILED/);
  assert.match(run.output, /Demo\.adds \.\.\. passed, on try 2\r\ntwo lines\r\nof it\r\nattached \/t\/log\.txt/);
  assert.match(run.output, /Demo\.Orders\.places \.\.\. skipped: no database/);
});

test("a test's cases are items under it, run and debugged one by one", { skip: !posix && "needs a shell script for sable" }, async () => {
  const root = tree({ "package.sb": PACKAGE, "src/main.sb": MAIN });
  const script = path.join(root, "cases-sable");
  fs.writeFileSync(script, `#!/bin/sh
if [ "$2" = "--list" ]; then
  printf '%s\\n' '{"type":"test","name":"Demo.adds","file":"src/main.sb","line":3,"suite":"Demo","tags":[]}'
  printf '%s\\n' '{"type":"test","name":"Demo.S.parses(\\"a.b (c)\\", 1.5)","file":"src/main.sb","line":7,"function":"Demo.S.parses","suite":"Demo.S","tags":[]}'
  printf '%s\\n' '{"type":"test","name":"Demo.S.parses(\\"\\", 0)","file":"src/main.sb","line":7,"function":"Demo.S.parses","suite":"Demo.S","tags":[]}'
  printf '%s\\n' '{"type":"test","name":"Demo.S.parses(\\"c\\", 2)","file":"src/main.sb","line":7,"function":"Demo.S.parses","suite":"Demo.S","tags":[]}'
  printf '%s\\n' '{"type":"test","name":"Demo.S.adds 1.5 (fast)","file":"src/main.sb","line":9,"suite":"Demo.S","tags":[]}'
  exit 0
fi
printf '%s\\n' "$@" > '${root}/arguments'
printf '%s\\n' '{"type":"testFinished","name":"Demo.S.parses(\\"a.b (c)\\", 1.5)","outcome":"failed","milliseconds":0.002,"message":"    expectation failed: x == 1 (src/main.sb:8)"}'
printf '%s\\n' '{"type":"testFinished","name":"Demo.S.parses(\\"\\", 0)","outcome":"passed","milliseconds":1}'
printf '%s\\n' '{"type":"testFinished","name":"Demo.S.parses(\\"c\\", 2)","outcome":"unfinished","milliseconds":1,"message":"the run was stopped"}'
exit 1
`, { mode: 0o755 });
  const { modules, recorded } = load({ folders: [root], settings: { "sable.path": script } });
  modules.testing.register(context(root));
  const controller = recorded.controllers[0];
  await controller.resolveHandler(undefined);

  const list = (item) => {
    const all = [];
    item.children.forEach((child) => all.push(child));
    return all;
  };
  const packages = [];
  controller.items.forEach((item) => packages.push(item));
  const [demo, s] = list(packages[0]);
  const [adds] = list(demo);
  const [parses, fast] = list(s);
  assert.deepEqual([adds.label, parses.label, s.label], ["adds", "parses", "Demo.S"]);
  assert.deepEqual([fast.label, list(fast).length], ["adds 1.5 (fast)", 0]);
  assert.deepEqual(list(parses).map((t) => t.label), ['("a.b (c)", 1.5)', '("", 0)', '("c", 2)']);

  const profile = controller.profiles.find((p) => p.isDefault);
  const token = cancellation().token;
  await profile.handler({ include: [parses], exclude: [] }, token);
  assert.deepEqual(fs.readFileSync(path.join(root, "arguments"), "utf8").trim().split("\n"), ["test", 'Demo.S.parses("a.b (c)", 1.5)', 'Demo.S.parses("", 0)', 'Demo.S.parses("c", 2)', "--exact", "--json"]);
  const run = controller.runs[0];
  const outcome = (id) => run.events.filter((e) => e.id === `${root}::${id}` && !["enqueued", "started"].includes(e.event)).map((e) => e.event);
  assert.deepEqual(outcome('Demo.S.parses("a.b (c)", 1.5)'), ["failed"]);
  assert.deepEqual(outcome('Demo.S.parses("", 0)'), ["passed"]);
  assert.deepEqual(outcome('Demo.S.parses("c", 2)'), ["errored"]);
  assert.match(run.events.find((e) => e.event === "failed").rest[0].message, /expectation failed: x == 1/);
});

test("the Test Explorer debugs a test in a harness built with debug information", { skip: !posix && "needs a shell script for sable" }, async () => {
  const root = tree({ "package.sb": PACKAGE, "src/main.sb": MAIN });
  const sablePath = fakeSable(root);
  const { modules, recorded } = load({ folders: [root], settings: { "sable.path": sablePath } });
  modules.testing.register(context(root));
  const controller = recorded.controllers[0];
  await controller.resolveHandler(undefined);

  const debug = controller.profiles.find((p) => p.kind === 2);
  assert.ok(debug, "a Debug profile");
  const packageItem = [];
  controller.items.forEach((item) => packageItem.push(item));
  const tests = [];
  packageItem[0].children.forEach((suite) => suite.children.forEach((item) => tests.push(item)));
  const fails = tests.find((t) => t.label === "fails");
  await debug.handler({ include: [fails], exclude: [] }, cancellation().token);

  assert.equal(recorded.started.length, 1);
  const { configuration } = recorded.started[0];
  assert.equal(configuration.type, "sable");
  assert.deepEqual(configuration.args, ["--run-test", "Demo.fails"]);
  assert.equal(configuration.cwd, root);
  assert.equal(path.basename(configuration.program), "harness");
  const run = controller.runs[0];
  assert.ok(run.ended);
  assert.deepEqual(run.events.map((e) => e.event), ["started", "skipped"]);
});

test("an LCOV report's lines and branches are read per file", () => {
  const { modules } = load();
  const records = modules.coverage.parseLcov([
    "TN:",
    "SF:/p/src/a.sb",
    "DA:1,3",
    "DA:2,0",
    "LF:2",
    "LH:1",
    "BRDA:1,0,0,3",
    "BRDA:1,0,1,0",
    "BRDA:1,1,0,-",
    "BRDA:1,1,1,-",
    "BRF:4",
    "BRH:1",
    "end_of_record",
    "SF:src/b.sb",
    "DA:5,1",
    "end_of_record",
    "",
  ].join("\r\n"));
  assert.deepEqual(records.map((r) => [r.file, [...r.lines]]), [["/p/src/a.sb", [[1, 3], [2, 0]]], ["src/b.sb", [[5, 1]]]]);
  assert.deepEqual(records[0].branches, [
    { line: 1, block: 0, branch: 0, taken: 3 },
    { line: 1, block: 0, branch: 1, taken: 0 },
    { line: 1, block: 1, branch: 0, taken: undefined },
    { line: 1, block: 1, branch: 1, taken: undefined },
  ]);
  assert.deepEqual(records[1].branches, []);
});

test("an LCOV record becomes a file's coverage: counts, lines, and each line's branches", () => {
  const { modules } = load();
  const [record] = modules.coverage.parseLcov("SF:src/a.sb\nDA:1,3\nDA:2,0\nDA:4,1\nBRDA:1,0,0,3\nBRDA:1,0,1,0\nBRDA:1,1,0,-\nBRDA:1,1,1,-\nBRDA:4,0,0,1\nBRDA:4,0,1,0\nend_of_record\n");
  const root = path.resolve("/work/pkg");
  const { coverage, details } = modules.coverage.toFileCoverage(record, root);

  // A relative path is the run's directory's.
  assert.equal(coverage.uri.fsPath, path.join(root, "src", "a.sb"));
  assert.deepEqual([coverage.statementCoverage.covered, coverage.statementCoverage.total], [2, 3]);
  assert.deepEqual([coverage.branchCoverage.covered, coverage.branchCoverage.total], [2, 6]);

  assert.deepEqual(details.map((s) => [s.location.line, s.location.character, s.executed, s.branches.length]), [[0, 0, 3, 4], [1, 0, 0, 0], [3, 0, 1, 2]]);
  // A decision never reached ('-') happened no times; two on a line are told apart.
  assert.deepEqual(details[0].branches.map((b) => [b.executed, b.label, b.location.line]), [
    [3, "decision 1, outcome 1", 0],
    [0, "decision 1, outcome 2", 0],
    [0, "decision 2, outcome 1", 0],
    [0, "decision 2, outcome 2", 0],
  ]);
  assert.deepEqual(details[2].branches.map((b) => [b.executed, b.label]), [[1, "outcome 1"], [0, "outcome 2"]]);

  // A file with no decisions has no branch count, rather than none of none.
  const [plain] = modules.coverage.parseLcov("SF:/x.sb\nDA:1,1\nend_of_record\n");
  const plainCoverage = modules.coverage.toFileCoverage(plain, root).coverage;
  assert.equal(plainCoverage.uri.fsPath, path.resolve("/x.sb"));
  assert.equal(plainCoverage.branchCoverage, undefined);
});

test("the report is the one the run's summary names, and none without a summary", () => {
  const { modules } = load();
  const root = path.resolve("/work/pkg");
  assert.equal(
    modules.coverage.lcovPath(root, "test result: ok.\n\ncoverage: 50% of lines (1 of 2), 100% of branches (2 of 2); target/coverage/lcov.info\n  a.sb: 50%\n"),
    path.join(root, "target", "coverage", "lcov.info"));
  assert.equal(modules.coverage.lcovPath(root, "error[S2002]: no symbol named 'x'\n"), undefined);
});

test("the Coverage profile runs the selected tests with --coverage and reports each file", { skip: !posix && "needs a shell script for sable" }, async () => {
  const root = tree({ "package.sb": PACKAGE, "src/main.sb": MAIN });
  const sablePath = fakeSable(root);
  const { modules, recorded } = load({ folders: [root], settings: { "sable.path": sablePath } });
  modules.testing.register(context(root));
  const controller = recorded.controllers[0];
  await controller.resolveHandler(undefined);

  const profile = controller.profiles.find((p) => p.kind === 3);
  assert.ok(profile, "a Coverage profile");
  assert.deepEqual(controller.profiles.map((p) => p.label), ["Run", "Debug", "Coverage"]);
  const packageItem = [];
  controller.items.forEach((item) => packageItem.push(item));
  const tests = [];
  packageItem[0].children.forEach((suite) => suite.children.forEach((item) => tests.push(item)));
  await profile.handler({ include: [tests.find((t) => t.label === "adds")], exclude: [] }, cancellation().token);

  const run = controller.runs[0];
  assert.ok(run.ended);
  assert.deepEqual(run.events.filter((e) => !["enqueued", "started"].includes(e.event)).map((e) => e.event), ["passed"]);
  assert.equal(run.coverage.length, 1);
  const [file] = run.coverage;
  assert.equal(file.uri.fsPath, path.join(root, "src", "main.sb"));
  assert.deepEqual([file.statementCoverage.covered, file.statementCoverage.total, file.branchCoverage.covered, file.branchCoverage.total], [2, 3, 1, 2]);

  const details = await profile.loadDetailedCoverage(run, file, { isCancellationRequested: false });
  assert.deepEqual(details.map((s) => [s.location.line, s.executed]), [[2, 2], [3, 2], [6, 0]]);
  assert.deepEqual(details[0].branches.map((b) => b.executed), [2, 0]);
});

test("without VS Code's coverage API there is no Coverage profile", { skip: !posix && "needs a shell script for sable" }, async () => {
  const root = tree({ "package.sb": PACKAGE, "src/main.sb": MAIN });
  const { modules, recorded, vscode } = load({ folders: [root], settings: { "sable.path": fakeSable(root) } });
  delete vscode.FileCoverage;
  modules.testing.register(context(root));
  assert.deepEqual(recorded.controllers[0].profiles.map((p) => p.label), ["Run", "Debug"]);
});

test("every snippet and grammar the manifest names exists", () => {
  for (const file of [
    ...manifest.contributes.grammars.map((g) => g.path),
    ...manifest.contributes.snippets.map((s) => s.path),
    ...manifest.contributes.languages.map((l) => l.configuration),
    manifest.main,
  ]) {
    assert.ok(fs.existsSync(path.join(__dirname, "..", file)), `${file} exists`);
  }
});

/** Runs with SABLE_HOME as given. */
function withHome(home, body) {
  const before = process.env.SABLE_HOME;
  process.env.SABLE_HOME = home;
  try {
    body();
  } finally {
    if (before === undefined) {
      delete process.env.SABLE_HOME;
    } else {
      process.env.SABLE_HOME = before;
    }
  }
}

test("the sable is the installed toolchain's, never a build of the workspace's", () => {
  const name = posix ? "sable" : "sable.exe";
  const workspace = tree({ [`compiler/target/release/${name}`]: "", [`compiler/target/dev/${name}`]: "" });
  const { modules } = load({ folders: [workspace] });

  const home = tree(posix ? { "bin/sable": "" } : { "default-toolchain": "0.9.0\r\n", "bin/sable.cmd": "", "toolchains/0.8.0/sable.exe": "", "toolchains/0.9.0/sable.exe": "" });
  withHome(home, () => {
    assert.equal(modules.sable.binary(), posix ? path.join(home, "bin", "sable") : path.join(home, "toolchains", "0.9.0", "sable.exe"));
  });

  // None installed there: the one on the PATH.
  withHome(tree({}), () => assert.equal(modules.sable.binary(), "sable"));

  // 'sable.path' still chooses another.
  const chosen = load({ folders: [workspace], settings: { "sable.path": "${workspaceFolder}/compiler/target/release/sable" } });
  withHome(home, () => {
    assert.equal(chosen.modules.sable.binary(), path.join(workspace, "compiler", "target", "release", "sable"));
  });
});

/** A cancellation token, and `cancel()` for it. */
function cancellation() {
  const listeners = new Set();
  const token = {
    isCancellationRequested: false,
    onCancellationRequested: (listener) => {
      listeners.add(listener);
      return { dispose: () => listeners.delete(listener) };
    },
  };
  return {
    token,
    listeners,
    cancel() {
      token.isCancellationRequested = true;
      [...listeners].forEach((listener) => listener());
    },
  };
}

/**
 * Has node answer for `sable` in a directory, on every system: `sable.path`
 * is node, and `sable test ...` runs the script `test` there. Each script
 * has `args`, what follows the command, `print(object)` for a line of JSON,
 * and records its call for `calls()`.
 * @param {string} directory
 * @param {Record<string, string>} commands
 */
function answering(directory, commands) {
  const log = path.join(scratch("sable-calls-"), "calls.log");
  for (const [command, body] of Object.entries(commands)) {
    fs.writeFileSync(path.join(directory, command), `"use strict";
const fs = require("fs");
const path = require("path");
const args = process.argv.slice(2);
const print = (object) => fs.writeSync(1, JSON.stringify(object) + "\\n");
fs.appendFileSync(${JSON.stringify(log)}, JSON.stringify([${JSON.stringify(command)}, ...args]) + "\\n");
${body}
`);
  }

  return () => (fs.existsSync(log) ? fs.readFileSync(log, "utf8").trim().split("\n").map((line) => JSON.parse(line)) : []);
}

/** Every test under a controller's items, by its name. */
function testsOf(controller) {
  const found = new Map();
  const walk = (item) => {
    if (item.children.size === 0 && item.id.includes("::")) {
      found.set(item.id.slice(item.id.indexOf("::") + 2), item);
    }

    item.children.forEach(walk);
  };
  controller.items.forEach(walk);
  return found;
}

test("in a member of a workspace, tests, coverage and a task's diagnostics are on the files they are of", async () => {
  const WORKSPACE = "let workspace = Workspace { members: [\"crates/*\"] }\n";
  const root = tree({
    "workspace.sb": WORKSPACE,
    "crates/lib/package.sb": PACKAGE,
    "crates/lib/src/lib.sb": "module Lib\n",
    "crates/lib/tests/lib.sb": "module LibTests\n",
    // Below a workspace that does not list it: a package of its own.
    "alone/package.sb": PACKAGE,
    "alone/tests/alone.sb": "module AloneTests\n",
  });
  const lib = path.join(root, "crates", "lib");
  const alone = path.join(root, "alone");
  const treeOf = (at) => `print({ root: ${JSON.stringify(at)}, members: [] });`;
  answering(lib, {
    tree: treeOf(root),
    test: `if (args.includes("--list")) {
  print({ type: "test", name: "LibTests.two", file: "crates/lib/tests/lib.sb", line: 8, suite: "LibTests", tags: [] });
} else {
  print({ type: "testFinished", name: "LibTests.two", outcome: "passed", milliseconds: 1 });
  fs.mkdirSync("../../target/coverage", { recursive: true });
  fs.writeFileSync("../../target/coverage/lcov.info", "SF:crates/lib/src/lib.sb\\nDA:3,1\\nend_of_record\\n");
  console.log("coverage: 100% of lines (1 of 1), 100% of branches (0 of 0); ../../target/coverage/lcov.info");
}`,
    check: 'console.log("error[S3004]: wrong\\n --> crates/lib/src/lib.sb:3:5\\n"); process.exitCode = 1;',
  });
  answering(alone, {
    tree: treeOf(alone),
    test: 'print({ type: "test", name: "AloneTests.one", file: "tests/alone.sb", line: 2, suite: "AloneTests", tags: [] });',
  });
  const { modules, recorded } = load({ folders: [root], settings: { "sable.path": process.execPath } });
  modules.testing.register(context(root));
  modules.build.register(context(root));
  const [controller] = recorded.controllers;
  await controller.resolveHandler(undefined);
  const tests = testsOf(controller);
  assert.equal(tests.get("LibTests.two").uri.fsPath, path.join(lib, "tests", "lib.sb"));
  assert.equal(tests.get("AloneTests.one").uri.fsPath, path.join(alone, "tests", "alone.sb"));

  const profile = controller.profiles.find((p) => p.kind === 3);
  await profile.handler({ include: [tests.get("LibTests.two")], exclude: [] }, cancellation().token);
  assert.deepEqual(controller.runs[0].coverage.map((c) => c.uri.fsPath), [path.join(lib, "src", "lib.sb")]);

  const listed = recorded.diagnostics.get("sable build");
  const run = async (args, cwd) => {
    const terminal = await modules.build.execution(process.execPath, args, cwd).callback();
    await new Promise((resolve) => {
      terminal.onDidClose(resolve);
      terminal.open();
    });
  };
  await run(["check"], lib);
  assert.deepEqual([...listed.keys()], [path.join(lib, "src", "lib.sb")]);

  // A file checked on its own is named from where sable runs.
  fs.writeFileSync(path.join(lib, "check"), 'console.log("error[S3004]: wrong\\n --> loose.sb:1:1\\n");');
  await run(["check", "loose.sb"], lib);
  assert.deepEqual([...listed.keys()], [path.join(lib, "loose.sb")]);
});

test("the program debugged is the one the build says it made", async () => {
  const root = tree({ "workspace.sb": "", "app/package.sb": PACKAGE, "alone/package.sb": PACKAGE, "target/dev/renamed": "", "target/dev/tool": "", "alone/target/release/demo": "" });
  const [app, alone] = [path.join(root, "app"), path.join(root, "alone")];
  const made = (name, file) => `if (!args.includes("--bin") || args.includes(${JSON.stringify(name)})) {
  print({ type: "artifact", kind: "executable", package: "demo", name: ${JSON.stringify(name)}, path: ${JSON.stringify(file)}, profile: "dev" });
}
`;
  const compiling = 'print({ type: "progress", what: "build" }); print({ type: "message", text: "   Compiling demo" });\n';
  const calls = answering(app, { build: compiling + made("renamed", path.join(root, "target", "dev", "renamed")) });
  const callsAlone = answering(alone, { build: compiling + made("demo", path.join(alone, "target", "release", "demo")) });
  /** @type {any} */
  const world = { folders: [root], settings: { "sable.path": process.execPath }, extensions: ["llvm-vs-code-extensions.lldb-dap"] };
  const { modules, recorded } = load(world);
  modules.debug.register(context(scratch("sable-debug-")));
  const resolver = recorded.debugProviders[0].provider;
  const resolve = (configuration) => resolver.resolveDebugConfigurationWithSubstitutedVariables(undefined, { type: "sable", request: "launch", name: "x", ...configuration });

  // A member's program is in the workspace's target/, and named as its target is.
  const member = await resolve({ package: app });
  assert.equal(member.program, path.join(root, "target", "dev", "renamed"));
  assert.equal(member.cwd, app);
  assert.deepEqual(calls(), [["build", "--message-format", "json"]]);
  assert.match(modules.sable.logged(), /^ {3}Compiling demo$/m);
  assert.doesNotMatch(modules.sable.logged(), /progress/);

  // Another profile.
  assert.equal((await resolve({ package: alone, buildArgs: ["--release"] })).program, path.join(alone, "target", "release", "demo"));
  assert.deepEqual(callsAlone(), [["build", "--release", "--message-format", "json"]]);

  // Several: which one is asked, unless 'bin' says it; none chosen, none started.
  answering(app, { build: made("renamed", path.join(root, "target", "dev", "renamed")) + made("tool", path.join(root, "target", "dev", "tool")) });
  const offered = [];
  world.pick = (items) => (offered.push(items.map((i) => i.label)), items[1]);
  assert.equal((await resolve({ package: app })).program, path.join(root, "target", "dev", "tool"));
  assert.deepEqual(offered, [["renamed", "tool"]]);
  assert.equal((await resolve({ package: app, bin: "renamed" })).program, path.join(root, "target", "dev", "renamed"));
  assert.equal(offered.length, 1);
  world.pick = () => undefined;
  assert.equal(await resolve({ package: app }), undefined);
  assert.equal(recorded.messages.length, 0);

  // Nothing built to debug, or a program that is not there: an error, not a session.
  assert.equal(await resolve({ package: app, bin: "other" }), undefined);
  assert.match(recorded.messages.pop().text, /made no program 'other' to debug/);
  fs.rmSync(path.join(root, "target", "dev", "renamed"));
  assert.equal(await resolve({ package: app, bin: "renamed" }), undefined);
  assert.match(recorded.messages.pop().text, /which is not there/);
});

test("Run and Debug on the entry file of one of several programs run that one, and on another file ask", async () => {
  const root = tree({ "package.sb": PACKAGE, "src/main.sb": MAIN, "src/bin/tool.sb": MAIN, "src/more.sb": "module Demo\n" });
  const at = (...parts) => path.join(root, "src", ...parts);
  const targets = [{ kind: "binary", name: "demo", path: at("main.sb") }, { kind: "binary", name: "tool", path: at("bin", "tool.sb") }];
  answering(root, { tree: `print(${JSON.stringify({ root, members: [{ name: "demo", directory: root, targets }] })});` });
  /** @type {any} */
  const world = { folders: [root], settings: { "sable.path": process.execPath } };
  const { modules, recorded, vscode } = load(world);
  await modules.extension.activate(context(scratch("sable-run-")));
  const [resolver] = recorded.debugProviders.map((p) => p.provider);
  const ran = async (file) => {
    await recorded.commands.get("sable.run")(Uri.file(file));
    await recorded.commands.get("sable.debug")(Uri.file(file));
    vscode.window.activeTextEditor = { document: document(file, MAIN) };
    const pressed = await resolver.resolveDebugConfiguration(undefined, {});
    return [recorded.executedTasks.pop()?.execution.args, recorded.started.pop()?.configuration.bin, pressed?.bin];
  };
  assert.deepEqual(await ran(at("bin", "tool.sb")), [["run", "--bin", "tool"], "tool", "tool"]);
  assert.deepEqual(await ran(at("main.sb")), [["run", "--bin", "demo"], "demo", "demo"]);

  let asked = 0;
  world.pick = (items) => (asked++, items.find((i) => i.label === "tool"));
  assert.deepEqual(await ran(at("more.sb")), [["run", "--bin", "tool"], "tool", "tool"]);
  assert.equal(asked, 3);
  world.pick = () => undefined;
  assert.deepEqual(await ran(at("more.sb")), [undefined, undefined, undefined]);

  // The other tasks are the whole package's.
  await recorded.commands.get("sable.build")(Uri.file(at("bin", "tool.sb")));
  assert.deepEqual(recorded.executedTasks.pop().execution.args, ["build"]);
});

/** A package whose `sable` lists the tests named, and builds a harness of them. */
function debuggable(directory, names) {
  return answering(directory, {
    test: `if (args.includes("--list")) {
  for (const name of ${JSON.stringify(names)}) {
    print({ type: "test", name, file: "tests/a.sb", line: 1, suite: "T", tags: [] });
  }
} else {
  fs.writeFileSync(args[args.indexOf("--output") + 1], "");
}`,
  });
}

test("debugging the tests of several packages passes one without tests by", async () => {
  const root = tree({ "a/package.sb": PACKAGE, "b/package.sb": PACKAGE });
  debuggable(path.join(root, "a"), []);
  debuggable(path.join(root, "b"), ["T.one", "T.two"]);
  /** Whether the harness is there as each session begins. */
  const there = [];
  /** @type {any} */
  const world = { folders: [root], settings: { "sable.path": process.execPath } };
  const { modules, recorded, vscode } = load(world);
  world.debugging = (session, start) => {
    there.push(fs.existsSync(session.configuration.program));
    start();
    setImmediate(() => vscode.debug.stopDebugging(session));
    return true;
  };
  modules.testing.register(context(root));
  const [controller] = recorded.controllers;
  await controller.resolveHandler(undefined);
  await controller.profiles.find((p) => p.kind === 2).handler({ include: undefined, exclude: [] }, cancellation().token);
  assert.deepEqual(recorded.started.map((s) => s.configuration.args[1]), ["T.one", "T.two"]);
  assert.ok(controller.runs[0].ended);

  // It is gone with its directory once the last session has ended.
  assert.deepEqual(there, [true, true]);
  assert.equal(fs.existsSync(path.dirname(recorded.started[0].configuration.program)), false);
});

test("Stop ends the debug session of a test, and the run", async () => {
  const root = tree({ "package.sb": PACKAGE });
  debuggable(root, ["T.hangs", "T.next"]);
  /** @type {any} */
  const world = { folders: [root], settings: { "sable.path": process.execPath } };
  const { modules, recorded } = load(world);
  modules.testing.register(context(root));
  const [controller] = recorded.controllers;
  await controller.resolveHandler(undefined);
  const debug = async (stop) => {
    await controller.profiles.find((p) => p.kind === 2).handler({ include: undefined, exclude: [] }, stop.token);
    const run = controller.runs.pop();
    assert.ok(run.ended);
    assert.equal(recorded.debugListeners() + stop.listeners.size, 0, "nothing listens on");
    return run.events.map((e) => `${e.event} ${e.id.slice(root.length + 2)}`);
  };

  // While it runs.
  let stop = cancellation();
  world.debugging = (_session, start) => {
    start();
    setImmediate(stop.cancel);
    return true;
  };
  assert.deepEqual(await debug(stop), ["started T.hangs", "skipped T.hangs"]);
  assert.deepEqual(recorded.stopped.map((s) => s.configuration.args[1]), ["T.hangs"]);

  // Before the session is there: stopped as it starts.
  stop = cancellation();
  world.debugging = (_session, start) => {
    stop.cancel();
    setImmediate(start);
    return true;
  };
  assert.deepEqual(await debug(stop), ["started T.hangs", "skipped T.hangs"]);
  assert.equal(recorded.stopped.length, 2);

  // A debugger that does not start: an error, and the next test's turn.
  world.debugging = () => false;
  assert.deepEqual(await debug(cancellation()), ["started T.hangs", "errored T.hangs", "started T.next", "errored T.next"]);
  assert.equal(recorded.stopped.length, 2);
});

test("a build stopped before the tests are debugged leaves them skipped, not failed", async () => {
  const root = tree({ "package.sb": PACKAGE });
  const calls = debuggable(root, ["T.one", "T.two"]);
  const { modules, recorded } = load({ folders: [root], settings: { "sable.path": process.execPath }, extensions: ["llvm-vs-code-extensions.lldb-dap"] });
  modules.testing.register(context(root));
  modules.debug.register(context(scratch("sable-stop-")));
  const [controller] = recorded.controllers;
  await controller.resolveHandler(undefined);

  // A build that does not end by itself.
  const hang = "setInterval(() => {}, 1000);";
  fs.appendFileSync(path.join(root, "test"), hang);
  const stop = cancellation();
  const ended = controller.profiles.find((p) => p.kind === 2).handler({ include: undefined, exclude: [] }, stop.token);
  await until(() => calls().some((c) => c.includes("--output")));
  stop.cancel();
  await ended;
  assert.deepEqual(controller.runs[0].events.map((e) => e.event), ["skipped", "skipped"]);
  assert.equal(recorded.started.length, 0);

  // The debugger's own build, too.
  const builds = answering(root, { build: hang });
  const other = cancellation();
  const resolved = recorded.debugProviders[0].provider.resolveDebugConfigurationWithSubstitutedVariables(undefined, { type: "sable", request: "launch", name: "x", package: root }, other.token);
  await until(() => builds().length > 0);
  other.cancel();
  assert.equal(await resolved, undefined);
  assert.deepEqual(recorded.messages, []);
});

test("a selection too long for one command line is run in several, its coverage added up", async () => {
  const root = tree({ "package.sb": PACKAGE });
  const calls = answering(root, {
    test: `if (args.includes("--list")) {
  for (let i = 0; i < 900; i++) {
    print({ type: "test", name: "Fake.Suite.aTestWithAnOrdinarilyLongName(\\"" + i + "\\")", file: "tests/a.sb", line: 1, suite: "Fake.Suite", tags: [] });
  }
} else {
  const names = args.filter((a) => !a.startsWith("--") && a !== "-");
  names.forEach((name) => print({ type: "testFinished", name, outcome: "passed", milliseconds: 0 }));
  fs.writeFileSync("lcov.info", "SF:src/a.sb\\nDA:3," + names.length + "\\nDA:4,0\\nBRDA:3,0,0," + names.length + "\\nBRDA:3,0,1,-\\nend_of_record\\n");
  console.log("coverage: 50% of lines (1 of 2), 50% of branches (1 of 2); lcov.info");
}`,
  });
  const { modules, recorded } = load({ folders: [root], settings: { "sable.path": process.execPath } });
  modules.testing.register(context(root));
  const [controller] = recorded.controllers;
  await controller.resolveHandler(undefined);
  const tests = [...testsOf(controller).values()];
  assert.equal(tests.length, 900);
  const left = tests[450];
  const include = [];
  controller.items.forEach((item) => include.push(item));
  await controller.profiles.find((p) => p.kind === 3).handler({ include, exclude: [left] }, cancellation().token);

  const runs = calls().filter((c) => !c.includes("--list"));
  assert.ok(runs.length > 1, "one command line does not hold them");
  runs.forEach((c) => assert.ok(c.includes("--exact") && c.join(" ").length < 32767));
  const run = controller.runs[0];
  const passed = run.events.filter((e) => e.event === "passed").map((e) => e.id);
  assert.deepEqual(passed, tests.filter((t) => t !== left).map((t) => t.id));
  assert.deepEqual(run.events.filter((e) => !["passed", "enqueued"].includes(e.event)), []);
  assert.equal(run.coverage.length, 1);
  assert.deepEqual(modules.coverage.details(run.coverage[0]).map((s) => [s.executed, s.branches.map((b) => b.executed)]), [[899, [899, 0]], [0, []]]);
});

test("the Test Explorer lists a few packages at once, not all of them", async () => {
  const names = ["a", "b", "c", "d", "e"];
  const root = tree(Object.fromEntries(names.map((name) => [`${name}/package.sb`, PACKAGE])));
  const { modules, recorded } = load({ folders: [root] });
  // Each listing is held until the test lets it end, so how many wait is no matter of time.
  const held = [];
  let most = 0;
  modules.sable.run = (args, { cwd }) => new Promise((resolve) => {
    const name = path.basename(cwd);
    held.push(() => resolve({ code: 0, stdout: JSON.stringify({ type: "test", name: `T.${name}`, file: "a.sb", line: 1, suite: "T", tags: [] }), stderr: "" }));
    most = Math.max(most, held.length);
  });
  modules.testing.register(context(root));
  const [controller] = recorded.controllers;
  let done = false;
  const listed = controller.resolveHandler(undefined).then(() => (done = true));
  await until(() => held.length > 0);
  // Every package is shown at once, those that wait as busy.
  const busy = [];
  controller.items.forEach((item) => busy.push(item.busy));
  assert.deepEqual(busy, names.map(() => true));

  while (!done) {
    await new Promise((resolve) => setImmediate(resolve));
    held.shift()?.();
  }

  await listed;
  assert.equal(most, 2);
  assert.deepEqual([...testsOf(controller).keys()], names.map((name) => `T.${name}`));
  controller.items.forEach((item) => assert.equal(item.busy, false));
});

test("the language configuration is JSON, its patterns compile, and ';' ends a word", () => {
  const configuration = JSON.parse(fs.readFileSync(path.join(__dirname, "..", "language-configuration.json"), "utf8"));
  const patterns = [
    configuration.wordPattern,
    configuration.folding.markers.start,
    configuration.folding.markers.end,
    ...Object.values(configuration.indentationRules),
    ...configuration.onEnterRules.flatMap((rule) => [rule.beforeText, rule.afterText ?? ""]),
  ];
  patterns.forEach((pattern) => new RegExp(pattern));

  const words = (text) => text.match(new RegExp(configuration.wordPattern, "g"));
  assert.deepEqual(words("a;b"), ["a", "b"]);
  assert.deepEqual(words("var total;"), ["var", "total"]);
  assert.deepEqual(words("größe.x(1.5)"), ["größe", "x", "1.5"]);
});

/** What a problem matcher of the manifest finds in some output, as VS Code runs it: its patterns on lines that follow each other. */
function matched(name, output) {
  const { pattern } = manifest.contributes.problemMatchers.find((m) => m.name === name);
  const lines = output.split("\n");
  const found = [];
  lines.forEach((_line, i) => {
    const matches = pattern.map((p, n) => new RegExp(p.regexp).exec(lines[i + n] ?? ""));
    if (matches.every(Boolean)) {
      const problem = {};
      pattern.forEach((p, n) => ["severity", "code", "message", "file", "line", "column"].filter((key) => key in p).forEach((key) => (problem[key] = matches[n][p[key]])));
      found.push(problem);
    }
  });
  return found;
}

test("the problem matchers find what 'sable' prints: a failed case whose argument has a space too", () => {
  // As 'sable test' printed it.
  const output = `test T.each("a b") ... FAILED (162.20 µs)
test T.each("c") ... ok (7.90 µs)

failures:

---- T.each("a b") (tests/str.sb:4) ----
    expectation failed: s == "c" (tests/str.sb:5)
        the values differ
           left: "a b"
          right: "c"

---- T.each("x (y.sb:1)") (tests/str.sb:4) ----
    expectation failed: s == "c" (tests/str.sb:5)

---- T.plain (tests/str.sb:9) ----
    expectation failed: false (tests/str.sb:10)

failed:
    T.each("a b")`;
  assert.deepEqual(matched("sable-test", output), [
    { code: 'T.each("a b")', file: "tests/str.sb", line: "4", message: 'expectation failed: s == "c" (tests/str.sb:5)' },
    { code: 'T.each("x (y.sb:1)")', file: "tests/str.sb", line: "4", message: 'expectation failed: s == "c" (tests/str.sb:5)' },
    { code: "T.plain", file: "tests/str.sb", line: "9", message: "expectation failed: false (tests/str.sb:10)" },
  ]);

  assert.deepEqual(matched("sable", CHECKED).map((p) => [p.severity, p.code, p.file, p.line, p.column]), [
    ["error", "S3004", "src/main.sb", "4", "21"],
    ["error", "S7003", "src/main.sb", "9", "5"],
    ["warning", "S3300", "../elsewhere/lib.sb", "2", "9"],
  ]);
});

test("a task's run replaces what that task listed, and leaves what another listed in the same file", () => {
  const { modules, recorded } = load({ folders: [] });
  modules.build.register(context(os.tmpdir()));
  const codes = () => [...(recorded.diagnostics.get("sable build").get(path.resolve("/w/lib.sb")) ?? [])].map((d) => d.code).sort();
  const run = (key, ...found) => modules.build.publish(key, modules.build.parse(found.map((code) => `error[${code}]: wrong\n --> lib.sb:1:1\n`).join("\n"), "/w"));

  run("build", "S7001", "S7002");
  run("test", "S8001", "S7001");
  assert.deepEqual(codes(), ["S7001", "S7002", "S8001"], "what both found is there once");
  run("test");
  assert.deepEqual(codes(), ["S7001", "S7002"]);
  run("build", "S7003");
  assert.deepEqual(codes(), ["S7003"]);
  run("build");
  assert.equal(recorded.diagnostics.get("sable build").size, 0);
});

test("a task's terminal shows the letters outside ASCII whole, wherever a read ends", async () => {
  // An odd byte first, so that a read of an even length ends inside a letter.
  const root = tree({ "check": 'process.stdout.write("a" + "é".repeat(200000)); process.stderr.write("b" + "ü".repeat(200000));' });
  const { modules } = load({ folders: [] });
  modules.build.register(context(os.tmpdir()));
  const terminal = await modules.build.execution(process.execPath, ["check"], root).callback();
  let shown = "";
  terminal.onDidWrite((text) => (shown += text));
  await new Promise((resolve) => {
    terminal.onDidClose(resolve);
    terminal.open();
  });
  assert.equal(shown.split("\uFFFD").length - 1, 0);
  assert.equal(shown.split("é").length - 1, 200000);
  assert.equal(shown.split("ü").length - 1, 200000);
});

test("with the server's lints off, a task lists those it reports", async () => {
  const root = tree({ "package.sb": PACKAGE, "src/main.sb": MAIN });
  const calls = answering(root, {
    check: 'console.log("warning[S3300]: constant \'x\' is never read\\n --> src/main.sb:2:9\\n\\nerror[S3004]: wrong\\n --> src/main.sb:3:1\\n\\nwarning[S3399]: no such lint\\n --> src/main.sb:1:1\\n");',
    lint: 'console.log("unused_local         warn   S3300  a local binding that is never read\\nforce_unwrap         allow  S3331  a \'!\'");',
  });
  const listed = async (settings) => {
    const { modules, recorded } = load({ folders: [root], settings: { "sable.path": process.execPath, ...settings } });
    // 'lint' is asked of the server's sable, wherever it runs; the script is in the folder.
    const { run } = modules.sable;
    modules.sable.run = (args, options) => run(args, { cwd: root, ...options });
    await modules.extension.activate(context(root));
    await until(() => modules.client.running());
    await modules.build.learn(modules.client.running());
    const terminal = await modules.build.execution(process.execPath, ["check"], root).callback();
    await new Promise((resolve) => {
      terminal.onDidClose(resolve);
      terminal.open();
    });
    return (recorded.diagnostics.get("sable build").get(path.join(root, "src", "main.sb")) ?? []).map((d) => d.code);
  };

  assert.deepEqual(await listed({}), [], "the server lists them all");
  assert.ok(!calls().some(([command]) => command === "lint"), "the lints are not asked for");
  assert.deepEqual(await listed({ "sable.lints.enable": false }), ["S3300"], "S3399 is no lint of the list");
  assert.deepEqual(calls().filter(([command]) => command === "lint"), [["lint", "--list"]]);

  // Without the list, S3300-S3399 are lints.
  fs.rmSync(path.join(root, "lint"));
  assert.deepEqual(await listed({ "sable.lints.enable": false }), ["S3300", "S3399"]);
});

test("the target's status item says that no server runs, and shows only the active file's target", async () => {
  const file = (name) => editor(path.join(os.tmpdir(), name), MAIN);
  const answers = [];
  const analyzed = (name) => ({ package: `file:///w/${name}`, name, os: name, arch: "arm64", symbols: [], features: [], conditions: { symbols: [], features: [] } });
  const options = { folders: [tree({})], editor: file("a.sb"), answers: { "sable/target": ({ textDocument }) => new Promise((resolve) => answers.push({ uri: textDocument.uri, resolve })) } };

  // Off: nothing is loading.
  const off = load({ ...options, settings: { "sable.server.enable": false } });
  await off.modules.extension.activate(context(os.tmpdir()));
  const shown = (recorded) => recorded.statusItems.find((i) => i.id === "sable.target");
  await until(() => shown(off.recorded).text === "no target");
  assert.match(shown(off.recorded).detail, /not running/);

  // The answer for the file left comes after the one for the file now active: it is dropped.
  const { modules, recorded, vscode } = load(options);
  await modules.extension.activate(context(os.tmpdir()));
  const settled = () => new Promise((resolve) => setTimeout(resolve, 0));
  await until(() => answers.length > 0);
  await settled();
  const before = answers.length;
  assert.match(shown(recorded).text, /sync~spin/);
  vscode.window.activeTextEditor = file("b.sb");
  const changed = recorded.editorListeners.fire(vscode.window.activeTextEditor);
  await until(() => answers.length > before);
  assert.match(answers[before].uri, /b\.sb$/);
  answers[before].resolve(analyzed("linux"));
  await changed;
  assert.equal(shown(recorded).text, "linux arm64");
  answers.slice(0, before).forEach(({ resolve }) => resolve(analyzed("macos")));
  await settled();
  assert.equal(shown(recorded).text, "linux arm64");

  // A server that stopped leaves no target behind.
  await recorded.clients[0].stop();
  await until(() => shown(recorded).text === "no target");
});

test("Explain shows a code's page as a document that is only read, the same one each time", async () => {
  const root = tree({});
  const calls = answering(root, {
    explain: 'if (args[0] === "S3004") { console.log("# S3004\\n\\nNo conversion."); } else { console.error("error: no page"); process.exitCode = 1; }',
  });
  const { modules, recorded } = load({ folders: [root], settings: { "sable.path": process.execPath } });
  const { run } = modules.sable;
  modules.sable.run = (args, options) => run(args, { cwd: root, ...options });
  await modules.extension.activate(context(root));

  const explain = recorded.commands.get("sable.explain");
  await explain("S3004");
  await explain(" 3004 ");
  const opened = recorded.executed.filter((e) => e.id === "markdown.showPreview").map((e) => e.args[0]);
  assert.deepEqual(opened.map((uri) => [uri.scheme, uri.path]), [["sable-explain", "S3004.md"], ["sable-explain", "S3004.md"]]);
  assert.deepEqual(recorded.untitled, [], "nothing to save");
  const provider = recorded.contentProviders.get("sable-explain");
  assert.equal(await provider.provideTextDocumentContent(opened[0]), "# S3004\n\nNo conversion.\n");
  assert.equal(calls().length, 2);

  await explain("S9999");
  assert.match(recorded.messages.pop().text, /no page/);
  assert.equal(recorded.executed.filter((e) => e.id === "markdown.showPreview").length, 2);

  // One VS Code opens again in its next session is read from sable then.
  const next = load({ folders: [root], settings: { "sable.path": process.execPath } });
  const again = next.modules.sable.run;
  next.modules.sable.run = (args, options) => again(args, { cwd: root, ...options });
  await next.modules.extension.activate(context(root));
  assert.match(await next.recorded.contentProviders.get("sable-explain").provideTextDocumentContent(opened[0]), /No conversion/);
});

test("a file is built for the debugger with the configuration's buildArgs", async () => {
  const root = tree({ "a.sb": MAIN });
  const calls = answering(root, { build: 'fs.writeFileSync(args[args.indexOf("-o") + 1], "");' });
  const { modules, recorded } = load({ folders: [root], settings: { "sable.path": process.execPath }, extensions: ["llvm-vs-code-extensions.lldb-dap"] });
  modules.debug.register(context(root));
  const file = path.join(root, "a.sb");
  const resolved = await recorded.debugProviders[0].provider.resolveDebugConfigurationWithSubstitutedVariables(undefined, {
    type: "sable", request: "launch", name: "x", program: file, buildArgs: ["--exclusivity=unchecked"],
  });
  assert.deepEqual(calls(), [["build", file, "-g", "--exclusivity=unchecked", "-o", resolved.program]]);
});

test("what the Sable output showed is kept, its latest 4 MB", () => {
  const { modules } = load();
  const output = modules.sable.channel();
  const lines = 200000;
  // Some 40 MB. Were it cut at each line, this would take minutes.
  for (let i = 0; i < lines; i++) {
    output.appendLine(String(i).padStart(200, "."));
  }

  const kept = modules.sable.logged();
  assert.equal(kept.length, 4 * 1024 * 1024);
  const whole = kept.trimEnd().split("\n").slice(1).map((line) => Number(line.replace(/^\.+/, "")));
  assert.deepEqual([whole[0], whole.at(-1), whole.length], [lines - whole.length, lines - 1, whole.length]);
  output.clear();
  assert.equal(modules.sable.logged(), "");
});

test("New Package takes the names 'sable new' takes, and opens the package's directory", async () => {
  const parent = tree({});
  const calls = answering(parent, { new: 'fs.mkdirSync(args[0].split("/").at(-1));' });
  /** @type {any} */
  const world = { settings: { "sable.path": process.execPath }, pick: (items) => items[1], openDialog: () => [Uri.file(parent)] };
  const make = async (folders, name) => {
    let refused;
    world.folders = folders;
    world.input = (options) => {
      refused = ["9x", "Org/name", "org/", "/name", "a/b/c", ""].filter((bad) => !options.validateInput(bad));
      assert.equal(options.validateInput(name), undefined);
      return name;
    };
    const { modules, recorded } = load(world);
    await modules.extension.activate(context(parent));
    await recorded.commands.get("sable.newPackage")();
    assert.deepEqual(refused, [], "refused as 'sable new' does");
    assert.deepEqual(recorded.messages, []);
    return recorded;
  };

  const outside = await make([], "org/name");
  assert.deepEqual(calls(), [["new", "org/name", "--lib"]]);
  const opened = outside.executed.find((e) => e.id === "vscode.openFolder");
  assert.equal(opened.args[0].fsPath, path.join(parent, "name"));

  const inside = await make([parent], "plain");
  assert.deepEqual(inside.shown.map((uri) => uri.fsPath), [path.join(parent, "plain", "src", "lib.sb")]);
});

test("the Test Explorer follows the disk: a package or a file made, changed or gone, a folder opened or closed", async () => {
  const LISTS = 'for (const name of fs.readdirSync("tests").filter((n) => n.endsWith(".sb"))) { console.log(JSON.stringify({ name: "T." + name.slice(0, -3) + fs.readFileSync("tests/" + name), suite: "T", file: "tests/" + name, line: 1 })); }';
  const root = tree({
    "one/package.sb": PACKAGE, "one/tests/a.sb": "", "one/tests/b.sb": "",
    "gone/package.sb": PACKAGE, "gone/tests/a.sb": "",
  });
  const at = (...parts) => path.join(root, ...parts);
  const add = (name) => {
    fs.mkdirSync(at(name, "tests"), { recursive: true });
    fs.writeFileSync(at(name, "package.sb"), PACKAGE);
    fs.writeFileSync(at(name, "tests", "a.sb"), "");
    fs.writeFileSync(at(name, "test"), `const fs = require("fs"); ${LISTS}`);
  };
  ["one", "gone"].forEach((name) => fs.writeFileSync(at(name, "test"), `const fs = require("fs"); fs.appendFileSync("listed", "."); ${LISTS}`));
  const { modules, recorded } = load({ folders: [root], settings: { "sable.path": process.execPath } });
  modules.testing.register(context(os.tmpdir()));
  const [controller] = recorded.controllers;
  const shown = () => {
    const found = [];
    controller.items.forEach((item) => item.children.forEach((suite) => suite.children.forEach((t) => found.push(`${path.basename(item.id)}:${t.label}`))));
    return found.sort().join(" ");
  };

  // Before the Test Explorer is looked at, nothing is run.
  recorded.onDisk("change", at("one", "tests", "a.sb"));
  recorded.onDisk("create", at("one", "package.sb"));
  await new Promise((resolve) => setTimeout(resolve, 600));
  assert.ok(!fs.existsSync(at("one", "listed")));
  await controller.resolveHandler(undefined);
  assert.equal(shown(), "gone:a one:a one:b");

  // A test file is deleted, one changed, one made.
  fs.rmSync(at("one", "tests", "b.sb"));
  recorded.onDisk("delete", at("one", "tests", "b.sb"));
  await until(() => shown() === "gone:a one:a");
  fs.writeFileSync(at("one", "tests", "a.sb"), "2");
  recorded.onDisk("change", at("one", "tests", "a.sb"));
  await until(() => shown() === "gone:a one:a2");
  fs.writeFileSync(at("one", "tests", "c.sb"), "");
  recorded.onDisk("create", at("one", "tests", "c.sb"));
  await until(() => shown() === "gone:a one:a2 one:c");

  // Two packages made, one of which is said by its directory alone, and one gone, said so too.
  add("two");
  recorded.onDisk("create", at("two", "package.sb"));
  await until(() => shown() === "gone:a one:a2 one:c two:a");
  add("three");
  recorded.onDisk("create", at("three"));
  await until(() => shown() === "gone:a one:a2 one:c three:a two:a");
  fs.rmSync(at("gone"), { recursive: true });
  recorded.onDisk("delete", at("gone"));
  await until(() => shown() === "one:a2 one:c three:a two:a");
  fs.rmSync(at("two", "package.sb"));
  recorded.onDisk("delete", at("two", "package.sb"));
  await until(() => shown() === "one:a2 one:c three:a");

  // What a build writes lists nothing.
  let busy;
  await until(() => {
    busy = 0;
    controller.items.forEach((item) => (busy += item.busy ? 1 : 0));
    return busy === 0;
  });
  const before = fs.readFileSync(at("one", "listed"), "utf8");
  recorded.onDisk("create", at("one", "target", "made.sb"));
  recorded.onDisk("change", at("one", "target", "made.sb"));
  recorded.onDisk("delete", at("one", "target"));
  await new Promise((resolve) => setTimeout(resolve, 600));
  assert.equal(fs.readFileSync(at("one", "listed"), "utf8"), before);

  recorded.setFolders([at("three")]);
  await until(() => shown() === "three:a");
  recorded.setFolders([at("three"), at("one")]);
  await until(() => shown() === "one:a2 one:c three:a");
});

test("nothing runs in a folder that is not trusted, and all of it once it is", async () => {
  const root = tree({ "package.sb": PACKAGE, "src/main.sb": MAIN });
  const calls = answering(root, { tree: 'console.log("{}");', test: "" });
  const { modules, recorded } = load({ folders: [root], settings: { "sable.path": process.execPath }, untrusted: true });
  await modules.extension.activate(context(root));
  await new Promise((resolve) => setTimeout(resolve, 100));
  assert.deepEqual(calls(), []);
  assert.deepEqual([recorded.clients.length, recorded.controllers.length, recorded.taskProviders.size, recorded.commands.size, recorded.watchers.length], [0, 0, 0, 0, 0]);
  await modules.extension.deactivate();

  await recorded.trust();
  await until(() => modules.client.running() && calls().length > 0);
  assert.equal(recorded.clients.length, 1);
  assert.equal(recorded.controllers.length, 1);
  assert.ok(recorded.commands.has("sable.run"));

  // Without it declared, VS Code turns the whole extension off there, the grammar too.
  const { untrustedWorkspaces } = manifest.capabilities;
  assert.equal(untrustedWorkspaces.supported, "limited");
  assert.deepEqual(untrustedWorkspaces.restrictedConfigurations, ["sable.path"]);
});

test("a server that does not start says so, with a way to the setting and to the output", async () => {
  /** @type {any} */
  const world = {
    folders: [tree({})],
    settings: { "sable.path": "/no/such/sable" },
    start: () => {
      throw new Error("spawn /no/such/sable ENOENT");
    },
  };
  for (const button of ["Open Settings", "Show Output", undefined]) {
    world.answer = (_text, choices) => {
      assert.deepEqual(choices, ["Open Settings", "Show Output"]);
      return button;
    };
    const { modules, recorded } = load(world);
    let outputs = 0;
    modules.sable.channel().show = () => outputs++;
    await modules.extension.activate(context(os.tmpdir()));
    await until(() => recorded.messages.length > 0);
    await new Promise((resolve) => setImmediate(resolve));

    assert.deepEqual(recorded.messages.map((m) => m.level), ["error"]);
    assert.match(recorded.messages[0].text, /could not start '\/no\/such\/sable lsp'/);
    assert.deepEqual(recorded.executed.filter((e) => e.id === "workbench.action.openSettings").map((e) => e.args), button === "Open Settings" ? [["sable.path"]] : []);
    assert.equal(outputs, button === "Show Output" ? 1 : 0);

    // The status bar has an item, which starts it again.
    const { failed, item, state } = modules.status.shown();
    assert.deepEqual([state, failed.visible, failed.command], ["failed", true, "sable.restartServer"]);
    assert.match(item.detail, /did not start: spawn .* ENOENT/);
    assert.equal(modules.client.running(), undefined);
  }
});

test("the server is restarted by the command, and after 'Restart' for a new path", async () => {
  /** @type {any} */
  const world = { folders: [tree({})], settings: { "sable.path": "/one/sable" } };
  const { modules, recorded } = load(world);
  await modules.extension.activate(context(os.tmpdir()));
  await until(() => modules.client.running());
  const running = () => recorded.clients.filter((c) => c.isRunning());
  const watchers = [...recorded.watchers];

  // One that stops by itself is shown, and started by the item's command.
  await recorded.clients[0].stop();
  assert.deepEqual([modules.status.shown().state, modules.status.shown().failed.visible], ["stopped", true]);
  await recorded.commands.get(modules.status.shown().failed.command)();
  assert.deepEqual(running(), [recorded.clients[1]]);
  assert.deepEqual([modules.status.shown().state, modules.status.shown().failed.visible], ["running", false]);

  // One that runs is stopped, and one is started in its place.
  await recorded.commands.get("sable.restartServer")();
  assert.equal(recorded.clients.length, 3);
  assert.deepEqual(running(), [recorded.clients[2]]);

  // A new path asks: dismissed, nothing; else a server of that path.
  const changed = { affectsConfiguration: (name) => name === "sable.path" };
  await recorded.configurationListeners.fire(changed);
  assert.equal(recorded.clients.length, 3);
  world.answer = (_text, choices) => choices[0];
  await recorded.configurationListeners.fire(changed);
  assert.deepEqual(recorded.messages.map((m) => m.choices), [["Restart"], ["Restart"]]);
  assert.deepEqual(running(), [recorded.clients[3]]);

  // The servers have the same watchers, one after the other: none more, and none that is gone.
  assert.deepEqual(recorded.watchers, watchers);
  assert.ok(watchers.every((w) => !w.disposed));
  assert.equal(recorded.clients[3].clientOptions.synchronize.fileEvents, recorded.clients[0].clientOptions.synchronize.fileEvents);
  await modules.extension.deactivate();
  assert.deepEqual(running(), []);
});

test("the packages are read again as a folder is opened or closed", async () => {
  const w = packagesWorkspace();
  const other = tree({});
  const { modules, recorded } = load({ folders: [other], settings: w.settings });
  await modules.extension.activate(context(os.tmpdir()));
  await modules.packages.refresh();
  const view = recorded.treeProviders.get("sable.packages");
  assert.deepEqual(view.getChildren(undefined), []);
  await recorded.setFolders([other, w.root]);
  await until(() => view.getChildren(undefined).length === 1);
  await recorded.setFolders([other]);
  await until(() => view.getChildren(undefined).length === 0);
});

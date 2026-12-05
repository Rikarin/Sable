// Runs a Sable program built for the browser under Node, which stands in for
// the page (`sable run` and `sable test --target wasm32-browser`; DeviceRun).
//
//     node run.mjs [--env NAME=value]... program.wasm [argument]...
//
// The module is loaded with the loader a page imports (sable.mjs, beside
// this file), its output is this process's, and the process exits with what
// its `main` returns. A function it imports from JavaScript that no page is
// here to give stops it, saying which, when it is called.

import { readFile } from "node:fs/promises";
import { load } from "./sable.mjs";

const given = process.argv.slice(2);
const env = {};
while (given[0] === "--env") {
    const [name, ...value] = given[1].split("=");
    env[name] = value.join("=");
    given.splice(0, 2);
}

const [path, ...args] = given;
const module = await WebAssembly.compile(await readFile(path));

// What the module imports besides WASI, each a function that says no page gave it.
const imports = {};
for (const { module: from, name, kind } of WebAssembly.Module.imports(module)) {
    if (from !== "wasi_snapshot_preview1" && kind === "function") {
        (imports[from] ??= {})[name] = () => {
            throw new Error(`the program called ${from}.${name}, which a page gives it, and Node stands in for no page`);
        };
    }
}

const program = await load(module, {
    imports,
    args,
    env,
    stdout: text => process.stdout.write(text),
    stderr: text => process.stderr.write(text),
});
process.exitCode = program.main();

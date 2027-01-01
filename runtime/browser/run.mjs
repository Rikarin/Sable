// Runs a Sable program built for the browser under Node, which stands in for
// the page (`sable run` and `sable test --target wasm32-browser`; DeviceRun).
//
//     node run.mjs [--env NAME=value]... [--imports page.mjs]... program.wasm [argument]...
//
// The module is loaded with the loader a page imports (sable.mjs, beside
// this file), its output is this process's, byte for byte, and the process
// exits with what its `main` returns, once it has and none of the tasks it
// left waits, whatever the page still has open (a timer, a connection): an
// async `main` that waits for the page returns to it first, and finishes as
// the page settles its calls. The
// functions it imports from JavaScript are what the `--imports` modules
// give, as a page would (`sable run --imports`, `sable test --imports`, a
// package's `tests/**/*.imports.mjs`): each
// module's default export is what `load` takes as `imports`, an object of
// modules of functions or a function given the program that returns one; a
// later module's function stands over an earlier one's. A function that
// none gives stops it, saying which, when it is called.

import { readFile } from "node:fs/promises";
import { resolve } from "node:path";
import { pathToFileURL } from "node:url";
import { load } from "./sable.mjs";

const given = process.argv.slice(2);
const env = {};
const pages = [];
while (given[0] === "--env" || given[0] === "--imports") {
    if (given[0] === "--env") {
        const [name, ...value] = given[1].split("=");
        env[name] = value.join("=");
    } else {
        const file = resolve(given[1]);
        const made = (await import(pathToFileURL(file).href)).default;
        if (made === undefined || made === null || (typeof made !== "object" && typeof made !== "function")) {
            throw new Error(`${file} gives no imports: its default export is an object of modules of functions, or a function given the program that returns one`);
        }

        pages.push(made);
    }

    given.splice(0, 2);
}

const [path, ...args] = given;
const module = await WebAssembly.compile(await readFile(path));

// What the module imports besides WASI, each a function that says no page
// gave it, unless an imports module does.
const missing = {};
for (const { module: from, name, kind } of WebAssembly.Module.imports(module)) {
    if (from !== "wasi_snapshot_preview1" && kind === "function") {
        (missing[from] ??= {})[name] = () => {
            throw new Error(`the program called ${from}.${name}, which a page gives it, and no --imports module gave it`);
        };
    }
}

const imports = program => {
    const all = {};
    for (const [from, functions] of Object.entries(missing)) {
        all[from] = { ...functions };
    }

    for (const page of pages) {
        const made = typeof page === "function" ? page(program) : page;
        for (const [from, functions] of Object.entries(made ?? {})) {
            all[from] = { ...(all[from] ?? {}), ...functions };
        }
    }

    return all;
};

const program = await load(module, {
    imports,
    args,
    env,
    bytes: true,
    stdout: bytes => process.stdout.write(bytes),
    stderr: bytes => process.stderr.write(bytes),
});
// Its status once its main has finished: at once, or, for an async main
// that waits for the page, once the page has settled what it waits for.
// One the page never settles leaves nothing to run, and Node to end.
program.ended.then(status => {
    process.exitCode = status;
}, () => {}); // `idle` tells the error
// Over, or with nothing left to do: the process ends, once what was written
// is, which a pipe may take later.
program.idle.then(async status => {
    for (const stream of [process.stdout, process.stderr]) {
        await new Promise(written => stream.write("", written));
    }

    process.exit(status);
});
process.on("exit", () => {
    if (!program.finished) {
        process.stderr.write("the program still waits for the page, which has nothing more to give it\n");
        process.exitCode = 1;
    }
});
program.main();

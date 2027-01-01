// The page's side of a Sable program built for the browser (docs/05 §5.2.16).
//
// `sable build --target wasm32-browser` writes this file beside the module.
// A page imports it, loads the module with the functions it gives the
// program (each `@extern("js", "module.name")` of it), starts it, and calls
// its exports (each `@export("js", "name")`) when it likes:
//
//     import { load } from "./sable.mjs";
//
//     const program = await load("canvas.wasm", {
//         imports: program => ({
//             env: {
//                 requestFrame: () => requestAnimationFrame(t => program.exports.frame(t)),
//                 present: (pixels, count) => draw(program.bytes(pixels, count)),
//             },
//         }),
//     });
//     program.main();
//
// The module is WASI's (preview 1), built as a reactor: `_initialize` sets
// the runtime up, which `load` calls, and `main` runs the program's `main`
// and returns its status, after which the module stays for the page to call.
// A task that waits for the page — a call it settles later, as a promise
// does (Sable.Core's JavaScript) — leaves the program's call when no other
// can run, and runs on once the page has settled the call: `settle`,
// `resolve` and `reject` give the program what it waits for, and `run` (which
// they ask for) runs it on. An async `main` that waits so returns to the
// page before it has finished; `ended` is its status, once it has.
// What it asks of the system this file answers as a page can: the standard
// output and error to the console a line at a time, the clocks, random bytes
// from `crypto`, arguments and variables the page gives, and no files,
// sockets or processes (each "not supported", which the program sees as the
// runtime reports any system that has not got them). Nothing here is
// third-party: the browser's, or Node's, WebAssembly and nothing else.

const ESUCCESS = 0;
const EBADF = 8;
const ENOSYS = 52;
const ESPIPE = 70;

// The most milliseconds setTimeout waits: what it is given is a signed 32-bit
// number, and a longer delay would be none.
const LONGEST_DELAY = 0x7fffffff;

// Every right but fd_seek's (bit 2) and fd_tell's (bit 5).
const TERMINAL_RIGHTS = 0xffffffffffffffffn & ~((1n << 2n) | (1n << 5n));

/** What `proc_exit` throws: the program ended, with `code`. */
export class Exit extends Error {
    constructor(code) {
        super(`the program exited with ${code}`);
        this.code = code;
    }
}

/**
 * A module loaded and initialized: its `exports`, its `memory`, and views of
 * what the program gives the page by address and length. A view is made
 * afresh for each call, since the memory's buffer is replaced when it grows.
 */
export class Program {
    constructor(instance, output) {
        this.instance = instance;
        this.exports = instance.exports;
        this.memory = instance.exports.memory;
        this.output = output;
        /** The program's status, once its `main` has finished or it has exited; an error it stopped with. */
        this.ended = new Promise((resolve, reject) => {
            this.endWith = resolve;
            this.stopWith = reject;
        });
        this.ended.catch(() => {});
        this.finished = false;
        this.over = false;
        this.scheduled = false;
        this.timer = null;
    }

    /**
     * Runs the program's `main`, and gives its status: what it returns, or
     * exits with. An async `main` that waits for the page has not finished
     * when this returns, and gives `undefined`: `ended` is its status, once
     * the page has settled what it waits for.
     */
    main() {
        let status;
        try {
            status = this.exports.main();
        } catch (error) {
            return this.stopped(error);
        } finally {
            this.output.flush();
        }

        if (this.exports.sable_main_waiting?.()) {
            this.later();
            return undefined;
        }

        this.finish(status);
        this.later();
        return status;
    }

    /**
     * Runs what of the program can run now: the tasks the page has settled
     * a call of, or whose sleep is over, and an async `main` on from where
     * it waited. `settle`, `resolve` and `reject` ask for it as the page's
     * microtasks run; a page calls it itself after an export of the program
     * that left tasks to run.
     */
    run() {
        this.scheduled = false;
        if (this.over || !this.exports.sable_run) {
            return;
        }

        clearTimeout(this.timer);
        this.timer = null;
        try {
            this.exports.sable_run();
        } catch (error) {
            this.stopped(error);
            return;
        } finally {
            this.output.flush();
        }

        if (!this.exports.sable_main_waiting()) {
            this.finish(this.exports.sable_main_status());
        }

        this.later();
    }

    /**
     * Settles the call `handle` (what the program gave the page with the
     * work it waits for, JavaScript.wait) with what `value` gives: its
     * value once it resolves, if it is a promise, or its error once it
     * rejects.
     */
    settle(handle, value) {
        Promise.resolve(value).then(given => this.resolve(handle, given), error => this.reject(handle, error));
    }

    /**
     * The call `handle` given its value, which the program gets as text: a
     * string as it is, an object as JSON, nothing as "", anything else as
     * `String` writes it.
     */
    resolve(handle, value) {
        this.give(handle, text(value), 0);
    }

    /** The call `handle` given its error: the program throws its message (an Error's `message`, or the text of anything else). */
    reject(handle, error) {
        this.give(handle, error instanceof Error ? error.message : text(error), 1);
    }

    give(handle, given, rejected) {
        if (this.over) {
            return;
        }

        const bytes = encoder.encode(given);
        const room = this.exports.sable_page_room(handle, bytes.length);
        if (room === 0) {
            throw new Error(`the program does not wait for the page's call ${handle}: it was settled already, or never made`);
        }

        // The memory may have grown for the room: a view made after.
        new Uint8Array(this.memory.buffer, unsigned(room), bytes.length).set(bytes);
        this.exports.sable_page_settle(handle, rejected);
        if (!this.scheduled) {
            this.scheduled = true;
            queueMicrotask(() => this.run());
        }
    }

    // A run when the earliest sleeper is due, if one is; or, of one due later
    // than a timer can wait, as late as it can, which finds nothing due and
    // comes here again.
    later() {
        const due = this.over || !this.exports.sable_next_wake ? -1 : this.exports.sable_next_wake();
        if (due >= 0) {
            clearTimeout(this.timer);
            this.timer = setTimeout(() => this.run(), Math.min(due, LONGEST_DELAY));
        }
    }

    finish(status) {
        if (!this.finished) {
            this.finished = true;
            this.endWith(status);
        }
    }

    // The program exited, with its status, or stopped: a trap, which is thrown.
    stopped(error) {
        this.over = true;
        clearTimeout(this.timer);
        if (error instanceof Exit) {
            this.finish(error.code);
            return error.code;
        }

        if (!this.finished) {
            this.finished = true;
            this.stopWith(error);
        }

        throw error;
    }

    /** `count` bytes of the program's memory from `address`: a view, not a copy. */
    bytes(address, count) {
        return new Uint8Array(this.memory.buffer, unsigned(address), Number(count));
    }

    /** `count` F32s from `address`, which is 4-byte aligned. */
    floats(address, count) {
        return new Float32Array(this.memory.buffer, unsigned(address), Number(count));
    }

    /** `count` I32s from `address`, which is 4-byte aligned. */
    ints(address, count) {
        return new Int32Array(this.memory.buffer, unsigned(address), Number(count));
    }

    /** The UTF-8 text of `count` bytes from `address`. */
    string(address, count) {
        return decoder.decode(this.bytes(address, count));
    }
}

const decoder = new TextDecoder();
const encoder = new TextEncoder();

// What the program is given of a JavaScript value: its text.
function text(value) {
    if (typeof value === "string") {
        return value;
    }

    if (value === undefined || value === null) {
        return "";
    }

    return typeof value === "object" ? JSON.stringify(value) : String(value);
}

// An address is an i32, which JavaScript reads signed; a count may be an I64's BigInt.
function unsigned(address) {
    return Number(address) >>> 0;
}

/**
 * Loads a module built for the browser and initializes it.
 *
 * `source` is where it is: a URL (fetched, and compiled as it streams), a
 * Response, its bytes, or a WebAssembly.Module. `options`:
 *  - `imports`: the functions the program imports, by module and name
 *    (`{ env: { requestFrame } }`), or a function that is given the Program
 *    and returns them, for functions that read its memory;
 *  - `args`, `env`: the program's arguments after its name, and variables;
 *  - `stdout`, `stderr`: given the text the program writes, as it writes
 *    it; by default the console's, a line at a time.
 */
export async function load(source, options = {}) {
    let program = null;
    const output = new Output(options.stdout, options.stderr);
    const system = wasi(() => program.memory, output, options);
    // The page's functions are called once the program runs, by when the
    // Program they are given stands for the one made below.
    const later = new Proxy({}, {
        get: (_, name) => typeof program[name] === "function" ? program[name].bind(program) : program[name],
    });
    const given = typeof options.imports === "function" ? options.imports(later) : options.imports ?? {};
    const imports = { ...given, sable: page(() => program, given), wasi_snapshot_preview1: system };
    const instance = await instantiate(source, imports);
    program = new Program(instance, output);
    instance.exports._initialize();
    return program;
}

// What the standard library imports of the loader: 'sable.call'
// (JavaScript.call), which calls the page's function by its name with the
// texts given, and settles the call with what it gives.
function page(program, given) {
    return {
        call: (handle, name, nameCount, at, count) => {
            const named = program().string(name, nameCount);
            const dot = named.indexOf(".");
            const from = dot < 0 ? "env" : named.slice(0, dot);
            const called = dot < 0 ? named : named.slice(dot + 1);
            // Each argument: its byte count, four bytes, the least first, then its UTF-8.
            const packed = program().bytes(at, count).slice();
            const view = new DataView(packed.buffer);
            const texts = [];
            for (let offset = 0; offset < packed.length;) {
                const length = view.getUint32(offset, true);
                texts.push(decoder.decode(packed.subarray(offset + 4, offset + 4 + length)));
                offset += 4 + length;
            }

            let result;
            try {
                const callee = given[from]?.[called];
                if (typeof callee !== "function") {
                    throw new Error(`the page gives no function ${from}.${called}`);
                }

                result = callee(...texts);
            } catch (error) {
                result = Promise.reject(error);
            }

            program().settle(handle, result);
        },
    };
}

async function instantiate(source, imports) {
    if (source instanceof WebAssembly.Module) {
        return WebAssembly.instantiate(source, imports);
    }

    if (typeof source === "string" || source instanceof URL) {
        source = fetch(source);
    }

    if (typeof Response !== "undefined" && (source instanceof Response || source instanceof Promise)) {
        const response = await source;
        if (WebAssembly.instantiateStreaming && response.headers?.get("Content-Type") === "application/wasm") {
            return (await WebAssembly.instantiateStreaming(response, imports)).instance;
        }

        source = await response.arrayBuffer();
    }

    return (await WebAssembly.instantiate(source, imports)).instance;
}

// The standard output and error: text to the page's functions as the
// program writes it, or to the console a line at a time.
class Output {
    constructor(stdout, stderr) {
        this.streams = [
            null,
            new Stream(stdout, line => console.log(line)),
            new Stream(stderr, line => console.error(line)),
        ];
    }

    write(fd, bytes) {
        this.streams[fd].write(bytes);
    }

    flush() {
        this.streams[1].flush();
        this.streams[2].flush();
    }
}

class Stream {
    constructor(given, line) {
        this.given = given;
        this.line = line;
        this.decoder = new TextDecoder();
        this.pending = "";
    }

    write(bytes) {
        const text = this.decoder.decode(bytes, { stream: true });
        if (this.given) {
            this.given(text);
            return;
        }

        this.pending += text;
        let end;
        while ((end = this.pending.indexOf("\n")) >= 0) {
            this.line(this.pending.slice(0, end));
            this.pending = this.pending.slice(end + 1);
        }
    }

    flush() {
        if (!this.given && this.pending.length > 0) {
            this.line(this.pending);
            this.pending = "";
        }
    }
}

// What WASI's preview 1 asks, answered as a page can. A function not named
// here says ENOSYS: the system has not got it.
function wasi(memory, output, options) {
    const args = ["program", ...(options.args ?? [])].map(a => encoder.encode(a + "\0"));
    const env = Object.entries(options.env ?? {}).map(([name, value]) => encoder.encode(`${name}=${value}\0`));
    const view = () => new DataView(memory().buffer);
    const bytes = () => new Uint8Array(memory().buffer);
    const start = typeof performance !== "undefined" ? performance : { now: () => Date.now() };

    // Strings laid out as WASI's args_get and environ_get lay them: the
    // pointers at `pointers`, the strings, NUL-ended, from `buffer`.
    const lay = (strings, pointers, buffer) => {
        const v = view();
        const b = bytes();
        let at = unsigned(buffer);
        strings.forEach((s, i) => {
            v.setUint32(unsigned(pointers) + i * 4, at, true);
            b.set(s, at);
            at += s.length;
        });
        return ESUCCESS;
    };
    const sizes = (strings, count, size) => {
        const v = view();
        v.setUint32(unsigned(count), strings.length, true);
        v.setUint32(unsigned(size), strings.reduce((n, s) => n + s.length, 0), true);
        return ESUCCESS;
    };
    const now = id => id === 0
        ? BigInt(Date.now()) * 1000000n
        : BigInt(Math.round(start.now() * 1000000));

    const answered = {
        args_sizes_get: (count, size) => sizes(args, count, size),
        args_get: (pointers, buffer) => lay(args, pointers, buffer),
        environ_sizes_get: (count, size) => sizes(env, count, size),
        environ_get: (pointers, buffer) => lay(env, pointers, buffer),

        clock_res_get: (id, resolution) => {
            view().setBigUint64(unsigned(resolution), 1000n, true);
            return ESUCCESS;
        },
        clock_time_get: (id, precision, time) => {
            view().setBigUint64(unsigned(time), now(id), true);
            return ESUCCESS;
        },

        random_get: (buffer, length) => {
            for (let done = 0; done < length; done += 65536) {
                crypto.getRandomValues(new Uint8Array(memory().buffer, unsigned(buffer) + done, Math.min(65536, length - done)));
            }
            return ESUCCESS;
        },

        // The standard streams are a terminal's, line-buffered; there is no other.
        fd_write: (fd, iovs, count, written) => {
            if (fd !== 1 && fd !== 2) {
                return EBADF;
            }

            const v = view();
            let total = 0;
            for (let i = 0; i < count; i++) {
                const at = v.getUint32(unsigned(iovs) + i * 8, true);
                const length = v.getUint32(unsigned(iovs) + i * 8 + 4, true);
                output.write(fd, new Uint8Array(memory().buffer, at, length).slice());
                total += length;
            }

            view().setUint32(unsigned(written), total, true);
            return ESUCCESS;
        },
        fd_read: (fd, iovs, count, read) => {
            if (fd !== 0) {
                return EBADF;
            }

            view().setUint32(unsigned(read), 0, true);
            return ESUCCESS;
        },
        fd_fdstat_get: (fd, stat) => {
            if (fd > 2) {
                return EBADF;
            }

            const v = view();
            bytes().fill(0, unsigned(stat), unsigned(stat) + 24);
            // A character device that cannot seek or tell: a terminal, to
            // wasi-libc, whose standard output is then line-buffered.
            v.setUint8(unsigned(stat), 2);
            v.setBigUint64(unsigned(stat) + 8, TERMINAL_RIGHTS, true);
            v.setBigUint64(unsigned(stat) + 16, TERMINAL_RIGHTS, true);
            return ESUCCESS;
        },
        fd_close: fd => fd <= 2 ? ESUCCESS : EBADF,
        fd_seek: fd => fd <= 2 ? ESPIPE : EBADF,
        fd_sync: fd => fd <= 2 ? ESUCCESS : EBADF,
        fd_datasync: fd => fd <= 2 ? ESUCCESS : EBADF,
        // No directory is given the program: wasi-libc stops looking at the first EBADF.
        fd_prestat_get: () => EBADF,
        fd_prestat_dir_name: () => EBADF,

        // A wait for clocks alone, which a page's one thread can only spin
        // through; a wait for a stream ends at once.
        poll_oneoff: (subscriptions, events, count, done) => {
            const v = view();
            let deadline = Infinity;
            let streams = 0;
            for (let i = 0; i < count; i++) {
                const at = unsigned(subscriptions) + i * 48;
                if (v.getUint8(at + 8) === 0) {
                    const id = v.getUint32(at + 16, true);
                    const timeout = v.getBigUint64(at + 24, true);
                    const absolute = (v.getUint16(at + 40, true) & 1) !== 0;
                    const ends = absolute ? timeout : now(id) + timeout;
                    deadline = Math.min(deadline, Number(ends - now(id)) / 1e6 + start.now());
                } else {
                    streams++;
                }
            }

            while (streams === 0 && start.now() < deadline) {
                // Spin: a page has nothing to block on.
            }

            let written = 0;
            for (let i = 0; i < count; i++) {
                const at = unsigned(subscriptions) + i * 48;
                const tag = v.getUint8(at + 8);
                if (tag === 0 && streams > 0) {
                    continue;
                }

                const event = unsigned(events) + written * 32;
                bytes().fill(0, event, event + 32);
                v.setBigUint64(event, v.getBigUint64(at, true), true);
                v.setUint16(event + 8, tag === 0 ? ESUCCESS : EBADF, true);
                v.setUint8(event + 10, tag);
                written++;
            }

            v.setUint32(unsigned(done), written, true);
            return ESUCCESS;
        },

        sched_yield: () => ESUCCESS,
        proc_raise: () => ENOSYS,
        proc_exit: code => {
            throw new Exit(code);
        },
    };

    return new Proxy(answered, {
        get: (target, name) => name in target ? target[name] : () => ENOSYS,
    });
}

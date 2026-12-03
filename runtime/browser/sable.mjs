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
 * A module loaded and initialised: its `exports`, its `memory`, and views of
 * what the program gives the page by address and length. A view is made
 * afresh for each call, since the memory's buffer is replaced when it grows.
 */
export class Program {
    constructor(instance, output) {
        this.instance = instance;
        this.exports = instance.exports;
        this.memory = instance.exports.memory;
        this.output = output;
    }

    /** Runs the program's `main`, and gives its status: what it returns, or exits with. */
    main() {
        try {
            return this.exports.main();
        } catch (error) {
            if (error instanceof Exit) {
                return error.code;
            }

            throw error;
        } finally {
            this.output.flush();
        }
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

// An address is an i32, which JavaScript reads signed; a count may be an I64's BigInt.
function unsigned(address) {
    return Number(address) >>> 0;
}

/**
 * Loads a module built for the browser and initialises it.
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
    const imports = { ...given, wasi_snapshot_preview1: system };
    const instance = await instantiate(source, imports);
    program = new Program(instance, output);
    instance.exports._initialize();
    return program;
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

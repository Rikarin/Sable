using System.Runtime.InteropServices;
using System.Text;

namespace Sable.SIL;

/// <summary>
///     The library's calls into the runtime that are its C functions and no
///     more (<see cref="SilBuiltins.RuntimeCall" />), interpreted: a
///     descriptor or handle closed and duplicated by the system's own call, a
///     library opened through .NET's loader, a closure given to C counted. What
///     lives in the runtime alone — its I/O sources (pipes, local sockets,
///     serial ports), shared memory, semaphores, raw sockets, the system's
///     tables of connections, arrays over C's memory, DLPack capsules — is a
///     trap that says so: natively the program has it.
/// </summary>
public sealed partial class SilInterpreter {
    /// <summary>The closures given to C so far: what <c>callback_begin</c> numbers the next.</summary>
    long _callbacks;

    /// <summary>What the last failure to open a library or find a symbol in one said, as C text in raw memory; 0 for none yet.</summary>
    long _libraryError;

    /// <summary>Why a plugin was not loaded, as plugin_error gives it.</summary>
    long _pluginError;

    object? RuntimeCall(string name, object?[] operands) {
        switch (name) {
            case "fd_close":
                return (OperatingSystem.IsWindows() ? Ucrt.Guarded(Ucrt.Close, Convert.ToInt32(operands[0])) : Libc.Close(Convert.ToInt32(operands[0]))) == 0;

            case "fd_duplicate":
                return (long)(OperatingSystem.IsWindows() ? Ucrt.Guarded(Ucrt.Duplicate, Convert.ToInt32(operands[0])) : RuntimeLibc.Duplicate(Convert.ToInt32(operands[0])));

            case "handle_close" when OperatingSystem.IsWindows():
                return Kernel32.CloseHandle((nint)(long)operands[0]!);

            case "handle_duplicate" when OperatingSystem.IsWindows(): {
                var process = Kernel32.GetCurrentProcess();
                return Kernel32.DuplicateHandle(process, (nint)(long)operands[0]!, process, out var duplicate, 0, false, 2) ? (long)duplicate : 0L;
            }

            // A C function given a closure calls it natively: interpreted,
            // nothing does, so the context it would be called with is a number.
            case "callback_begin":
                return ++_callbacks;

            case "callback_end":
                return null;

            case "library_open": {
                var path = (long)operands[0]! == 0 ? null : CText((long)operands[0]!);
                if (path is null) {
                    return LibraryFailed("the program itself is not a library the interpreter can open");
                }

                return NativeLibrary.TryLoad(path, out var library) ? (long)library : LibraryFailed($"{path}: cannot be opened");
            }

            case "library_symbol": {
                var symbol = CText((long)operands[1]!);
                if (!NativeLibrary.TryGetExport((nint)(long)operands[0]!, symbol, out var address)) {
                    LibraryFailed($"{symbol}: no such symbol");
                    return false;
                }

                WriteRawInt((long)operands[2]!, address);
                return true;
            }

            case "library_close":
                NativeLibrary.Free((nint)(long)operands[0]!);
                return null;

            case "library_error":
                return _libraryError != 0 ? _libraryError : RawCText("");

            // A plugin is native code built against the native runtime: the
            // interpreter loads none (PluginError.Unsupported), and every
            // callable type it knows is the program's.
            case "plugin_load":
                _pluginError = RawCText("the interpreter loads no plugins: build the program to load one");
                return -5L;

            case "plugin_unload":
                _pluginError = RawCText("no plugin is loaded");
                return -1L;

            case "plugin_error":
                return _pluginError != 0 ? _pluginError : RawCText("");

            case "callable_image":
                return 0L;

            case "hot_apply":
                _pluginError = RawCText("the interpreter applies no patches: build the program with --hot");
                return -5L;

            // macOS's product version and Windows's, as the runtime reads
            // them (runtime/platform.c); no other system has versions to ask.
            // No executor: the interpreter runs tasks one at a time, on its own.
            case "task_statistic":
                return 0L;

            case "heap_watch":
                HeapWatch((long)operands[0]! != 0);
                return null;

            case "diagnostics_tracing":
                return false;

            // No audio device is driven interpreted: a stream opened is
            // unsupported, as under WASI.
            case "audio_output_open":
            case "audio_input_open":
                return -1L;

            case "audio_last_status":
                return 0L;

            case "os_version_at_least": {
                var asked = new Version((int)(long)operands[0]!, (int)(long)operands[1]!, (int)(long)operands[2]!);
                var running = Environment.OSVersion.Version;
                return (OperatingSystem.IsMacOS() || OperatingSystem.IsWindows())
                    && new Version(running.Major, Math.Max(running.Minor, 0), Math.Max(running.Build, 0)) >= asked;
            }

            default:
                throw new SilTrap($"'sable_{name}' is the runtime's, which the interpreter does not have; build the program to run it");
        }
    }

    long LibraryFailed(string message) {
        _libraryError = RawCText(message);
        return 0L;
    }

    /// <summary>The NUL-terminated UTF-8 text at an address in raw memory.</summary>
    string CText(long address) {
        var bytes = new List<byte>();
        for (var at = address; ; at++) {
            var (block, offset) = RawRange(at, 1);
            if (!block.Written[offset]) {
                throw new SilTrap($"a C string at 0x{address:x} reads a byte no one wrote");
            }

            if (block.Bytes[offset] == 0) {
                return Encoding.UTF8.GetString([..bytes]);
            }

            bytes.Add(block.Bytes[offset]);
        }
    }

    /// <summary>Text made C's, in a block of raw memory of its own that is never freed, as the runtime's message is not.</summary>
    long RawCText(string text) {
        var bytes = Encoding.UTF8.GetBytes(text + "\0");
        var start = (_rawNext + 15) / 16 * 16;
        _rawNext = start + bytes.Length + 16;
        var block = new RawBlock(start, bytes.Length);
        bytes.CopyTo(block.Bytes, 0);
        Array.Fill(block.Written, true);
        _rawBlocks.Add(start, block);
        return start;
    }

    /// <summary>An Int written to raw memory, as the runtime writes one through a pointer.</summary>
    void WriteRawInt(long address, long value) {
        var (block, at) = RawAccess(address, SilType.Int, 8, aligned: true);
        Forget(block, at, 8);
        BitConverter.GetBytes(value).CopyTo(block.Bytes, at);
        Array.Fill(block.Written, true, at, 8);
    }

    static class RuntimeLibc {
        [DllImport("libc", EntryPoint = "dup", SetLastError = true)]
        public static extern int Duplicate(int descriptor);
    }

    static class Ucrt {
        [DllImport("ucrtbase", EntryPoint = "_close")]
        public static extern int Close(int descriptor);

        [DllImport("ucrtbase", EntryPoint = "_dup")]
        public static extern int Duplicate(int descriptor);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
        delegate void InvalidParameter(nint expression, nint function, nint file, uint line, nuint reserved);

        [DllImport("ucrtbase", EntryPoint = "_set_thread_local_invalid_parameter_handler")]
        static extern nint SetThreadLocalInvalidParameterHandler(nint handler);

        /// <summary>Kept, so that the pointer to it C is given stays callable.</summary>
        static readonly InvalidParameter Ignored = static (_, _, _, _, _) => { };

        static readonly nint IgnoredPointer = Marshal.GetFunctionPointerForDelegate(Ignored);

        /// <summary>
        ///     A call on a descriptor with the C runtime's invalid parameter
        ///     handler, on this thread, doing nothing: to <c>_close</c> and
        ///     <c>_dup</c> a descriptor not open is one, and the default
        ///     handler ends the process at once, with nothing said (the test
        ///     host, closing a descriptor twice). The call fails with EBADF
        ///     instead, as the runtime's does (platform_win32.c).
        /// </summary>
        public static int Guarded(Func<int, int> call, int descriptor) {
            var before = SetThreadLocalInvalidParameterHandler(IgnoredPointer);
            try {
                return call(descriptor);
            } finally {
                SetThreadLocalInvalidParameterHandler(before);
            }
        }
    }

    static class Kernel32 {
        [DllImport("kernel32", SetLastError = true)]
        public static extern bool CloseHandle(nint handle);

        [DllImport("kernel32")]
        public static extern nint GetCurrentProcess();

        [DllImport("kernel32", SetLastError = true)]
        public static extern bool DuplicateHandle(nint sourceProcess, nint source, nint targetProcess, out nint target, uint access, bool inherit, uint options);
    }
}

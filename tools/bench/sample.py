#!/usr/bin/env python3
"""Where a program's processor time goes, by function: a sampling profiler for
Windows that needs neither an administrator nor anything installed (#6586).

    tools/bench/sample.py [--interval MS] [--top N] [--stacks FILE] -- <command> [argument ...]
    tools/bench/sample.py --read FILE [--top N] [--within NAME] [--callers NAME]

Runs the command and looks at each of its threads every --interval
milliseconds (default 2). A thread that ran since the last look is stopped,
its stack walked, and the processor cycles it used meanwhile are counted for
that stack: a waiting thread counts nothing, and a machine that is loaded
changes the counts little. Only the process started is looked at, not those
it starts.

It prints the functions by the cycles spent in them ("self") and in them and
what they call ("whole", a recursive function counted once). --stacks writes
every stack with its cycles, outermost function first and `;` between them
(what flame graph tools read), and --read prints the tables of such a file
again without running anything: --within only of the stacks that go through
functions whose name has NAME in it, with what is above those left out, and
--callers says who calls them.

Functions are named from the executable's `.pdb`, which has to be beside it
under the name it was built with. `sable build --release` writes none:
compiler/package.sb has a profile that does, `sable build --profile
profiling`. A function's instances of different types are different functions
here, and one inlined is its caller. What the C library says of itself
(`snwprintf_s` below every thread) is the nearest name it exports.

Linux has `perf record -g` and macOS `sample` for the same.
"""

import argparse
import collections
import ctypes
import os
import pathlib
import shutil
import subprocess
import sys
import time


# A thread that spent less since it was last looked at is asleep: what it spent
# is mostly the look, and it would be found so for ever.
MINIMUM = 150000


def record(command, interval):
    """Runs the command: (its exit code, seconds, the stacks: a tuple of names, innermost first -> cycles)."""
    from ctypes import wintypes as w

    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    ntdll = ctypes.WinDLL("ntdll")
    dbghelp = ctypes.WinDLL("dbghelp", use_last_error=True)
    kernel.GetThreadId.argtypes = [w.HANDLE]
    kernel.QueryThreadCycleTime.argtypes = [w.HANDLE, ctypes.POINTER(ctypes.c_uint64)]
    kernel.SuspendThread.argtypes = kernel.ResumeThread.argtypes = kernel.CloseHandle.argtypes = [w.HANDLE]
    kernel.SuspendThread.restype = w.DWORD
    kernel.GetThreadContext.argtypes = [w.HANDLE, ctypes.c_void_p]
    ntdll.NtGetNextThread.argtypes = [w.HANDLE, w.HANDLE, w.DWORD, w.DWORD, w.DWORD, ctypes.POINTER(w.HANDLE)]
    kernel.K32EnumProcessModules.argtypes = [w.HANDLE, ctypes.POINTER(ctypes.c_uint64), w.DWORD, ctypes.POINTER(w.DWORD)]
    winmm = ctypes.WinDLL("winmm")

    class Address(ctypes.Structure):
        _fields_ = [("offset", ctypes.c_uint64), ("segment", w.WORD), ("mode", ctypes.c_int)]

    class Frame(ctypes.Structure):
        _fields_ = [("pc", Address), ("ret", Address), ("frame", Address), ("stack", Address), ("backing", Address),
                    ("table", ctypes.c_void_p), ("params", ctypes.c_uint64 * 4), ("far", w.BOOL), ("virtual", w.BOOL),
                    ("reserved", ctypes.c_uint64 * 3), ("help", ctypes.c_uint64 * 20)]

    class Symbol(ctypes.Structure):
        _fields_ = [("size", w.ULONG), ("type", w.ULONG), ("reserved", ctypes.c_uint64 * 2), ("index", w.ULONG),
                    ("length", w.ULONG), ("base", ctypes.c_uint64), ("flags", w.ULONG), ("value", ctypes.c_uint64),
                    ("address", ctypes.c_uint64), ("register", w.ULONG), ("scope", w.ULONG), ("tag", w.ULONG),
                    ("nameLength", w.ULONG), ("maximum", w.ULONG), ("name", ctypes.c_char * 2000)]

    dbghelp.SymInitialize.argtypes = [w.HANDLE, ctypes.c_char_p, w.BOOL]
    dbghelp.SymLoadModuleEx.argtypes = [w.HANDLE, w.HANDLE, ctypes.c_char_p, ctypes.c_char_p, ctypes.c_uint64, w.DWORD, ctypes.c_void_p, w.DWORD]
    dbghelp.SymLoadModuleEx.restype = ctypes.c_uint64
    dbghelp.SymRefreshModuleList.argtypes = [w.HANDLE]
    dbghelp.SymFromAddr.argtypes = [w.HANDLE, ctypes.c_uint64, ctypes.POINTER(ctypes.c_uint64), ctypes.POINTER(Symbol)]
    dbghelp.StackWalk64.argtypes = [w.DWORD, w.HANDLE, w.HANDLE, ctypes.POINTER(Frame), ctypes.c_void_p,
                                    ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p, ctypes.c_void_p]
    table_access = ctypes.cast(dbghelp.SymFunctionTableAccess64, ctypes.c_void_p)
    module_base = ctypes.cast(dbghelp.SymGetModuleBase64, ctypes.c_void_p)
    # SYMOPT_UNDNAME | SYMOPT_DEFERRED_LOADS | SYMOPT_FAIL_CRITICAL_ERRORS
    dbghelp.SymSetOptions(0x2 | 0x4 | 0x200)

    # An x64 CONTEXT: 1232 bytes, 16-aligned, its flags at 48, rsp at 152,
    # rbp at 160 and rip at 248.
    raw = ctypes.create_string_buffer(1232 + 16)
    context = (ctypes.addressof(raw) + 15) & ~15
    flags = ctypes.c_uint32.from_address(context + 48)
    rsp, rbp, rip = (ctypes.c_uint64.from_address(context + at) for at in (152, 160, 248))

    winmm.timeBeginPeriod(1)
    began = time.perf_counter()
    child = subprocess.Popen(command)
    process = w.HANDLE(int(child._handle))
    stacks = collections.Counter()
    threads = {}
    time.sleep(0.01)
    if not dbghelp.SymInitialize(process, None, True):
        dbghelp.SymInitialize(process, None, False)
    looks = 0
    base = ctypes.c_uint64()
    cycles = ctypes.c_uint64()
    while child.poll() is None:
        if not base.value:
            # The executable is the first of a process's modules.
            kernel.K32EnumProcessModules(process, ctypes.byref(base), 8, ctypes.byref(w.DWORD()))
        if looks % 10 == 0:
            if looks in (10, 50, 500):
                dbghelp.SymRefreshModuleList(process)
            # THREAD_GET_CONTEXT | THREAD_SUSPEND_RESUME | THREAD_QUERY_INFORMATION
            previous, found = None, w.HANDLE()
            while ntdll.NtGetNextThread(process, previous, 0x8 | 0x2 | 0x40, 0, 0, ctypes.byref(found)) == 0:
                identity = kernel.GetThreadId(found)
                handle = found.value
                if identity in threads:
                    kept = threads[identity][0]
                    kernel.CloseHandle(found)
                    handle = kept
                else:
                    threads[identity] = [handle, 0]
                previous = handle
                found = w.HANDLE()
        looks += 1
        for entry in threads.values():
            handle = entry[0]
            if not kernel.QueryThreadCycleTime(handle, ctypes.byref(cycles)):
                continue
            spent = cycles.value - entry[1]
            if spent < MINIMUM:
                continue
            entry[1] = cycles.value
            if kernel.SuspendThread(handle) == 0xFFFFFFFF:
                continue
            flags.value = 0x10000B  # CONTEXT_FULL
            pcs = []
            if kernel.GetThreadContext(handle, context):
                frame = Frame()
                frame.pc.offset, frame.pc.mode = rip.value, 3
                frame.frame.offset, frame.frame.mode = rbp.value, 3
                frame.stack.offset, frame.stack.mode = rsp.value, 3
                while len(pcs) < 600 and dbghelp.StackWalk64(0x8664, process, handle, ctypes.byref(frame), context, None,
                                                             table_access, module_base, None) and frame.pc.offset:
                    pcs.append(frame.pc.offset)
            kernel.ResumeThread(handle)
            stacks[tuple(pcs)] += spent
        time.sleep(interval / 1000)
    seconds = time.perf_counter() - began
    winmm.timeEndPeriod(1)

    # The process is gone, and the symbols of a large executable are read only
    # once one is asked for: from its file, as a module of its own, whose .pdb
    # is looked for beside it.
    executable = w.HANDLE(0x5AB1E)
    file = pathlib.Path(shutil.which(command[0]) or command[0]).resolve()
    dbghelp.SymInitialize(executable, os.fsencode(file.parent), False)
    dbghelp.SymSetOptions(0x2 | 0x200)
    dbghelp.SymLoadModuleEx(executable, None, os.fsencode(file), None, base.value, 0, None, 0)
    names = {}

    def name(address):
        if address not in names:
            symbol = Symbol()
            symbol.size, symbol.maximum = 88, 1990
            off = ctypes.c_uint64()
            known = any(dbghelp.SymFromAddr(handle, address, ctypes.byref(off), ctypes.byref(symbol)) for handle in (executable, process))
            names[address] = symbol.name.decode("utf-8", "replace").replace(";", ",") if known else "?"
        return names[address]

    named = collections.Counter()
    for pcs, spent in stacks.items():
        # A return address is the instruction after the call.
        named[tuple(name(pc - 1 if at else pc) for at, pc in enumerate(pcs)) or ("?",)] += spent
    return child.returncode, seconds, named


def read(path):
    stacks = collections.Counter()
    for line in pathlib.Path(path).read_text(encoding="utf-8").splitlines():
        stack, _, spent = line.rpartition(" ")
        stacks[tuple(reversed(stack.split(";")))] += int(spent)
    return stacks


def show(stacks, top, within, callers):
    total = sum(stacks.values())
    if within:
        kept = collections.Counter()
        for stack, spent in stacks.items():
            outermost = max((at for at, name in enumerate(stack) if within in name), default=-1)
            if outermost >= 0:
                kept[stack[:outermost + 1]] += spent
        stacks = kept
    print(f"{sum(stacks.values()) / 1e9:.2f} billion cycles" + (f" of {total / 1e9:.2f} within '{within}'" if within else ""))
    if callers:
        by = collections.Counter()
        for stack, spent in stacks.items():
            for at in range(len(stack) - 1, -1, -1):
                if callers in stack[at]:
                    by[(stack[at], stack[at + 1] if at + 1 < len(stack) else "-")] += spent
                    break
        for (called, caller), spent in by.most_common(top):
            print(f"{spent / total:7.2%}  {called[:90]}  from  {caller[:110]}")
        return
    self_of, whole = collections.Counter(), collections.Counter()
    for stack, spent in stacks.items():
        self_of[stack[0]] += spent
        for name in set(stack):
            whole[name] += spent
    for title, counts in (("self", self_of), ("whole", whole)):
        print(f"\n{title}")
        for name, spent in counts.most_common(top):
            print(f"{spent / total:7.2%}  {name[:170]}")


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--interval", type=float, default=2, help="milliseconds between looks (default 2)")
    parser.add_argument("--top", type=int, default=40, help="how many functions each table has (default 40)")
    parser.add_argument("--stacks", help="write the stacks to this file")
    parser.add_argument("--read", help="run nothing: print the tables of a file of --stacks")
    parser.add_argument("--within", help="only what runs in functions whose name has this in it")
    parser.add_argument("--callers", help="who calls the functions whose name has this in it")
    parser.add_argument("command", nargs="*", help="the command to run, after --")
    options = parser.parse_args()
    sys.stdout.reconfigure(encoding="utf-8")
    code = 0
    if options.read:
        stacks = read(options.read)
    else:
        if os.name != "nt":
            sys.exit("sample: Windows only; use 'perf record -g' on Linux and 'sample' on macOS")
        if not options.command:
            parser.error("no command to run")
        code, seconds, stacks = record(options.command, options.interval)
        print(f"exit code {code} after {seconds:.2f} s")
        if options.stacks:
            lines = [f"{';'.join(reversed(stack))} {spent}\n" for stack, spent in stacks.most_common()]
            pathlib.Path(options.stacks).write_text("".join(lines), encoding="utf-8", newline="\n")
    show(stacks, options.top, options.within, options.callers)
    sys.exit(code)


if __name__ == "__main__":
    main()

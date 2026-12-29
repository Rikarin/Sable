"""What a command costs: wall time, processor time, memory and bytes read and
written, those of every process it starts among them (#6586;
tools/bench/commands.py and tools/selfhost/baseline.py run this).

    from spent import run
    cost = run(["sable", "check"], cwd=..., environment=...)
    cost.wall, cost.processor   # milliseconds
    cost.peak                   # megabytes: the command's own process
    cost.tree                   # megabytes committed at once by all of them, or None
    cost.read, cost.written     # megabytes, or None
    cost.processes              # how many ran, or None
    cost.code, cost.output

On Windows the processes are held in a job object, which counts all that ran
in it. The system counts processor time there by its tick, 15.6 ms, so that of
the command's own process is worked out from the cycles it used, which are
exact; of the processes it starts it is by the tick. On POSIX the times are
wait4's, which has those of the processes the command waited for, and `peak`
is of the largest one of them all; what is None is not known there.
"""

import collections
import os
import subprocess
import sys
import threading
import time

Cost = collections.namedtuple("Cost", "wall processor peak tree read written processes code output")
MEGABYTE = 1024 * 1024

if os.name == "nt":
    import ctypes
    import winreg
    from ctypes import wintypes as w

    _kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    _ntdll = ctypes.WinDLL("ntdll")
    _kernel.CreateJobObjectW.restype = w.HANDLE
    _kernel.CreateJobObjectW.argtypes = [ctypes.c_void_p, w.LPCWSTR]
    _kernel.AssignProcessToJobObject.argtypes = [w.HANDLE, w.HANDLE]
    _kernel.QueryInformationJobObject.argtypes = [w.HANDLE, ctypes.c_int, ctypes.c_void_p, w.DWORD, ctypes.c_void_p]
    _kernel.TerminateJobObject.argtypes = [w.HANDLE, w.UINT]
    _kernel.CloseHandle.argtypes = [w.HANDLE]
    _kernel.QueryProcessCycleTime.argtypes = [w.HANDLE, ctypes.POINTER(ctypes.c_uint64)]
    _kernel.GetProcessTimes.argtypes = [w.HANDLE, *[ctypes.POINTER(w.FILETIME)] * 4]
    _kernel.K32GetProcessMemoryInfo.argtypes = [w.HANDLE, ctypes.c_void_p, w.DWORD]
    _ntdll.NtResumeProcess.argtypes = [w.HANDLE]
    _CREATE_SUSPENDED = 0x4

    class _Limits(ctypes.Structure):  # JOBOBJECT_EXTENDED_LIMIT_INFORMATION
        _fields_ = [("times", ctypes.c_int64 * 2), ("flags", w.DWORD), ("sets", ctypes.c_size_t * 2), ("active", w.DWORD),
                    ("affinity", ctypes.c_size_t), ("priority", w.DWORD), ("scheduling", w.DWORD), ("io", ctypes.c_uint64 * 6),
                    ("processLimit", ctypes.c_size_t), ("jobLimit", ctypes.c_size_t), ("peakProcess", ctypes.c_size_t), ("peakJob", ctypes.c_size_t)]

    class _Accounting(ctypes.Structure):  # JOBOBJECT_BASIC_AND_IO_ACCOUNTING_INFORMATION
        _fields_ = [("user", ctypes.c_int64), ("kernel", ctypes.c_int64), ("periodUser", ctypes.c_int64), ("periodKernel", ctypes.c_int64),
                    ("faults", w.DWORD), ("processes", w.DWORD), ("active", w.DWORD), ("terminated", w.DWORD), ("io", ctypes.c_uint64 * 6)]

    class _Memory(ctypes.Structure):  # PROCESS_MEMORY_COUNTERS
        _fields_ = [("size", w.DWORD), ("faults", w.DWORD), ("peakSet", ctypes.c_size_t), ("rest", ctypes.c_size_t * 7)]

    with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"HARDWARE\DESCRIPTION\System\CentralProcessor\0") as _key:
        _cycles_a_millisecond = winreg.QueryValueEx(_key, "~MHz")[0] * 1000


def run(command, cwd=None, environment=None, limit=1200):
    """Runs a command to its end and says what it cost. One that runs for more
    than `limit` seconds is ended, with all it started, and TimeoutError raised."""
    command = [str(each) for each in command]
    return (_windows if os.name == "nt" else _posix)(command, cwd, environment, limit)


def _windows(command, cwd, environment, limit):
    job = _kernel.CreateJobObjectW(None, None)
    try:
        began = time.perf_counter()
        # Suspended until it is in the job, so that nothing it starts is missed.
        child = subprocess.Popen(command, cwd=cwd, env=environment, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, creationflags=_CREATE_SUSPENDED)
        handle = int(child._handle)
        if not _kernel.AssignProcessToJobObject(job, handle):
            child.kill()
            raise ctypes.WinError(ctypes.get_last_error())
        _ntdll.NtResumeProcess(handle)
        try:
            output, _ = child.communicate(timeout=limit)
        except subprocess.TimeoutExpired:
            _kernel.TerminateJobObject(job, 1)
            child.communicate()
            raise TimeoutError(f"ended after {limit} s: {' '.join(command)}") from None
        wall = (time.perf_counter() - began) * 1000
        accounting, limits, memory, cycles = _Accounting(), _Limits(), _Memory(), ctypes.c_uint64()
        _kernel.QueryInformationJobObject(job, 8, ctypes.byref(accounting), ctypes.sizeof(accounting), None)
        _kernel.QueryInformationJobObject(job, 9, ctypes.byref(limits), ctypes.sizeof(limits), None)
        memory.size = ctypes.sizeof(memory)
        _kernel.K32GetProcessMemoryInfo(handle, ctypes.byref(memory), memory.size)
        _kernel.QueryProcessCycleTime(handle, ctypes.byref(cycles))
        times = [w.FILETIME() for _ in range(4)]
        _kernel.GetProcessTimes(handle, *(ctypes.byref(each) for each in times))
        own = sum((each.dwHighDateTime << 32) | each.dwLowDateTime for each in times[2:])
        others = max(0, accounting.user + accounting.kernel - own) / 10_000
        return Cost(wall, cycles.value / _cycles_a_millisecond + others, memory.peakSet / MEGABYTE, limits.peakJob / MEGABYTE,
                    accounting.io[3] / MEGABYTE, accounting.io[4] / MEGABYTE, accounting.processes, child.returncode, output)
    finally:
        _kernel.CloseHandle(job)


def _posix(command, cwd, environment, limit):
    began = time.perf_counter()
    child = subprocess.Popen(command, cwd=cwd, env=environment, stdin=subprocess.DEVNULL, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, start_new_session=True)
    late = threading.Event()

    def end():
        late.set()
        os.killpg(child.pid, 9)

    timer = threading.Timer(limit, end)
    timer.start()
    try:
        output = child.stdout.read()
        _, status, usage = os.wait4(child.pid, 0)
    finally:
        timer.cancel()
        child.stdout.close()
    wall = (time.perf_counter() - began) * 1000
    child.returncode = os.waitstatus_to_exitcode(status)
    if late.is_set():
        raise TimeoutError(f"ended after {limit} s: {' '.join(command)}")
    # Bytes on macOS, kilobytes elsewhere.
    peak = usage.ru_maxrss / (MEGABYTE if sys.platform == "darwin" else 1024)
    return Cost(wall, (usage.ru_utime + usage.ru_stime) * 1000, peak, None, None, None, None, child.returncode, output)

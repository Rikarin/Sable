"""A program run with a time limit, and ended with all it has started: what
tools/compiler-tests.py and tools/library-tests.py run theirs with.

    sys.path.append(str(<the repository>/tools))
    import process_tree
    done = process_tree.run([...], 60, cwd=...)  # subprocess.TimeoutExpired past it
    program = process_tree.Program([...], stdout=subprocess.PIPE)
    program.end()

A program runs in a job object on Windows and in a session of its own
elsewhere, and only what is in it is ever ended: never a process by a number
that another may have been given since. What a program detached on purpose (a
session of its own on POSIX, out of the job on Windows) is not in it. Nor is
anything ended that a program leaves running as it ends by itself.
"""

import os
import subprocess
import threading

# Seconds for what was ended to be gone, and for its output to come to an end.
ENDING = 30

_running = set()
_lock = threading.Lock()
_stopped = False


def _windows():
    import ctypes
    from ctypes import wintypes
    kernel = ctypes.WinDLL("kernel32", use_last_error=True)
    kernel.CreateJobObjectW.restype = wintypes.HANDLE
    kernel.CreateJobObjectW.argtypes = [ctypes.c_void_p, wintypes.LPCWSTR]
    kernel.SetInformationJobObject.argtypes = [wintypes.HANDLE, ctypes.c_int, ctypes.c_void_p, wintypes.DWORD]
    kernel.AssignProcessToJobObject.argtypes = [wintypes.HANDLE, wintypes.HANDLE]
    kernel.TerminateJobObject.argtypes = [wintypes.HANDLE, wintypes.UINT]
    kernel.CloseHandle.argtypes = [wintypes.HANDLE]
    system = ctypes.WinDLL("ntdll")
    system.NtResumeProcess.argtypes = [wintypes.HANDLE]
    return ctypes, kernel, system


class _Limits:
    """JOBOBJECT_EXTENDED_LIMIT_INFORMATION with a flag alone: a program may
    start one outside the job where it asks to (CREATE_BREAKAWAY_FROM_JOB)."""
    CLASS = 9
    BREAKAWAY_OK = 0x800

    @classmethod
    def set(cls, ctypes, kernel, job):
        pointer = ctypes.sizeof(ctypes.c_void_p)
        limits = (ctypes.c_char * (144 if pointer == 8 else 112))()
        # After the two times of 8 bytes: LimitFlags.
        ctypes.c_uint32.from_buffer(limits, 16).value = cls.BREAKAWAY_OK
        return kernel.SetInformationJobObject(job, cls.CLASS, limits, len(limits))


class Program(subprocess.Popen):
    """subprocess.Popen, whose `end` ends what the program started too."""

    job = None

    def __init__(self, arguments, **options):
        if os.name != "nt":
            super().__init__(arguments, start_new_session=True, **options)
        else:
            # Held until it is in its job, so that nothing it starts is outside.
            suspended = 0x4
            super().__init__(arguments, creationflags=options.pop("creationflags", 0) | suspended, **options)
            try:
                self._hold()
            except BaseException:
                self.kill()
                raise
        with _lock:
            _running.add(self)
            stopped = _stopped
        if stopped:
            self.end()
            raise RuntimeError("the run was stopped")

    def _hold(self):
        ctypes, kernel, system = _windows()
        self.job = kernel.CreateJobObjectW(None, None)
        if not self.job or not _Limits.set(ctypes, kernel, self.job) or not kernel.AssignProcessToJobObject(self.job, int(self._handle)):
            raise ctypes.WinError(ctypes.get_last_error())
        if system.NtResumeProcess(int(self._handle)) != 0:
            raise OSError("the program could not be let run")

    def end(self):
        """Ends the program, if it still runs, and all that it started."""
        if os.name == "nt":
            with _lock:
                if self.job:
                    _windows()[1].TerminateJobObject(self.job, 1)
        elif self._holds_its_group():
            try:
                os.killpg(self.pid, 9)
            except OSError:
                pass
        try:
            self.wait(timeout=ENDING)
        except subprocess.TimeoutExpired:
            pass
        self.leave()

    def _holds_its_group(self):
        """Whether the group of the program's number is still its own: one that
        was waited for has given its number back, which no process is given
        while a process of the group lives."""
        if self.returncode is None:
            return True
        try:
            os.kill(self.pid, 0)
        except ProcessLookupError:
            return True
        except OSError:
            pass
        return False

    def leave(self):
        """Lets go of a program that ended, and of what it left running."""
        with _lock:
            _running.discard(self)
            if self.job:
                _windows()[1].CloseHandle(self.job)
                self.job = None


def run(arguments, limit, input=None, cwd=None, env=None):
    """The program's subprocess.CompletedProcess, its output and its error as
    bytes. It is given no input rather than the caller's. Past so many seconds
    it is ended with all it started, and subprocess.TimeoutExpired raised, which has
    what it wrote; also
    where only its output is still held open, by a program it left."""
    program = Program(arguments, cwd=cwd, env=env, stdin=subprocess.DEVNULL if input is None else subprocess.PIPE,
                      stdout=subprocess.PIPE, stderr=subprocess.PIPE)
    try:
        out, error = program.communicate(input, timeout=limit)
    except BaseException as e:
        program.end()
        try:
            said = program.communicate(timeout=ENDING)
            if isinstance(e, subprocess.TimeoutExpired):
                e.output, e.stderr = said
        except (subprocess.TimeoutExpired, OSError, ValueError):
            pass  # held by one that left the tree: not waited for
        raise
    program.leave()
    return subprocess.CompletedProcess(arguments, program.returncode, out, error)


def stop():
    """Ends every program that runs, and lets no other start: for a script that
    is interrupted, as a session of its own is not told of Ctrl-C."""
    global _stopped
    with _lock:
        _stopped = True
        running = list(_running)
    for program in running:
        program.end()

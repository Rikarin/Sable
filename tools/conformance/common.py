"""What the suites' scripts share: building the Sable program that answers
for the library, and asking it; and a server of a suite's, run while its
clients are."""

import argparse
import contextlib
import pathlib
import re
import socket
import subprocess
import sys
import tempfile
import threading
import time

ROOT = pathlib.Path(__file__).resolve().parents[2]
sys.path.append(str(ROOT / "tools"))
import process_tree  # noqa: E402
import sable_executable  # noqa: E402


def write_utf8():
    """A failed case has letters that Windows' code page, which a pipe is
    given, has not: what does not fit would end the script at the first."""
    for stream in (sys.stdout, sys.stderr):
        if hasattr(stream, "reconfigure"):
            stream.reconfigure(encoding="utf-8", errors="backslashreplace")


write_utf8()


def parser(documentation):
    """A script's arguments, of which --help shows the script's documentation:
    what it does not know, or is not given, ends it with its usage and 2."""
    return argparse.ArgumentParser(description=documentation, formatter_class=argparse.RawDescriptionHelpFormatter)


def sable():
    """The command that runs this repository's compiler (tools/sable_executable.py)."""
    return [sable_executable.sable(None)]


def build(program):
    """The program built, optimized; the executable's path. It is gone when
    the script ends."""
    directory = tempfile.TemporaryDirectory(prefix="sable-conformance-")
    build.kept.append(directory)
    output = pathlib.Path(directory.name) / program.stem
    subprocess.run(sable() + ["build", str(program), "-o", str(output)], check=True, cwd=directory.name)
    return output


build.kept = []


def ask(executable, lines):
    """The program's answers, a line each, to the lines of requests."""
    text = "".join(line + "\n" for line in lines)
    done = subprocess.run([str(executable)], input=text.encode(), stdout=subprocess.PIPE)
    answers = done.stdout.decode().split("\n")[:-1]
    if done.returncode != 0 or len(answers) != len(lines):
        at = lines[len(answers)][:300] if len(answers) < len(lines) else "the end"
        sys.exit(f"{executable} ended with {done.returncode} after {len(answers)} of {len(lines)} answers, at: {at}")
    return answers


def free_ports(count, kind=socket.SOCK_STREAM):
    """Ports of 127.0.0.1 that were free, each another: all are held till the
    last is taken."""
    with contextlib.ExitStack() as held:
        sockets = [held.enter_context(socket.socket(socket.AF_INET, kind)) for _ in range(count)]
        for each in sockets:
            each.bind(("127.0.0.1", 0))
        return [each.getsockname()[1] for each in sockets]


def first_line(process, seconds):
    """The first line the program writes, "" where it wrote none before it
    ended; None if it wrote none in time. The rest of what it says is read, so
    that its pipe never fills."""
    lines, came = [], threading.Event()

    def read():
        with process.stdout as said:
            lines.append(said.readline())
            came.set()
            while said.read(1 << 16):
                pass

    threading.Thread(target=read, daemon=True).start()
    return lines[0].decode(errors="replace").strip() if came.wait(seconds) else None


def wait_until_listening(port, process, deadline, what):
    """Waits for the program to listen, till time.monotonic() is the
    deadline: Windows does not refuse a connection at once, so that a count of
    tries is no limit of time."""
    while (left := deadline - time.monotonic()) > 0:
        if process.poll() is not None:
            sys.exit(f"{what} ended with {process.returncode} before it listened")
        try:
            with socket.create_connection(("127.0.0.1", port), timeout=min(left, 0.5)):
                return
        except OSError:
            time.sleep(0.1)
    sys.exit(f"nothing listened on {port}")


def stop(process):
    """Ends the server, with what it started, and waits for it, so that its
    program can be removed."""
    process.terminate()
    try:
        process.wait(timeout=60)
    except subprocess.TimeoutExpired:
        pass
    process.end()


@contextlib.contextmanager
def serving(command, ports, what="the server", seconds=60, says_line=False, tells=False, **options):
    """The program run, from when it listens on each port to the end of the
    `with`, which is given the first line it writes where it says one. It ends
    the script if it does not in so many seconds, and is stopped however that
    goes. Where it `tells`, what it writes to its standard error is shown if
    it ends before it is stopped, and else left out."""
    errors = tempfile.TemporaryFile() if tells else None
    if tells:
        options["stderr"] = errors
    if says_line:
        options["stdout"] = subprocess.PIPE
    process = process_tree.Program(command, **options)
    try:
        deadline = time.monotonic() + seconds
        line = first_line(process, seconds) if says_line else None
        if says_line and line is None:
            sys.exit(f"{what} said nothing in {seconds} s")
        for port in ports:
            wait_until_listening(port, process, deadline, what)
        yield line
    finally:
        ended = process.poll()
        stop(process)
        if errors is not None:
            with errors:
                errors.seek(0)
                if ended is not None:
                    print(f"{what} ended with {ended} by itself: " + (errors.read().decode(errors="replace").strip() or "it said nothing"), file=sys.stderr, flush=True)


# Whose NIST's files are, by the names CAVP's archives and ACVP's directories
# give them: crypto/run.py and ciphers/run.py may be given one directory.
NIST = {
    "crypto": re.compile(r"(SHA3_\d+|SHA512_\d+|SHA\d+|SHAKE\d+|HMAC)[^-]*|(SHA1|SHA2|SHA3|SHAKE|HMAC|KMAC)-.*|KDA-HKDF-.*|PBKDF-.*"),
    "ciphers": re.compile(r"gcm.*|(DVPT|VADT|VNT|VPT|VTT)\d+|KWP?_A[DE]_\d+(_inv)?|(ECB|CBC|CFB128|CFB8|CFB1|OFB)[A-Za-z]+\d{3}|"
                          r"ACVP-AES-(GCM|CCM|CBC|CTR|ECB|CFB8|CFB128|KW|KWP)-1\.0"),
}


def nist_name(path):
    """What names a file of NIST's: ACVP-Server's own have their directory's name."""
    return path.parent.name if path.stem == "internalProjection" else path.stem


def nist_files(tally, suite, script, paths):
    """Those of the paths that are the script's, a key of NIST. The other
    script's are passed over; one that is neither's is said, as a skip."""
    own = []
    for path in paths:
        whose = next((key for key, names in NIST.items() if names.fullmatch(nist_name(path))), None)
        if whose == script:
            own.append(path)
        elif whose is None:
            print(f"{suite}: {path} is no file of these suites, by its name")
            tally.absent(suite, "of a name that no script knows")
    return own


def require(files):
    """Ends the script where a file it needs is not there, naming each: a run
    of the others alone would pass."""
    gone = [str(file) for file in files if not file.exists()]
    if gone:
        sys.exit("\n".join([f"{len(gone)} files of the suite are not there, and nothing was run:", *(f"    {file}" for file in gone)]))


def missed(names, outcomes):
    """Says of each case `--pick` named and `outcomes` has not as "passed"
    what became of it, and whether there is one."""
    gone = [name for name in names if outcomes.get(name) != "passed"]
    for name in gone:
        print(f"--pick {name}: {outcomes.get(name, 'not found')}")
    return bool(gone)


class Tally:
    """Counts what passed, failed, failed as it is known to and was skipped,
    by the part of a suite."""

    def __init__(self):
        write_utf8()
        self.parts = {}
        self.expected = {}
        self.shown = 0
        self.not_there = 0

    def part(self, name):
        return self.parts.setdefault(name, [0, 0, {}])

    def check(self, part, passed, describe):
        counts = self.part(part)
        counts[0 if passed else 1] += 1
        if not passed and self.shown < 200:
            self.shown += 1
            print(f"FAIL {part}: {describe}")

    def known(self, part, passed, reason, describe):
        """A case run though it is listed as one that fails, for the reason:
        counted so where it does. One that passes fails the script, which is
        to list it no more."""
        if passed:
            self.check(part, False, f"{describe}: passes, and is listed as one that does not: {reason}. Take it out of the list")
            return
        self.part(part)
        reasons = self.expected.setdefault(part, {})
        reasons[reason] = reasons.get(reason, 0) + 1

    def skip(self, part, reason):
        reasons = self.part(part)[2]
        reasons[reason] = reasons.get(reason, 0) + 1

    def absent(self, suite, why="not there"):
        """A suite of the script's whose data was not found: said, as a skip,
        and no case of a run that has no other (finish)."""
        self.skip(suite, why)
        self.not_there += 1

    def suites(self, asked, functions):
        """Runs each suite's function, by its name, which puts its cases in
        `asked` or skips them; one that does neither is not there."""
        for name, function in functions.items():
            before = len(asked), self.count()
            function()
            if (len(asked), self.count()) == before:
                self.absent(name)

    def count(self):
        return sum(passed + failed + sum(skipped.values()) for passed, failed, skipped in self.parts.values()) + sum(sum(reasons.values()) for reasons in self.expected.values())

    def finish(self, otherwise=False):
        """Says the counts, and ends the script: with 1 if a case failed, if
        none was found, as where the data is at another path, or if what else
        the script was to do did not work (`otherwise`)."""
        width = max((len(name) for name in self.parts), default=0)
        total = [0, 0, 0, 0]

        def line(name, passed, failed, known, skipped, reasons=""):
            listed = f"  {known:5} known to fail" if self.expected else ""
            print(f"{name:{width}}  {passed:6} passed  {failed:4} failed{listed}  {skipped:5} skipped" + (f"  ({reasons})" if reasons else ""))

        for name, (passed, failed, skipped) in sorted(self.parts.items()):
            known = self.expected.get(name, {})
            reasons = "; ".join(f"{count} {reason}" for reason, count in [*sorted(known.items()), *sorted(skipped.items())])
            counts = [passed, failed, sum(known.values()), sum(skipped.values())]
            line(name, *counts, reasons)
            total = [a + b for a, b in zip(total, counts)]
        line("all", *total)
        nothing = self.count() == self.not_there
        if nothing:
            print("no case was found: is the data where the script was told, and is what it was asked for there?")
        sys.exit(1 if total[1] or nothing or otherwise else 0)

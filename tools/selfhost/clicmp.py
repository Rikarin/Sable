#!/usr/bin/env python3
"""The command line of the compiler in Sable held to the C# driver's.

    python -I tools/selfhost/clicmp.py --candidate <sable> [--reference <sable>]
        [--jobs N] [--timeout S] [--only <command>]... [--keep-going] [--list]
        [--coverage-only] [--work <dir>] [--keep]

Every command of the C# driver and each of its options, as the driver
itself lists them ('sable completions bash', which is made from each
command's usage, and its global options), is the inventory; it is taken
from the reference on every run, so that it cannot fall behind. The
handling before a command is dispatched (Program.cs: no command, '--help',
'help <command>', '-V', '-generics=', an unknown command, '--') is listed
here, under the command 'program'; the global options under 'global'.

The cases are tools/selfhost/clicases.toml: for each (command, option) pair
at least one, with the fixture it needs (tools/selfhost/clifixtures, or
files of the repository), and for every command these, made here: the
command alone, '--help', 'help <command>' and an unknown option. A pair of
the inventory that no case covers is an error, listed, and the exit
status is 2 whatever the comparison found: the point of the tool.

Each case is run by the reference and then by the candidate in the same
fresh directory under the repository's target/clicmp/ (the port finds
lib/ from the nearest directory above it), with $SABLE_HOME a fresh
directory inside it, and the two compared: standard output, standard
error, the exit status and every file the case left, byte for byte, but
for the masks clicases.toml lists, each with its reason. A case whose
candidate refuses as not ported (says 'not ported', or answers with the
port's own top-level usage) is counted as such, not as a difference.

The report is a table, command by option: same, differs (the case, and
the first differing line of each side), not ported, or skipped (why),
then the totals. '--keep-going' reports every difference (by default the
run stops at the first). Exit status: 0 when nothing differs, 1 when
something does, 2 when the coverage check fails or the tool cannot run.
"""

import argparse
import concurrent.futures
import fnmatch
import os
import re
import shlex
import shutil
import signal
import socket
import subprocess
import sys
import threading
import time
import tomllib

ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
HERE = os.path.join(ROOT, "tools", "selfhost")
CASES = os.path.join(HERE, "clicases.toml")
FIXTURES = os.path.join(HERE, "clifixtures")
EXE = ".exe" if os.name == "nt" else ""

# Program.cs's handling before dispatch, as (command, option) pairs: not in
# any usage, so listed here; Program.cs is read to check that each is still
# there (a line of it that the key names).
PROGRAM = {
    "(none)": "rest.Length == 0",
    "-h": '"-h" or "--help"',
    "--help": '"-h" or "--help"',
    "help": 'rest is ["help"]',
    "help <command>": 'rest is ["help", var topic]',
    "help <unknown>": "Command.Find(topic) is not { } helped",
    "<unknown command>": "Command.Find(rest[0]) is not { } command",
    "<command> -h": 'rest[1] is "-h" or "--help"',
    "-V": '"-V" or "--version"',
    "--version": '"-V" or "--version"',
    "-generics=": '"-generics="',
    "--generics=": '"--generics="',
    "--": '"--"',
}

# What every command gets without a case of its own: (option, arguments).
GENERATED = [
    ("(none)", []),
    ("--help", ["--help"]),
    ("help <command>", None),
    ("(unknown option)", ["--no-such-option"]),
]

# The first bytes of a native binary: PE, a COFF object for x86_64 or
# arm64 (and a big one), an archive, a PDB, ELF, Mach-O, wasm, LLVM bitcode
# (what an LTO build's objects are).
NATIVE = [b"MZ", b"\0\0\xff\xff", b"\x64\x86", b"\x64\xaa", b"!<arch>\n", b"Microsoft C/C++ MSF",
          b"\x7fELF", b"\xcf\xfa\xed\xfe", b"\xca\xfe\xba\xbe", b"\0asm",
          b"BC\xc0\xde", b"\xde\xc0\x17\x0b"]

# The candidate's ways of refusing what is not ported: a message saying so,
# ("is not ported", "... by this compiler yet (#496)"), or the top-level
# usage of compiler/src/main.sb for a command it does not
# dispatch at all.
REFUSED = [re.compile(r"not ported|this compiler yet \(#496\)"), re.compile(r"^usage: sable dump tokens\|tree", re.M)]


# --------------------------------------------------------------------------
# The inventory


def run_quiet(command, **kwargs):
    return subprocess.run(command, capture_output=True, text=True, encoding="utf-8", errors="replace", **kwargs)


def inventory(reference):
    """{command: [option...]} and the global options, from 'sable completions bash'."""
    found = run_quiet([reference, "completions", "bash"], cwd=ROOT, env=clean_environment(None))
    if found.returncode != 0:
        sys.exit(f"clicmp: '{reference} completions bash' failed:\n{found.stderr}")
    lines = re.findall(r'^\s+("?[\w-]*"?)\) words="([^"]*)" ;;$', found.stdout, re.M)
    commands = {}
    global_flags = None
    for name, words in lines:
        words = words.split()
        if name == '""':
            global_flags = words[words.index("help") + 1:]
        elif name != "help":
            commands[name] = words
    if global_flags is None or not commands:
        sys.exit("clicmp: cannot read the commands from 'sable completions bash'")
    options = {}
    for name, words in commands.items():
        # The command's own options come first, then the global ones it
        # did not name itself (CompletionsCommand: Concat, then Distinct).
        for k in range(len(words) + 1):
            own = words[:k]
            if words[k:] == [g for g in global_flags if g not in own]:
                options[name] = own
                break
        else:
            sys.exit(f"clicmp: cannot tell {name}'s own options from the global ones: {words}")
    program = open(os.path.join(ROOT, "src", "Sable.Driver", "Program.cs"), encoding="utf-8").read()
    for key, text in PROGRAM.items():
        if text not in program:
            sys.exit(f"clicmp: Program.cs no longer has '{text}' ({key}): update PROGRAM in clicmp.py")
    return options, global_flags


def pairs(options, global_flags):
    """Every (command, option) the cases must cover."""
    result = [("program", key) for key in PROGRAM]
    result += [("global", flag) for flag in global_flags]
    for command, own in options.items():
        result += [(command, option) for option, _ in GENERATED]
        result += [(command, option) for option in own]
    return result


GLOBAL_WITH_VALUE = {"--color", "--message-format", "-j", "--jobs"}


def covered(args, options, global_flags):
    """The (command, option) pairs a command line covers."""
    found = set()
    rest = []  # what Program.cs leaves for the command
    every = []  # the same with the global options in it: a command may name one too (fuzz -j)
    i = 0
    while i < len(args):
        argument = args[i]
        if argument == "--":
            rest += args[i:]
            every += args[i:]
            break
        name = argument.split("=", 1)[0]
        if argument.startswith("-j") and argument[2:].isdigit():
            name = "-j"
        if name in global_flags:
            found.add(("global", name))
            if name not in ("-h", "--help", "-V", "--version"):
                every.append(argument)
                if argument == name and name in GLOBAL_WITH_VALUE and i + 1 < len(args):
                    i += 1
                    every.append(args[i])
                i += 1
                continue
        if argument.startswith("-generics=") or argument.startswith("--generics="):
            found.add(("program", name + "="))
            i += 1
            continue
        rest.append(argument)
        every.append(argument)
        i += 1
    if "--" in args:
        found.add(("program", "--"))
    if not rest or rest[0] == "--":
        found.add(("program", "(none)"))
        return found
    command = rest[0]
    if command in ("-h", "--help"):
        found.add(("program", command))
    elif command in ("-V", "--version"):
        found.add(("program", command))
    elif command == "help":
        if len(rest) == 1:
            found.add(("program", "help"))
        elif rest[1] in options:
            found.add(("program", "help <command>"))
            found.add((rest[1], "help <command>"))
        else:
            found.add(("program", "help <unknown>"))
    elif command not in options:
        found.add(("program", "<unknown command>"))
    else:
        own = options[command]
        if len(rest) == 1:
            found.add((command, "(none)"))
        if len(rest) > 1 and rest[1] in ("-h", "--help"):
            found.add(("program", "<command> -h"))
            found.add((command, "--help"))
        for argument in every[every.index(command) + 1:]:
            for option in own:
                if argument == option or argument.startswith(option + "=") or (
                        argument.startswith("-j") and argument[2:].isdigit() and option == "-j"):
                    found.add((command, option))
            if argument == "--no-such-option":
                found.add((command, "(unknown option)"))
    return found


# --------------------------------------------------------------------------
# The cases


class Case:
    def __init__(self, number, args, settings):
        self.number = number
        self.text = args
        self.args = shlex.split(args)
        self.fixture = settings.get("fixture")
        self.fixtures = settings.get("fixtures", [])
        self.copy = settings.get("copy", [])
        self.cwd = settings.get("cwd", ".")
        self.setup = settings.get("setup", [])
        self.env = settings.get("env", {})
        self.stdin = settings.get("stdin", "")
        self.timeout = settings.get("timeout")
        self.kill_after = settings.get("kill_after")
        self.server = settings.get("server", False)
        self.masks = settings.get("masks", [])
        self.skip = settings.get("skip")
        self.covers = [tuple(c.split(" ", 1)) for c in settings.get("covers", [])]
        self.needs = settings.get("needs", [])
        self.name = args if not self.fixture and not self.fixtures else f"{args}  [{self.fixture or ','.join(self.fixtures)}]"

    def directory(self, work):
        return os.path.join(work, f"c{self.number:04d}")


def load_cases(options):
    with open(CASES, "rb") as f:
        table = tomllib.load(f)
    cases = []
    for group in table.get("group", []):
        settings = {k: v for k, v in group.items() if k != "cases"}
        for entry in group["cases"]:
            if isinstance(entry, str):
                cases.append(Case(len(cases) + 1, entry, settings))
            else:
                merged = dict(settings)
                merged.update(entry)
                cases.append(Case(len(cases) + 1, entry["args"], merged))
    # Each command alone, with --help, through 'help', and with an unknown
    # option: in an empty directory.
    for command in options:
        for option, args in GENERATED:
            line = f"help {command}" if args is None else " ".join([command] + args)
            cases.append(Case(len(cases) + 1, line, {}))
    masks = {mask["name"]: mask for mask in table.get("mask", [])}
    for case in cases:
        for name in case.masks:
            if name not in masks or masks[name].get("always"):
                sys.exit(f"clicmp: case '{case.text}' names mask '{name}', which is not an opt-in mask of clicases.toml")
    return cases, masks


# --------------------------------------------------------------------------
# Running


def clean_environment(home):
    environment = {k: v for k, v in os.environ.items() if not k.upper().startswith("SABLE_")}
    for name in ("NO_COLOR", "BROWSER", "CC"):
        environment.pop(name, None)
    if home is not None:
        environment["SABLE_HOME"] = home
    true = shutil.which("true")
    if true:
        # 'sable doc --open' opens nothing.
        environment["BROWSER"] = true
    return environment


def free_port():
    with socket.socket() as s:
        s.bind(("127.0.0.1", 0))
        return s.getsockname()[1]


def kill_tree(process):
    if os.name == "nt":
        subprocess.run(["taskkill", "/F", "/T", "/PID", str(process.pid)], capture_output=True)
    else:
        try:
            os.killpg(process.pid, signal.SIGKILL)
        except ProcessLookupError:
            pass


def execute(command, cwd, environment, stdin, timeout, kill_after=None):
    """(stdout bytes, stderr bytes, exit status or 'timeout'/'killed')."""
    extra = {"start_new_session": True} if os.name != "nt" else {"creationflags": subprocess.CREATE_NEW_PROCESS_GROUP}
    process = subprocess.Popen(command, cwd=cwd, env=environment, stdin=subprocess.PIPE,
                               stdout=subprocess.PIPE, stderr=subprocess.PIPE, **extra)
    limit = kill_after if kill_after else timeout
    try:
        out, err = process.communicate(stdin.encode("utf-8"), timeout=limit)
        return out, err, process.returncode
    except subprocess.TimeoutExpired:
        kill_tree(process)
        out, err = process.communicate()
        return out, err, "killed" if kill_after else "timeout"


class Server:
    """A network registry on a loopback port, served by the reference."""

    def __init__(self, reference, root, port, environment):
        self.url = f"http://127.0.0.1:{port}/"
        self.process = subprocess.Popen([reference, "registry", "serve", "--root", root, "--listen", self.url],
                                        env=environment, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        for _ in range(100):
            try:
                with socket.create_connection(("127.0.0.1", port), timeout=0.5):
                    return
            except OSError:
                time.sleep(0.1)
        self.stop()
        raise RuntimeError(f"the registry server at {self.url} did not start")

    def stop(self):
        kill_tree(self.process)
        self.process.wait()


def substitute(text, values):
    return re.sub(r"\{(\w+)\}", lambda m: values.get(m.group(1), m.group(0)), text)


def copy_into(source, destination):
    if os.path.isdir(source):
        shutil.copytree(source, destination, dirs_exist_ok=True)
    else:
        os.makedirs(os.path.dirname(destination), exist_ok=True)
        shutil.copy2(source, destination)


def writable(function, path, _):
    """rmtree's retry for a read-only file (git's objects)."""
    os.chmod(path, 0o700)
    function(path)


def remove(path):
    if not os.path.exists(path):
        return
    for attempt in range(20):
        try:
            shutil.rmtree(path, onerror=writable)
            return
        except OSError:
            # A process just killed may still hold a file on Windows.
            time.sleep(0.5)
    shutil.rmtree(path, onerror=writable)


def snapshot(directory, ignored, renames):
    """{relative path: bytes} of every file under the directory, its name masked."""
    files = {}
    for parent, dirs, names in os.walk(directory):
        dirs.sort()
        for name in sorted(names):
            path = os.path.join(parent, name)
            relative = os.path.relpath(path, directory).replace("\\", "/")
            if any(fnmatch.fnmatch(relative, pattern) for pattern in ignored):
                continue
            for pattern, replacement in renames:
                relative = re.sub(pattern, replacement, relative)
            with open(path, "rb") as f:
                files[relative] = f.read()
        for name in list(dirs):
            relative = os.path.relpath(os.path.join(parent, name), directory).replace("\\", "/") + "/"
            if any(fnmatch.fnmatch(relative, pattern) for pattern in ignored):
                dirs.remove(name)
    return files


class Runner:
    def __init__(self, arguments, masks):
        self.reference = arguments.reference
        self.candidate = arguments.candidate
        self.timeout = arguments.timeout
        self.work = arguments.work
        self.keep = arguments.keep
        self.masks = masks
        self.stop = threading.Event()
        self.keep_going = arguments.keep_going

    def prepare(self, case):
        """The case's directory as each driver starts in it, kept as a template; the values to substitute."""
        directory = case.directory(self.work)
        template = directory + ".template"
        remove(directory)
        remove(template)
        os.makedirs(os.path.join(directory, "home"))
        if case.fixture:
            copy_into(os.path.join(FIXTURES, case.fixture), directory)
        for name in case.fixtures:
            copy_into(os.path.join(FIXTURES, name), os.path.join(directory, name))
        for path in case.copy:
            copy_into(os.path.join(ROOT, path), os.path.join(directory, os.path.basename(path.rstrip("/"))))
        values = {
            "case": directory,
            "root": ROOT,
            "reference_dir": os.path.dirname(os.path.abspath(self.reference)),
            "pid": "4000000",
            "free_port": str(free_port()),
        }
        environment = clean_environment(os.path.join(directory, "home"))
        server = None
        if case.server:
            root = directory + ".server"
            remove(root)
            os.makedirs(root)
            issued = run_quiet([self.reference, "registry", "token", "--root", root, "--user", "alice", "--org", "acme"],
                               env=environment)
            if issued.returncode != 0:
                raise RuntimeError(f"cannot issue a registry token: {issued.stderr}")
            values["token"] = issued.stdout.strip().splitlines()[-1]
            values["port"] = str(free_port())
            values["server"] = f"http://127.0.0.1:{values['port']}/"
            server = Server(self.reference, root, int(values["port"]), environment)
        try:
            for step in case.setup:
                cwd = directory
                capture = None
                match = re.match(r"^(\w+)=\s*(.*)$", step)
                if match:
                    capture, step = match.groups()
                match = re.match(r"^@(\S+)\s+(.*)$", step)
                if match:
                    cwd = os.path.join(directory, match.group(1))
                    step = match.group(2)
                words = [substitute(w, values) for w in shlex.split(step)]
                if words[0] == "sable":
                    words[0] = self.reference
                elif words[0] == "git":
                    words[1:1] = ["-c", "user.name=clicmp", "-c", "user.email=clicmp@example.invalid",
                                  "-c", "commit.gpgsign=false", "-c", "tag.gpgsign=false", "-c", "init.defaultBranch=main",
                                  "-c", "core.autocrlf=false"]
                elif words[0].startswith("./"):
                    words[0] = os.path.join(cwd, words[0][2:])
                step_environment = dict(environment)
                step_environment.update({k: substitute(v, values) for k, v in case.env.items()})
                step_environment.update({"GIT_AUTHOR_DATE": "2026-01-01T00:00:00Z", "GIT_COMMITTER_DATE": "2026-01-01T00:00:00Z"})
                out, err, status = execute(words, cwd, step_environment, "", self.timeout)
                if status != 0:
                    raise RuntimeError(f"setup '{step}' failed ({status}): {err.decode('utf-8', 'replace')}{out.decode('utf-8', 'replace')}")
                if capture:
                    values[capture] = out.decode("utf-8").strip().splitlines()[-1]
        finally:
            if server:
                server.stop()
        shutil.copytree(directory, template, symlinks=True)
        return directory, template, values

    def run_one(self, case, driver, directory, template, values):
        remove(directory)
        shutil.copytree(template, directory, symlinks=True)
        environment = clean_environment(os.path.join(directory, "home"))
        environment.update({k: substitute(v, values) for k, v in case.env.items()})
        server = None
        if case.server:
            root = directory + ".server-run"
            remove(root)
            shutil.copytree(directory + ".server", root)
            server = Server(self.reference, root, int(values["port"]), clean_environment(os.path.join(directory, "home")))
        try:
            args = [substitute(a, values) for a in case.args]
            out, err, status = execute([driver] + args, os.path.join(directory, case.cwd), environment,
                                       substitute(case.stdin, values), case.timeout or self.timeout, case.kill_after)
        finally:
            if server:
                server.stop()
                remove(directory + ".server-run")
        ignored = [p for m in self.applicable(case) for p in m.get("ignore_files", [])]
        renames = [(m["rename"], m.get("rename_to", "")) for m in self.applicable(case) if "rename" in m]
        files = snapshot(directory, ignored, renames)
        return {"stdout": out, "stderr": err, "status": status, "files": files}

    def applicable(self, case):
        return [m for m in self.masks.values() if m.get("always") or m["name"] in case.masks]

    def normalise(self, case, name, data, values):
        """The text or bytes with the case's masks applied."""
        if name not in ("stdout", "stderr") and any(m.get("native_binaries") for m in self.applicable(case)):
            if any(data.startswith(magic) for magic in NATIVE):
                return b"<native binary>"
        try:
            text = data.decode("utf-8")
        except UnicodeDecodeError:
            return data
        for mask in self.applicable(case):
            where = mask.get("where", ["stdout", "stderr", "files"])
            if name in ("stdout", "stderr"):
                if name not in where:
                    continue
            elif "files" not in where:
                continue
            if "pattern" in mask:
                text = re.sub(mask["pattern"], mask.get("replace", ""), text, flags=re.M)
            for value in mask.get("values", []):
                if value in values:
                    text = text.replace(values[value], "{" + value + "}")
        if name in ("stdout", "stderr") and any(m.get("sort_lines") for m in self.applicable(case)):
            # A line another process wrote may lack the '\r' of its neighbours.
            text = "\n".join(sorted((line.rstrip("\r") for line in text.split("\n"))))
        return text

    def compare(self, case):
        if case.skip:
            return {"case": case, "result": "skipped", "detail": case.skip}
        for need in case.needs:
            if not shutil.which(need):
                return {"case": case, "result": "skipped", "detail": f"'{need}' is not on PATH"}
        if self.stop.is_set():
            return {"case": case, "result": "not run", "detail": "stopped at an earlier difference"}
        try:
            directory, template, values = self.prepare(case)
            reference = self.run_one(case, self.reference, directory, template, values)
            candidate = self.run_one(case, self.candidate, directory, template, values)
        except (RuntimeError, OSError) as error:
            return {"case": case, "result": "error", "detail": str(error)}
        finally:
            if not self.keep:
                for path in (case.directory(self.work), case.directory(self.work) + ".template", case.directory(self.work) + ".server"):
                    try:
                        remove(path)
                    except OSError:
                        pass
        if reference["status"] == "timeout":
            return {"case": case, "result": "error", "detail": "the reference timed out"}
        error_text = candidate["stderr"].decode("utf-8", "replace")
        if candidate["status"] not in (0, "killed") and any(r.search(error_text) for r in REFUSED):
            first = error_text.strip().splitlines()[0] if error_text.strip() else ""
            return {"case": case, "result": "not ported", "detail": first[:160]}
        difference = self.difference(case, reference, candidate, values)
        if difference is None:
            return {"case": case, "result": "same", "detail": ""}
        if not self.keep_going:
            self.stop.set()
        return {"case": case, "result": "differs", "detail": difference}

    def difference(self, case, reference, candidate, values):
        if reference["status"] != candidate["status"]:
            detail = f"exit status {reference['status']} | {candidate['status']}"
            for stream in ("stderr", "stdout"):
                left = self.normalise(case, stream, reference[stream], values)
                right = self.normalise(case, stream, candidate[stream], values)
                if left != right:
                    detail += "; " + first_difference(stream, left, right)
                    break
            return detail
        for stream in ("stdout", "stderr"):
            left = self.normalise(case, stream, reference[stream], values)
            right = self.normalise(case, stream, candidate[stream], values)
            if left != right:
                return first_difference(stream, left, right)
        left_files, right_files = reference["files"], candidate["files"]
        for name in sorted(set(left_files) | set(right_files)):
            if name not in right_files:
                return f"file {name}: written by the reference only"
            if name not in left_files:
                return f"file {name}: written by the candidate only"
            left = self.normalise(case, name, left_files[name], values)
            right = self.normalise(case, name, right_files[name], values)
            if left != right:
                return first_difference(f"file {name}", left, right)
        return None


def first_difference(where, left, right):
    if isinstance(left, bytes) or isinstance(right, bytes):
        left = left if isinstance(left, bytes) else left.encode("utf-8")
        right = right if isinstance(right, bytes) else right.encode("utf-8")
        at = next((i for i in range(min(len(left), len(right))) if left[i] != right[i]), min(len(left), len(right)))
        return f"{where}: bytes differ at offset {at} (sizes {len(left)} | {len(right)})"
    # A difference of line endings alone ('\r\n', as .NET's WriteLine ends a
    # line on Windows, against '\n') is said so, and does not hide another.
    if left.replace("\r\n", "\n") == right.replace("\r\n", "\n"):
        return "only line endings: " + first_line(where, left, right)
    found = first_line(where, left.replace("\r\n", "\n"), right.replace("\r\n", "\n"))
    if ("\r\n" in left) != ("\r\n" in right):
        found += " (and line endings)"
    return found


def first_line(where, left, right):
    a, b = left.split("\n"), right.split("\n")
    for i in range(max(len(a), len(b))):
        x = a[i] if i < len(a) else "<end>"
        y = b[i] if i < len(b) else "<end>"
        if x != y:
            # From a little before the first column that differs.
            column = next((j for j in range(min(len(x), len(y))) if x[j] != y[j]), min(len(x), len(y)))
            start = max(0, column - 40)
            return f"{where} line {i + 1}, column {column + 1}: {x[start:start + 160]!r} | {y[start:start + 160]!r}"
    return f"{where}: differ"


# --------------------------------------------------------------------------
# The report


def report(results, all_pairs, options, global_flags):
    by_pair = {pair: [] for pair in all_pairs}
    for result in results:
        case = result["case"]
        for pair in set(covered(case.args, options, global_flags)) | set(case.covers):
            if pair in by_pair:
                by_pair[pair].append(result)
    order = ["differs", "error", "same", "not ported", "skipped", "not run"]
    print(f"{'command':<12} {'option':<22} result")
    for (command, option), found in by_pair.items():
        if not found:
            continue
        counts = {r: sum(1 for f in found if f["result"] == r) for r in order}
        summary = ", ".join(f"{r} {n}" for r, n in counts.items() if n)
        print(f"{command:<12} {option:<22} {summary}")
        for result in found:
            if result["result"] in ("differs", "error"):
                print(f"{'':<35} {result['result']}: {result['case'].text}: {result['detail']}")
    print()
    for result in results:
        if result["result"] == "skipped":
            print(f"skipped: {result['case'].text}: {result['detail']}")
    print()
    totals = {r: sum(1 for x in results if x["result"] == r) for r in order}
    print("cases: " + ", ".join(f"{n} {r}" for r, n in totals.items() if n) + f" (of {len(results)})")
    pair_states = {}
    for pair, found in by_pair.items():
        states = {f["result"] for f in found}
        state = next((r for r in order if r in states), "uncovered")
        if state == "same" and "not ported" in states:
            state = "partly ported"
        pair_states.setdefault(state, 0)
        pair_states[state] += 1
    print("pairs: " + ", ".join(f"{n} {s}" for s, n in sorted(pair_states.items())) + f" (of {len(by_pair)})")
    lacking = []
    for command in options:
        found = [r for r in results if any(p[0] == command and p[1] not in ("--help", "help <command>")
                                           for p in covered(r["case"].args, options, global_flags))]
        if found and all(r["result"] in ("not ported", "skipped") for r in found):
            lacking.append(command)
    print("commands the candidate refuses entirely: " + (" ".join(lacking) if lacking else "none"))
    return totals


def main():
    parser = argparse.ArgumentParser(description=__doc__.split("\n")[0])
    parser.add_argument("--reference", default=os.environ.get("SABLE_REFERENCE") or os.path.join(
        ROOT, "src", "Sable.Driver", "bin", "Debug", "net11.0", "sable" + EXE))
    parser.add_argument("--candidate")
    parser.add_argument("--jobs", type=int, default=4)
    parser.add_argument("--timeout", type=int, default=300, help="seconds a case may run (default 300)")
    parser.add_argument("--only", action="append", default=[], help="the cases of this command (repeatable)")
    parser.add_argument("--keep-going", action="store_true", help="every difference, not the first")
    parser.add_argument("--list", action="store_true", help="the inventory and the cases covering each pair")
    parser.add_argument("--coverage-only", action="store_true", help="check that every pair has a case, and run nothing")
    parser.add_argument("--work", default=os.path.join(ROOT, "target", "clicmp"))
    parser.add_argument("--keep", action="store_true", help="keep each case's directory")
    arguments = parser.parse_args()
    arguments.work = os.path.abspath(arguments.work)
    if not os.path.isfile(arguments.reference):
        sys.exit(f"clicmp: no reference driver at {arguments.reference}")

    options, global_flags = inventory(arguments.reference)
    all_pairs = pairs(options, global_flags)
    cases, masks = load_cases(options)
    coverage = {}
    for case in cases:
        for pair in set(covered(case.args, options, global_flags)) | set(case.covers):
            coverage.setdefault(pair, []).append(case)
    unknown = sorted({p for c in cases for p in c.covers if p not in set(all_pairs)})
    missing = [pair for pair in all_pairs if pair not in coverage]
    if arguments.list:
        for pair in all_pairs:
            print(f"{pair[0]:<12} {pair[1]:<22} {len(coverage.get(pair, []))} case(s)")
    if unknown:
        print("clicmp: 'covers' names pairs the inventory does not have: " + ", ".join(" ".join(p) for p in unknown))
    if missing:
        print(f"clicmp: {len(missing)} (command, option) pairs have no case in clicases.toml:")
        for command, option in missing:
            print(f"  {command} {option}")
    if arguments.list or arguments.coverage_only:
        return 2 if missing or unknown else 0
    if not arguments.candidate:
        sys.exit("clicmp: --candidate is required")
    arguments.candidate = os.path.abspath(arguments.candidate)
    arguments.reference = os.path.abspath(arguments.reference)

    selected = cases
    if arguments.only:
        selected = [c for c in cases if any(p[0] in arguments.only for p in covered(c.args, options, global_flags))
                    or (c.args and c.args[0] in arguments.only)]
    os.makedirs(arguments.work, exist_ok=True)
    runner = Runner(arguments, masks)
    results = []
    with concurrent.futures.ThreadPoolExecutor(max_workers=arguments.jobs) as pool:
        futures = [pool.submit(runner.compare, case) for case in selected]
        for done, future in enumerate(concurrent.futures.as_completed(futures), 1):
            result = future.result()
            results.append(result)
            print(f"[{done}/{len(selected)}] {result['result']}: {result['case'].text}"
                  + (f": {result['detail']}" if result["result"] in ("differs", "error") else ""), file=sys.stderr, flush=True)
    results.sort(key=lambda r: r["case"].number)
    totals = report(results, [p for p in all_pairs if any(p in covered(c.args, options, global_flags) | set(c.covers) for c in selected)],
                    options, global_flags)
    if missing or unknown:
        return 2
    return 1 if totals["differs"] or totals["error"] else 0


if __name__ == "__main__":
    sys.exit(main())

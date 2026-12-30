#!/usr/bin/env python3
"""What the commands of `sable` cost, in the situations they are run in all
day (#6586): wall time, processor time and peak memory, those of the processes
they start among them.

    tools/bench/commands.py [--compiler SABLE] [--against SABLE] [--full]
                            [--runs N] [--together N] [--stages]
                            [--program DIR [--edit FILE]] [--home DIR]
                            [--json FILE] [--markdown FILE] [name ...]
    tools/bench/commands.py --compare BEFORE.json AFTER.json

A measure is named <command>/<program>/<situation>, `check/package/body`;
names given select those that contain one of them. The programs:

    file        examples/01-hello.sb
    package     a generated package of 11 files and 3,600 lines, with tests,
                and a program that uses it (tools/incremental/genworkspace.py)
    workspace   16 packages of 1,100 lines each and a program that uses all
    library     three modules of lib/ of this checkout, and
                the tests of tests/lib/Sable.RateLimiting
    compiler    a copy of compiler/ (--full only)
    given       a copy of the package at --program, edited in --edit (its
                largest file, if none is named)

and the situations, each of which is made anew before each run:

    start       nothing to do but to start (`sable --version`)
    cold        nothing of the program is kept: its target/ is deleted. The
                library is known to check and the runtime is built.
    first       nothing at all is kept: SABLE_HOME is empty too (--full only)
    nothing     nothing has changed since the last time
    comment     a line of comment more in one file
    body        a statement more in one function's body
    signature   a public function more
    file        a file more
    error       an error more, in the body
    import      a file that imports two modules, each known to check, which no
                program has imported together yet
    unknown     a file with an error, by a compiler of which it is not known
                yet that its library checks
    branch      six files changed, as by checking out another branch
                (--full only)

The least of --runs runs is kept of each (default 3; one of what is cold, and
no more once they took four seconds), as what disturbs a run only adds to it.
--against measures a second compiler in turn with the first, run by run, and
says how the two compare. Each has its own copy of the programs and its own
SABLE_HOME, where the standard library and the runtime are first compiled: a
minute or two, which --home DIR saves the next time with the same compiler.
--together runs N of each command at once, in N copies: the wall time is the
last one's, the processor time that of one of them, on average.

--stages runs each command that has `--timings` once more, and says what its
stages take, and how much of the processor time no stage claims. Stages that
hold others (`bind`, `sil`) are named with what is in them, so theirs do not
add up to the whole. tools/bench/sample.py says what is in none.

That took under four minutes for a compiler on a busy machine, its --home kept;
--full takes much longer, as it builds compiler/ too.
--json writes all that was measured, for --compare, and --markdown the tables.
"""

import argparse
import datetime
import hashlib
import json
import os
import pathlib
import platform
import re
import shutil
import subprocess
import sys
import tempfile
import threading

ROOT = pathlib.Path(__file__).resolve().parents[2]
sys.path[:0] = [str(ROOT / "tools"), str(ROOT / "tools" / "bench")]
import git_environment  # noqa: E402
import sable_executable  # noqa: E402
import spent  # noqa: E402

git_environment.leave_repository()

FUNCTION = re.compile(r"^( *)(?:(?:public|internal|package|private|static|override|final) )*fn [^\n]*\{\n", re.MULTILINE)
EDITS = ["nothing", "comment", "body", "error", "signature", "file"]
TESTS = """module {module}Tests

import {module}
import Sable.Testing

@test
fn theFirstValue() {{
    expect({call} >= 0)
}}

@test(arguments: [1, 2, 3])
fn aValueOf(seed: Int) {{
    expect(seed > 0)
}}
"""


class Program:
    """A package a compiler has to itself: where it is, and how it is edited."""

    def __init__(self, folder, edited, others=()):
        self.folder = folder
        self.edited = edited
        self.others = list(others)
        self.original = {}
        self.turn = 0
        for file in [edited, *others]:
            self.original[file] = file.read_bytes().decode("utf-8").replace("\r\n", "\n")
        self.added = edited.parent / "added_by_the_benchmark.sb"

    def write(self, file, text):
        file.write_text(text, encoding="utf-8", newline="\n")

    def restore(self):
        for file, text in self.original.items():
            if file.read_bytes() != text.encode("utf-8"):
                self.write(file, text)
        self.added.unlink(missing_ok=True)

    def bodied(self, text, statement="_ = {}"):
        """The text with a statement more in the function in the middle of it."""
        found = list(FUNCTION.finditer(text))
        if not found:
            sys.exit(f"commands: no function to edit in {self.edited}")
        at = found[len(found) // 2]
        return text[:at.end()] + f"{at.group(1)}    {statement.format(self.turn)}\n" + text[at.end():]

    def make(self, situation, home):
        self.turn += 1
        if situation == "first":
            shutil.rmtree(home, ignore_errors=True)
        if situation in ("cold", "first"):
            self.restore()
            for target in [self.folder / "target", *self.folder.glob("*/target")]:
                shutil.rmtree(target, ignore_errors=True)
        text = self.original[self.edited]
        if situation == "comment":
            # In the middle, where what follows it moves.
            at = text.index("\n", len(text) // 2) if "/*" not in text else 0
            at = text.rfind("\n}\n", 0, at) + 3 if text.rfind("\n}\n", 0, at) >= 0 else 0
            self.write(self.edited, f"{text[:at]}// {self.turn}\n{text[at:]}")
        elif situation == "body":
            self.write(self.edited, self.bodied(text))
        elif situation == "error":
            self.write(self.edited, self.bodied(text, 'let wrong: Int = "{}"'))
        elif situation == "signature":
            self.write(self.edited, f"{text}\npublic fn addedByTheBenchmark{self.turn}() -> Int {{\n    return {self.turn}\n}}\n")
        elif situation == "file":
            module = re.search(r"^module .*$", text, re.MULTILINE)
            self.write(self.added, f"{module.group(0) if module else ''}\n\npublic fn addedByTheBenchmark{self.turn}() -> Int {{\n    return {self.turn}\n}}\n")
        elif situation == "branch":
            for file in [self.edited, *self.others]:
                self.write(file, self.bodied(self.original[file]))


def importing(side, measure):
    """A program of modules each known to check, and never yet imported together."""
    file = side.scratch / "import.sb"
    forget(side)
    for modules in (["Sable.Net.Http"], ["Sable.Drawing"], ["Sable.Net.Http", "Sable.Drawing"]):
        file.write_text("".join(f"import {module}\n" for module in modules) + "print(1)\n", encoding="utf-8", newline="\n")
        if len(modules) == 1:
            side.run(measure, measure.folder, [])


def unknown(side, measure):
    """A program with an error, by a compiler that has not checked its library yet."""
    forget(side)
    (side.scratch / "unknown.sb").write_text('import Sable.Net.Http\nlet wrong: Int = "text"\n', encoding="utf-8", newline="\n")


def forget(side):
    """Has a compiler's library no longer known to check, and its symbols made again."""
    for kept in ("library-checked", "library-symbols"):
        shutil.rmtree(side.home / "cache" / kept, ignore_errors=True)


class Measure:
    def __init__(self, name, arguments, program, folder, environment=None, codes=(0,), timings=False, runs=None, prepare=None):
        self.name = name
        self.situation = name.split("/")[2]
        self.arguments = arguments
        self.program = program  # which of a side's programs, or None
        self.folder = folder    # where it runs, in the program or from the repository
        self.environment = environment or {}
        self.codes = codes
        self.timings = timings
        self.runs = runs
        self.prepare = prepare  # (side, measure): what is done before each run


def measures(full, given):
    """All there is to measure, those of a program and a command together, the cold one first."""
    found = [Measure("version/-/start", ["--version"], None, ROOT)]
    hello = str(ROOT / "examples" / "01-hello.sb")
    found += [Measure("check/file/nothing", ["check", hello], None, ROOT),
              Measure("build/file/nothing", ["build", hello, "-o", "{scratch}/hello"], None, ROOT),
              Measure("run/file/nothing", ["run", hello], None, ROOT),
              Measure("check/file/import", ["check", "{scratch}/import.sb"], None, ROOT, prepare=importing, runs=1),
              Measure("check/file/unknown", ["check", "{scratch}/unknown.sb"], None, ROOT, prepare=unknown, codes=(1,), runs=1)]

    def of(program, folder, command, arguments, situations, timings=False, runs=None, environment=None):
        for situation in situations:
            few = 1 if situation in ("cold", "first") else runs
            found.append(Measure(f"{command}/{program}/{situation}", arguments, program, folder, environment, codes=(0, 1) if situation == "error" or command == "fmt" else (0,), timings=timings and situation != "error", runs=few))

    rare = lambda *situations: situations if full else ()
    of("package", "pkg0", "check", ["check"], ["cold", *(EDITS if full else ["nothing", "comment", "body", "error"]), *rare("branch", "first")], timings=True)
    of("package", "app", "build", ["build"], ["cold", *(EDITS if full else ["nothing", "body", "signature"]), *rare("branch", "first")], timings=True)
    of("package", "app", "build-release", ["build", "--release"], [*rare("cold"), "body"], timings=True)
    of("package", "app", "run", ["run"], [*rare("cold"), "nothing"])
    of("package", "pkg0", "test", ["test"], ["cold", "nothing", "body"])
    of("package", "pkg0", "test-one", ["test", "--filter", "theFirstValue"], rare("body"))
    of("package", "pkg0", "lint", ["lint"], [*rare("cold"), "body"])
    of("package", "pkg0", "fmt", ["fmt", "--check"], ["nothing"])
    of("package", "pkg0", "doc", ["doc"], rare("cold", "body"))
    of("workspace", ".", "check", ["check"], [*rare("cold", "nothing", "comment"), "body", *rare("signature")], timings=True)
    of("workspace", ".", "build", ["build"], [*rare("cold", "nothing", "comment"), "body", *rare("signature")], timings=True)
    of("workspace", "app", "build-app", ["build"], [*rare("nothing"), "body", *rare("signature")], timings=True)
    own = {"SABLE_LIBRARY_SOURCE": str(ROOT)}
    for module in ("Sable.Core", "Sable.Text", "Sable.Net.Http"):
        found.append(Measure(f"check/{module}/nothing", ["check", f"lib/{module}"], None, ROOT, own))
    for situation in ("cold", "nothing"):
        found.append(Measure(f"test/Sable.RateLimiting/{situation}", ["test", "tests/lib/Sable.RateLimiting"], None, ROOT, own, runs=1 if situation == "cold" else None))
    if full:
        found.append(Measure("check/library/nothing", ["check", "lib"], None, ROOT, own, runs=1))
        source = {"SABLE_LIBRARY_SOURCE": str(ROOT)}
        of("compiler", ".", "check", ["check"], ["cold", *EDITS], timings=True, runs=1, environment=source)
        of("compiler", ".", "build", ["build"], ["cold", *EDITS], timings=True, runs=1, environment=source)
        of("compiler", ".", "test-one", ["test", "src", "tests", "--filter", "whatIsKeptReadsBackWhole"], ["cold", "nothing", "body"], runs=1, environment=source)
        of("compiler", ".", "fmt", ["fmt", "--check", "src"], ["nothing"], runs=1)
    if given:
        of("given", ".", "check", ["check"], ["cold", *EDITS, "branch"], timings=True, runs=2)
        of("given", ".", "build", ["build"], ["cold", *EDITS, "branch"], timings=True, runs=2)
    return found


class Side:
    """A compiler with its SABLE_HOME and its own copy of every program."""

    def __init__(self, sable, scratch, options):
        self.sable = sable
        self.scratch = scratch
        self.home = scratch / "home"
        if options.home:
            # One for each compiler, and for each copy that runs at once.
            file = pathlib.Path(sable).stat()
            identity = hashlib.sha256(f"{sable}\n{file.st_size}\n{file.st_mtime_ns}".encode("utf-8")).hexdigest()[:16]
            self.home = options.home.resolve() / f"{identity}-{scratch.name.partition('-')[2]}"
        self.options = options
        self.programs = {}
        self.kept = {}   # the program and command whose results are kept

    def program(self, name):
        if name in self.programs:
            return self.programs[name]
        folder = self.scratch / name
        generate = [sys.executable, "-I", str(ROOT / "tools" / "incremental" / "genworkspace.py"), str(folder)]
        if name == "package":
            subprocess.run([*generate, "--packages", "1", "--units", "40", "--files", "10"], check=True)
            tests = folder / "pkg0" / "tests"
            tests.mkdir()
            (tests / "values.sb").write_text(TESTS.format(module="Pkg0", call="pkg0Value(1)"), encoding="utf-8", newline="\n")
            sources = sorted((folder / "pkg0" / "src").glob("part*.sb"))
            made = Program(folder, sources[5], [each for at, each in enumerate(sources) if at != 5][:5])
        elif name == "workspace":
            subprocess.run([*generate, "--packages", "16"], check=True)
            made = Program(folder, folder / "pkg8" / "src" / "part1.sb", [folder / f"pkg{each}" / "src" / "part0.sb" for each in (1, 3, 5, 9, 12)])
        else:
            source = ROOT / "compiler" if name == "compiler" else self.options.program
            left_out = shutil.ignore_patterns("target", ".git")
            if name == "compiler":
                # What its files embed is beside it in the checkout.
                folder = folder / "compiler"
                for each in ("lib", "runtime", "docs", "examples", "tools", "tests/corpus", "tests/negative", "tests/programs"):
                    shutil.copytree(ROOT / each, folder.parent / each, ignore=left_out)
            shutil.copytree(source, folder, ignore=left_out)
            sources = sorted((folder / "src").rglob("*.sb"), key=lambda each: each.stat().st_size, reverse=True)
            edited = folder / ("src/Symbols/BinderOverloads.sb" if name == "compiler" else self.options.edit or sources[0].relative_to(folder))
            others = [each for each in sources if each != edited and FUNCTION.search(each.read_text(encoding="utf-8"))]
            made = Program(folder, edited, others[:5])
        self.programs[name] = made
        return made

    def environment(self, measure):
        environment = dict(os.environ)
        environment.pop("SABLE_LIBRARY_SOURCE", None)
        environment["SABLE_HOME"] = str(self.home)
        environment.update(measure.environment)
        return environment

    def command(self, measure):
        return [self.sable, *(["-j", str(self.options.jobs)] if self.options.jobs else []),
                *(each.replace("{scratch}", str(self.scratch)) for each in measure.arguments)]

    def once(self, measure, timings=False):
        program = self.program(measure.program) if measure.program else None
        folder = program.folder / measure.folder if program else measure.folder
        kind = tuple(measure.arguments)
        if measure.name == "test/Sable.RateLimiting/cold":
            shutil.rmtree(ROOT / "tests" / "lib" / "Sable.RateLimiting" / "target", ignore_errors=True)
        if self.kept.get(measure.program) != kind and not measure.prepare and measure.situation not in ("first", "start"):
            # What the command keeps is of the program as it is, before it is edited.
            if program:
                program.restore()
            self.run(measure, folder, [])
        self.kept[measure.program] = kind
        if program:
            program.restore()
            if measure.situation == "nothing":
                self.run(measure, folder, [])
            program.make(measure.situation, self.home)
        elif measure.prepare:
            measure.prepare(self, measure)
        return self.run(measure, folder, ["--timings", "--message-format", "json"] if timings else [])

    def run(self, measure, folder, more):
        cost = spent.run([*self.command(measure), *more], cwd=folder, environment=self.environment(measure), limit=3600)
        if cost.code not in measure.codes:
            sys.stderr.write(cost.output.decode("utf-8", "replace")[-4000:])
            sys.exit(f"commands: {measure.name} failed with exit code {cost.code}")
        return cost


def together(sides, measure):
    """One command at once in every side: the last one's wall time, a middle one's else."""
    costs = [None] * len(sides)
    if len(sides) == 1:
        return sides[0].once(measure)

    def one(at):
        costs[at] = sides[at].once(measure)

    threads = [threading.Thread(target=one, args=(at,)) for at in range(len(sides))]
    for thread in threads:
        thread.start()
    for thread in threads:
        thread.join()
    if None in costs:
        sys.exit(1)
    return costs[0]._replace(wall=max(each.wall for each in costs), processor=sum(each.processor for each in costs) / len(costs),
                             peak=max(each.peak for each in costs))


def stages(cost):
    """The phases of a run with --timings --message-format json: [name, wall, processor]."""
    for line in reversed(cost.output.decode("utf-8", "replace").splitlines()):
        if line.startswith('{"type":"timings"'):
            return [[each["name"], each["milliseconds"], each["processorMilliseconds"]] for each in json.loads(line)["phases"]]
    return []


def least(costs):
    fields = ("wall", "processor", "peak", "tree", "read", "written", "processes")
    return {field: min(getattr(each, field) for each in costs) for field in fields if getattr(costs[0], field) is not None}


def machine():
    name = platform.processor()
    if sys.platform.startswith("linux"):
        found = re.search(r"model name\s*: (.*)", pathlib.Path("/proc/cpuinfo").read_text(encoding="utf-8"))
        name = found.group(1) if found else name
    elif sys.platform == "win32":
        import winreg
        with winreg.OpenKey(winreg.HKEY_LOCAL_MACHINE, r"HARDWARE\DESCRIPTION\System\CentralProcessor\0") as key:
            name = winreg.QueryValueEx(key, "ProcessorNameString")[0].strip()
    return f"{platform.system()} {platform.machine()}, {name}, {os.cpu_count()} threads"


def time_of(ms):
    return f"{ms / 1000:.2f} s" if ms >= 1000 else f"{ms:.0f} ms"


def table(rows, left=(0,)):
    """Markdown, its columns aligned to the right, but those of 'left'."""
    widths = [max(len(row[at]) for row in rows) for at in range(len(rows[0]))]
    lines = ["| " + " | ".join(cell.ljust(width) if at in left else cell.rjust(width) for at, (cell, width) in enumerate(zip(row, widths))) + " |" for row in rows]
    lines.insert(1, "|" + "|".join("-" * (width + 2) if at in left else "-" * (width + 1) + ":" for at, width in enumerate(widths)) + "|")
    return "\n".join(lines)


def results_table(results):
    rows = [["Measure", "wall", "processor", "peak MB", "read MB", "written MB", "processes"]]
    for name, each in results.items():
        optional = [f"{each[field]:.0f}" if field in each else "-" for field in ("read", "written", "processes")]
        rows.append([f"`{name}`", time_of(each["wall"]), time_of(each["processor"]), f"{each['peak']:.0f}", *optional])
    return table(rows)


def compared(before, after):
    rows = [["Measure", "wall before", "after", "ratio", "processor before", "after", "ratio", "peak MB", "after"]]
    for name, old in before.items():
        if name in after:
            new = after[name]
            rows.append([f"`{name}`", time_of(old["wall"]), time_of(new["wall"]), f"{new['wall'] / old['wall']:.2f}",
                         time_of(old["processor"]), time_of(new["processor"]), f"{new['processor'] / max(1, old['processor']):.2f}",
                         f"{old['peak']:.0f}", f"{new['peak']:.0f}"])
    return table(rows)


def stages_table(results, most=6):
    """The largest stages of each measure that has them, and what is in none."""
    rows = [["Measure", "processor", "in no stage", "the largest stages"]]
    for name, each in results.items():
        if "stages" not in each:
            continue
        # What another stage holds is not counted twice.
        names = {stage[0] for stage in each["stages"]}
        holds = {"sil": ("sil", "sil checks"), "lint": ("lints",), "pass": ("passes",), "aside": ()}
        # A check has no 'bind': its bodies are what is left without the rest.
        outer = [stage for stage in each["stages"] if ": " not in stage[0] or not names.intersection(holds.get(stage[0].split(": ")[0], (stage[0].split(": ")[0],)))]
        claimed = sum(stage[2] for stage in outer)
        # A build's 'bind' is its units', and the members it only checks have
        # the parts of it alone.
        bind = sum(stage[2] for stage in each["stages"] if stage[0] == "bind")
        claimed += max(0, sum(stage[2] for stage in each["stages"] if stage[0].startswith("bind: ")) - bind) if bind else 0
        largest = sorted(each["stages"], key=lambda stage: stage[2], reverse=True)[:most]
        rows.append([f"`{name}`", time_of(each["staged"]), time_of(max(0, each["staged"] - claimed)),
                     ", ".join(f"{stage[0]} {time_of(stage[2])}" for stage in largest)])
    return table(rows, left=(0, 3))


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--compiler", help="the sable to measure (default: compiler/target/release/sable)")
    parser.add_argument("--against", help="a second sable, measured in turn with it: the one before")
    parser.add_argument("--full", action="store_true", help="the compiler, the whole library and the rare situations too")
    parser.add_argument("--runs", type=int, default=3)
    parser.add_argument("--jobs", type=int, help="the -j each command is given (default: none)")
    parser.add_argument("--together", type=int, default=1, help="how many of each command run at once")
    parser.add_argument("--stages", action="store_true", help="say what each stage takes, too")
    parser.add_argument("--program", type=pathlib.Path, help="a package or workspace to measure as well")
    parser.add_argument("--edit", type=pathlib.Path, help="the file of --program that is edited, relative to it")
    parser.add_argument("--home", type=pathlib.Path, help="keep each compiler's SABLE_HOME in this directory for the next time")
    parser.add_argument("--json", type=pathlib.Path, help="write the results here")
    parser.add_argument("--markdown", type=pathlib.Path, help="write the tables here")
    parser.add_argument("--compare", nargs=2, type=pathlib.Path, metavar=("BEFORE", "AFTER"), help="measure nothing: compare two files of --json")
    parser.add_argument("--list", action="store_true", help="name the measures, and run none")
    parser.add_argument("names", nargs="*", help="only the measures whose name contains one of these")
    options = parser.parse_args()
    sys.stdout.reconfigure(encoding="utf-8", line_buffering=True)
    if options.compare:
        before, after = (json.loads(each.read_text(encoding="utf-8"))["results"] for each in options.compare)
        print(compared(before, after))
        return
    if options.program:
        options.program = options.program.resolve()
    wanted = [each for each in measures(options.full, options.program) if not options.names or any(name in each.name for name in options.names)]
    if options.list:
        print("\n".join(each.name for each in wanted))
        return

    compilers = [str(pathlib.Path(each).resolve()) for each in (options.against, options.compiler or sable_executable.sable("Release")) if each]
    with tempfile.TemporaryDirectory(prefix="sable-commands-", ignore_cleanup_errors=True) as directory:
        scratch = pathlib.Path(directory)
        groups = []
        for at, sable in enumerate(compilers):
            groups.append([])
            for copy in range(options.together):
                (scratch / f"{at}-{copy}").mkdir()
                side = Side(sable, scratch / f"{at}-{copy}", options)
                # The library known to check, and the runtime built.
                side.run(Measure("build/file/first", ["build", str(ROOT / "examples" / "01-hello.sb"), "-o", str(side.scratch / "hello")], None, ROOT), ROOT, [])
                groups[-1].append(side)
        results = [{} for _ in compilers]
        for measure in wanted:
            costs = [[] for _ in compilers]
            for turn in range(measure.runs or options.runs):
                if turn and sum(each.wall for each in costs[0]) > 4000:
                    break
                order = range(len(compilers)) if turn % 2 == 0 else reversed(range(len(compilers)))
                for at in order:
                    costs[at].append(together(groups[at], measure))
            for at, each in enumerate(costs):
                results[at][measure.name] = least(each)
                if options.stages and measure.timings and options.together == 1:
                    staged = groups[at][0].once(measure, timings=True)
                    results[at][measure.name].update(staged=staged.processor, stages=stages(staged))
            said = "   ".join(f"{time_of(each[measure.name]['wall']):>9} {time_of(each[measure.name]['processor']):>9} {each[measure.name]['peak']:6.0f} MB" for each in results)
            print(f"{measure.name:34} {said}")

    head = f"{datetime.date.today().isoformat()}, {machine()}" + (f", {options.together} at once" if options.together > 1 else "")
    said = f"{head}\n\n" + (compared(*results) if options.against else results_table(results[-1]))
    if options.stages and options.together == 1:
        said += "\n\n" + stages_table(results[-1])
    print("\n" + said)
    if options.markdown:
        options.markdown.write_text(said + "\n", encoding="utf-8", newline="\n")
    if options.json:
        options.json.write_text(json.dumps({"machine": head, "runs": options.runs, "results": results[-1], **({"against": results[0]} if options.against else {})}, indent=1) + "\n",
                                encoding="utf-8", newline="\n")


if __name__ == "__main__":
    main()

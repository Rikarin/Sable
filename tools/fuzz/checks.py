"""Checks after edits held to checks from nothing (#4300). A small package of
two modules is edited at random, inside its bodies and what it declares, many
times over; after each edit `sable check` runs with what the checks before kept
(target/check/<package>.bodies, .lints and .names), and once more in a copy with
nothing kept, and the two must say the same and end the same.

    python -I -X utf8 tools/fuzz/checks.py --compiler <sable> --work <directory> \\
        --home <directory> --seed 1 --runs 4 --steps 100

A run is given by its seed alone; an odd one checks each module by itself
(SABLE_CHECK_MODULES=1). `--home` is the SABLE_HOME of the checks. Of a
difference the package is left in '<work>/<seed>', and the bodies it had are
printed. It ends with how many checks went by what was kept, and why others
did not. tools/fuzz/edits.sb does the same of builds.
"""

import argparse
import collections
import os
import pathlib
import random
import re
import shutil
import subprocess
import sys

# The package; '@name@' stands for one of the bodies or declarations of that
# name below.
FILES = {
    'package.sb': '''import Sable.Build

let manifest = Package {
    name: "shapes",
    version: "0.1.0",
}
''',
    'src/a.sb': '''module Base

public open class Shape {
    public var name: String = "s"
    @field@

    public init() { }

    public open fn grown(by amount: Int) -> Int {
        @grown@
    }

    public fn label(_ other: String&) -> String& {
        @label@
    }
}

public fn pick(_ a: String&, _ b: String&) -> String& {
    @pick@
}

public fn choose<T>(_ a: T&, _ b: T&) -> T& {
    @choose@
}

public fn twice<T: Hashable>(_ v: T) -> Int {
    @twice@
}

public fn hold(_ f: @escaping () -> Int) -> () -> Int {
    @hold@
}

@helperHead@
    @helper@
}

@spareHead@
    return n
}

enum Corner {
    @cases@
}

@moreOfA@

public fn corners() -> Int {
    @corners@
}
''',
    'src/b.sb': '''module Base

public fn through(_ a: String&, _ b: String&) -> String& {
    return pick(a, b)
}

public fn chooseAll<T>(_ a: T&, _ b: T&) -> T& {
    return choose(a, b)
}

public struct Pair: Hashable {
    public var x: Int
    public var y: Int

    public init(_ x: Int, _ y: Int) {
        self.x = x
        self.y = y
    }

    public fn hash(into hasher: inout Hasher) {
        @hash@
    }

    public static operator == (a: Pair, b: Pair) -> Bool => a.x == b.x && a.y == b.y
}

public fn sum(_ n: Int) -> Int {
    return helper(n) + twice(Pair(n, n))
}

@moreOfB@

public let first: Int = makeFirst()
public let second: Int = makeSecond()

public fn makeFirst() -> Int {
    @makeFirst@
}
''',
    'src/c.sb': '''module Base

public fn makeSecond() -> Int {
    @makeSecond@
}

@relayHead@
    @relay@
}
''',
    'src/main.sb': '''module Main

import Base

final class Square: Shape {
    override fn grown(by amount: Int) -> Int {
        @squareGrown@
    }
}

fn user(_ a: String&) -> String& {
    let own = "own" + a
    return @user@
}

fn direct(_ a: String&) -> String& {
    @direct@
}

fn generic(_ a: String&, _ s: Shape) -> Int {
    @generic@
}

fn main() {
    @main@
}
''',
    'src/more.sb': '''module Main

import Base

fn also(_ a: Pair&) -> Pair& {
    let own = Pair(1, 2)
    return @also@
}

fn plain(_ a: Pair&, _ b: Pair&) -> Int {
    @plain@
}
''',
}

# Some runs have it: its 'user' is the program's too, so the two are checked
# apart, the program as one more with bodies of its own.
TESTS = {
    'tests/shape_tests.sb': '''module Main

import Base
import Sable.Testing

fn user(_ n: Int) -> Int {
    @tested@
}

@test
fn itAdds() {
    expect(user(1) > 0)
    expect(plain(Pair(1, 2), Pair(3, 4)) > 0)
}
''',
}

BODIES = {
    # What is declared.
    'field': ['var spareField: Int = 0', 'public var spareField: Int = 0', 'var spareField: Int = 0\n    public var more: String = ""', 'var spareField: Int? = 0'],
    'helperHead': ['fn helper(_ n: Int) -> Int {', 'public fn helper(_ n: Int) -> Int {', '@discardable\nfn helper(_ n: Int, by _m: Int = 1) -> Int {', 'fn helper(_ n: Int) -> Int? {'],
    'spareHead': ['fn spare(_ n: Int) -> Int {', 'fn spare<T>(_ n: T) -> T {', 'fn spare(_ n: Int, by _m: Int = 1) -> Int {', 'fn spare(_ n: Int) -> Int? {'],
    'cases': ['Round\n    Sharp', 'Round\n    Sharp\n    Flat', 'Sharp\n    Round'],
    'moreOfA': ['', 'extension Shape {\n    public fn area() -> Int { return spareField }\n}', 'public protocol Sized { }\n\nextension Shape: Sized { }',
        'fn spare(_ n: String) -> Int {\n    return n.count\n}', 'fn choose(_ a: Pair&, _ b: Pair&) -> Pair& {\n    return b\n}', 'private fn plain(_ n: Int) -> Int {\n    return n\n}'],
    'moreOfB': ['', 'extension Pair {\n    public var most: Int => x\n}', 'extension Pair: Comparable {\n    public static operator < (a: Pair, b: Pair) -> Bool => a.x < b.x\n}', 'public alias Id = Int',
        'extension Pair {\n    public static operator + (a: Pair, b: Pair) -> Pair => Pair(a.x + b.x, a.y + b.y)\n}'],
    'relayHead': ['public fn relay(_ n: Int) -> Int {', '@discardable\npublic fn relay(_ n: Int) -> Int {', 'public fn relay(_ n: Int, _more: Int = 0) -> Int {'],
    'tested': ['return n', 'return sum(n)', 'return twice(Pair(n, n))', 'return Shape().grown(by: n)'],
    'grown': ['return amount','return spareField + amount','let unused = 1\n        return amount'],
    'label': ['return other','return name','return other.count > 1 ? other : name'],
    'pick': ['return a','return b','return a.count > b.count ? a : b','return a // said'],
    'choose': ['return a','return b','return corners() > 1 ? a : b'],
    'twice': ['return v.hashValue','var set: Set<Int> = Set()\n    set.insert(v.hashValue)\n    return set.count','let a = v\n    let b = v\n    return a == b ? 1 : 0','return [v].count'],
    'hold': ['return f','return { f() + 1 }','_ = f()\n    return { 1 }'],
    'helper': ['return n','return spare(n)','return n + 1\n    // spare Round','let deep = { (m: Int) in m + n }\n    return deep(n)','let m: Int = spare(n)\n    spare(n)\n    return m','fn local(_ q: Int) -> Int { return q }\n    return local(n)'],
    'corners': ['return 3','let c: Corner = first > 0 ? .Round : .Sharp\n    return c == .Round ? 1 : 2','let c: Corner = .Round\n    return c == .Round ? 1 : 2'],
    'hash': ['hasher.combine(x)','hasher.combine(x)\n        hasher.combine(y)','x.hash(into: &hasher)'],
    'makeFirst': ['return 1','return relay(1)','return second'],
    'makeSecond': ['return 2','helper(1)\n    let m: Int = helper(2)\n    return m','return first','return relay(2)'],
    'relay': ['return n','return first + n','return second + n','class Under: Shape { }\n    return Under().grown(by: n)'],
    'squareGrown': ['return amount * 2','return super.grown(by: amount)','return sum(amount)'],
    'user': ['pick(a, own)','through(a, own)','a','chooseAll(a, own)','choose(a, own)'],
    'direct': ['return a','return through(a, a)','let s = Shape()\n    return s.label(a)','return chooseAll(a, a)'],
    'generic': ['return twice(a) + s.grown(by: 1)','return sum(2)','return twice([1, 2])','let f = hold({ s.grown(by: 1) })\n    return f()','return s.label(a).count'],
    'main': ['print(user("a"))\n    print(generic("b", Square()))\n    print(plain(Pair(1, 2), Pair(3, 4)))\n    print(direct("c"))\n    print(first + second)','print(sum(3))','print(user("a"))\n    let p = Pair(1, 2)\n    print(also(p).x)','print(missing)'],
    'also': ['choose(a, own)','a','chooseAll(own, a)'],
    'plain': ['return twice(a)','return chooseAll(a, b).x','return a.x','relay(1)\n    let n: Int = relay(2)\n    return n','let n: Int = 4\n    return n'],
}


def write(folder, state, files):
    for path, text in files.items():
        for name, choices in BODIES.items():
            text = text.replace(f"@{name}@", choices[state[name]])
        file = folder / path
        file.parent.mkdir(parents=True, exist_ok=True)
        file.write_text(text, encoding="utf-8", newline="\n")


def check(options, folder, kept, modules):
    environment = dict(os.environ, SABLE_HOME=str(options.home), SABLE_CHECK_BODIES="1" if kept else "0", SABLE_CHECK_MODULES=modules if kept else "0")
    ran = subprocess.run([options.compiler, "check", "-j", "1", "--timings"], cwd=folder, env=environment, capture_output=True)
    text = (ran.stdout + ran.stderr).decode("utf-8", "replace").replace("\r", "")
    said, _, timings = text.partition("     Timings ")
    lines = [line for line in said.split("\n") if line.strip() and not re.match(r"\s+(Checking|Finished|Generating) ", line)]
    return ran.returncode, lines, timings


def errors(lines):
    """The errors alone: whether the lints ran beside one hangs on whether the
    library was known to check."""
    reports = re.split(r"\n(?=error|warning|note)", "\n".join(lines))
    return [report for report in reports if report.startswith("error[")]


def run(options, seed):
    chance = random.Random(seed)
    modules = str(seed % 2)
    work = options.work / str(seed)
    shutil.rmtree(work, ignore_errors=True)
    state = {name: 0 for name in BODIES}
    files = dict(FILES, **TESTS) if seed % 4 >= 2 else FILES
    good = dict(state)
    write(work / "kept", state, files)
    check(options, work / "kept", True, modules)
    # The first makes the library known, without which nothing is kept.
    shutil.rmtree(work / "kept" / "target", ignore_errors=True)
    check(options, work / "kept", True, modules)
    counts = collections.Counter()
    for step in range(options.steps):
        for _ in range(chance.choice([1, 1, 1, 2, 3])):
            name = chance.choice(list(BODIES))
            state[name] = chance.randrange(len(BODIES[name]))
        for folder in ["kept", "fresh"]:
            write(work / folder, state, files)
        shutil.rmtree(work / "fresh" / "target", ignore_errors=True)
        code, said, timings = check(options, work / "kept", True, modules)
        wanted, expected, _ = check(options, work / "fresh", False, modules)
        why = re.search(r"bodies known, and checked again: (.*?)\s+\d+\n", timings)
        if why:
            counts[re.sub(r"\S*[.$]\S*", "<name>", why[1])] += 1
        elif re.search(r"bodies checked before\s+[1-9]", timings):
            counts["kept"] += 1
        if code != wanted or (errors(said) != errors(expected) if wanted else said != expected):
            print(f"seed {seed}, step {step}: a check after an edit says something else ({work})")
            print({name: choice for name, choice in state.items() if choice})
            print("\n".join(["-- after the edit:"] + said + ["-- from nothing:"] + expected))
            return False
        if wanted == 0:
            good = dict(state)
        elif chance.random() < 0.85:
            state = dict(good)
    print(f"seed {seed}: {options.steps} edits, " + ", ".join(f"{count} {what}" for what, count in counts.most_common()))
    shutil.rmtree(work, ignore_errors=True)
    return True


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("--compiler", required=True, help="the sable to check with")
    parser.add_argument("--work", required=True, type=lambda text: pathlib.Path(text).resolve(), help="where the packages are put")
    parser.add_argument("--home", required=True, type=lambda text: pathlib.Path(text).resolve(), help="the SABLE_HOME of the checks")
    parser.add_argument("--seed", type=int, default=1)
    parser.add_argument("--runs", type=int, default=1)
    parser.add_argument("--steps", type=int, default=100)
    options = parser.parse_args()
    options.compiler = str(pathlib.Path(options.compiler).resolve())
    return 0 if all([run(options, seed) for seed in range(options.seed, options.seed + options.runs)]) else 1


if __name__ == "__main__":
    sys.exit(main())

#!/usr/bin/env python3
"""A synthetic workspace for measuring builds: N library packages in a DAG,
each a few hundred to a few thousand lines of ordinary Sable (structs,
unions, classes, generics, closures, loops, string interpolation), and an
`app` package whose binary uses all of them.

    genworkspace.py <directory> [--packages 100] [--units 12] [--files 4] [--deps 3] [--seed 1]

The directory is made, or is an empty one. Each unit is ~90 lines; a package
has --units units spread over at most --files files, so 12 units is ~1,100 lines a package. Package i depends on up to
--deps packages with a smaller index, chosen by a seeded PRNG, so the graph
is a DAG with a long critical path as well as wide layers: one of them is
the package before. With --deps 0 no package depends on another.
"""

import argparse
import os
import random


def unit(p: int, u: int) -> str:
    n = f"{p}_{u}"
    return f"""
/// A record of unit {u}: an id, a label and a score.
public struct Item{n} {{
    public var id: Int
    public var label: String
    public var score: Int
}}

/// The shapes unit {u} knows about.
public union Shape{n} {{
    Dot(x: Int)
    Line(length: Int)
    Box(width: Int, height: Int)
}}

fn area{n}(_ s: Shape{n}) -> Int {{
    return match s {{
        case .Dot(let x) => x
        case .Line(let length) => length * 2
        case .Box(let width, let height) => width * height
    }}
}}

/// Adds numbers up, keeping each.
public class Counter{n} {{
    var total: Int = 0
    var seen: Int[] = []

    public init() {{ }}

    public fn add(_ x: Int) {{
        total = total + x
        seen.append(x)
    }}

    public var count: Int {{ get {{ return seen.count }} }}

    public fn sum() -> Int {{
        return total
    }}
}}

/// The largest of the values, or none.
fn largest{n}<T: Comparable>(_ xs: T[]) -> T? {{
    if xs.count == 0 {{
        return none
    }}
    var best = xs[0]
    for x in xs {{
        if x > best {{
            best = x
        }}
    }}
    return best
}}

fn build{n}(_ count: Int) -> Item{n}[] {{
    var items: Item{n}[] = []
    var i = 0
    while i < count {{
        items.append(Item{n} {{ id: i, label: "item \\(i) of {n}", score: i * 3 + {u} }})
        i = i + 1
    }}
    return items
}}

/// Unit {u}'s work for a seed.
public fn run{n}(_ seed: Int) -> Int {{
    let items = build{n}(seed % 7 + 3)
    let counter = Counter{n}()
    for item in items {{
        counter.add(item.score + item.label.count)
    }}
    let shapes: Shape{n}[] = [.Dot(x: seed % 11), .Line(length: {u}), .Box(width: 2, height: seed % 5)]
    var total = counter.sum() + counter.count
    for s in shapes {{
        total = total + area{n}(s)
    }}
    let scale = {{ (x: Int) -> Int in x * 2 + 1 }}
    var ids: Int[] = []
    for item in items {{
        ids.append(scale(item.id))
    }}
    if let top = largest{n}(ids) {{
        total = total + top
    }}
    return total % 100000
}}
"""


def package_sources(p: int, deps: list[int], units: int, files: int) -> dict[str, str]:
    module = f"Pkg{p}"
    imports = "".join(f"import Pkg{d}\n" for d in deps)
    per_file = max(1, (units + files - 1) // files)
    sources = {}
    for f in range(files):
        body = "".join(unit(p, u) for u in range(f * per_file, min(units, (f + 1) * per_file)))
        if body:
            sources[f"src/part{f}.sb"] = f"module {module}\n\n{imports}{body}"
    calls = "\n".join(f"    total = total + run{p}_{u}(seed + {u})" for u in range(units))
    dep_calls = "\n".join(f"    total = total + run{d}_0(seed)" for d in deps)
    sources["src/lib.sb"] = f"""module {module}

{imports}
/// Package {p}'s answer for a seed: its units', and a little of each dependency's.
public fn pkg{p}Value(_ seed: Int) -> Int {{
    var total = 0
{calls}
{dep_calls}
    return total % 1000000
}}
"""
    return sources


def write(path: str, text: str) -> None:
    os.makedirs(os.path.dirname(path), exist_ok=True)
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write(text)


def at_least(least: int):
    """The type of an option that is a count of so many or more."""
    def count(text: str) -> int:
        if not text.isascii() or not text.isdigit() or int(text) < least:
            raise argparse.ArgumentTypeError(f"'{text}' is not a count of {least} or more")
        return int(text)
    return count


def main(arguments=None) -> None:
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("directory", help="where the workspace goes: not there yet, or empty")
    parser.add_argument("--packages", type=at_least(1), default=100, help="how many library packages (100)")
    parser.add_argument("--units", type=at_least(1), default=12, help="the units of ~90 lines in each package (12)")
    parser.add_argument("--files", type=at_least(1), default=4, help="the files a package's units are spread over, at most, beside its lib.sb (4)")
    parser.add_argument("--deps", type=at_least(0), default=3, help="how many packages before it each depends on, at most (3)")
    parser.add_argument("--seed", type=int, default=1, help="chooses the dependencies; the same one gives the same workspace (1)")
    args = parser.parse_args(arguments)
    if os.path.isdir(args.directory) and os.listdir(args.directory):
        parser.error(f"{args.directory} is not empty: what an earlier workspace left there would be built too")
    if os.path.exists(args.directory) and not os.path.isdir(args.directory):
        parser.error(f"{args.directory} is a file")
    rng = random.Random(args.seed)

    root = args.directory
    members = []
    for p in range(args.packages):
        deps = sorted(rng.sample(range(p), min(p, args.deps))) if p > 0 else []
        # Bias towards the previous package, for a long critical path.
        if p > 0 and args.deps > 0 and p - 1 not in deps:
            deps = sorted(deps[1:] + [p - 1])
        name = f"pkg{p}"
        members.append(name)
        dependencies = ", ".join(f'.path("pkg{d}", "../pkg{d}")' for d in deps)
        write(f"{root}/{name}/package.sb", f'import Sable.Build\n\nlet manifest = Package {{ name: "{name}", version: "0.1.0", dependencies: [{dependencies}] }}\n')
        for rel, text in package_sources(p, deps, args.units, args.files).items():
            write(f"{root}/{name}/{rel}", text)

    app_deps = ", ".join(f'.path("pkg{p}", "../pkg{p}")' for p in range(args.packages))
    write(f"{root}/app/package.sb", f'import Sable.Build\n\nlet manifest = Package {{ name: "app", version: "0.1.0", dependencies: [{app_deps}] }}\n')
    imports = "".join(f"import Pkg{p}\n" for p in range(args.packages))
    calls = "\n".join(f"    total = total + pkg{p}Value({p})" for p in range(args.packages))
    write(f"{root}/app/src/main.sb", f"""module App

import Sable.IO
{imports}
fn main() {{
    var total = 0
{calls}
    print("total \\(total)")
}}
""")
    members.append("app")
    member_list = ", ".join(f'"{m}"' for m in members)
    write(f"{root}/workspace.sb", f"import Sable.Build\n\nlet workspace = Workspace {{ members: [{member_list}] }}\n")


if __name__ == "__main__":
    main()

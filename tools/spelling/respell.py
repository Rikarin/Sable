#!/usr/bin/env python3
"""A branch's commits in US spelling, so that they go onto a history that
has been respelled (us.py) as if they had been written after it.

    python -I -X utf8 tools/spelling/respell.py BASE TIP [--sable SABLE] [--ref NAME]

BASE is the commit the branch began at and TIP its last. Makes, beside them, a
commit of BASE's files respelled and, after it, one for each commit of
BASE..TIP: its files respelled, and its message, author and dates as they
were. Prints 'git cherry-pick' of them. Nothing else is touched: no branch, no
file of the working directory, no index; with --ref the last of them is given
that name, a branch's or a tag's, whatever it named before.

With --sable the Sable files a commit changes, and what BASE has of them, are
formatted too ('sable fmt'), as those of the respelled history are: a word
that is shorter in US spelling lets more on a line.

Every one of these is respelled by the us.py beside this file, whichever the
branch has.
"""

import argparse
import concurrent.futures
import importlib.util
import os
import subprocess
import sys
import tempfile

HERE = os.path.dirname(os.path.abspath(__file__))
SPEC = importlib.util.spec_from_file_location("us", os.path.join(HERE, "us.py"))
us = importlib.util.module_from_spec(SPEC)
sys.modules["us"] = us
SPEC.loader.exec_module(us)

# Where the Sable files are kept as 'sable fmt' writes them.
FORMATTED = ("lib/", "tests/lib/", "examples/", "tools/", "compiler/src/", "compiler/tests/")


def git(*arguments, given=None, **variables):
    done = subprocess.run(["git", *arguments], input=given, stdout=subprocess.PIPE, check=True, env={**os.environ, **variables})
    return done.stdout


def blobs(names):
    """The contents of objects, by name."""
    names = sorted(set(names))
    found, given = {}, git("cat-file", "--batch", given="".join(n + "\n" for n in names).encode())
    at = 0
    for name in names:
        end = given.index(b"\n", at)
        size = int(given[at:end].split()[2])
        found[name] = given[end + 1:end + 1 + size]
        at = end + 1 + size + 1
    return found


def store(contents):
    """Objects of these contents: their names, in the same order."""
    if not contents:
        return []
    with tempfile.TemporaryDirectory(prefix="sable-respell-") as folder:
        paths = []
        for index, content in enumerate(contents):
            paths.append(os.path.join(folder, str(index)))
            with open(paths[-1], "wb") as file:
                file.write(content)
        return git("hash-object", "-w", "--no-filters", "--stdin-paths", given="".join(p.replace(os.sep, "/") + "\n" for p in paths).encode()).decode().split()


def formatted(contents, sable):
    """Sable files as 'sable fmt' writes them, by their paths; one it does
    not format is as it was."""
    if not sable or not contents:
        return contents
    with tempfile.TemporaryDirectory(prefix="sable-respell-") as folder:
        paths = {path: os.path.join(folder, str(index), os.path.basename(path)) for index, path in enumerate(contents)}
        for path, file_path in paths.items():
            os.makedirs(os.path.dirname(file_path))
            with open(file_path, "wb") as file:
                file.write(contents[path])
        subprocess.run([sable, "fmt", *paths.values()], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
        made = {}
        for path, file_path in paths.items():
            with open(file_path, "rb") as file:
                made[path] = file.read()
        return made


def respell(path, content):
    return us.respelled_name(path), us.respelled_bytes(path, content)


def respelled(entries, sable, formats):
    """The entries of a tree, (path, mode, object), respelled: those whose
    path 'formats' has are formatted too."""
    contents = blobs(name for _, mode, name in entries if mode.startswith("100"))
    files = [e for e in entries if e[1].startswith("100")]
    given = [contents[name] for _, _, name in files]
    if len(files) < 200:
        made = [respell(path, content) for (path, _, _), content in zip(files, given)]
    else:
        with concurrent.futures.ProcessPoolExecutor(min(8, os.cpu_count() or 1)) as pool:
            made = list(pool.map(respell, [e[0] for e in files], given, chunksize=100))

    sources = {path: content for (old, _, _), (path, content) in zip(files, made) if old in formats and path.endswith(".sb") and path.startswith(FORMATTED)}
    neat = formatted(sources, sable)
    made = [(path, neat.get(path, content)) for path, content in made]
    changed = [index for index, (_, content) in enumerate(made) if content != given[index]]
    names = [name for _, _, name in files]
    for index, name in zip(changed, store([made[i][1] for i in changed])):
        names[index] = name
    return [(path, mode, name) for (_, mode, _), (path, _), name in zip(files, made, names)] + [e for e in entries if not e[1].startswith("100")]


def tree_of(commit):
    entries = []
    for line in git("ls-tree", "-r", "-z", "--full-tree", commit).decode("utf-8", "surrogateescape").split("\0"):
        if line:
            facts, path = line.split("\t", 1)
            mode, _, name = facts.split()
            entries.append((path, mode, name))
    return entries


def changed_by(commit):
    """What a commit changes, renames as a file gone and one made: the paths
    gone, and the entries there are."""
    gone, there = [], []
    fields = git("diff-tree", "-r", "-z", "--no-renames", "--no-commit-id", commit).decode("utf-8", "surrogateescape").split("\0")
    for facts, path in zip(fields[0::2], fields[1::2]):
        _, mode, _, name, status = facts.split()
        if status == "D":
            gone.append(path)
        else:
            there.append((path, mode, name))
    return gone, there


def commit(tree, parent, like, said=None):
    text = git("cat-file", "commit", like)
    head, message = text.split(b"\n\n", 1)
    facts = {}
    for line in head.decode("utf-8", "replace").split("\n"):
        key, _, value = line.partition(" ")
        if key in ("author", "committer"):
            who, when = value.rsplit("> ", 1)
            name, email = who.split(" <", 1)
            facts |= {f"GIT_{key.upper()}_NAME": name, f"GIT_{key.upper()}_EMAIL": email, f"GIT_{key.upper()}_DATE": when}
    return git("commit-tree", tree, "-p", parent, given=said or message, **facts).decode().strip()


def main():
    parser = argparse.ArgumentParser(description="a branch's commits in US spelling (the module's doc says how)")
    parser.add_argument("base")
    parser.add_argument("tip")
    parser.add_argument("--sable", help="a compiler, to format the Sable files that change")
    parser.add_argument("--ref", help="a name for the last of the commits: refs/heads/... or refs/tags/..., or a branch's alone")
    arguments = parser.parse_args()

    base = git("rev-parse", "--verify", arguments.base + "^{commit}").decode().strip()
    commits = git("rev-list", "--reverse", "--topo-order", "--parents", f"{base}..{arguments.tip}").decode().splitlines()
    if not commits:
        raise SystemExit(f"respell.py: {arguments.tip} has no commit after {arguments.base}")
    for line in commits:
        if len(line.split()) != 2:
            raise SystemExit(f"respell.py: {line.split()[0]} is a merge: give the commits before and after it apart")
    commits = [line.split()[0] for line in commits]
    changes = [changed_by(c) for c in commits]
    formats = {path for gone, there in changes for path in gone + [e[0] for e in there]}

    with tempfile.TemporaryDirectory(prefix="sable-respell-") as folder:
        index = {"GIT_INDEX_FILE": os.path.join(folder, "index")}

        def write(entries):
            given = "".join(f"{mode} {name}\t{path}\0" for path, mode, name in entries)
            git("update-index", "-z", "--index-info", given=given.encode("utf-8", "surrogateescape"), **index)
            return git("write-tree", **index).decode().strip()

        entries = respelled(tree_of(base), arguments.sable, formats)
        paths = [e[0] for e in entries]
        if len(set(paths)) != len(paths):
            raise SystemExit("respell.py: two files would have one name")
        first = at = commit(write(entries), base, base, f"{base[:12]} in US spelling\n".encode())
        for one, (gone, there) in zip(commits, changes):
            at = commit(write([(us.respelled_name(path), "0", "0" * 40) for path in gone] + respelled(there, arguments.sable, formats)), at, one)

    if arguments.ref:
        name = arguments.ref if arguments.ref.startswith("refs/") else "refs/heads/" + arguments.ref
        git("update-ref", name, at)
    print(f"git cherry-pick {first}..{at}")
    return 0


if __name__ == "__main__":
    sys.exit(main())

#!/usr/bin/env python3
"""A release's notes, from its commits: what release.yml publishes with a tag.

    python -I tools/release/notes.py <tag> [--since <tag>] [--repository <owner/name>]

Lists every commit after the previous version tag (or --since) up to <tag>,
oldest first, merges and the version commits left out: each commit's
subject, then the issues its message names with 'Fixes #N' or 'Part of #N'.
GitHub's own generated notes list pull requests merged between the tags,
and releases tagged on a branch that pull requests did not reach got none
but the link to the comparison.

GitHub refuses notes of more than 125,000 characters: where they would be
longer, the longest subjects are cut, each to the same length, the issues
kept. An attribute a subject names ('@flags') is written as code: bare, it
would mention whoever has that name on GitHub.

Python's standard library and git only.
"""

import argparse
import pathlib
import re
import subprocess
import sys

sys.path.append(str(pathlib.Path(__file__).resolve().parents[1]))
import git_environment  # noqa: E402

git_environment.leave_repository()

REFERENCE = re.compile(r"\b(Fixes|Part of)(?::\s*|\s+)((?:#\d+(?:,?\s+and\s+|,\s*|\s*))+)", re.IGNORECASE)
VERSION_COMMIT = re.compile(r"^Version \d+\.\d+\.\d+$")

# '@name', in single quotes or bare; not an address's or a path's.
MENTION = re.compile(r"(?<![\w`./@])('?)(@[A-Za-z][\w-]*)\1(?!\w)")

# GitHub's limit is 125,000 characters.
LONGEST = 120_000


def git(*arguments):
    return subprocess.run(["git", *arguments], capture_output=True, text=True, encoding="utf-8", check=True).stdout


def previous_tag(tag):
    tags = git("tag", "--merged", f"{tag}^", "--list", "v*", "--sort=-v:refname").split()
    return tags[0] if tags else None


def issues_of(message):
    fixes, parts = [], []
    for kind, numbers in REFERENCE.findall(message):
        target = fixes if kind.lower() == "fixes" else parts
        for number in re.findall(r"#(\d+)", numbers):
            if f"#{number}" not in target:
                target.append(f"#{number}")
    return fixes, parts


def unmentioned(subject):
    """The subject with each '@name' outside code written as code."""
    parts = re.split(r"(`[^`]*`)", subject)
    return "".join(part if i % 2 else MENTION.sub(lambda m: f"`{m[2]}`", part) for i, part in enumerate(parts))


def cut(subject, length):
    """The subject in at most 'length' characters, ended at a word."""
    if len(subject) <= length:
        return subject
    return subject[: length - 1].rsplit(" ", 1)[0].rstrip(" ,;:") + "…"


def notes(changes, end):
    """The notes of (subject, references) pairs, none longer than LONGEST where cutting subjects does it."""
    def written(length):
        lines = [f"- {cut(subject, length)}{references}" for subject, references in changes]
        return "\n".join(["## Changes", "", *(lines or ["- No changes but the version."]), *end]) + "\n"

    length = max((len(subject) for subject, _ in changes), default=0)
    while len(written(length)) > LONGEST and length > 40:
        length -= 10
    return written(length)


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("tag")
    parser.add_argument("--since", help="the tag the notes start after (default: the previous version tag)")
    parser.add_argument("--repository", default="Rikarin/Sable")
    arguments = parser.parse_args()

    since = arguments.since or previous_tag(arguments.tag)
    span = f"{since}..{arguments.tag}" if since else arguments.tag
    log = git("log", "--reverse", "--no-merges", "--format=%H%x1f%s%x1f%b%x1e", span)

    changes = []
    for record in log.split("\x1e"):
        record = record.strip("\n")
        if not record:
            continue
        _, subject, body = record.split("\x1f", 2)
        if VERSION_COMMIT.match(subject):
            continue
        fixes, parts = issues_of(subject + "\n" + body)
        references = []
        if fixes:
            references.append("fixes " + ", ".join(fixes))
        if parts:
            references.append("part of " + ", ".join(parts))
        changes.append((unmentioned(subject), f" ({'; '.join(references)})" if references else ""))

    end = []
    if since:
        end = ["", f"**Full changelog**: https://github.com/{arguments.repository}/compare/{since}...{arguments.tag}"]
    sys.stdout.write(notes(changes, end))
    return 0


if __name__ == "__main__":
    sys.exit(main())

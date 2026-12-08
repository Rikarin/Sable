#!/usr/bin/env python3
"""A release's notes, from its commits: what release.yml publishes with a tag.

    python -I tools/release/notes.py <tag> [--since <tag>] [--repository <owner/name>]

Lists every commit after the previous version tag (or --since) up to <tag>,
oldest first, merges and the version commits left out: each commit's
subject, then the issues its message names with 'Fixes #N' or 'Part of #N'.
GitHub's own generated notes list pull requests merged between the tags,
and releases tagged on a branch that pull requests did not reach got none
but the link to the comparison.

Python's standard library and git only.
"""

import argparse
import re
import subprocess
import sys

REFERENCE = re.compile(r"\b(Fixes|Part of)\s+((?:#\d+(?:,\s*|\s+and\s+|\s*))+)", re.IGNORECASE)
VERSION_COMMIT = re.compile(r"^Version \d+\.\d+\.\d+$")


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


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("tag")
    parser.add_argument("--since", help="the tag the notes start after (default: the previous version tag)")
    parser.add_argument("--repository", default="Rikarin/Sable")
    arguments = parser.parse_args()

    since = arguments.since or previous_tag(arguments.tag)
    span = f"{since}..{arguments.tag}" if since else arguments.tag
    log = git("log", "--reverse", "--no-merges", "--format=%H%x1f%s%x1f%b%x1e", span)

    lines = []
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
        lines.append(f"- {subject}" + (f" ({'; '.join(references)})" if references else ""))

    out = ["## Changes", ""]
    out += lines or ["- No changes but the version."]
    if since:
        out += ["", f"**Full changelog**: https://github.com/{arguments.repository}/compare/{since}...{arguments.tag}"]
    sys.stdout.write("\n".join(out) + "\n")
    return 0


if __name__ == "__main__":
    sys.exit(main())

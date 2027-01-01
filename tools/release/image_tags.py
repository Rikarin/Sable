#!/usr/bin/env python3
"""The tags a release's container image is pushed with, one a line.

    gh api ... --jq ... | python -I tools/release/image_tags.py <image> <version>

The releases' tags are read from standard input, one a line. The image is
`<image>:<version>`, and `<image>:latest` too where no release is of a higher
version: one of an older line, tagged later, leaves `latest` as it is. Only
`v<number>.<number>.<number>` is a version that `latest` may be.
"""

import argparse
import re
import sys

VERSION = re.compile(r"v?(\d+)\.(\d+)\.(\d+)")


def number(version):
    found = VERSION.fullmatch(version)
    return tuple(map(int, found.groups())) if found else None


def tags(image, version, released):
    own = number(version)
    highest = own is not None and all(other is None or other <= own for other in map(number, released))
    return [f"{image}:{version}", *([f"{image}:latest"] if highest else [])]


def main(arguments=None):
    parser = argparse.ArgumentParser(description="The tags a release's container image is pushed with, by the releases' tags on standard input.")
    parser.add_argument("image", help="the image's name, without a tag")
    parser.add_argument("version", help="the release's version")
    given = parser.parse_args(arguments)
    for tag in tags(given.image, given.version, sys.stdin.read().split()):
        print(tag)


if __name__ == "__main__":
    main()

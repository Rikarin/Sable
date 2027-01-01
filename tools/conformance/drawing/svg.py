#!/usr/bin/env python3
"""resvg's test suite against Sable.Drawing's SVG renderer (SvgDocument).

    python3 -I tools/conformance/drawing/svg.py <resvg>/crates/resvg/tests
        [--program <answer>] [--only <part>] [--all] [--show]
        [--save <directory>] [--pick <directory> <part/name>...]

<resvg>/crates/resvg/tests is the tests directory of resvg's source (0.50.0
is what was checked: MIT or Apache 2.0, as resvg is; its fonts are OFL or
Apache 2.0, each with its license beside it): tests/<area>/<feature>/<name>.svg
with resvg's render of it, <name>.png, 300 pixels wide, beside it.
svganswer.sb (built here, or the `--program` given) renders each SVG as
resvg's harness does, with the fonts of fonts/, and counts the pixels
further from resvg's than DrawingSupport's tolerance allows (3 in a
channel, premultiplied; 64 on an edge). A case passes where no more than
1/400 of its pixels are off: resvg's anti-aliasing is not the canvas's
(4 supersampled scanlines a row against exact coverage), and a stroke's
joins, a blur's boxes or a glyph's hinting land a pixel or two apart along
an edge.

What the renderer does not do is skipped, by its feature directory (`--all`
runs it too): the parts below and why, the cases where resvg is not the
reference, and those whose title marks them "(UB)", undefined. `--only <part>` runs one part (`shapes/rect`), `--show`
names what passes too, `--save` writes each render beside the PNG it is
compared with (`<part>--<name>.png`, and resvg's as `.resvg.png`), and
`--pick` copies the
cases named (`shapes/rect/simple-case`) that pass, with resvg's renders,
into <directory>, for SvgTests.
"""

import pathlib
import shutil
import sys

sys.path.insert(0, str(pathlib.Path(__file__).resolve().parents[1]))
from common import Tally, ask, build  # noqa: E402

HERE = pathlib.Path(__file__).resolve().parent

# Feature directories not in scope, and why.
SKIPPED = {
    "text/color-font": "color fonts (#561)",
}

# Cases where resvg's render is not what the renderer is held to, and why.
# The first six are those resvg's own harness (gen-tests.py's IGNORE)
# does not run.
SKIPPED_CASES = {
    "text/font-family/noto-sans-malayalam-1": "needs the Indic shaper (#559): OpenTypeShaper forms no Malayalam conjunct",
    "structure/svg/negative-size": "resvg's harness does not run it: an invalid size",
    "structure/svg/no-size": "resvg's harness does not run it: an invalid size",
    "structure/svg/zero-size": "resvg's harness does not run it: an invalid size",
    "structure/svg/not-UTF-8-encoding": "resvg's harness does not run it: an invalid encoding",
    "paint-servers/radialGradient/focal-point-correction": "resvg's harness does not run it: SIMD rounding differs by machine",
    "painting/mix-blend-mode/hue": "resvg clamps a channel under 0 in the non-separable modes, which W3C's ClipColor does not",
    "painting/mix-blend-mode/saturation": "resvg clamps a channel under 0 in the non-separable modes, which W3C's ClipColor does not",
    "painting/fill/rgba-0-127-0-50percent": "resvg reads CSS 4's mixed numbers and percentages as no color",
    "painting/fill/rgba-0-50percent-0-0.5": "resvg reads CSS 4's mixed numbers and percentages as no color",
}

# What may be off: a 400th of the pixels.
SHARE = 400


def cases(tests, only):
    """Each case: its part, its SVG and its PNG."""
    for svg in sorted((tests / "tests").rglob("*.svg")):
        png = svg.with_suffix(".png")
        part = "/".join(svg.relative_to(tests / "tests").parts[:2])
        if only and part != only and not part.startswith(only + "/"):
            continue
        yield part, svg, png


def main(args):
    if not args:
        sys.exit(__doc__)
    tests = pathlib.Path(args[0]).resolve()
    program = None
    only = None
    pick = None
    if "--program" in args:
        program = pathlib.Path(args[args.index("--program") + 1])
    if "--only" in args:
        only = args[args.index("--only") + 1]
    if "--pick" in args:
        k = args.index("--pick")
        pick = (pathlib.Path(args[k + 1]), set(a for a in args[k + 2:] if not a.startswith("--")))
    save = None
    if "--save" in args:
        save = pathlib.Path(args[args.index("--save") + 1])
        save.mkdir(parents=True, exist_ok=True)
    every = "--all" in args
    show = "--show" in args
    if program is None:
        program = build(HERE / "svganswer.sb")
    tally = Tally()
    requests = []
    pending = []
    fonts = tests / "fonts"
    for part, svg, png in cases(tests, only):
        if part in SKIPPED and not every:
            tally.skip(part, SKIPPED[part])
            continue
        name = f"{part}/{svg.stem}"
        if name in SKIPPED_CASES and not every:
            tally.skip(part, f"{name}: {SKIPPED_CASES[name]}")
            continue
        if not png.exists():
            tally.skip(part, "resvg has no render of it")
            continue
        title = svg.read_text(encoding="utf-8", errors="replace").split("</title>")[0]
        if "(UB)" in title and not every:
            tally.skip(part, f"{name}: undefined, as resvg's suite marks it")
            continue
        words = ["svg", svg.as_posix(), png.as_posix(), fonts.as_posix()]
        if save:
            stem = name.replace("/", "--")
            words.append((save / f"{stem}.png").as_posix())
            shutil.copyfile(png, save / f"{stem}.resvg.png")
        requests.append("\t".join(words))
        pending.append((part, svg, png))
    answers = ask(program, requests) if requests else []
    picked = []
    for (part, svg, png), answer in zip(pending, answers):
        name = f"{part}/{svg.stem}"
        if answer.startswith("error"):
            tally.check(part, False, f"{name}: {answer}")
            continue
        pixels, off, worst = (int(v) for v in answer.split())
        passed = off * SHARE <= pixels
        tally.check(part, passed, f"{name}: {off} pixels off, by {worst} at most")
        if show and passed:
            print(f"PASS {name}")
        if pick and name in pick[1] and passed:
            picked.append((name, svg, png))
    if pick:
        out = pick[0]
        out.mkdir(parents=True, exist_ok=True)
        for name, svg, png in picked:
            stem = name.replace("/", "--")
            shutil.copyfile(svg, out / f"{stem}.svg")
            shutil.copyfile(png, out / f"{stem}.png")
        print(f"copied {len(picked)} cases to {out}")
    tally.finish()


if __name__ == "__main__":
    sys.exit(main(sys.argv[1:]))

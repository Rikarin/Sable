"""What the scripts of tools/ that write tables into lib/ share: the text of a
table, whose format tools/unicode-tables.py describes, and the writing of the
file that holds it."""

import os
import pathlib

DIGITS = "".join(chr(0x30 + i) for i in range(32))  # '0'..'O'


def digits(value, width):
    """The value's digits of base 32, the highest first."""
    if value < 0 or value >= 32 ** width:
        raise ValueError(f"{value} does not fit {width} base-32 digits")
    out = []
    for _ in range(width):
        out.append(DIGITS[value % 32])
        value //= 32
    return "".join(reversed(out))


def digits64(value, width):
    """The value's digits of base 64, '0' (0) to 'o' (63), the lowest first."""
    assert 0 <= value < 64 ** width, (value, width)
    return "".join(chr(0x30 + (value >> 6 * i & 63)) for i in range(width))


def lines_literal(lines):
    """The lines as a string literal of several lines."""
    return '"""\n' + "\n".join("    " + line.replace("\\", "\\\\") for line in lines) + '\n    """'


def table(name, records, width, comment, per_line):
    """A table of records of the width in base-32 digits, `per_line` to a line."""
    assert all(len(r) == width for r in records)
    lines = ["".join(records[i:i + per_line]) for i in range(0, len(records), per_line)]
    return (
        f"// {comment}\n"
        f"// {len(records)} records of {width} digits.\n"
        f"const {name}Count = {len(records)}\n"
        f"const {name} = {lines_literal(lines)}\n"
    )


def staged_table(name, values, comment=None, shifts=(4, 5, 6, 7, 8), says_width=False):
    """A table of every code point's value in two stages, in the shape that is
    smallest; with `says_width` a const has a value's width in digits."""
    width = next(w for w in range(1, 6) if max(values) < 64 ** w)
    best = None
    for shift in shifts:
        blocks, index = {}, []
        size = 1 << shift
        for start in range(0, len(values), size):
            block = tuple(values[start:start + size])
            index.append(blocks.setdefault(block, len(blocks)))
        zero = blocks.get((0,) * size)
        while index and index[-1] == zero:
            index.pop()
        cost = len(index) * 2 + len(blocks) * size * width
        if best is None or cost < best[0]:
            best = cost, shift, index, list(blocks)
    _, shift, index, blocks = best
    entries = [digits64(i, 2) for i in index]
    index_lines = ["".join(entries[i:i + 64]) for i in range(0, len(entries), 64)]
    block_lines = ["".join(digits64(v, width) for v in block) for block in blocks] + ["0" * 8]
    return (
        (f"// {comment}\n" if comment else "")
        + f"// {len(index)} blocks of {1 << shift} named in {name}Index, "
        f"{len(blocks)} distinct ones in {name}Blocks, {width} digit(s) a value.\n"
        f"const {name}Shift = {shift}\n"
        f"const {name}Limit = {len(index)}\n"
        + (f"const {name}Width = {width}\n" if says_width else "")
        + f"const {name}Index = {lines_literal(index_lines)}\n"
        f"const {name}Blocks = {lines_literal(block_lines)}\n"
    )


def write(path, text):
    """Writes the file, in UTF-8 with LF, in place of the one there is only
    once the text is whole."""
    path = pathlib.Path(path)
    made = path.with_name(f"{path.name}.{os.getpid()}.made")
    try:
        made.write_text(text, encoding="utf-8", newline="\n")
        os.replace(made, path)
    finally:
        made.unlink(missing_ok=True)

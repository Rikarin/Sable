"""The reference commands of Sable.IO.Compression's codecs, by which run.py
compares what is written and throughput.py how fast."""

# The levels compared, those the library has and its command.
LEVELS = {
    "gzip": range(0, 10), "zstd": [-5, -1, *range(1, 20)], "brotli": range(0, 12), "lz4": range(1, 13),
    "xz": range(0, 10), "lzma": range(0, 10), "lzip": range(0, 10), "bzip2": range(1, 10),
}
# The command a codec is known to.
COMMANDS = {"gzip": "gzip", "zstd": "zstd", "brotli": "brotli", "lz4": "lz4", "xz": "xz", "lzma": "xz", "lzip": "lzip", "bzip2": "bzip2"}
READERS = {
    "gzip": ["gzip", "-dc"], "zstd": ["zstd", "-dcq"], "brotli": ["brotli", "-dc"], "lz4": ["lz4", "-dcq"],
    "xz": ["xz", "-dc"], "lzma": ["xz", "-dc", "--format=lzma"], "lzip": ["lzip", "-dc"], "bzip2": ["bzip2", "-dc"],
}
WRITERS = {
    "gzip": lambda level: ["gzip", "-c", f"-{max(level, 1)}"],
    "zstd": lambda level: ["zstd", "-cq", f"-{level}" if level > 0 else f"--fast={-level}"],
    "brotli": lambda level: ["brotli", "-c", "-q", str(level)],
    "lz4": lambda level: ["lz4", "-cq", f"-{level}"],
    "xz": lambda level: ["xz", "-c", f"-{level}"],
    "lzma": lambda level: ["xz", "-c", "--format=lzma", f"-{level}"],
    "lzip": lambda level: ["lzip", "-c", f"-{level}"],
    "bzip2": lambda level: ["bzip2", "-c", f"-{level}"],
}


def has(codec, level):
    """Whether the codec's command has the level: gzip has no 0, which its
    writer above takes for 1, and zstd has every negative one."""
    return level in LEVELS[codec] and (codec, level) != ("gzip", 0) or codec == "zstd" and level < 0

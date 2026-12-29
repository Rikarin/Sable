#!/usr/bin/env python3
"""Programs on shared libraries, cross-built and run on the other machine (#6606).

    shared-libraries.py build <sable> <triple> <directory>
    shared-libraries.py run <directory>

'build' puts the standard library and the packages of the cases below in
<directory>/lib with 'sable install --libraries', builds each case's program
against what is there, and writes what it is to print beside it. 'run', on a
machine of the target, runs each and compares. The cases are those of
tests/compiler/packages/shared-library-tests.sb that are a program that is run.
"""

import os
import re
import shutil
import subprocess
import sys
import tempfile
from pathlib import Path

CASES = Path(__file__).resolve().parents[2] / "tests/compiler/packages/shared-library-tests"


def split(text: str, mark: str) -> dict[str, str]:
    """What is under each line that starts with 'mark', by the rest of the line."""
    parts = re.split(rf"^{re.escape(mark)} (.*)\n", text, flags=re.M)
    return dict(zip(parts[1::2], parts[2::2]))


def cases() -> dict[str, tuple[dict[str, str], str]]:
    """Each case's files and what it prints; but those that are commands ('steps')."""
    outputs = split(CASES.with_suffix(".out").read_text(encoding="utf-8"), "//===")
    found = {}
    for name, body in split(CASES.with_suffix(".sb").read_text(encoding="utf-8"), "//===").items():
        files = split(body, "//---")
        if "src/main.sb" in files and not re.match(r"//@ (steps|run:)", body):
            found[name] = (files, outputs[name])
    return found


def build(sable: str, triple: str, directory: Path) -> None:
    libraries = directory / "lib"
    libraries.mkdir(parents=True, exist_ok=True)
    common = ["--profile", "dev", "--target", triple]
    subprocess.run([sable, "install", "sable-std", *common, "--libraries", libraries], check=True)
    for name, (files, output) in cases().items():
        with tempfile.TemporaryDirectory() as made:
            for file, text in files.items():
                path = Path(made, file)
                path.parent.mkdir(parents=True, exist_ok=True)
                path.write_text(text, encoding="utf-8", newline="\n")
            subprocess.run([sable, "install", "--path", ".", *common, "--libraries", libraries, "--installed-libraries", libraries], cwd=made, check=True)
            subprocess.run([sable, "build", *common, "--installed-libraries", libraries], cwd=made, check=True)
            # Not under the triple's name where it is this machine's own.
            shutil.copy(next(Path(made, "target").glob("**/dev/app")), directory / name)
        (directory / f"{name}.out").write_text(output, encoding="utf-8", newline="\n")
    # What programs are built against is not needed to run them.
    shutil.rmtree(libraries / "interfaces")


def run(directory: Path) -> int:
    failed = 0
    wanted = sorted(directory.glob("*.out"))
    for output in wanted:
        program = output.with_suffix("")
        program.chmod(0o755)
        ran = subprocess.run([program.resolve()], capture_output=True, text=True, encoding="utf-8", env={**os.environ, "LD_LIBRARY_PATH": str(directory / "lib")})
        good = ran.returncode == 0 and ran.stdout.split() == output.read_text(encoding="utf-8").split()
        print(f"{'ok' if good else 'FAILED'}  {program.name}")
        if not good:
            failed += 1
            print(f"exit {ran.returncode}\n{ran.stdout}{ran.stderr}")
    if not wanted:
        print("there is no program to run")
    return 1 if failed or not wanted else 0


if __name__ == "__main__":
    if sys.argv[1:2] == ["build"] and len(sys.argv) == 5:
        build(str(Path(sys.argv[2]).resolve()), sys.argv[3], Path(sys.argv[4]).resolve())
    elif sys.argv[1:2] == ["run"] and len(sys.argv) == 3:
        sys.exit(run(Path(sys.argv[2])))
    else:
        sys.exit(__doc__)

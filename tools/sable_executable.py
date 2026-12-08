"""The `sable` the repository's scripts run (tools/sable-executable.sh is the
same for shell scripts):

1. $SABLE, if it is set: a path, or a command on PATH;
2. else the compiler in Sable, compiler/target/<profile>/sable: the release
   profile's for Release, the dev profile's for Debug, else the other's.

    sys.path.append(str(<the repository>/tools))
    import sable_executable
    subprocess.run([sable_executable.sable("Release"), "build", ...])

The result is the executable's absolute path, as a string. With no
compiler to be found the script stops, saying how to get one.
"""

import os
import pathlib
import shutil
import sys

ROOT = pathlib.Path(__file__).resolve().parents[1]
EXE = ".exe" if os.name == "nt" else ""


def _given(value):
    found = shutil.which(value)
    if found is not None:
        return str(pathlib.Path(found).resolve())
    if os.sep in value or "/" in value:
        return str(pathlib.Path(value).resolve())
    return value


def sable(configuration="Debug", missing_ok=False):
    """The `sable` to run. `configuration` is Debug or Release, or None for
    whichever of the two is built (Release first). With `missing_ok`, a
    compiler not built yet is where it would be, rather than the script's
    end."""
    if os.environ.get("SABLE"):
        return _given(os.environ["SABLE"])

    profiles = ["release", "dev"] if configuration in (None, "Release") else ["dev", "release"]
    built = [ROOT / "compiler" / "target" / profile / f"sable{EXE}" for profile in profiles]
    found = next((str(path) for path in built if path.exists()), None)
    if found is None and missing_ok:
        return str(built[0])
    if found is None:
        sys.exit(f"no compiler at {built[0]}: build it in compiler/ (`sable build{' --release' if profiles[0] == 'release' else ''}`), or set SABLE")
    return found

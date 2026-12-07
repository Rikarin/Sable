"""The `sable` the repository's scripts run (tools/sable-executable.sh is the
same for shell scripts):

1. $SABLE, if it is set: a path, or a command on PATH;
2. else, while src/ is there, the C# driver, src/Sable.Driver's build of the
   configuration asked for (built first with build=True, into `output` if
   given);
3. else the compiler in Sable, compiler/target/<profile>/sable: the release
   profile's for Release, the dev profile's for Debug, else the other's.

    sys.path.append(str(<the repository>/tools))
    import sable_executable
    subprocess.run([sable_executable.sable("Release", build=True), "build", ...])

The result is the executable's absolute path, as a string. With no
compiler to be found the script stops, saying how to get one.
"""

import os
import pathlib
import shutil
import subprocess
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


def sable(configuration="Debug", build=False, output=None, missing_ok=False):
    """The `sable` to run. `configuration` is Debug or Release, or None for
    whichever of the two is built (Release first). `build` builds the C#
    driver first (`dotnet build`), `output` naming the directory it goes to
    (`-o`) rather than its bin/. With `missing_ok`, a compiler not built yet
    is where it would be, rather than the script's end."""
    if os.environ.get("SABLE"):
        return _given(os.environ["SABLE"])

    driver = ROOT / "src" / "Sable.Driver"
    if driver.is_dir():
        configurations = [configuration] if configuration else ["Release", "Debug"]
        if build:
            command = ["dotnet", "build", str(driver), "-m:2", "-c", configurations[0], "-v", "quiet", "-nologo"]
            if output is not None:
                command += ["-o", str(output)]
            # Quiet unless it fails: then what it said, on standard error.
            done = subprocess.run(command, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, errors="replace")
            if done.returncode != 0:
                sys.stderr.write(done.stdout)
                sys.exit(f"the C# driver does not build ({' '.join(command)})")
            if output is not None:
                return str(pathlib.Path(output).resolve() / f"sable{EXE}")
        built = [driver / "bin" / c / "net11.0" / f"sable{EXE}" for c in configurations]
        found = next((str(path) for path in built if path.exists()), None)
        if found is None and missing_ok:
            return str(built[0])
        if found is None:
            sys.exit(f"no C# driver at {built[0]}: build Sable.slnx first, or set SABLE")
        return found

    profiles = ["release", "dev"] if configuration in (None, "Release") else ["dev", "release"]
    built = [ROOT / "compiler" / "target" / profile / f"sable{EXE}" for profile in profiles]
    found = next((str(path) for path in built if path.exists()), None)
    if found is None and missing_ok:
        return str(built[0])
    if found is None:
        sys.exit(f"no compiler at {built[0]}: build it in compiler/ (`sable build{' --release' if profiles[0] == 'release' else ''}`), or set SABLE")
    return found

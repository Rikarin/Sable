"""What the suites' scripts share: building the Sable program that answers
for the library, and asking it."""

import pathlib
import re
import subprocess
import sys
import tempfile

ROOT = pathlib.Path(__file__).resolve().parents[2]
sys.path.append(str(ROOT / "tools"))
import sable_executable  # noqa: E402


def sable():
    """The command that runs this repository's compiler (tools/sable_executable.py)."""
    return [sable_executable.sable(None)]


def build(program):
    """The program built, optimized; the executable's path. It is gone when
    the script ends."""
    directory = tempfile.TemporaryDirectory(prefix="sable-conformance-")
    build.kept.append(directory)
    output = pathlib.Path(directory.name) / program.stem
    subprocess.run(sable() + ["build", str(program), "-o", str(output)], check=True, cwd=directory.name)
    return output


build.kept = []


def ask(executable, lines):
    """The program's answers, a line each, to the lines of requests."""
    text = "".join(line + "\n" for line in lines)
    done = subprocess.run([str(executable)], input=text.encode(), stdout=subprocess.PIPE)
    answers = done.stdout.decode().split("\n")[:-1]
    if done.returncode != 0 or len(answers) != len(lines):
        at = lines[len(answers)][:300] if len(answers) < len(lines) else "the end"
        sys.exit(f"{executable} ended with {done.returncode} after {len(answers)} of {len(lines)} answers, at: {at}")
    return answers


# Whose NIST's files are, by the names CAVP's archives and ACVP's directories
# give them: crypto/run.py and ciphers/run.py may be given one directory.
NIST = {
    "crypto": re.compile(r"(SHA3_\d+|SHA512_\d+|SHA\d+|SHAKE\d+|HMAC)[^-]*|(SHA1|SHA2|SHA3|SHAKE|HMAC|KMAC)-.*|KDA-HKDF-.*|PBKDF-.*"),
    "ciphers": re.compile(r"gcm.*|(DVPT|VADT|VNT|VPT|VTT)\d+|KWP?_A[DE]_\d+(_inv)?|(ECB|CBC|CFB128|CFB8|CFB1|OFB)[A-Za-z]+\d{3}|"
                          r"ACVP-AES-(GCM|CCM|CBC|CTR|ECB|CFB8|CFB128|KW|KWP)-1\.0"),
}


def nist_name(path):
    """What names a file of NIST's: ACVP-Server's own have their directory's name."""
    return path.parent.name if path.stem == "internalProjection" else path.stem


def nist_files(tally, suite, script, paths):
    """Those of the paths that are the script's, a key of NIST. The other
    script's are passed over; one that is neither's is said, as a skip."""
    own = []
    for path in paths:
        whose = next((key for key, names in NIST.items() if names.fullmatch(nist_name(path))), None)
        if whose == script:
            own.append(path)
        elif whose is None:
            print(f"{suite}: {path} is no file of these suites, by its name")
            tally.absent(suite, "of a name that no script knows")
    return own


class Tally:
    """Counts what passed, failed and was skipped, by the part of a suite."""

    def __init__(self):
        self.parts = {}
        self.shown = 0
        self.not_there = 0

    def part(self, name):
        return self.parts.setdefault(name, [0, 0, {}])

    def check(self, part, passed, describe):
        counts = self.part(part)
        counts[0 if passed else 1] += 1
        if not passed and self.shown < 200:
            self.shown += 1
            print(f"FAIL {part}: {describe}")

    def skip(self, part, reason):
        reasons = self.part(part)[2]
        reasons[reason] = reasons.get(reason, 0) + 1

    def absent(self, suite, why="not there"):
        """A suite of the script's whose data was not found: said, as a skip,
        and no case of a run that has no other (finish)."""
        self.skip(suite, why)
        self.not_there += 1

    def suites(self, asked, functions):
        """Runs each suite's function, by its name, which puts its cases in
        `asked` or skips them; one that does neither is not there."""
        for name, function in functions.items():
            before = len(asked), self.count()
            function()
            if (len(asked), self.count()) == before:
                self.absent(name)

    def count(self):
        return sum(passed + failed + sum(skipped.values()) for passed, failed, skipped in self.parts.values())

    def finish(self):
        """Says the counts, and ends the script: with 1 if a case failed, or
        if none was found, as where the data is at another path."""
        width = max((len(name) for name in self.parts), default=0)
        total = [0, 0, 0]
        for name, (passed, failed, skipped) in sorted(self.parts.items()):
            reasons = "; ".join(f"{count} {reason}" for reason, count in sorted(skipped.items()))
            print(f"{name:{width}}  {passed:6} passed  {failed:4} failed  {sum(skipped.values()):5} skipped" + (f"  ({reasons})" if reasons else ""))
            total = [total[0] + passed, total[1] + failed, total[2] + sum(skipped.values())]
        print(f"{'all':{width}}  {total[0]:6} passed  {total[1]:4} failed  {total[2]:5} skipped")
        nothing = self.count() == self.not_there
        if nothing:
            print("no case was found: is the data where the script was told, and is what it was asked for there?")
        sys.exit(1 if total[1] or nothing else 0)

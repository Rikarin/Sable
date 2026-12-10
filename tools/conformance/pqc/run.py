#!/usr/bin/env python3
"""Sable.Crypto's post-quantum algorithms against NIST's ACVP vectors and
Wycheproof's: ML-KEM, ML-DSA and SLH-DSA.

    python3 -I tools/conformance/pqc/fetch.py data/pqc
    python3 -I tools/conformance/pqc/run.py data/pqc
"""

import argparse
import json
import pathlib
import sys

HERE = pathlib.Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
import common

tally = common.Tally()
asked = []


def ask(part, line, check, describe):
    asked.append((part, line, check, describe))


def equals(expected):
    expected = expected.lower() or "-"
    return lambda answer: answer == expected


def word(value):
    return value.lower() or "-"


def size(parameter_set):
    return parameter_set.split("-")[-1]


def acvp_ml_kem(data):
    for group in data.get("ML-KEM-keyGen-FIPS203", {}).get("testGroups", []):
        set = size(group["parameterSet"])
        for test in group["tests"]:
            ask("ACVP ML-KEM keyGen", f"mlkem keygen {set} {word(test['d'] + test['z'])}", equals(test["ek"] + " " + test["dk"]), f"{group['parameterSet']} {test['tcId']}")
    for group in data.get("ML-KEM-encapDecap-FIPS203", {}).get("testGroups", []):
        set, function = size(group["parameterSet"]), group["function"]
        for test in group["tests"]:
            describe = f"{group['parameterSet']} {test['tcId']}: {test.get('reason', '')}"
            if function == "encapsulation":
                ask("ACVP ML-KEM encapsulation", f"mlkem encaps {set} {word(test['ek'])} {word(test['m'])}", equals(test["c"] + " " + test["k"]), describe)
            elif function == "decapsulation":
                ask("ACVP ML-KEM decapsulation", f"mlkem decaps {set} {word(test['dk'])} {word(test['c'])}", equals(test["k"]), describe)
            else:
                kind = "public" if function == "encapsulationKeyCheck" else "private"
                key = test["ek"] if kind == "public" else test["dk"]
                ask(f"ACVP ML-KEM {function}", f"mlkem {kind} {set} {word(key)}", equals("valid" if test["testPassed"] else "error"), describe)


def wycheproof_ml_kem(file, data):
    for group in data["testGroups"]:
        set, kind = size(group["parameterSet"]), group["type"]
        for test in group["tests"]:
            describe = f"{file} {test['tcId']}: {test['result']}: {test.get('comment', '')} {test.get('flags', [])}"
            valid = test["result"] == "valid"
            if kind == "MLKEMTest":
                # The seed's key, its public key and the secret of a ciphertext.
                if "ek" in test:
                    ask("Wycheproof ML-KEM", f"mlkem keygen {set} {word(test['seed'])}", lambda answer, ek=test["ek"].lower(): answer.split(" ")[0] == ek, describe + " (public key)")
                ask("Wycheproof ML-KEM", f"mlkem seeded {set} {word(test['seed'])} {word(test['c'])}", equals(test["K"] if valid else "error"), describe)
            elif kind == "MLKEMEncapsTest":
                ask("Wycheproof ML-KEM encapsulation", f"mlkem encaps {set} {word(test['ek'])} {word(test['m'])}", equals(test["c"] + " " + test["K"] if valid else "error"), describe)
            elif kind == "MLKEMKeyGen":
                ask("Wycheproof ML-KEM keyGen", f"mlkem keygen {set} {word(test['seed'])}", equals(test["ek"] + " " + test["dk"]), describe)
            elif kind == "MLKEMDecapsValidationTest":
                ask("Wycheproof ML-KEM decapsulation", f"mlkem decaps {set} {word(test['dk'])} {word(test['c'])}", equals(test["K"] if valid else "error"), describe)
            else:
                tally.skip(kind, "of a kind the script does not know")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("data", type=pathlib.Path)
    arguments = parser.parse_args()
    acvp = {file.stem: json.loads(file.read_text(encoding="utf-8")) for file in sorted((arguments.data / "acvp").glob("*.json"))}
    acvp_ml_kem(acvp)
    for file in sorted((arguments.data / "wycheproof").glob("mlkem_*.json")):
        wycheproof_ml_kem(file.name, json.loads(file.read_text(encoding="utf-8")))
    answers = common.ask(common.build(HERE / "answer.sb"), [line for _, line, _, _ in asked])
    for (part, line, check, describe), answer in zip(asked, answers):
        tally.check(part, check(answer), f"{describe}: answered {answer[:200]}")
    tally.finish()


main()

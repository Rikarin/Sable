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
sys.path.insert(0, str(HERE))
import common
import fetch

tally = common.Tally()
asked = []


def ask(part, line, check, describe):
    asked.append((part, line, check, describe))


def equals(expected):
    expected = expected.lower() or "-"
    return lambda answer: answer == expected


def word(value):
    return (value or "").lower() or "-"


def size(parameter_set):
    return parameter_set.split("-")[-1]


def acvp_ml_kem(data):
    for group in data["ML-KEM-keyGen-FIPS203"]["testGroups"]:
        set = size(group["parameterSet"])
        for test in group["tests"]:
            ask("ACVP ML-KEM keyGen", f"mlkem keygen {set} {word(test['d'] + test['z'])}", equals(test["ek"] + " " + test["dk"]), f"{group['parameterSet']} {test['tcId']}")
    for group in data["ML-KEM-encapDecap-FIPS203"]["testGroups"]:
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


HASHES = {"SHA2-256", "SHA2-384", "SHA2-512", "SHA3-256", "SHA3-384", "SHA3-512"}


def signature_kind(group):
    """How an ACVP group's message is signed: pure, prehash, mu or internal."""
    if group.get("externalMu"):
        return "mu"
    if group.get("signatureInterface") == "internal":
        return "internal"
    return "prehash" if group.get("preHash") == "preHash" else "pure"


def acvp_ml_dsa(data):
    for group in data["ML-DSA-keyGen-FIPS204"]["testGroups"]:
        set = size(group["parameterSet"])
        for test in group["tests"]:
            ask("ACVP ML-DSA keyGen", f"mldsa keygen {set} {word(test['seed'])}", equals(test["pk"] + " " + test["sk"]), f"{group['parameterSet']} {test['tcId']}")
    for mode in ("sigGen", "sigVer"):
        for group in data[f"ML-DSA-{mode}-FIPS204"]["testGroups"]:
            set, kind = size(group["parameterSet"]), signature_kind(group)
            part = f"ACVP ML-DSA {mode} {kind}"
            for test in group["tests"]:
                hash = test.get("hashAlg", "none")
                if kind == "prehash" and hash not in HASHES:
                    tally.skip(part, f"of {hash}, which the library has not")
                    continue
                data_word = word(test["mu"] if kind == "mu" else test["message"])
                describe = f"{group['parameterSet']} {test['tcId']}: {test.get('reason', '')}"
                if mode == "sigGen":
                    rnd = word(test.get("rnd", "")) if not group["deterministic"] else "-"
                    ask(part, f"mldsa sign {set} expanded {word(test['sk'])} - {kind} {word(test.get('context', ''))} {rnd} {data_word} {hash}", equals(test["signature"]), describe)
                else:
                    ask(part, f"mldsa verify {set} {word(test['pk'])} {kind} {word(test.get('context', ''))} {data_word} {word(test['signature'])} {hash}", equals("valid" if test["testPassed"] else "invalid"), describe)


def wycheproof_ml_dsa(file, data):
    for group in data["testGroups"]:
        set, kind = data["algorithm"].split("-")[-1], group["type"]
        for test in group["tests"]:
            describe = f"{file} {test['tcId']}: {test['result']}: {test.get('comment', '')} {test.get('flags', [])}"
            result = test["result"]
            form = "pure" if "msg" in test else "mu"
            data_word = word(test["msg"] if form == "pure" else test["mu"])
            if kind == "MlDsaSign":
                key = ("seed", group["privateSeed"]) if "privateSeed" in group else ("expanded", group["privateKey"])
                expected = test["sig"].lower() if result == "valid" else "error"
                check = (lambda answer: True) if result == "acceptable" else equals(expected)
                ask("Wycheproof ML-DSA sign", f"mldsa sign {set} {key[0]} {word(key[1])} {word(group['publicKey'])} {form} {word(test.get('ctx', ''))} {word(test.get('rnd', ''))} {data_word} none", check, describe)
            elif kind == "MlDsaVerify":
                check = (lambda answer: True) if result == "acceptable" else (lambda answer, valid=result == "valid": (answer == "valid") == valid)
                ask("Wycheproof ML-DSA verify", f"mldsa verify {set} {word(group['publicKey'])} {form} {word(test.get('ctx', ''))} {data_word} {word(test['sig'])} none", check, describe)
            else:
                tally.skip(kind, "of a kind the script does not know")


def acvp_slh_dsa(data):
    for group in data["SLH-DSA-keyGen-FIPS205"]["testGroups"]:
        set = group["parameterSet"].removeprefix("SLH-DSA-")
        for test in group["tests"]:
            ask("ACVP SLH-DSA keyGen", f"slhdsa keygen {set} {word(test['skSeed'])} {word(test['skPrf'])} {word(test['pkSeed'])}", equals(test["pk"] + " " + test["sk"]), f"{group['parameterSet']} {test['tcId']}")
    for mode in ("sigGen", "sigVer"):
        for group in data[f"SLH-DSA-{mode}-FIPS205"]["testGroups"]:
            set, kind = group["parameterSet"].removeprefix("SLH-DSA-"), signature_kind(group)
            part = f"ACVP SLH-DSA {mode} {kind}"
            for test in group["tests"]:
                hash = test.get("hashAlg", "none")
                if kind == "internal":
                    tally.skip(part, "of the internal interface, which the library does not offer")
                    continue
                if kind == "prehash" and hash not in HASHES:
                    tally.skip(part, f"of {hash}, which the library has not")
                    continue
                describe = f"{group['parameterSet']} {test['tcId']}: {test.get('reason', '')}"
                if mode == "sigGen":
                    rnd = word(test.get("additionalRandomness", "")) if not group["deterministic"] else "-"
                    ask(part, f"slhdsa sign {set} {word(test['sk'])} {kind} {word(test.get('context', ''))} {rnd} {word(test['message'])} {hash}", equals(test["signature"]), describe)
                else:
                    ask(part, f"slhdsa verify {set} {word(test['pk'])} {kind} {word(test.get('context', ''))} {word(test['message'])} {word(test['signature'])} {hash}", equals("valid" if test["testPassed"] else "invalid"), describe)


def wycheproof(directory, pattern, function):
    for file in sorted(directory.glob(pattern)):
        function(file.name, json.loads(file.read_text(encoding="utf-8")))


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("data", type=pathlib.Path)
    parser.add_argument("--only", default="mlkem,mldsa,slhdsa", help="the algorithms to run, apart by commas")
    arguments = parser.parse_args()
    only = arguments.only.split(",")
    if unknown := set(only) - {"mlkem", "mldsa", "slhdsa"}:
        parser.error(f"--only: no algorithm '{min(unknown)}'")
    prefixes = tuple({"mlkem": ("acvp/ML-KEM-", "wycheproof/mlkem_"), "mldsa": ("acvp/ML-DSA-", "wycheproof/mldsa_"), "slhdsa": ("acvp/SLH-DSA-",)}[name] for name in only)
    common.require(arguments.data / f"{name}.json" for name in fetch.FILES if name.startswith(sum(prefixes, ())))
    acvp = {file.stem: json.loads(file.read_text(encoding="utf-8")) for file in sorted((arguments.data / "acvp").glob("*.json"))}
    if "mlkem" in only:
        tally.suites(asked, {
            "ACVP ML-KEM": lambda: acvp_ml_kem(acvp),
            "Wycheproof ML-KEM": lambda: wycheproof(arguments.data / "wycheproof", "mlkem_*.json", wycheproof_ml_kem),
        })
    if "mldsa" in only:
        tally.suites(asked, {
            "ACVP ML-DSA": lambda: acvp_ml_dsa(acvp),
            "Wycheproof ML-DSA": lambda: wycheproof(arguments.data / "wycheproof", "mldsa_*.json", wycheproof_ml_dsa),
        })
    if "slhdsa" in only:
        tally.suites(asked, {"ACVP SLH-DSA": lambda: acvp_slh_dsa(acvp)})
    answers = common.ask(common.build(HERE / "answer.sb"), [line for _, line, _, _ in asked])
    for (part, line, check, describe), answer in zip(asked, answers):
        tally.check(part, check(answer), f"{describe}: answered {answer[:200]}")
    tally.finish()


if __name__ == "__main__":
    main()

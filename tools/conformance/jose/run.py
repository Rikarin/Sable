#!/usr/bin/env python3
"""Sable.Crypto.Jose's tests of RFC 7520 (the JOSE cookbook), RFC 8037's
examples and the COSE Working Group's examples, written from their data.

    python3 -I tools/conformance/jose/run.py fetch <data>
    python3 -I tools/conformance/jose/run.py write <data> [--check]

fetch downloads into <data> (a new, empty directory) the JSON files of the
ietf-jose/cookbook and cose-wg/Examples repositories at the commits COOKBOOK
and COSE, as cookbook/ and cose/. The data is read as JSON, never run.

write makes of them tests/lib/Sable.Crypto.Jose/Cookbook.sb and
CoseExamples.sb, which the module's tests (`sable test
tests/lib/Sable.Crypto.Jose`) check every case of; with --check it writes
nothing and exits with 1 if either differs from what it would write.

Left out, and counted: RFC 7520 §5.1 and §5.2 (RSA1_5, RSA-OAEP: the library
has no RSA encryption yet, #588) and §5.13's RSA1_5 recipient; COSE
examples of an algorithm or message the library does not have (COSE_Sign,
COSE_Mac, COSE_Encrypt with recipients, Ed448, AES-MAC, HKDF, key wrap),
of a Partial IV, and ecdsa-sig-04 (ES512 of a P-256 key, which RFC 9053
does not allow).
"""

import base64
import glob
import io
import json
import os
import pathlib
import sys
import urllib.request
import zipfile

COOKBOOK = ("ietf-jose/cookbook", "13692b68bfc18b99557a5b1ed311fd5077bfff04")
COSE = ("cose-wg/Examples", "53c9d634333bb4f529d78f5980fffa2667ee2c12")
TESTS = pathlib.Path(__file__).resolve().parents[3] / "tests" / "lib" / "Sable.Crypto.Jose"

COSE_DIRECTORIES = [
    "sign1-tests", "mac0-tests", "encrypted-tests", "ecdsa-examples", "eddsa-examples", "hmac-examples", "aes-gcm-examples",
    "aes-ccm-examples", "chacha-poly-examples", "RFC8152",
]
COSE_ALGORITHMS = {
    "ES256", "ES384", "ES512", "EdDSA", "HS256", "HS384", "HS512", "HS256/64", "A128GCM", "A192GCM", "A256GCM", "ChaCha-Poly1305",
    "AES-CCM-16-128/64", "AES-CCM-16-256/64", "AES-CCM-64-128/64", "AES-CCM-64-256/64", "AES-CCM-16-128/128",
    "AES-CCM-16-256/128", "AES-CCM-64-128/128", "AES-CCM-64-256/128",
}


def fetch(data):
    if data.exists() and any(data.iterdir()):
        sys.exit(f"{data} is not empty")
    for (repository, commit), into in [(COOKBOOK, "cookbook"), (COSE, "cose")]:
        url = f"https://codeload.github.com/{repository}/zip/{commit}"
        with urllib.request.urlopen(url, timeout=120) as response:
            archive = zipfile.ZipFile(io.BytesIO(response.read()))
        count = 0
        for member in archive.namelist():
            parts = pathlib.PurePosixPath(member).parts[1:]
            if not member.endswith(".json") or not parts or any(part in ("..", "") or ":" in part for part in parts):
                continue
            path = data.joinpath(into, *parts)
            path.parent.mkdir(parents=True, exist_ok=True)
            path.write_bytes(archive.read(member))
            count += 1
        print(f"{repository} at {commit[:12]}: {count} JSON files")


def raw(text):
    if '"#' in text:
        raise ValueError(f"a text a raw string cannot hold: {text[:40]!r}")
    return '#"' + text + '"#'


def compact(value):
    return json.dumps(value, separators=(",", ":"), ensure_ascii=False)


def b64u(data):
    return base64.urlsafe_b64encode(data).decode().rstrip("=")


def load(path):
    with open(path, encoding="utf-8") as file:
        return json.load(file)


def outputs(document):
    def optional(name):
        if name not in document:
            return "none"
        return raw(document[name]) if name == "compact" else raw(compact(document[name]))

    return optional


def cookbook(root, left):
    out = [
        "module Cookbook\n",
        "// RFC 7520's examples (the JOSE cookbook), as its machine-readable copy",
        "// (the ietf-jose/cookbook repository) has them: the keys of §3, the",
        "// signatures of §4 and the encryptions of §5 the library has.",
        "// tools/conformance/jose/run.py writes this file.\n",
        "/// A JWS of §4: the keys and algorithms, and what it is in each form.",
        "public struct SignedCase: Debug {",
    ]
    for name in ["section", "keys", "algorithms", "payload", "compact", "json", "flattened"]:
        kind = "String?" if name in ("compact", "flattened") else ("String[>..]" if name in ("keys", "algorithms") else "String")
        out.append(f"    public let {name}: {kind}")
    out += ["    public let isReproducible: Bool\n", "    public fn debugDescription() -> String => section", "}\n"]
    for name, file in [
        ("ecPublicKey", "3_1.ec_public_key"), ("ecPrivateKey", "3_2.ec_private_key"), ("rsaPublicKey", "3_3.rsa_public_key"),
        ("rsaPrivateKey", "3_4.rsa_private_key"), ("macKey", "3_5.symmetric_key_mac_computation"),
        ("encryptionKey", "3_6.symmetric_key_encryption"),
    ]:
        out.append(f"public let {name} = {raw(compact(load(os.path.join(root, 'jwk', file + '.json'))))}\n")
    out.append("public let signed: SignedCase[>..] = [")
    for file in sorted(glob.glob(os.path.join(root, "jws", "*.json"))) + [os.path.join(root, "curve25519", "jws.json")]:
        document = load(file)
        section = os.path.basename(file).split(".")[0].replace("_", ".")
        if section == "jws":
            section = "RFC 8037 A.4"
        keys = document["input"]["key"]
        keys = keys if isinstance(keys, list) else [keys]
        algorithms = document["input"]["alg"]
        algorithms = algorithms if isinstance(algorithms, list) else [algorithms]
        result = document["output"]
        optional = outputs(result)
        out.append(
            f'    SignedCase(section: "{section}", keys: [{", ".join(raw(compact(k)) for k in keys)}], '
            f'algorithms: [{", ".join(chr(34) + a + chr(34) for a in algorithms)}], payload: "{document["input"]["payload"]}", '
            f'compact: {optional("compact")}, json: {raw(compact(result["json"]))}, flattened: {optional("json_flat")}, '
            f'isReproducible: {str(bool(document.get("reproducible"))).lower()}),'
        )
    out.append("]")
    out += [
        "\n/// A JWE of §5: the keys, and what it is in each form.",
        "public struct EncryptedCase: Debug {",
    ]
    for name, kind in [
        ("section", "String"), ("keys", "String[>..]"), ("plaintext", "String"), ("compact", "String?"), ("json", "String"),
        ("flattened", "String?"),
    ]:
        out.append(f"    public let {name}: {kind}")
    out += [
        "\n    public fn debugDescription() -> String => section",
        "}\n",
        "// RSA1_5 (§5.1) and RSA-OAEP (§5.2) are left out: the library has no RSA",
        "// encryption. §5.13 has one recipient of RSA1_5 among its three.",
        "public let encrypted: EncryptedCase[>..] = [",
    ]
    files = sorted(glob.glob(os.path.join(root, "jwe", "*.json")), key=lambda f: int(os.path.basename(f).split(".")[0].split("_")[1]))
    for file in files + [os.path.join(root, "curve25519", "ecdh-es.json")]:
        document = load(file)
        section = os.path.basename(file).split(".")[0].replace("_", ".")
        if section == "ecdh-es":
            section = "RFC 8037 A.6"
        given = document["input"]
        if given["alg"] in ("RSA1_5", "RSA-OAEP"):
            left.append(f"RFC 7520 {section}: {given['alg']}")
            continue
        if "pwd" in given:
            keys = [{"kty": "oct", "k": b64u(given["pwd"].encode("utf-8"))}]
        else:
            keys = given["key"] if isinstance(given["key"], list) else [given["key"]]
            if any(k["kty"] == "RSA" for k in keys):
                left.append(f"RFC 7520 {section}: its RSA recipient")
            keys = [k for k in keys if k["kty"] != "RSA"]
        result = document["output"]
        optional = outputs(result)
        out.append(
            f'    EncryptedCase(section: "{section}", keys: [{", ".join(raw(compact(k)) for k in keys)}], '
            f'plaintext: {raw(given["plaintext"])}, compact: {optional("compact")}, json: {raw(compact(result["json"]))}, '
            f'flattened: {optional("json_flat")}),'
        )
    out.append("]")
    return "\n".join(out) + "\n"


def cose(root, left):
    out = [
        "module CoseExamples", "",
        "// The COSE Working Group's examples (the cose-wg/Examples repository) of",
        "// COSE_Sign1, COSE_Mac0 and COSE_Encrypt0 by the algorithms the library has,",
        "// RFC 8152's (RFC 9052's) appendix C among them: those that must verify,",
        "// and those changed so that they must not. A secret key is the CEK the",
        "// example gives, as RFC 8152 C.4.1's JWK is not Base64url. A Partial IV,",
        "// Ed448 and ES512 of P-256 (ecdsa-sig-04) are left out.",
        "// tools/conformance/jose/run.py writes this file.", "",
        "/// An example: what kind of message, the key, the external data, the CBOR",
        "/// in hexadecimal, and whether it is one that must fail.",
        "public struct CoseCase: Debug {",
    ]
    for name, kind in [
        ("name", "String"), ("kind", "String"), ("key", "String"), ("external", "String"), ("cbor", "String"), ("plaintext", "String"),
        ("fails", "Bool"),
    ]:
        out.append(f"    public let {name}: {kind}")
    out += ["", "    public fn debugDescription() -> String => name", "}", "", "public let coseCases: CoseCase[>..] = ["]
    for directory in COSE_DIRECTORIES:
        for file in sorted(glob.glob(os.path.join(root, directory, "*.json"))):
            document = load(file)
            given = document["input"]
            name = directory + "/" + os.path.basename(file)[:-5]
            kind = next((k for k in ("sign0", "mac0", "encrypted") if k in given), None)
            if kind is None:
                left.append(f"{name}: a COSE_Sign, COSE_Mac or COSE_Encrypt")
                continue
            message = given[kind]
            algorithm = message.get("alg") or message.get("protected", {}).get("alg") or message.get("unprotected", {}).get("alg")
            if algorithm not in COSE_ALGORITHMS:
                left.append(f"{name}: {algorithm}")
                continue
            if "partialIV_hex" in message.get("unprotected", {}):
                left.append(f"{name}: a Partial IV")
                continue
            key = dict(message["key"] if kind == "sign0" else message["recipients"][0]["key"])
            for label in list(key):
                if label.endswith("_hex"):
                    key[label[:-4]] = b64u(bytes.fromhex(key.pop(label)))
            if key.get("crv") == "Ed448" or algorithm == "ES512" and key.get("crv") != "P-521":
                left.append(f"{name}: {algorithm} of {key.get('crv')}")
                continue
            secret = document.get("intermediates", {}).get("CEK_hex")
            if secret and key.get("kty") == "oct":
                key["k"] = b64u(bytes.fromhex(secret))
            out.append(
                f'    CoseCase(name: "{name}", kind: "{kind}", key: {raw(compact(key))}, external: "{message.get("external", "")}", '
                f'cbor: "{document["output"]["cbor"]}", plaintext: "{given["plaintext"]}", fails: {str(bool(document.get("fail"))).lower()}),'
            )
    out.append("]")
    return "\n".join(out) + "\n"


def write(data, check):
    left = []
    files = {
        TESTS / "Cookbook.sb": cookbook(str(data / "cookbook"), left),
        TESTS / "CoseExamples.sb": cose(str(data / "cose"), left),
    }
    differs = False
    for path, text in files.items():
        old = path.read_text(encoding="utf-8") if path.exists() else None
        if old == text:
            print(f"{path.name}: unchanged, {text.count('Case(')} cases")
        elif check:
            print(f"{path.name}: differs")
            differs = True
        else:
            path.write_text(text, encoding="utf-8", newline="\n")
            print(f"{path.name}: written, {text.count('Case(')} cases")
    print(f"left out: {len(left)}")
    for reason in left:
        print(f"    {reason}")
    return 1 if differs else 0


def main():
    if len(sys.argv) < 3 or sys.argv[1] not in ("fetch", "write"):
        sys.exit(__doc__)
    data = pathlib.Path(sys.argv[2])
    if sys.argv[1] == "fetch":
        fetch(data)
        return 0
    return write(data, "--check" in sys.argv[3:])


if __name__ == "__main__":
    sys.exit(main())

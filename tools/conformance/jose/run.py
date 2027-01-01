#!/usr/bin/env python3
"""Sable.Crypto.Jose's tests of RFC 7520 (the JOSE cookbook), RFC 8037's
examples and the COSE Working Group's examples, written from their data.

    python3 -I tools/conformance/jose/run.py fetch <data>
    python3 -I tools/conformance/jose/run.py write <data> [--check]
    python3 -I tools/conformance/jose/run.py wycheproof <data/wycheproof>

fetch downloads into <data> (a new, empty directory) the JSON files of the
ietf-jose/cookbook and cose-wg/Examples repositories at the commits COOKBOOK
and COSE, as cookbook/ and cose/, each archive held to its SHA-256. The data is read as JSON, never run.

write makes of them tests/lib/Sable.Crypto.Jose/Cookbook.sb and
CoseExamples.sb, which the module's tests (`sable test
tests/lib/Sable.Crypto.Jose`) check every case of; with --check it writes
nothing and exits with 1 if either differs from what it would write.

Every example of RFC 7520 is written. Left out, and counted: COSE
examples of an algorithm the library does not have (Ed448), signatures of
ES512 by a P-256 key (ecdsa-04, ecdsa-sig-04: RFC 9053 does not allow it),
and recipients that agree on a key (ECDH-ES, ECDH-SS, HKDF) or have
recipients of their own (RFC 8152's appendix B): an example whose every
recipient is such is left out, one with others is written with those.
Not read at all: the directories of what the library does not have —
countersignatures (countersign, countersign1), ECDH and HKDF recipients
(ecdh-*, hkdf-*, X25519-tests), hash-based signatures (hashsig).

wycheproof asks the library of Wycheproof's JWS, JWE and JWK vectors
(json_web_*_test.json), by answer.sb beside this: a valid token gives what it
says, an invalid one nothing, with the group's private key and its public one
if it has one, every algorithm but "none" allowed.
"""

import base64
import glob
import io
import json
import os
import pathlib
import re
import sys
import zipfile

HERE = pathlib.Path(__file__).resolve().parent
sys.path.insert(0, str(HERE.parent))
import common  # noqa: E402
import fetching  # noqa: E402

# Each repository's commit, and the SHA-256 of GitHub's archive of it.
COOKBOOK = ("ietf-jose/cookbook", "13692b68bfc18b99557a5b1ed311fd5077bfff04", "fdb2114433c238699ebe8c4de33770a084a488f14be5cdc14f78729a76687d10")
COSE = ("cose-wg/Examples", "53c9d634333bb4f529d78f5980fffa2667ee2c12", "f323f1d1906253d6ea68ab0992bfabc27b0076926cc86199f9d3c73a6c514031")
TESTS = HERE.parents[2] / "tests" / "lib" / "Sable.Crypto.Jose"

COSE_DIRECTORIES = [
    "sign1-tests", "mac0-tests", "encrypted-tests", "sign-tests", "mac-tests", "enveloped-tests", "ecdsa-examples",
    "eddsa-examples", "rsa-pss-examples", "hmac-examples", "cbc-mac-examples", "aes-gcm-examples", "aes-ccm-examples",
    "chacha-poly-examples", "aes-wrap-examples", "rsa-oaep-examples", "x509-examples", "CWT", "RFC8152",
]
COSE_SIGNING = {"ES256", "ES384", "ES512", "EdDSA", "RSA-PSS-256", "RSA-PSS-384", "RSA-PSS-512"}
COSE_CONTENT = {
    "HS256", "HS384", "HS512", "HS256/64", "AES-MAC-128/64", "AES-MAC-256/64", "AES-MAC-128/128", "AES-MAC-256/128", "A128GCM",
    "A192GCM", "A256GCM", "ChaCha-Poly1305", "AES-CCM-16-128/64", "AES-CCM-16-256/64", "AES-CCM-64-128/64",
    "AES-CCM-64-256/64", "AES-CCM-16-128/128", "AES-CCM-16-256/128", "AES-CCM-64-128/128", "AES-CCM-64-256/128",
}
COSE_RECIPIENTS = {"direct", "A128KW", "A192KW", "A256KW", "RSA-OAEP", "RSA-OAEP-256", "RSA-OAEP-512"}


def fetch(data):
    if data.exists() and any(data.iterdir()):
        sys.exit(f"{data} is not empty")
    for (repository, commit, digest), into in [(COOKBOOK, "cookbook"), (COSE, "cose")]:
        url = f"https://codeload.github.com/{repository}/zip/{commit}"
        archive = zipfile.ZipFile(io.BytesIO(fetching.fetched(url, digest)))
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
        kind = "String?" if name in ("compact", "flattened") else ("String[]" if name in ("keys", "algorithms") else "String")
        out.append(f"    public let {name}: {kind}")
    out += ["    public let isReproducible: Bool\n", "    public fn debugDescription() -> String => section", "}\n"]
    for name, file in [
        ("ecPublicKey", "3_1.ec_public_key"), ("ecPrivateKey", "3_2.ec_private_key"), ("rsaPublicKey", "3_3.rsa_public_key"),
        ("rsaPrivateKey", "3_4.rsa_private_key"), ("macKey", "3_5.symmetric_key_mac_computation"),
        ("encryptionKey", "3_6.symmetric_key_encryption"),
    ]:
        out.append(f"public let {name} = {raw(compact(load(os.path.join(root, 'jwk', file + '.json'))))}\n")
    out.append("public let signed: SignedCase[] = [")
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
        ("section", "String"), ("keys", "String[]"), ("plaintext", "String"), ("compact", "String?"), ("json", "String"),
        ("flattened", "String?"),
    ]:
        out.append(f"    public let {name}: {kind}")
    out += [
        "\n    public fn debugDescription() -> String => section",
        "}\n",
        "public let encrypted: EncryptedCase[] = [",
    ]
    files = sorted(glob.glob(os.path.join(root, "jwe", "*.json")), key=lambda f: int(os.path.basename(f).split(".")[0].split("_")[1]))
    for file in files + [os.path.join(root, "curve25519", "ecdh-es.json")]:
        document = load(file)
        section = os.path.basename(file).split(".")[0].replace("_", ".")
        if section == "ecdh-es":
            section = "RFC 8037 A.6"
        given = document["input"]
        if "pwd" in given:
            keys = [{"kty": "oct", "k": b64u(given["pwd"].encode("utf-8"))}]
        else:
            keys = given["key"] if isinstance(given["key"], list) else [given["key"]]
        result = document["output"]
        optional = outputs(result)
        out.append(
            f'    EncryptedCase(section: "{section}", keys: [{", ".join(raw(compact(k)) for k in keys)}], '
            f'plaintext: {raw(given["plaintext"])}, compact: {optional("compact")}, json: {raw(compact(result["json"]))}, '
            f'flattened: {optional("json_flat")}),'
        )
    out.append("]")
    return "\n".join(out) + "\n"


def alg(layer):
    return layer.get("alg") or layer.get("protected", {}).get("alg") or layer.get("unprotected", {}).get("alg")


def jwk(key):
    """The example's key as a JWK: its members in hexadecimal in Base64url,
    COSE's names of them made JOSE's."""
    made = {}
    for label, value in key.items():
        if label.endswith("_hex"):
            label, value = label[:-4], b64u(bytes.fromhex(value))
        made[{"dP": "dp", "dQ": "dq"}.get(label, label)] = value
    if made.get("kty") == "EC2":
        made["kty"] = "EC"
    return made


def named(key, layer):
    """The key, of the id the layer's header gives it, if any."""
    kid = layer.get("protected", {}).get("kid") or layer.get("unprotected", {}).get("kid")
    key.pop("kid", None)
    if kid:
        key["kid"] = kid
    return key


def cose(root, left):
    out = [
        "module CoseExamples", "",
        "// The COSE Working Group's examples (the cose-wg/Examples repository) of",
        "// every message, by the algorithms and recipients the library has, RFC",
        "// 8152's (RFC 9052's) appendix C among them: those that must verify, and",
        "// those changed so that they must not. A key of a recipient \"direct\" is",
        "// the CEK the example gives, as RFC 8152 C.4.1's JWK is not Base64url; a",
        "// Base IV, the IV the example gives without its Partial IV.",
        "// tools/conformance/jose/run.py writes this file.", "",
        "/// An example: what kind of message, the keys that open it (a signer's",
        "/// or a recipient's each), and in hexadecimal the Base IV, the external",
        "/// data, the CBOR and the plaintext; and whether it is one that must",
        "/// fail.",
        "public struct CoseCase: Debug {",
    ]
    for name, kind in [
        ("name", "String"), ("kind", "String"), ("keys", "String[]"), ("baseIv", "String"), ("external", "String"),
        ("cbor", "String"), ("plaintext", "String"), ("fails", "Bool"),
    ]:
        out.append(f"    public let {name}: {kind}")
    out += ["", "    public fn debugDescription() -> String => name", "}", "", "public let coseCases: CoseCase[] = ["]
    for directory in COSE_DIRECTORIES:
        for file in sorted(glob.glob(os.path.join(root, directory, "*.json"))):
            document = load(file)
            given = document["input"]
            name = directory + "/" + os.path.basename(file)[:-5]
            kind = next((k for k in ("sign0", "mac0", "encrypted", "sign", "mac", "enveloped") if k in given), None)
            if kind is None:
                left.append(f"{name}: no message")
                continue
            message = given[kind]
            if "crit" in message.get("protected", {}):
                left.append(f"{name}: a critical header label, which a caller has to name")
                continue
            external = message.get("external", "")
            keys = []
            if kind == "sign0" or kind == "sign":
                for signer in [message] if kind == "sign0" else message["signers"]:
                    algorithm, key = alg(signer), named(jwk(signer["key"]), signer)
                    external = external or signer.get("external", "")
                    if algorithm not in COSE_SIGNING:
                        left.append(f"{name}: a signer of {algorithm}")
                    elif key.get("crv") == "Ed448" or algorithm == "ES512" and key.get("crv") != "P-521":
                        left.append(f"{name}: a signer of {algorithm} of {key.get('crv')}")
                    else:
                        keys.append(key)
            else:
                algorithm = alg(message)
                if algorithm not in COSE_CONTENT:
                    left.append(f"{name}: {algorithm}")
                    continue
                secrets = document.get("intermediates", {})
                for recipient in message["recipients"]:
                    way, key = alg(recipient), named(jwk(recipient["key"]), recipient) if "key" in recipient else {}
                    if way not in COSE_RECIPIENTS or "recipients" in recipient:
                        left.append(f"{name}: a recipient of {way}" + (" with recipients" if "recipients" in recipient else ""))
                        continue
                    if way == "direct" and secrets.get("CEK_hex"):
                        key["k"] = b64u(bytes.fromhex(secrets["CEK_hex"]))
                    keys.append(key)
            if not keys:
                continue
            plaintext = given.get("plaintext_hex") or given["plaintext"].encode("utf-8").hex()
            base = ""
            partial = message.get("unprotected", {}).get("partialIV_hex")
            if partial:
                full = bytes.fromhex(message.get("unsent", {})["IV_hex"])
                padded = bytes(len(full) - len(bytes.fromhex(partial))) + bytes.fromhex(partial)
                base = bytes(a ^ b for a, b in zip(full, padded)).hex().upper()
            out.append(
                f'    CoseCase(name: "{name}", kind: "{kind}", keys: [{", ".join(raw(compact(k)) for k in keys)}], baseIv: "{base}", '
                f'external: "{external}", cbor: "{document["output"]["cbor"]}", plaintext: "{plaintext}", '
                f'fails: {str(bool(document.get("fail"))).lower()}),'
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


def unasked(group, key, test, token):
    """Why a vector is not asked: what it wants is not what the RFCs, or the
    others, want. None of one that is."""
    if group["comment"] in ("jws_mixedSymmetryKeyset", "jws_duplicate_kid"):
        return "of a set of keys RFC 7517 allows: a MAC's beside a signature's, or two of one 'kid'"
    if test["result"] != "valid":
        same = any(other["result"] == "valid" and other.get("jws") == token for other in group["tests"])
        return "marked invalid, and byte for byte the one marked valid" if same and "jws" in test else None
    if not re.fullmatch(r"[A-Za-z0-9_.-]*", token):
        return "marked valid, with a character that is not Base64url's (RFC 7515 §2)"
    if "keys" in key:
        return None
    header = json.loads(base64.urlsafe_b64decode(token.split(".")[0] + "=="))
    if "jws" in test and key.get("alg", header["alg"]) != header["alg"]:
        return "of a key whose 'alg' is another than the token's"
    if "jws" in test and "verify" not in key.get("key_ops", ["verify"]):
        return "of a private key whose 'key_ops' does not have 'verify'; its public key is asked"
    return None


def wycheproof(data):
    tally, asked = common.Tally(), []
    files = sorted(data.rglob("testvectors_v1/json_web_*_test.json"))
    if not files:
        sys.exit(f"no testvectors_v1/json_web_*_test.json in {data}")
    for file in files:
        for group in load(file)["testGroups"]:
            for test in group["tests"]:
                for which in ("private", "public"):
                    # A JWE is not opened by a public key.
                    if which not in group or which == "public" and "jwe" in test:
                        continue
                    kind = "jwe" if "jwe" in test else "jws"
                    # Three are the JSON serialization, which a reader of the
                    # compact one refuses.
                    token = test[kind] if isinstance(test[kind], str) else compact(test[kind])
                    reason = unasked(group, group[which], test, token)
                    if reason:
                        tally.skip(f"{group['type']}, {which} key", reason)
                        continue
                    line = " ".join([kind, compact(group[which]).encode().hex(), token.encode().hex() or "-"])
                    asked.append((group, which, test, line))
    answers = common.ask(common.build(HERE / "answer.sb"), [line for *_, line in asked])
    for (group, which, test, _), answer in zip(asked, answers):
        refused = answer.startswith("error")
        if test["result"] == "valid":
            # A JWE's plaintext is given; a JWS's payload is in it.
            passed = not refused and (test.get("pt") is None or answer == (test["pt"] or "-"))
        else:
            passed = refused
        tally.check(f"{group['type']}, {which} key", passed, f"{group['comment']} {test['tcId']}: {test['result']}: {test['comment']} {test['flags']}: answered {answer[:200]}")
    tally.finish()


def main():
    arguments = common.parser(__doc__)
    arguments.add_argument("what", choices=["fetch", "write", "wycheproof"])
    arguments.add_argument("data", type=pathlib.Path)
    arguments.add_argument("--check", action="store_true", help="of write: write nothing, and fail where a file differs")
    options = arguments.parse_args()
    if options.check and options.what != "write":
        arguments.error("--check is write's")
    if options.what == "fetch":
        fetch(options.data)
        return 0
    if options.what == "wycheproof":
        return wycheproof(options.data)
    return write(options.data, options.check)


if __name__ == "__main__":
    sys.exit(main())

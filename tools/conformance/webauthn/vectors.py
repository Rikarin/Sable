"""Writes tests/lib/Sable.Security/WebAuthnVectors.sb, the test vectors of W3C's
Web Authentication Level 3 (§16, "Test Vectors"), from the specification's
HTML, downloaded:

    curl -o data/webauthn-3.html https://www.w3.org/TR/webauthn-3/
    python3 -I tools/conformance/webauthn/vectors.py data/webauthn-3.html

Each example's registration (its challenge, client data and attestation object,
and the credential's id) and authentication (its challenge, client data,
authenticator data and signature) are kept, in hexadecimal; the keys and the
inputs they were derived from are not. WebAuthnTests checks them."""

import argparse
import html
import pathlib
import re

ROOT = pathlib.Path(__file__).resolve().parents[3]
OUT = ROOT / "tests" / "lib" / "Sable.Security" / "WebAuthnVectors.sb"

FIELDS = [
    ("reg.challenge", "registrationChallenge"),
    ("reg.clientDataJSON", "registrationClientData"),
    ("reg.attestationObject", "attestationObject"),
    ("reg.credential_id", "credentialId"),
    ("auth.challenge", "assertionChallenge"),
    ("auth.clientDataJSON", "assertionClientData"),
    ("auth.authenticatorData", "authenticatorData"),
    ("auth.signature", "signature"),
]


def sections(text):
    """Each example's name (its section's id, less the prefix) and its values."""
    ids = re.findall(r'id="sctn-test-vectors-([^"]+)"', text)
    found = {}
    for k, name in enumerate(ids):
        start = text.find(f'id="sctn-test-vectors-{name}"')
        end = text.find(f'id="sctn-test-vectors-{ids[k + 1]}"') if k + 1 < len(ids) else text.find('id="sctn-', start + 10)
        plain = html.unescape(re.sub(r"<[^>]+>", "", text[start:end]))
        values = {}
        phase = "reg"
        for line in plain.split("\n"):
            if line.strip().startswith("Authentication"):
                phase = "auth"
            match = re.match(r"\s*([A-Za-z_]+)\s*=\s*h'([0-9a-f]*)'", line)
            if match:
                values[f"{phase}.{match.group(1)}"] = match.group(2)
        found[name] = values
    return found


def main():
    arguments = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    arguments.add_argument("specification", type=pathlib.Path, help="the specification's text")
    found = sections(arguments.parse_args().specification.read_text(encoding="utf-8"))
    root = found.pop("attestation-root-cert")["reg.attestation_ca_cert"]
    lines = [
        "module WebAuthnTests",
        "",
        "// W3C's Web Authentication Level 3, §16 \"Test Vectors\": written by",
        "// tools/conformance/webauthn/vectors.py from the specification. Do not edit.",
        "",
        "struct WebAuthnVector {",
    ]
    lines += [f"    let {name}: String" for _, name in [("", "name")] + FIELDS]
    lines += [
        "}",
        "",
        "// The root of every example's attestation certificates.",
        f'let attestationRoot: String = "{root}"',
        "",
        "let webAuthnVectors: WebAuthnVector[] = [",
    ]
    for name, values in found.items():
        lines.append("    WebAuthnVector {")
        lines.append(f'        name: "{name}",')
        for key, field in FIELDS:
            lines.append(f'        {field}: "{values.get(key, "")}",')
        lines.append("    },")
    lines += ["]", ""]
    with open(OUT, "w", encoding="utf-8", newline="\n") as out:
        out.write("\n".join(lines))
    print(f"{OUT}: {len(found)} examples")


if __name__ == "__main__":
    main()

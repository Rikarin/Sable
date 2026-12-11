#!/usr/bin/env python3
"""The PKCS #12, encrypted PKCS #8 and CMS files of Sable.Crypto's and
Sable.Crypto.X509's tests, made by OpenSSL 3 (3.4 or later, for PBMAC1):

    python3 -I tools/conformance/pkcs12/make.py <openssl> <directory>

Each run makes new keys, so the files differ from those under tests/lib but
for their kinds. The tests take tests/lib/Sable.Crypto/pkcs8/*,
tests/lib/Sable.Crypto.X509/pkcs12/* and tests/lib/Sable.Crypto.X509/cms/*
from the directory, and read them knowing only the passwords below.
"""

import os
import pathlib
import subprocess
import sys

PASSWORD = "sable-été"


def run(openssl, directory, *arguments, data=None):
    # A configuration of its own, as an installation may have none.
    environment = dict(os.environ, OPENSSL_CONF=str(directory / "openssl.cnf"))
    done = subprocess.run([openssl, *arguments], cwd=directory, input=data, capture_output=True, env=environment)
    if done.returncode != 0:
        sys.exit(f"openssl {' '.join(arguments)}:\n{done.stderr.decode(errors='replace')}")


def main():
    if len(sys.argv) != 3:
        sys.exit(__doc__)

    openssl = sys.argv[1]
    directory = pathlib.Path(sys.argv[2])
    for part in ("pkcs8", "pkcs12", "cms"):
        (directory / part).mkdir(parents=True, exist_ok=True)

    (directory / "openssl.cnf").write_text("[req]\ndistinguished_name = name\n[name]\n")

    def make(*arguments, data=None):
        run(openssl, directory, *arguments, data=data)

    # A root of RSA, and two leaves it issues: one of P-256 and one of RSA.
    make("req", "-x509", "-newkey", "rsa:2048", "-nodes", "-keyout", "root.key", "-out", "root.crt", "-subj", "/CN=Sable Test Root",
         "-days", "7300", "-addext", "basicConstraints=critical,CA:TRUE", "-addext", "keyUsage=critical,keyCertSign,cRLSign")
    for name, algorithm in (("ec", ["-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256"]), ("rsa", ["-newkey", "rsa:2048"])):
        make("req", *algorithm, "-nodes", "-keyout", f"{name}.key", "-out", f"{name}.csr", "-subj", f"/CN=Sable Test {name.upper()}")
        make("x509", "-req", "-in", f"{name}.csr", "-CA", "root.crt", "-CAkey", "root.key", "-out", f"{name}.crt", "-days", "7300",
             "-extfile", "-", data=b"keyUsage=critical,digitalSignature,keyEncipherment,keyAgreement\nsubjectKeyIdentifier=hash\n")
        make("pkcs8", "-topk8", "-nocrypt", "-in", f"{name}.key", "-out", f"pkcs8/{name}.der", "-outform", "DER")

    # In a file, as UTF-8: a command line on Windows is in the code page.
    (directory / "password.txt").write_bytes(PASSWORD.encode() + b"\n")
    password = "file:password.txt"
    # Encrypted PKCS #8: PBES2 of each kind, and PKCS #12's own scheme.
    for name, arguments in (
        ("aes256-sha512", ["-v2", "aes-256-cbc", "-v2prf", "hmacWithSHA512"]),
        ("aes128-sha1", ["-v2", "aes-128-cbc", "-v2prf", "hmacWithSHA1"]),
        ("des3", ["-v2", "des3"]),
        ("pbe-sha1-3des", ["-v1", "PBE-SHA1-3DES"]),
        ("pbe-sha1-rc2-128", ["-v1", "PBE-SHA1-RC2-128", "-provider", "legacy", "-provider", "default"]),
    ):
        make("pkcs8", "-topk8", "-in", "ec.key", "-outform", "DER", "-out", f"pkcs8/ec-{name}.der", "-passout", password, *arguments)

    # PKCS #12: OpenSSL 3's own, the old one, each scheme, and none.
    export = ["pkcs12", "-export", "-inkey", "ec.key", "-in", "ec.crt", "-certfile", "root.crt", "-name", "Sable EC"]
    for name, arguments in (
        ("ec-aes256", []),
        ("ec-legacy", ["-legacy"]),
        ("ec-3des-sha1", ["-keypbe", "PBE-SHA1-3DES", "-certpbe", "PBE-SHA1-3DES", "-macalg", "sha1"]),
        ("ec-aes128-sha512", ["-keypbe", "AES-128-CBC", "-certpbe", "AES-128-CBC", "-macalg", "sha512"]),
        ("ec-pbmac1", ["-pbmac1_pbkdf2", "-pbmac1_pbkdf2_md", "sha256"]),
        ("ec-plain", ["-keypbe", "NONE", "-certpbe", "NONE", "-nomac"]),
    ):
        make(*export, "-out", f"pkcs12/{name}.p12", "-passout", password, *arguments)

    make(*export, "-out", "pkcs12/ec-empty.p12", "-passout", "pass:")
    make("pkcs12", "-export", "-inkey", "rsa.key", "-in", "rsa.crt", "-out", "pkcs12/rsa-aes256.p12", "-passout", password)
    for name in ("root", "ec", "rsa"):
        (directory / "pkcs12" / f"{name}.crt").write_bytes((directory / f"{name}.crt").read_bytes())

    make("pkey", "-in", "ec.key", "-out", "pkcs12/ec.key")
    make("pkey", "-in", "rsa.key", "-out", "pkcs12/rsa.key")

    # CMS: SignedData of each key, with the content and without, with and
    # without signed attributes, and EnvelopedData to each.
    (directory / "cms" / "content.txt").write_bytes(b"Signed and sealed by OpenSSL's cms.\r\n")
    sign = ["cms", "-sign", "-binary", "-in", "cms/content.txt", "-outform", "DER"]
    for name, arguments in (
        ("signed-ec", ["-signer", "ec.crt", "-inkey", "ec.key", "-nodetach", "-certfile", "root.crt"]),
        ("signed-ec-sha384-keyid", ["-signer", "ec.crt", "-inkey", "ec.key", "-nodetach", "-md", "sha384", "-keyid", "-nocerts"]),
        ("signed-rsa-detached", ["-signer", "rsa.crt", "-inkey", "rsa.key"]),
        ("signed-rsa-pss", ["-signer", "rsa.crt", "-inkey", "rsa.key", "-nodetach", "-keyopt", "rsa_padding_mode:pss"]),
        ("signed-rsa-noattr", ["-signer", "rsa.crt", "-inkey", "rsa.key", "-nodetach", "-noattr"]),
        ("signed-rsa-nocerts", ["-signer", "rsa.crt", "-inkey", "rsa.key", "-nodetach", "-nocerts"]),
        ("signed-two", ["-signer", "rsa.crt", "-inkey", "rsa.key", "-signer", "ec.crt", "-inkey", "ec.key", "-nodetach"]),
    ):
        make(*sign, "-out", f"cms/{name}.der", *arguments)

    encrypt = ["cms", "-encrypt", "-binary", "-in", "cms/content.txt", "-outform", "DER"]
    for name, arguments in (
        ("enveloped-rsa", ["-aes256", "rsa.crt"]),
        ("enveloped-rsa-oaep", ["-aes128", "-recip", "rsa.crt", "-keyopt", "rsa_padding_mode:oaep"]),
        ("enveloped-ec", ["-aes192", "ec.crt"]),
        ("enveloped-ec-sha256kdf", ["-aes256", "-recip", "ec.crt", "-keyopt", "ecdh_kdf_md:sha256"]),
        ("enveloped-both-keyid", ["-aes256", "-keyid", "rsa.crt", "ec.crt"]),
    ):
        make(*encrypt, "-out", f"cms/{name}.der", *arguments)


if __name__ == "__main__":
    main()

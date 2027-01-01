#!/usr/bin/env python3
"""The PKCS #12, encrypted PKCS #8, CMS, RFC 3161 timestamp and OCSP files of
Sable.Crypto's and Sable.Crypto.X509's tests, made by OpenSSL 3 (3.4 or
later, for PBMAC1):

    python3 -I tools/conformance/pkcs12/make.py <openssl> <directory> [<libcrypto>]

With the path of OpenSSL's libcrypto, a file of no password at all is made
too, which its command cannot.

Each run makes new keys, so the files differ from those under tests/lib but
for their kinds. The tests take tests/lib/Sable.Crypto/pkcs8/*,
tests/lib/Sable.Crypto.X509/pkcs12/*, tests/lib/Sable.Crypto.X509/cms/*,
tests/lib/Sable.Crypto.X509/timestamp/* and tests/lib/Sable.Crypto.X509/ocsp/*
from the directory, and read them knowing only the passwords below.
"""

import argparse
import ctypes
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


def make_without_password(libcrypto, key, certificate, authority, out):
    """PKCS12_create with NULL for a password, which is not the empty one,
    of Triple DES and a MAC of SHA-1. All of it is in PEM but what is made."""
    library = ctypes.CDLL(str(pathlib.Path(libcrypto).resolve()))
    pointer, number = ctypes.c_void_p, ctypes.c_int

    def call(name, result, *arguments):
        function = getattr(library, name)
        function.restype = result
        function.argtypes = [kind for kind, _ in arguments]
        made = function(*[value for _, value in arguments])
        if not made or (result is number and made < 0):
            sys.exit(f"{name} of libcrypto failed")

        return made

    def read(name, file):
        pem = pathlib.Path(file).read_bytes()
        source = call("BIO_new_mem_buf", pointer, (ctypes.c_char_p, pem), (number, len(pem)))
        return call(name, pointer, (pointer, source), (pointer, None), (pointer, None), (pointer, None))

    def read_certificate(file):
        return read("PEM_read_bio_X509", file)

    chain = call("OPENSSL_sk_new_null", pointer)
    call("OPENSSL_sk_push", number, (pointer, chain), (pointer, read_certificate(authority)))
    triple_des = 146  # NID_pbe_WithSHA1And3_Key_TripleDES_CBC
    made = call("PKCS12_create", pointer, (ctypes.c_char_p, None), (ctypes.c_char_p, b"Sable EC"), (pointer, read("PEM_read_bio_PrivateKey", key)),
                (pointer, read_certificate(certificate)), (pointer, chain), (number, triple_des), (number, triple_des), (number, 2048), (number, -1), (number, 0))
    sha1 = call("EVP_sha1", pointer)
    call("PKCS12_set_mac", number, (pointer, made), (ctypes.c_char_p, None), (number, -1), (pointer, None), (number, 0), (number, 2048), (pointer, sha1))
    buffer = pointer(None)
    length = call("i2d_PKCS12", number, (pointer, made), (ctypes.POINTER(pointer), ctypes.byref(buffer)))
    pathlib.Path(out).write_bytes(ctypes.string_at(buffer, length))


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("openssl", help="OpenSSL's command: a path, or a name on PATH")
    parser.add_argument("directory", type=pathlib.Path, help="where the files go")
    parser.add_argument("libcrypto", nargs="?", help="the path of OpenSSL's library")
    options = parser.parse_args()

    # OpenSSL runs in the directory, so neither path may be relative to where
    # this script does. A bare name is PATH's to find.
    openssl = options.openssl
    if os.path.dirname(openssl):
        openssl = str(pathlib.Path(openssl).resolve())
    directory = options.directory.resolve()
    for part in ("pkcs8", "pkcs12", "cms", "timestamp", "ocsp"):
        (directory / part).mkdir(parents=True, exist_ok=True)

    (directory / "openssl.cnf").write_text("[req]\ndistinguished_name = name\n[name]\n", encoding="utf-8", newline="\n")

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
        ("scrypt", ["-scrypt"]),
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
    if options.libcrypto:
        make_without_password(options.libcrypto, directory / "ec.key", directory / "ec.crt", directory / "root.crt", directory / "pkcs12/ec-null-3des.p12")

    # A bundle in PEM, as OpenSSL gives a file's contents: the key encrypted
    # (PBES2), and the certificates, each with notes of its bag before it.
    # (A file read twice gives its second line the second time.)
    (directory / "password2.txt").write_bytes(PASSWORD.encode() + b"\n")
    make("pkcs12", "-in", "pkcs12/ec-aes256.p12", "-passin", password, "-passout", "file:password2.txt", "-out", "pkcs12/ec-bundle.pem")

    # A key of an algorithm the library does not have, encrypted, and in
    # files with a MAC and without.
    make("genpkey", "-algorithm", "ED448", "-out", "ed448.key")
    make("pkcs8", "-topk8", "-in", "ed448.key", "-out", "pkcs8/ed448.pem", "-passout", password)
    for name, arguments in (("ed448", []), ("ed448-nomac", ["-nomac"])):
        make("pkcs12", "-export", "-nocerts", "-inkey", "ed448.key", "-out", f"pkcs12/{name}.p12", "-passout", password, *arguments)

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
        ("enveloped-rsa-gcm", ["-aes-256-gcm", "rsa.crt"]),
        ("enveloped-ec-gcm", ["-aes-128-gcm", "ec.crt"]),
    ):
        make(*encrypt, "-out", f"cms/{name}.der", *arguments)

    # RFC 3161: a timestamping authority of RSA the root issues, whose
    # purpose is critical, as the RFC asks, and OpenSSL's answers.
    make("req", "-newkey", "rsa:2048", "-nodes", "-keyout", "tsa.key", "-out", "tsa.csr", "-subj", "/CN=Sable Test TSA")
    make("x509", "-req", "-in", "tsa.csr", "-CA", "root.crt", "-CAkey", "root.key", "-out", "tsa.crt", "-days", "7300", "-extfile", "-",
         data=b"keyUsage=critical,digitalSignature\nextendedKeyUsage=critical,timeStamping\nsubjectKeyIdentifier=hash\n")
    (directory / "serial.txt").write_text("01\n", encoding="utf-8", newline="\n")
    with open(directory / "openssl.cnf", "a", encoding="utf-8", newline="\n") as configuration:
        configuration.write(
            "[tsa_full]\nserial = serial.txt\nsigner_cert = tsa.crt\nsigner_key = tsa.key\ncerts = root.crt\nsigner_digest = sha256\n"
            "default_policy = 1.2.3.4.1\nother_policies = 1.2.3.4.5\ndigests = sha1, sha256, sha384, sha512\n"
            "accuracy = secs:1, millisecs:500, microsecs:100\nclock_precision_digits = 3\nordering = yes\ntsa_name = yes\n"
            "ess_cert_id_alg = sha256\n"
            "[tsa_short]\nserial = serial.txt\nsigner_cert = tsa.crt\nsigner_key = tsa.key\nsigner_digest = sha384\n"
            "default_policy = 1.2.3.4.1\nother_policies = 1.2.3.4.5\ndigests = sha256, sha512\ness_cert_id_alg = sha1\n")

    query = ["ts", "-query", "-data", "cms/content.txt"]
    make(*query, "-sha256", "-cert", "-out", "timestamp/request.tsq")
    make(*query, "-sha512", "-no_nonce", "-tspolicy", "1.2.3.4.5", "-out", "timestamp/request-short.tsq")
    make(*query, "-sha384", "-out", "timestamp/request-sha384.tsq")
    reply = ["ts", "-reply", "-config", "openssl.cnf"]
    make(*reply, "-section", "tsa_full", "-queryfile", "timestamp/request.tsq", "-out", "timestamp/reply.tsr")
    make(*reply, "-section", "tsa_short", "-queryfile", "timestamp/request-short.tsq", "-token_out", "-out", "timestamp/token-short.der")
    # A hash the authority does not take: an answer of refusal.
    make(*reply, "-section", "tsa_short", "-queryfile", "timestamp/request-sha384.tsq", "-out", "timestamp/reply-refused.tsr")
    for name in ("root.crt", "tsa.crt", "tsa.key"):
        (directory / "timestamp" / name).write_bytes((directory / name).read_bytes())

    # OCSP: the root's own answers, and those of a responder it issued, for
    # a certificate that is good, one that is revoked and one not known.
    make("req", "-newkey", "ec", "-pkeyopt", "ec_paramgen_curve:P-256", "-nodes", "-keyout", "ocsp.key", "-out", "ocsp.csr", "-subj", "/CN=Sable Test OCSP")
    make("x509", "-req", "-in", "ocsp.csr", "-CA", "root.crt", "-CAkey", "root.key", "-out", "ocsp.crt", "-days", "7300", "-extfile", "-",
         data=b"keyUsage=critical,digitalSignature\nextendedKeyUsage=OCSPSigning\nsubjectKeyIdentifier=hash\nnoCheck=ignored\n")
    for number, name in ((0x1001, "good"), (0x1002, "revoked"), (0x1003, "unknown")):
        make("x509", "-req", "-in", "ec.csr", "-CA", "root.crt", "-CAkey", "root.key", "-out", f"ocsp/{name}.crt", "-days", "7300",
             "-set_serial", str(number), "-extfile", "-", data=b"authorityInfoAccess=OCSP;URI:http://ocsp.example/\n")
    (directory / "index.txt").write_text(
        "V\t20500101000000Z\t\t1001\tunknown\t/CN=Sable Test EC\n"
        "R\t20500101000000Z\t260101000000Z,keyCompromise\t1002\tunknown\t/CN=Sable Test EC\n", newline="\n", encoding="utf-8")
    ask = ["ocsp", "-issuer", "root.crt"]
    make(*ask, "-cert", "ocsp/good.crt", "-reqout", "ocsp/request.der")
    make(*ask, "-sha256", "-cert", "ocsp/good.crt", "-cert", "ocsp/revoked.crt", "-cert", "ocsp/unknown.crt", "-no_nonce", "-reqout", "ocsp/request-all.der")
    answer = ["ocsp", "-index", "index.txt", "-CA", "root.crt", "-ndays", "7"]
    make(*answer, "-rsigner", "ocsp.crt", "-rkey", "ocsp.key", "-reqin", "ocsp/request.der", "-respout", "ocsp/response.der")
    make(*answer, "-rsigner", "ocsp.crt", "-rkey", "ocsp.key", "-resp_key_id", "-reqin", "ocsp/request-all.der", "-respout", "ocsp/response-all.der")
    make(*answer, "-rsigner", "root.crt", "-rkey", "root.key", "-resp_no_certs", "-reqin", "ocsp/request.der", "-respout", "ocsp/response-root.der")
    (directory / "ocsp" / "root.crt").write_bytes((directory / "root.crt").read_bytes())


if __name__ == "__main__":
    main()

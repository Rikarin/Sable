#!/usr/bin/env python3
"""Downloads the post-quantum suite's data into a directory.

    python3 -I tools/conformance/pqc/fetch.py <data>

NIST's ACVP vectors for ML-KEM, ML-DSA and SLH-DSA (each
gen-val/json-files/<name>/internalProjection.json of
https://github.com/usnistgov/ACVP-Server, as <data>/acvp/<name>.json) and
Wycheproof's for ML-KEM and ML-DSA (https://github.com/C2SP/wycheproof's
testvectors_v1/<name>.json, as <data>/wycheproof/<name>.json), each at a
fixed commit and checked against its SHA-256. Nothing is run; a file already
there is not fetched again."""

import hashlib
import pathlib
import sys
import urllib.request

ACVP = "c719d09ba78c58c8a2083f0967c23fafb2e088bc"
WYCHEPROOF = "c0cfeee0654850a5f407628a00381e6e685227cd"

FILES = {
    "acvp/ML-KEM-keyGen-FIPS203": "1708c2d54d17a53577cd56694c002ef7a6687baaf05d567a077fee770a56d713",
    "acvp/ML-KEM-encapDecap-FIPS203": "42d4cf0816c9998fd43259ffd28773944be096a94dff2140346fa3f6de75f055",
    "acvp/ML-DSA-keyGen-FIPS204": "d4f2771fcb883f8cb77503b6e10416b0e2d4f7c20f5cd4998fa387a3b8ac9c8c",
    "acvp/ML-DSA-sigGen-FIPS204": "ba88872cab864233a00a440bd8702fc6592ab28c46f556d608c82e36a6b0d3b6",
    "acvp/ML-DSA-sigVer-FIPS204": "4854f7925098fab1a5d934ad9d18c7173588257fded326749977630d5fe9173a",
    "acvp/SLH-DSA-keyGen-FIPS205": "37e3005b8c9592ea602157e46eb7d9cd17d95455b9c5fc0c1a1a4726609c8592",
    "acvp/SLH-DSA-sigGen-FIPS205": "88ebee9d9aa95a38cd4ecf6c0bb63668782c3af9a931acbcd6364f86e6693347",
    "acvp/SLH-DSA-sigVer-FIPS205": "fc63f0985992bad1e68d24a74b3eec2b82199b4a94b06ba7195b61c44ec092d0",
    "wycheproof/mlkem_512_test": "18bc5455d5bf8226b3ab1d1deb51f3ed7c44b3d90039eb25416d40fa77e76f20",
    "wycheproof/mlkem_768_test": "c59c067ae794c343df575dd90f6f7458f51881b11a22d6e9d8677c8d9ee21e90",
    "wycheproof/mlkem_1024_test": "17c5b764d78c05522f1980fcb41d82add573f11de5d13004ae0b83bf46d9c43a",
    "wycheproof/mlkem_512_encaps_test": "85a69664f2e8243f5085f01fb22f9635b100b16a8935cf2b2ac94c127511a20c",
    "wycheproof/mlkem_768_encaps_test": "9d4381f94c40853bba430245b94968b7390d9175aacd9f1ae4e250a71c78b713",
    "wycheproof/mlkem_1024_encaps_test": "da41e8daf57e40a6b334a722e3f56067817352f5583fdb2434da1a2cd611358e",
    "wycheproof/mlkem_512_keygen_seed_test": "877ae6f5550d0e802086e5812bdbd23c16afa31cd3bff9669cd9661d3fbf2d85",
    "wycheproof/mlkem_768_keygen_seed_test": "fde5abe284396f4cb3c4610b90d680f0b57782e94c3365c97aee59e24881ebe4",
    "wycheproof/mlkem_1024_keygen_seed_test": "cd9241bf5d65a78e005866ea2c660615c17f50caa9afc2b96fd1573cc65617b5",
    "wycheproof/mlkem_512_semi_expanded_decaps_test": "bb90c7997dc3695e52882608b7c79675a012c031dd50dc08e76c4775a762ad14",
    "wycheproof/mlkem_768_semi_expanded_decaps_test": "e4438ab7d4dd7b6ace7165e45aeed4403082f981f86300c8369f69d3d071060a",
    "wycheproof/mlkem_1024_semi_expanded_decaps_test": "a4a7c88152df3d8d4b3f33aad584167dfaff67195cfde08aac4b981030b4d05c",
    "wycheproof/mldsa_44_sign_seed_test": "cc12df1c6c7dd5591195151ed2ae98708bf5de2df24bb06dc00b031f7c60b8cd",
    "wycheproof/mldsa_65_sign_seed_test": "e26b2bb9ab8d45ed570ba6828c7e40b6fa3e1545bb8bc2c449c77531760133e0",
    "wycheproof/mldsa_87_sign_seed_test": "6e801c2916fee64e71cd845928513726cdbfe688ef41be4544e472e4d8742c8e",
    "wycheproof/mldsa_44_sign_noseed_test": "82191a3caf22c00a2c0686ca7e29dbf45b91b6d1c361bdd5687fb228d423d442",
    "wycheproof/mldsa_65_sign_noseed_test": "a83aa58a50bad259d34e0ad626e7eacd095ee7ae80d9717c4cbe1c765edd7223",
    "wycheproof/mldsa_87_sign_noseed_test": "911e90bfc5a40e1ebed21580c079bb5e7233e6bd87a35fa285af5870ecfb79ad",
    "wycheproof/mldsa_44_verify_test": "f70759c95146ff3057ae9708438f6e8d25ba822e3af11d2e87bb20d9a9c39d0e",
    "wycheproof/mldsa_65_verify_test": "1ca235f61928421a173a171780beb00264ae9155dc33c52a11e1766cc7979034",
    "wycheproof/mldsa_87_verify_test": "54adffe10f6dad7941ffd97f77ad4e5c85cb3a54d44cf5ce1c95cb1757b9ba14",
}


def url(name):
    source, file = name.split("/")
    if source == "acvp":
        return f"https://raw.githubusercontent.com/usnistgov/ACVP-Server/{ACVP}/gen-val/json-files/{file}/internalProjection.json"
    return f"https://raw.githubusercontent.com/C2SP/wycheproof/{WYCHEPROOF}/testvectors_v1/{file}.json"


def main():
    if len(sys.argv) != 2:
        sys.exit(__doc__)
    data = pathlib.Path(sys.argv[1])
    failed = False
    for name, digest in FILES.items():
        path = data / f"{name}.json"
        path.parent.mkdir(parents=True, exist_ok=True)
        if not path.exists():
            with urllib.request.urlopen(url(name), timeout=120) as response:
                path.write_bytes(response.read())
        found = hashlib.sha256(path.read_bytes()).hexdigest()
        if found != digest:
            path.unlink()
            print(f"{name}: SHA-256 {found}, not {digest}")
            failed = True
            continue
        print(f"{name}: ok")
    sys.exit(1 if failed else 0)


main()

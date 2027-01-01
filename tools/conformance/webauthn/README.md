# WebAuthn: the FIDO2 conformance server

`vectors.py` writes W3C's test vectors to `tests/lib/Sable.Security`
(`tools/conformance/README.md` says how). `server.sb` is the server the FIDO
Alliance's conformance tool tests: the API of *FIDO2: Server Requirements and
Transport Binding Profile* §7 over Sable.Security's `UserManager` and
`RelyingParty`, served by Sable.Web, its users in memory. Nothing here runs
the tool, which is the FIDO Alliance's program: it is downloaded from them,
after registering, and run by hand.

## Starting the server

From the repository's root:

```bash
sable run tools/conformance/webauthn/server.sb -- --origin http://localhost:3000
```

It serves `POST /attestation/options`, `/attestation/result`,
`/assertion/options` and `/assertion/result` until it is ended (Ctrl-C), and
prints what metadata it loaded. Its options:

| Option | What it is |
| --- | --- |
| `--origin <url>` | The URL the tool is given, and the origin its client data says: `http://localhost:3000` if not given. The server listens on its port, on 127.0.0.1. |
| `--rp-id <id>` | The relying party's id: the origin's host if not given. |
| `--rp-name <name>` | The relying party's name, said in the options. |
| `--listen <address:port>` | Where to listen instead, `0.0.0.0:3000` for another machine. |
| `--metadata <path>` | A metadata statement's JSON file, or a directory whose `.json` files (and those under it) are each one. Repeatable. |
| `--mds <url or file>` | A Metadata Service BLOB, fetched (with the revocation lists its certificates name) or read. Repeatable. |
| `--mds-root <file>` | The Metadata Service's root certificate, PEM or DER; needed with `--mds`, and refused without. |
| `--tls-certificate <pem>`, `--tls-key <pem>` | Serve HTTPS, for an `https://` origin: both, or neither. An `https://` origin without them wants `--listen`, where the proxy that does its TLS reaches the server. |

Without `--metadata` or `--mds` attestations are checked, but not held to
any statement: the Metadata tests then fail where they expect a refusal.

## Pointing the tool at it

1. In the tool, choose *FIDO2*, *Server* tests, and give it the URL of
   `--origin` (`http://localhost:3000`).
2. *DOWNLOAD SERVER METADATA* gives a zip of the test authenticators'
   metadata statements. Unpack it, say to `fido-metadata/`.
3. For the MDS tests, register the same URL at https://mds3.fido.tools/
   (the tool's *MDS3 test server* link), which gives five BLOB URLs, and
   download its root certificate, https://mds3.fido.tools/pki/MDS3ROOT.crt.
4. Start the server with all of it:

   ```bash
   sable run tools/conformance/webauthn/server.sb -- --origin http://localhost:3000 \
       --metadata fido-metadata \
       --mds <BLOB URL 1> … --mds <BLOB URL 5> \
       --mds-root MDS3ROOT.crt
   ```

   The log says which BLOBs were believed: the tool serves some that must
   not be (a bad signature, a bad chain, a revoked certificate), whose
   authenticators' registrations must then fail.
5. Run the tests, restarting the server between runs: its users are in
   memory, and a test may expect a user it has not registered.

## What each group needs

- **Server-ServerPublicKeyCredentialCreationOptions** and
  **-GetOptions** (Req-1): nothing more. An unknown user's GetOptions
  fails, as the profile's example has it; a site's own endpoint would
  better give options of no credentials, which says nothing of who has an
  account.
- **Server-ServerAuthenticatorAttestationResponse** Resp-1 to Resp-4
  (structure, client data, attestation object, algorithms): nothing more.
  The algorithms served are ES256/384/512, EdDSA (Ed25519), RS256/384/512,
  PS256/384/512 and RS1.
- **Resp-5 to Resp-A** (packed full and self, none, fido-u2f, tpm,
  android-key): the tool's metadata (`--metadata`), which holds each
  attestation to its statement's roots and attestation types.
  **Resp-B (android-safetynet) is not supported**: Google has ended
  SafetyNet, and the library has no `android-safetynet` format, so those
  tests fail. The library has `apple` besides, which the tool does not test.
- **Server-ServerAuthenticatorAssertionResponse** Resp-1 to Resp-3: nothing
  more (a count that stays 0 is taken; one that does not go up is refused).
- **Metadata Service** tests: `--mds` of the five BLOB URLs and
  `--mds-root`. A BLOB's revocation lists are fetched from its
  certificates' distribution points, so the server must reach
  mds3.fido.tools.

Each failure is answered with HTTP 400 and
`{"status":"failed","errorMessage":"…"}`, the reason in the text; the tool
reads only the status.

## Testing it without the tool

```bash
sable test tools/conformance/webauthn
```

`ServerTests.sb` plays the tool's part over loopback: it asks for options,
makes credentials and signs them as an authenticator would (none, packed
self and full, fido-u2f), and checks each endpoint's answers, those that
fail as well as those that succeed, and the loading of metadata files and
BLOBs from a fetcher of its own.

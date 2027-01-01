"""What the scripts of tools/ that download data share: a file is fetched
from its URL, held to the SHA-256 the script has of it, and written only
where it is that one. It is data then, read and never run."""

import hashlib
import http.client
import sys
import urllib.request

# A server that refuses urllib's own name is told what asks; none is told that
# it is a browser.
AGENT = "sable-tools"


def fetched(url, digest, timeout=120):
    """The bytes at the URL, whose SHA-256 is the digest; the program ends
    with what is wrong where they are another file's, or cannot be had.
    `timeout` is how many seconds the server may say nothing."""
    request = urllib.request.Request(url, headers={"User-Agent": AGENT})
    try:
        with urllib.request.urlopen(request, timeout=timeout) as response:
            data = response.read()
    except (OSError, http.client.HTTPException) as error:
        sys.exit(f"could not download {url}: {error}")
    return held(data, digest, url)


def held(data, digest, name):
    """The bytes, where their SHA-256 is the digest; the program ends else."""
    found = hashlib.sha256(data).hexdigest()
    if found != digest:
        sys.exit(f"{name}: SHA-256 {found}, not {digest}")
    return data


def fetch(url, digest, path, timeout=120):
    """The file at the URL, written to the path, its directory made. One that
    is there already is held to the digest too, and not fetched again."""
    if path.exists():
        held(path.read_bytes(), digest, path)
        return
    data = fetched(url, digest, timeout)
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes(data)

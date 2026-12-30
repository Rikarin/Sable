#!/usr/bin/env python3
"""Runs install.sh or install.ps1 against a server on this machine that fails
as a network does, and prints what the script said and did:

    install-check.py curl|wget|powershell <the script> <folder of its own>
    install-check.py starts <install.sh> <folder of its own>

'starts' has no server: it gives install.sh archives of a sable that does not
start, and prints what is the default after each.

The script is run as it is. What it calls is put before it: a curl, a wget
or an Invoke-WebRequest that asks the server here where the script asked
github.com, and a sleep that only says how long it was asked to wait.
tests/compiler/cli/install-script-tests.sb runs this."""

import hashlib, http.server, io, os, re, shutil, socket, stat, struct, subprocess, sys, tarfile, threading

WINDOWS = os.name == "nt"
VERSION = "9.9.9"
REPOSITORY = "/Rikarin/Sable/releases"

# What each run is, the version asked for, and what the server does to each
# file asked for, one after another; the last goes on for ever.
RUNS = [
    ("a connection reset twice", VERSION, {"SHA256SUMS": ["reset", "reset", "ok"]}),
    ("a busy server, then an archive cut short", VERSION, {"archive": ["503", "cut", "ok"]}),
    ("the latest, at the second try", None, {"latest": ["reset", "ok"]}),
    ("no such file", VERSION, {"SHA256SUMS": ["404"]}),
    ("no such release", VERSION, {"archive": ["404"]}),
    ("refused", VERSION, {"archive": ["403"]}),
    ("reset for ever", VERSION, {"archive": ["reset"]}),
]


def archive(rid, version=VERSION, content=b"#!/bin/sh\necho sable\n"):
    name = f"sable-{version}-{rid}"
    program = "sable.exe" if rid.startswith("win") else "sable"
    data = io.BytesIO()
    with tarfile.open(fileobj=data, mode="w:gz") as tar:
        entry = tarfile.TarInfo(f"{name}/{program}")
        entry.size, entry.mode = len(content), 0o755
        tar.addfile(entry, io.BytesIO(content))
    return name + ".tar.gz", data.getvalue()


class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *arguments):
        pass

    def do_HEAD(self):
        self.do_GET()

    def do_GET(self):
        name = self.path.rsplit("/", 1)[1]
        what = "archive" if name.endswith(".tar.gz") else name
        plan = self.server.plans.get(what, ["ok"])
        # .NET asks again by itself, once, where a connection is lost: the
        # same try, which is answered as before.
        number = self.headers.get("X-Try")
        if number is None or number != self.server.last[0]:
            act = plan.pop(0) if len(plan) > 1 else plan[0]
            # The page the latest release's address leads to is no file.
            if what in ("archive", "SHA256SUMS", "latest"):
                self.server.asked.append(f"{what}: {act}")
            self.server.last = number, act
        act = self.server.last[1]
        self.close_connection = True
        if act == "reset":
            # Closed at once with nothing sent: the peer is told of a reset.
            self.connection.setsockopt(socket.SOL_SOCKET, socket.SO_LINGER, struct.pack("hh" if WINDOWS else "ii", 1, 0))
            self.connection.close()
            return
        if act.isdigit():
            self.send_response(int(act))
            self.send_header("Content-Length", "0")
            self.end_headers()
        elif what == "latest":
            self.send_response(302)
            self.send_header("Location", f"{REPOSITORY}/tag/v{VERSION}")
            self.send_header("Content-Length", "0")
            self.end_headers()
        else:
            body = self.server.files.get(name, b"")
            self.send_response(200)
            self.send_header("Content-Length", str(len(body)))
            self.send_header("Connection", "close")
            self.end_headers()
            if self.command != "HEAD":
                self.wfile.write(body[:len(body) // 2] if act == "cut" else body)

    def finish(self):
        try:
            super().finish()
        except (OSError, ValueError):
            pass


def script(path, text):
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        f.write("#!/bin/sh\n" + text)
    os.chmod(path, os.stat(path).st_mode | stat.S_IXUSR)


def shell_command(tool, install, folder, server):
    """How sh runs install.sh with only `tool` to download with."""
    tools = os.path.join(folder, "tools")
    os.makedirs(tools)
    # github.com's addresses are the server's, which has no TLS.
    script(os.path.join(tools, tool), f"""
count=$#
while [ $count -gt 0 ]; do
    case $1 in
        --proto) shift; count=$((count - 1)) ;;
        --tlsv1.2 | --https-only) ;;
        https://github.com/*) set -- "$@" "{server}${{1#https://github.com}}" ;;
        *) set -- "$@" "$1" ;;
    esac
    shift
    count=$((count - 1))
done
exec "{shutil.which(tool).replace(os.sep, '/')}" "$@"
""")
    script(os.path.join(tools, "sleep"), 'echo "waited $1" >&2\n')
    # So that the platform is one with a release, whichever runs this.
    script(os.path.join(tools, "uname"), 'case $1 in -s) echo Linux ;; *) echo x86_64 ;; esac\n')
    path = tools + os.pathsep + os.environ["PATH"]
    if tool == "wget":
        # A PATH with no curl: what else the script runs, and nothing more.
        for name in "sh sed tail tr awk cut mktemp rm mkdir mv tar gzip basename cat sha256sum shasum perl".split():
            if shutil.which(name):
                os.symlink(shutil.which(name), os.path.join(tools, name))
        path = tools
    return [shutil.which("sh"), install, "--no-link"], path


def powershell_command(install, server):
    text = f"""
function Invoke-WebRequest([switch] $UseBasicParsing, [string] $Uri, [string] $Method = "Get", [string] $OutFile, [switch] $PassThru) {{
    $given = @{{ UseBasicParsing = $true; Method = $Method; Headers = @{{ "X-Try" = "$([Guid]::NewGuid())" }}; Uri = $Uri.Replace("https://github.com", "{server}") }}
    if ($OutFile) {{ $given.OutFile = $OutFile; $given.PassThru = $PassThru }}
    Microsoft.PowerShell.Utility\\Invoke-WebRequest @given
}}
function Start-Sleep([int] $Seconds) {{ [Console]::Error.WriteLine("waited $Seconds") }}
try {{ & "{install}" -NoLink }} catch {{ [Console]::Error.WriteLine("$_"); exit 1 }}
"""
    program = shutil.which("pwsh") or shutil.which("powershell")
    return [program, "-NoProfile", "-ExecutionPolicy", "Bypass", "-Command", text], os.environ["PATH"]


def said(output, home, server):
    """The script's lines on the download, without what differs by machine:
    how each tool words what went wrong."""
    for line in output.replace(server, "https://github.com").replace(home, "HOME").replace("\\", "/").splitlines():
        if re.match(r"Downloading |The download |waited |error: |Installed ", line):
            line = re.sub(r"( failed) \((.+)\): trying again", lambda m: f"{m[1]} ({why(m[2])}): trying again", line)
            line = re.sub(r"^(error: the download of \S+ failed): (.+)$", lambda m: f"{m[1]}: {why(m[2])}", line)
            print("  " + re.sub(r"(linux|win)-x64", "PLATFORM", line))


def why(reason):
    status = re.search(r"\b[45]\d\d\b", reason)
    return f"it says {status[0]}" if status else "it says why"


# A sable for each version 'starts' installs, one after another: one that
# runs, one whose loader is not there, as a glibc program's on musl, and one
# that ends with an error.
SABLES = [
    ("1.0.0", b"#!/bin/sh\necho sable 1.0.0\n"),
    ("2.0.0", b"#!/no/such/loader\n"),
    ("3.0.0", b"#!/bin/sh\necho 'version GLIBC_9.9 not found' >&2\nexit 1\n"),
]


def starts(install, folder):
    os.makedirs(os.path.join(folder, "tools"))
    script(os.path.join(folder, "tools", "uname"), 'case $1 in -s) echo Linux ;; *) echo x86_64 ;; esac\n')
    home = os.path.join(folder, "home")
    environment = {**os.environ, "PATH": os.path.join(folder, "tools") + os.pathsep + os.environ["PATH"], "SABLE_HOME": home}

    def run(title, version, *options):
        file = os.path.join(folder, f"sable-{version}-linux-x64.tar.gz")
        done = subprocess.run([shutil.which("sh"), install, "--archive", file, *options], env=environment, capture_output=True, encoding="utf-8", timeout=300)
        print(f"{title}: exit code {done.returncode}")
        for line in done.stderr.replace(home, "HOME").splitlines():
            if re.match(r"error: |Installed |version |HOME/bin/sable is now|sable .* already", line):
                print("  " + line)
        print("  installed: " + ", ".join(sorted(os.listdir(os.path.join(home, "toolchains")))))
        print("  the default: " + os.readlink(os.path.join(home, "bin", "sable")))

    for version, content in SABLES:
        name, data = archive("linux-x64", version, content)
        with open(os.path.join(folder, name), "wb") as f:
            f.write(data)
        run(version, version)
    run("3.0.0, not to be the default", "3.0.0", "--no-link")
    # One an install from before left there.
    shutil.copytree(os.path.join(home, "toolchains", "1.0.0"), os.path.join(home, "toolchains", "2.0.0"))
    script(os.path.join(home, "toolchains", "2.0.0", "sable"), "exit 1\n")
    run("2.0.0, installed already", "2.0.0")


def main():
    if sys.argv[1] == "starts":
        starts(*map(os.path.abspath, sys.argv[2:4]))
        return

    tool, install, folder = sys.argv[1], *map(os.path.abspath, sys.argv[2:4])
    name, data = archive("win-x64" if tool == "powershell" else "linux-x64")
    server = http.server.ThreadingHTTPServer(("127.0.0.1", 0), Handler)
    server.files = {name: data, "SHA256SUMS": f"{hashlib.sha256(data).hexdigest()}  {name}\n".encode()}
    threading.Thread(target=server.serve_forever, daemon=True).start()
    address = f"http://127.0.0.1:{server.server_address[1]}"
    command, path = powershell_command(install, address) if tool == "powershell" else shell_command(tool, install, folder, address)
    for i, (title, version, plans) in enumerate(RUNS):
        server.plans, server.asked = {what: list(plan) for what, plan in plans.items()}, []
        server.last = None, None
        home = os.path.join(folder, f"home-{i}")
        environment = {**os.environ, "PATH": path, "SABLE_HOME": home, "SABLE_VERSION": version or "", "SABLE_REPOSITORY": ""}
        done = subprocess.run(command, env=environment, capture_output=True, text=True, encoding="utf-8", errors="replace", timeout=300)
        print(f"{title}: exit code {done.returncode}")
        said(done.stderr, home, address)
        print("  asked for " + ", ".join(server.asked))
        if os.environ.get("INSTALL_CHECK_VERBOSE"):
            print(done.stdout + done.stderr)


main()

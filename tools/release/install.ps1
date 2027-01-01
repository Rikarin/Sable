<#
.SYNOPSIS
Installs or updates the Sable toolchain on Windows from a GitHub release.

.DESCRIPTION
    irm https://github.com/Rikarin/Sable/releases/latest/download/install.ps1 | iex

Run again to update. To install a given version, set SABLE_VERSION first, or
run the script with -Version:

    $env:SABLE_VERSION = "0.30.1"; irm https://github.com/Rikarin/Sable/releases/latest/download/install.ps1 | iex
    & ([scriptblock]::Create((irm https://github.com/Rikarin/Sable/releases/latest/download/install.ps1))) -Version 0.30.1

The Windows counterpart of install.sh. The toolchain goes into
$SABLE_HOME\toolchains\<version> (SABLE_HOME is %USERPROFILE%\.sable by
default), beside any installed before it, which is where `sable toolchain`
keeps them. It is then made the default with the installed sable's own
`sable toolchain default <version>`: $SABLE_HOME\bin\sable.cmd runs the
toolchain $SABLE_HOME\default-toolchain names, and $SABLE_HOME\bin\sable,
the same in sh, is what Git Bash, MSYS2 and Cygwin run as `sable` (they run
no .cmd by its bare name). A workspace that pins another
installed version (`sable toolchain pin`) is still built with that one. The
download is checked against the release's SHA256SUMS.

sable ships its runtime compiled and links in its own process: a C compiler
is needed only for C a package brings and for 'sable fuzz'. A link needs
Visual Studio's C runtime and the Windows SDK: the script says how to install
what is missing.

.PARAMETER Version
Install that version, not the latest.

.PARAMETER Archive
Install a release archive already on disk, as release.yml checks one (no
download, no checksum).

.PARAMETER NoLink
Install, but leave the default toolchain as it is.
#>
[CmdletBinding()]
param(
    [string] $Version = $env:SABLE_VERSION,
    [string] $Archive = "",
    [switch] $NoLink
)

# Run through `irm | iex`, the script is in the caller's session: the rest is
# in a scope of its own, so that its preferences and names go with it, and
# a failure throws rather than exits, which would close the window.
& {
    $ErrorActionPreference = "Stop"
    $ProgressPreference = "SilentlyContinue"

    function Fail([string] $message) {
        throw "error: $message"
    }

    function Say([string] $message) {
        [Console]::Error.WriteLine($message)
    }

    # What Invoke-WebRequest answers for the address. What the network or the
    # server failed at is asked for again, a few times; not what the server
    # refuses (a 404, for which it fails with $missing), as it would again.
    function Request([string] $missing, [string] $uri, [hashtable] $options) {
        foreach ($wait in 2, 4, 8, 0) {
            try {
                $answer = Invoke-WebRequest -UseBasicParsing -Uri $uri @options
                # Windows PowerShell 5.1 takes a file that was cut short.
                $length = "$($answer.Headers["Content-Length"])"
                if ($options.OutFile -and $length -and (Get-Item -LiteralPath $options.OutFile).Length -ne [long] $length) {
                    throw "the connection was closed before the end of the file"
                }

                return $answer
            } catch {
                $reason = $_.Exception.GetBaseException().Message
                $status = if ($_.Exception.Response) { [int] $_.Exception.Response.StatusCode } else { 0 }
            }

            if ($status -eq 404) {
                Fail $missing
            }

            $refused = $status -ge 400 -and $status -lt 500 -and $status -ne 408 -and $status -ne 429
            if ($refused -or $wait -eq 0) {
                Fail "the download of $uri failed: $reason"
            }

            Say "The download of $uri failed ($reason): trying again in $wait seconds"
            Start-Sleep -Seconds $wait
        }
    }

    $repository = if ($env:SABLE_REPOSITORY) { $env:SABLE_REPOSITORY } else { "Rikarin/Sable" }
    # As sable finds it: SABLE_HOME, else .sable in the user's profile.
    $sableHome = if ($env:SABLE_HOME) { $env:SABLE_HOME } else { Join-Path ([Environment]::GetFolderPath("UserProfile")) ".sable" }
    $Version = $Version -replace "^v", ""

    # Windows PowerShell 5.1 has no $IsWindows, and runs only on Windows.
    if ($PSVersionTable.PSEdition -eq "Core" -and -not $IsWindows) {
        Fail "install.ps1 is for Windows: on Linux and macOS, run install.sh"
    }

    $architecture = [System.Runtime.InteropServices.RuntimeInformation]::OSArchitecture
    if ($architecture -ne [System.Runtime.InteropServices.Architecture]::X64) {
        Fail "there is no release of sable for Windows on $architecture yet: build it from source (CONTRIBUTING.md)"
    }

    $rid = "win-x64"

    # Windows PowerShell 5.1 may not offer TLS 1.2 unless asked.
    if ($PSVersionTable.PSEdition -ne "Core") {
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12
    }

    $temporary = Join-Path ([IO.Path]::GetTempPath()) ("sable-install-" + [Guid]::NewGuid().ToString("N"))
    New-Item -ItemType Directory -Path $temporary | Out-Null

    try {
        if ($Archive) {
            if (-not (Test-Path -LiteralPath $Archive -PathType Leaf)) {
                Fail "no archive at '$Archive'"
            }

            $Archive = (Resolve-Path -LiteralPath $Archive).Path
            $file = Split-Path -Leaf $Archive
            if ($file -notmatch "^sable-(.+)-$rid\.tar\.gz$") {
                Fail "'$Archive' is not named sable-<version>-$rid.tar.gz"
            }

            $Version = $Matches[1]
            $name = "sable-$Version-$rid"
        } else {
            if (-not $Version) {
                # The latest release's tag, from where github.com/…/releases/latest
                # redirects to: no API call, so no rate limit.
                $response = Request "cannot find the latest release of $repository" "https://github.com/$repository/releases/latest" @{ Method = "Head" }
                $final = if ($response.BaseResponse.ResponseUri) { $response.BaseResponse.ResponseUri } else { $response.BaseResponse.RequestMessage.RequestUri }
                $latest = "$final"
                if ($latest -notmatch "/tag/v([^/]+)$") {
                    Fail "cannot find the latest release of $repository"
                }

                $Version = $Matches[1]
            }

            $name = "sable-$Version-$rid"
            $base = "https://github.com/$repository/releases/download/v$Version"
            Say "Downloading sable $Version for $rid"
            $Archive = Join-Path $temporary "$name.tar.gz"
            Request "no $name.tar.gz in release v$Version of $repository" "$base/$name.tar.gz" @{ OutFile = $Archive; PassThru = $true } | Out-Null
            $sums = Join-Path $temporary "SHA256SUMS"
            Request "no SHA256SUMS in release v$Version of $repository" "$base/SHA256SUMS" @{ OutFile = $sums; PassThru = $true } | Out-Null

            $expected = Get-Content -LiteralPath $sums |
                ForEach-Object { $fields = -split $_; if ($fields.Count -eq 2 -and $fields[1].TrimStart("*") -eq "$name.tar.gz") { $fields[0] } } |
                Select-Object -First 1
            if (-not $expected) {
                Fail "SHA256SUMS of v$Version does not list $name.tar.gz"
            }

            $actual = (Get-FileHash -Algorithm SHA256 -LiteralPath $Archive).Hash
            if ($actual -ne $expected) {
                Fail "$name.tar.gz does not match its checksum in SHA256SUMS: not installed"
            }
        }

        # A letter or digit at both ends: Windows leaves the dots at the end of a
        # name out, so that "..." would be the directory of them all.
        if ($Version -notmatch "^[0-9A-Za-z]([0-9A-Za-z.+_-]*[0-9A-Za-z])?$") {
            Fail "'$Version' is no version"
        }

        $toolchains = Join-Path $sableHome "toolchains"
        $target = Join-Path $toolchains $Version
        if (Test-Path -LiteralPath (Join-Path $target "sable.exe")) {
            Say "sable $Version is already installed in $target"
        } else {
            New-Item -ItemType Directory -Force -Path $toolchains | Out-Null
            # Windows' own tar (bsdtar, in System32 since Windows 10 1803) reads .tar.gz.
            $tar = Join-Path $env:SystemRoot "System32\tar.exe"
            if (-not (Test-Path -LiteralPath $tar)) {
                $tar = "tar"
            }

            & $tar -xzf $Archive -C $temporary
            if ($LASTEXITCODE -ne 0) {
                Fail "$(Split-Path -Leaf $Archive) could not be unpacked"
            }

            $unpacked = Join-Path $temporary $name
            if (-not (Test-Path -LiteralPath (Join-Path $unpacked "sable.exe"))) {
                Fail "$(Split-Path -Leaf $Archive) has no $name\sable.exe in it"
            }

            # Moved in whole, so an interrupted install leaves nothing half there.
            $staging = "$target.tmp"
            if (Test-Path -LiteralPath $staging) {
                Remove-Item -Recurse -Force -LiteralPath $staging
            }

            Move-Item -LiteralPath $unpacked -Destination $staging
            if (Test-Path -LiteralPath $target) {
                # What an uninstall cut short left there: a move would go into it.
                Remove-Item -Recurse -Force -LiteralPath $target
            }

            Move-Item -LiteralPath $staging -Destination $target
            Say "Installed sable $Version in $target"
        }

        if (-not $NoLink) {
            # The toolchain writes bin\sable.cmd and default-toolchain itself, as
            # `sable toolchain default` always does: run from here, with the
            # home this script installed into, so that no pin can hand the
            # command to another toolchain.
            $previousHome = $env:SABLE_HOME
            $previousActive = $env:SABLE_TOOLCHAIN_ACTIVE
            Push-Location -LiteralPath $temporary
            try {
                $env:SABLE_HOME = $sableHome
                $env:SABLE_TOOLCHAIN_ACTIVE = $Version
                & (Join-Path $target "sable.exe") toolchain default $Version
                if ($LASTEXITCODE -ne 0) {
                    Fail "sable $Version is installed, but could not be made the default"
                }
            } finally {
                Pop-Location
                $env:SABLE_HOME = $previousHome
                $env:SABLE_TOOLCHAIN_ACTIVE = $previousActive
            }

            # bin\sable beside bin\sable.cmd, for Git Bash (a GitHub Actions
            # job's `shell: bash` among them, #654): `sable toolchain default`
            # writes it from the release after 0.10.0 on, and this writes the
            # same for one before, which writes only the .cmd. The text is
            # Toolchains.posixShim's (compiler/src/Driver/Toolchains.sb).
            $posix = Join-Path (Join-Path $sableHome "bin") "sable"
            if (-not (Test-Path -LiteralPath $posix)) {
                $shim = @(
                    '#!/bin/sh',
                    "# Runs the default Sable toolchain, which ../default-toolchain names: 'sable toolchain default <version>' sets it.",
                    'here=$(dirname "$0")',
                    'version=$(tr -d ''\r\n'' <"$here/../default-toolchain" 2>/dev/null)',
                    'if [ -z "$version" ]; then',
                    '    echo "error: there is no default toolchain: ''sable toolchain default <version>'' sets one" >&2',
                    '    exit 1',
                    'fi',
                    'if [ ! -f "$here/../toolchains/$version/sable.exe" ]; then',
                    '    echo "error: the default toolchain $version is not installed" >&2',
                    '    exit 1',
                    'fi',
                    'exec "$here/../toolchains/$version/sable.exe" "$@"'
                )
                [System.IO.File]::WriteAllText($posix, (($shim -join "`n") + "`n"), (New-Object System.Text.UTF8Encoding $false))
            }
        }
    } finally {
        Remove-Item -Recurse -Force -LiteralPath $temporary -ErrorAction SilentlyContinue
    }

    $bin = Join-Path $sableHome "bin"
    $onPath = ($env:Path -split ";") | Where-Object { $_.TrimEnd("\") -eq $bin.TrimEnd("\") }
    if (-not $NoLink -and -not $onPath) {
        Say ""
        Say "$bin is not on your PATH: add it for your user with"
        Say "    [Environment]::SetEnvironmentVariable('Path', `"$bin;`" + [Environment]::GetEnvironmentVariable('Path', 'User'), 'User')"
        Say "and open a new terminal."
    }

    $kits = Join-Path ${env:ProgramFiles(x86)} "Windows Kits\10\Lib"
    if (-not (Test-Path $kits)) {
        Say ""
        Say "warning: a program links with Visual Studio's C runtime and the Windows SDK, and there is no SDK here:"
        Say "    winget install Microsoft.VisualStudio.2022.BuildTools --override `"--add Microsoft.VisualStudio.Workload.VCTools --includeRecommended --passive`""
    }

    $compiler = if ($env:CC) { $env:CC } else { "clang" }
    if (-not (Get-Command $compiler -ErrorAction SilentlyContinue)) {
        Say ""
        Say "note: there is no '$compiler' here: a package's own C sources and 'sable fuzz' need one:"
        Say "    winget install LLVM.LLVM"
    }
}

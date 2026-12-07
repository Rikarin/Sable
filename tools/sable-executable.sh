# The `sable` the repository's shell scripts run (tools/sable_executable.py
# is the same for Python), sourced with the repository's root in $root:
#
#     . "$root/tools/sable-executable.sh"
#     sable=$(sable_executable Release --build)
#
#     sable_executable [Debug|Release] [--build [<directory>]] [--missing-ok]
#
# prints, in order of choice:
#
# 1. $SABLE, if it is set;
# 2. else, while src/ is there, the C# driver: src/Sable.Driver's build of
#    the configuration (Debug by default), built first with --build (into
#    <directory> if given, rather than its bin/; what the build says is
#    shown only if it fails);
# 3. else the compiler in Sable, compiler/target/<profile>/sable: the
#    release profile's for Release, the dev profile's for Debug, else the
#    other's.
#
# With no compiler to be found it fails, saying how to get one; with
# --missing-ok it prints where the compiler would be.

sable_executable() {
    _sable_configuration=Debug
    _sable_build=
    _sable_output=
    _sable_missing_ok=
    while [ $# -gt 0 ]; do
        case $1 in
            Debug | Release) _sable_configuration=$1 ;;
            --build)
                _sable_build=1
                case ${2:-} in
                    '' | -*) ;;
                    *) _sable_output=$2; shift ;;
                esac
                ;;
            --missing-ok) _sable_missing_ok=1 ;;
            *) echo "sable_executable: unknown argument '$1'" >&2; return 2 ;;
        esac
        shift
    done

    if [ -n "${SABLE:-}" ]; then
        printf '%s\n' "$SABLE"
        return 0
    fi

    if [ -d "$root/src/Sable.Driver" ]; then
        if [ -n "$_sable_build" ]; then
            # Quiet unless it fails: then what it said, on standard error.
            if ! _sable_log=$(dotnet build "$root/src/Sable.Driver" -m:2 -c "$_sable_configuration" ${_sable_output:+-o "$_sable_output"} -v quiet -nologo 2>&1); then
                printf '%s\n' "$_sable_log" >&2
                return 1
            fi
            if [ -n "$_sable_output" ]; then
                printf '%s\n' "$_sable_output/sable"
                return 0
            fi
        fi
        _sable_found="$root/src/Sable.Driver/bin/$_sable_configuration/net11.0/sable"
        if [ -e "$_sable_found" ] || [ -n "$_sable_missing_ok" ]; then
            printf '%s\n' "$_sable_found"
            return 0
        fi
        echo "no C# driver at $_sable_found: build Sable.slnx first, or set SABLE" >&2
        return 1
    fi

    case $_sable_configuration in
        Release) set -- release dev ;;
        *) set -- dev release ;;
    esac
    for _sable_profile in "$@"; do
        if [ -e "$root/compiler/target/$_sable_profile/sable" ] || [ -e "$root/compiler/target/$_sable_profile/sable.exe" ]; then
            printf '%s\n' "$root/compiler/target/$_sable_profile/sable"
            return 0
        fi
    done
    if [ -n "$_sable_missing_ok" ]; then
        printf '%s\n' "$root/compiler/target/$1/sable"
        return 0
    fi
    case $1 in
        release) _sable_hint='sable build --release' ;;
        *) _sable_hint='sable build' ;;
    esac
    echo "no compiler at $root/compiler/target/$1/sable: build it in compiler/ ($_sable_hint), or set SABLE" >&2
    return 1
}

# The `sable` the repository's shell scripts run (tools/sable_executable.py
# is the same for Python), sourced with the repository's root in $root:
#
#     . "$root/tools/sable-executable.sh"
#     sable=$(sable_executable Release)
#
#     sable_executable [Debug|Release] [--missing-ok]
#
# prints, in order of choice:
#
# 1. $SABLE, if it is set: a path, or a command on PATH, made absolute, so a
#    script asks before it changes directory;
# 2. else the compiler in Sable, compiler/target/<profile>/sable: the
#    release profile's for Release, the dev profile's for Debug, else the
#    other's.
#
# With no compiler to be found, or none that $SABLE names, it fails, saying
# so; with --missing-ok it prints where the compiler would be.

sable_executable() {
    _sable_configuration=Debug
    _sable_missing_ok=
    while [ $# -gt 0 ]; do
        case $1 in
            Debug | Release) _sable_configuration=$1 ;;
            --missing-ok) _sable_missing_ok=1 ;;
            *) echo "sable_executable: unknown argument '$1'" >&2; return 2 ;;
        esac
        shift
    done

    if [ -n "${SABLE:-}" ]; then
        _sable_found=$(command -v "$SABLE" 2>/dev/null) || _sable_found=
        if [ -z "$_sable_found" ] && [ -z "$_sable_missing_ok" ]; then
            echo "SABLE is '$SABLE', which is neither a file to run nor a command on PATH" >&2
            return 1
        fi
        _sable_found=${_sable_found:-$SABLE}
        case $_sable_found in
            /* | [A-Za-z]:[/\\]*) ;;
            */*) _sable_found=$(pwd)/$_sable_found ;;
        esac
        printf '%s\n' "$_sable_found"
        return 0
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

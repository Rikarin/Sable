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
# 1. $SABLE, if it is set;
# 2. else the compiler in Sable, compiler/target/<profile>/sable: the
#    release profile's for Release, the dev profile's for Debug, else the
#    other's.
#
# With no compiler to be found it fails, saying how to get one; with
# --missing-ok it prints where the compiler would be.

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
        printf '%s\n' "$SABLE"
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

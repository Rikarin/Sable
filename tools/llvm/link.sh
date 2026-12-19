#!/usr/bin/env bash
# link.sh <out>: makes sable-llvm (<out>.dll on Windows under Git Bash, <out>.so
# on Linux) in this directory's build/, from LLVM's release archive (docs/05 §5.8).
# LLVM_ARCHIVE is where the archive's include/ and lib/ were extracted
# (zstd -dc --long=31 | tar -x). On Linux it needs clang, lld, and zlib's and
# zstd's development files; on Windows clang-cl and Visual Studio's C++ libraries.
# A trial's script: the packaging repository's starts from it.
set -euo pipefail
here=$(cd "$(dirname "$0")" && pwd); X=${LLVM_ARCHIVE:?where include/ and lib/ are}; out=${1:-sable-llvm}
kept='AArch64|WebAssembly|X86'
mkdir -p "$here/build"; cd "$here/build"

# Empty initialisers for the other backends: lld's linkers name every one the
# archive was built with, which would link them all.
others=$(sed -n 's/^LLVM_TARGET(\(.*\))$/\1/p' "$X/include/llvm/Config/Targets.def" | tr -d '\r' | grep -vxE "$kept")
for t in $others; do
    for part in TargetInfo Target TargetMC AsmPrinter AsmParser; do echo "void LLVMInitialize$t$part(void) {}"; done
done > backends.c

# Every library of LLVM's and lld's but those backends' and what is no part of it.
libraries() {
    ls "$X"/lib/*LLVM*"$1" "$X"/lib/*lld*"$1" | grep -vE "/(lib)?(LLVM-C|LLVM($(echo $others | tr ' ' '|'))(Asm|Code|Desc|Dis|Info|Target|Utils)[A-Za-z0-9]*|LLVMExegesis[A-Za-z0-9]*|lldMinGW)\\$1\$"
}

case $(uname -s) in
Linux)
    cxx="${CXX:-clang++} -O2 -fPIC -fvisibility=hidden -ffunction-sections -fdata-sections"
    $cxx -std=c++17 -fno-exceptions -fno-rtti -w -DNDEBUG -D_GNU_SOURCE -D__STDC_CONSTANT_MACROS -D__STDC_FORMAT_MACROS -D__STDC_LIMIT_MACROS -I"$X/include" -c ../shim.cpp -o shim.o
    ${CC:-clang} -O2 -fPIC -w -c ../stubs.c -o stubs.o
    ${CC:-clang} -O2 -fPIC -c backends.c -o backends.o
    { echo '{ global: SableLlvm*;'; sed 's/$/;/' ../exports.txt; echo 'local: *; };'; } > exports.map
    sed 's/^/-Wl,-u,/' ../exports.txt > undefined.rsp
    # shellcheck disable=SC2046,SC2086
    $cxx -fuse-ld=lld -shared -o "$out.so" -Wl,-soname,sable-llvm.so shim.o stubs.o backends.o @undefined.rsp \
        -Wl,--start-group $(libraries .a) -Wl,--end-group -Wl,-Bstatic -lz -lzstd -Wl,-Bdynamic ${LIBSTDCXX--static-libstdc++ -static-libgcc} \
        -Wl,--version-script,exports.map -Wl,--gc-sections -Wl,--icf=safe -Wl,-z,defs -Wl,-s -Wl,-Map,"$out.map" -lpthread -ldl -lrt -lm
    ;;
*)
    export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL='*'
    clang-cl -nologo -c -MT -O2 -std:c++17 -GR- -EHs-c- -DUNICODE -D_UNICODE -D_CRT_SECURE_NO_WARNINGS -DNDEBUG -w "-I$X/include" ../shim.cpp -Foshim.obj
    clang-cl -nologo -c -MT -O2 -w -DNO_COMPRESSION ../stubs.c -Fostubs.obj
    clang-cl -nologo -c -MT -O2 backends.c -Fobackends.obj
    { echo EXPORTS; sed 's/^/  /' ../exports.txt; } > "$out.def"
    libraries .lib > libraries.rsp
    lld-link -nologo -dll "-out:$out.dll" "-implib:$out.lib" "-def:$out.def" shim.obj stubs.obj backends.obj @libraries.rsp \
        -include:malloc -opt:ref -opt:icf "-map:$out.map" -delayload:shell32.dll -delayload:ole32.dll delayimp.lib \
        psapi.lib shell32.lib ole32.lib uuid.lib advapi32.lib ws2_32.lib ntdll.lib version.lib
    ;;
esac
ls -l "$out".{so,dll} 2>/dev/null || true

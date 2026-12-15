# link.sh <out> <exports file>: links sable-llvm.dll from LLVM's Windows archive (docs/05 §5.8).
# LLVM_ARCHIVE is where its include/ and lib/ were extracted (zstd --long=31); run it here, with
# shim.obj (shim.cpp, /MT, C++17, no exceptions or RTTI) and stubs.obj (stubs.c) compiled beside it.
# A trial's script, kept as it was but for this head: the packaging repository's starts from it.
X=${LLVM_ARCHIVE:?where include/ and lib/ are}; export MSYS_NO_PATHCONV=1 MSYS2_ARG_CONV_EXCL='*'
python -I - "$2" > $1.def <<'P'
import sys; print('EXPORTS'); [print(' ',l.strip()) for l in open(sys.argv[1]) if l.strip()]
P
L=$(ls $X/lib/LLVM*.lib $X/lib/lld*.lib | grep -vE "/(LLVM-C|LLVM(ARM|BPF|RISCV|NVPTX|Exegesis)[A-Za-z0-9]*|lldMinGW)\.lib")
printf '%s\n' -nologo -dll -out:$1.dll -implib:$1.lib -def:$1.def shim.obj stubs.obj $L -include:malloc -opt:ref -opt:icf -map:$1.map -delayload:shell32.dll -delayload:ole32.dll delayimp.lib psapi.lib shell32.lib ole32.lib uuid.lib advapi32.lib ws2_32.lib ntdll.lib version.lib $EXTRA > $1.rsp
(time lld-link @$1.rsp) > $1.log 2>&1; grep -v "^$" $1.log | cut -c1-300 | head -${N:-40}; ls -la $1.dll

/* The backends lld's drivers name and Sable does not ship. */
#define K(T) void LLVMInitialize##T##TargetInfo(void){} void LLVMInitialize##T##Target(void){} void LLVMInitialize##T##TargetMC(void){} void LLVMInitialize##T##AsmPrinter(void){}
K(ARM) K(BPF) K(RISCV) K(NVPTX)
void LLVMInitializeARMAsmParser(void){} void LLVMInitializeBPFAsmParser(void){} void LLVMInitializeRISCVAsmParser(void){}
/* PROTOTYPE ONLY: zlib, zstd and libxml2 are not in LLVM's archive. crc32 works; the rest fail. */
#include <stddef.h>
typedef unsigned long uL;
uL crc32(uL c, const unsigned char *p, unsigned n){ c=~c; while(n--){ c^=*p++; for(int k=0;k<8;k++) c = c&1 ? (c>>1)^0xEDB88320u : c>>1; } return ~c; }
int compress2(void*a,void*b,const void*c,uL d,int e){return -2;} uL compressBound(uL n){return n+64;} int uncompress(void*a,void*b,const void*c,uL d){return -2;}
uL adler32(uL a,const void*b,unsigned c){return 1;} uL adler32_combine(uL a,uL b,long c){return 1;}
int deflateInit2_(void*a,int b,int c,int d,int e,int f,const char*g,int h){return -2;} int deflate(void*a,int b){return -2;} int deflateEnd(void*a){return -2;}
void*ZSTD_createCCtx(void){return 0;} size_t ZSTD_freeCCtx(void*a){return 0;} size_t ZSTD_CCtx_setParameter(void*a,int b,int c){return (size_t)-1;}
size_t ZSTD_compress2(void*a,void*b,size_t c,const void*d,size_t e){return (size_t)-1;} size_t ZSTD_compressBound(size_t n){return n+64;}
size_t ZSTD_compressStream2(void*a,void*b,void*c,int d){return (size_t)-1;} size_t ZSTD_decompress(void*a,size_t b,const void*c,size_t d){return (size_t)-1;}
unsigned ZSTD_isError(size_t a){return a>(size_t)-120;} const char*ZSTD_getErrorName(size_t a){return "zstd is not in this build";}
#define X(n) void*n(void){return 0;}
X(xmlAddChild) X(xmlCopyNamespace) X(xmlDocDumpFormatMemoryEnc) X(xmlDocGetRootElement) X(xmlDocSetRootElement) X(xmlFreeDoc) X(xmlFreeNode) X(xmlFreeNs) X(xmlNewDoc) X(xmlNewNs) X(xmlNewProp) X(xmlReadMemory) X(xmlSetGenericErrorFunc) X(xmlStrdup) X(xmlUnlinkNode)
static void nofree(void*p){} void (*xmlFree)(void*)=nofree;

// What Sable needs of LLVM that its C API lacks, with a C interface.
#include "lld/Common/Driver.h"
#include "llvm-c/TargetMachine.h"
#include "llvm-c/Core.h"
#include "llvm/IR/Module.h"
#include "llvm/LTO/LTO.h"
#include "llvm/MC/TargetRegistry.h"
#include "llvm/Passes/PassBuilder.h"
#include "llvm/Plugins/PassPlugin.h"
#include "llvm/Support/Caching.h"
#include "llvm/Support/FileSystem.h"
#include "llvm/Support/MemoryBuffer.h"
#include "llvm/Support/Threading.h"
#include "llvm/Target/TargetMachine.h"
#include "llvm/Transforms/IPO/ThinLTOBitcodeWriter.h"
#include <set>
#include <mutex>
using namespace llvm;
LLD_HAS_DRIVER(coff) LLD_HAS_DRIVER(elf) LLD_HAS_DRIVER(macho) LLD_HAS_DRIVER(wasm)
#ifdef _WIN32
#define API extern "C" __declspec(dllexport)
#else
#define API extern "C" __attribute__((visibility("default")))
#endif

// The pass plugins LLVM was built with (Linux's archive has Polly), which its
// LTO registers: none of them, so that they are not linked.
#define HANDLE_EXTENSION(Ext) \
  PassPluginLibraryInfo get##Ext##PluginInfo() { return {LLVM_PLUGIN_API_VERSION, #Ext, "none", [](PassBuilder &) {}}; }
#include "llvm/Support/Extension.def"

static char *said(const std::string &s) { return LLVMCreateMessage(s.c_str()); }

// A target machine with the options LLVMTargetMachineOptions has no setter for.
API LLVMTargetMachineRef SableLlvmTargetMachine(const char *triple, const char *cpu, const char *features, int level,
                                               int functionSections, int dataSections, char **error) {
  std::string why; Triple t(triple);
  const Target *target = TargetRegistry::lookupTarget(t, why);
  if (!target) { *error = said(why); return nullptr; }
  TargetOptions o; o.FunctionSections = functionSections; o.DataSections = dataSections;
  return reinterpret_cast<LLVMTargetMachineRef>(target->createTargetMachine(t, cpu, features, o, Reloc::PIC_, std::nullopt,
      static_cast<CodeGenOptLevel>(level)));
}

// Runs 'passes' (none for "") and writes ThinLTO's bitcode, the summary with it.
API int SableLlvmThinBitcode(LLVMModuleRef module, LLVMTargetMachineRef machine, const char *passes, const char *path, char **error) {
  Module &m = *unwrap(module);
  std::error_code ec; raw_fd_ostream os(path, ec, sys::fs::OF_None);
  if (ec) { *error = said(ec.message()); return 1; }
  LoopAnalysisManager lam; FunctionAnalysisManager fam; CGSCCAnalysisManager cam; ModuleAnalysisManager mam;
  PassBuilder pb(reinterpret_cast<TargetMachine *>(machine));
  pb.registerModuleAnalyses(mam); pb.registerCGSCCAnalyses(cam); pb.registerFunctionAnalyses(fam); pb.registerLoopAnalyses(lam);
  pb.crossRegisterProxies(lam, fam, cam, mam);
  ModulePassManager mpm;
  if (*passes) if (Error e = pb.parsePassPipeline(mpm, passes)) { *error = said(toString(std::move(e))); return 1; }
  mpm.addPass(ThinLTOBitcodeWriterPass(os, nullptr));
  mpm.run(m, mam);
  return 0;
}

// ThinLTO of 'inputs' in this process; the symbols named in 'kept' stay
// visible to what is linked after. The objects are <prefix>.<task>.obj; their
// number in 'made'.
API int SableLlvmThinLink(const char *const *inputs, int inputCount, const char *const *kept, int keptCount, const char *cpu,
                          int level, int jobs, const char *cache, const char *prefix, int *made, char **error) {
  lto::Config c; c.CPU = cpu; c.OptLevel = level; c.CGOptLevel = level > 2 ? CodeGenOptLevel::Aggressive : CodeGenOptLevel::Default;
  c.Options.FunctionSections = c.Options.DataSections = true;
  lto::LTO lto(std::move(c), lto::createInProcessThinBackend(heavyweight_hardware_concurrency(jobs)));
  std::set<std::string> keep(kept, kept + keptCount), have;
  std::vector<std::unique_ptr<MemoryBuffer>> buffers;
  for (int i = 0; i < inputCount; i++) {
    auto b = MemoryBuffer::getFile(inputs[i]);
    if (!b) { *error = said(b.getError().message()); return 1; }
    buffers.push_back(std::move(*b));
    auto in = lto::InputFile::create(buffers.back()->getMemBufferRef());
    if (!in) { *error = said(toString(in.takeError())); return 1; }
    std::vector<lto::SymbolResolution> rs;
    for (auto &s : (*in)->symbols()) {
      lto::SymbolResolution r; std::string n = s.getName().str();
      r.Prevailing = !s.isUndefined() && have.insert(n).second;
      r.FinalDefinitionInLinkageUnit = !s.isUndefined();
      r.VisibleToRegularObj = keep.count(n) != 0;
      rs.push_back(r);
    }
    if (Error e = lto.add(std::move(*in), rs)) { *error = said(toString(std::move(e))); return 1; }
  }
  std::mutex lock; int n = 0;
  auto name = [&](unsigned task) { lock.lock(); n = std::max<int>(n, task + 1); lock.unlock(); return std::string(prefix) + "." + std::to_string(task) + ".obj"; };
  auto stream = [&](unsigned task, const Twine &) -> Expected<std::unique_ptr<CachedFileStream>> {
    std::error_code ec; auto os = std::make_unique<raw_fd_ostream>(name(task), ec, sys::fs::OF_None);
    if (ec) return errorCodeToError(ec);
    return std::make_unique<CachedFileStream>(std::move(os));
  };
  FileCache files;
  if (*cache) {
    auto made = localCache("ThinLTO", "Thin", cache, [&](unsigned task, const Twine &, std::unique_ptr<MemoryBuffer> mb) {
      std::error_code ec; raw_fd_ostream os(name(task), ec, sys::fs::OF_None); os << mb->getBuffer(); });
    if (!made) { *error = said(toString(made.takeError())); return 1; }
    files = std::move(*made);
  }
  if (Error e = lto.run(stream, files)) { *error = said(toString(std::move(e))); return 1; }
  *made = n;
  return 0;
}

// lld: 'args[0]' names the flavour (lld-link, ld.lld, ld64.lld, wasm-ld). What
// it says is in 'output'. 'again' is whether it can be called another time.
// One link at a time: lld keeps its state in globals, and two at once crash.
API int SableLlvmLink(const char *const *args, int count, int *again, char **output) {
  std::string text; raw_string_ostream os(text);
  const lld::DriverDef drivers[] = {{lld::WinLink, &lld::coff::link}, {lld::Gnu, &lld::elf::link},
                                    {lld::Darwin, &lld::macho::link}, {lld::Wasm, &lld::wasm::link}};
  static std::mutex one;
  std::lock_guard<std::mutex> held(one);
  lld::Result r = lld::lldMain(ArrayRef<const char *>(args, count), os, os, drivers);
  *again = r.canRunAgain; *output = said(os.str());
  return r.retCode;
}

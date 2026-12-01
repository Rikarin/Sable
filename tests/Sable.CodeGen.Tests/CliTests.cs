using System.Text.Json.Nodes;
using Sable.Driver.Commands;
using Sable.Driver.Packages;

namespace Sable.CodeGen.Tests;

/// <summary>
///     The <c>sable</c> binary's own surface (docs/05 §5.1): <c>--version</c>,
///     <c>help</c>, completions, the options every command takes, toolchains
///     and <c>bindgen</c>.
/// </summary>
public sealed class CliTests {
    [Fact]
    public void VersionAndHelpForACommand() {
        using var fixture = new PackageFixture();
        var version = SableProcess.Run(fixture.Root, fixture.Home, "--version");
        Assert.Equal(0, version.ExitCode);
        Assert.StartsWith($"sable {Toolchains.RunningVersion} (", version.Output, StringComparison.Ordinal);
        Assert.Equal(version.Output, SableProcess.Run(fixture.Root, fixture.Home, "-V").Output);

        var help = SableProcess.Run(fixture.Root, fixture.Home, "help", "build");
        Assert.Equal(0, help.ExitCode);
        Assert.Equal(SableProcess.Run(fixture.Root, fixture.Home, "build", "--help").Output, help.Output);
        Assert.Contains("--release", help.Output, StringComparison.Ordinal);

        var general = SableProcess.Run(fixture.Root, fixture.Home, "--help");
        Assert.Contains("--message-format", general.Output, StringComparison.Ordinal);
        Assert.Contains("toolchain", general.Output, StringComparison.Ordinal);
        Assert.Equal(2, SableProcess.Run(fixture.Root, fixture.Home, "help", "nothing").ExitCode);
    }

    [Fact]
    public void TestAndBenchSayAFileIsOptional() {
        Assert.Contains("usage: sable test [<file.sb>|<directory>...]", new TestCommand().Usage, StringComparison.Ordinal);
        Assert.Contains("usage: sable bench [<file.sb>|<directory>...]", new BenchCommand().Usage, StringComparison.Ordinal);
    }

    [Fact]
    public void GlobalOptionsAreTakenFromAnywhereBeforeTheProgramsArguments() {
        var (options, rest) = GlobalOptions.Parse(["-q", "build", "--release", "-j4", "--offline", "--color=never", "--", "-v"], out _)!.Value;
        Assert.Equal(Verbosity.Quiet, options.Verbosity);
        Assert.Equal(4, options.Jobs);
        Assert.True(options.Offline);
        Assert.Equal(ColorChoice.Never, options.Color);
        Assert.Equal(["build", "--release", "--", "-v"], rest);

        (options, rest) = GlobalOptions.Parse(["check", "--message-format", "json", "-j", "2", "-v"], out _)!.Value;
        Assert.Equal(MessageFormat.Json, options.MessageFormat);
        Assert.Equal(2, options.Jobs);
        Assert.Equal(Verbosity.Verbose, options.Verbosity);
        Assert.Equal(["check"], rest);

        Assert.Null(GlobalOptions.Parse(["-j", "none"], out var error));
        Assert.Contains("-j takes a number", error, StringComparison.Ordinal);
        Assert.Null(GlobalOptions.Parse(["--color=sometimes"], out error));
        Assert.Contains("auto, always or never", error, StringComparison.Ordinal);
        Assert.Null(GlobalOptions.Parse(["--message-format=xml"], out _));
    }

    [Fact]
    public void JsonMessagesCarryEachDiagnosticsFields() {
        using var fixture = new PackageFixture();
        fixture.Write("bad.sb", "module M\n\nfn main() {\n    let x: Int = \"a\"\n}\n");
        var result = SableProcess.Run(fixture.Root, fixture.Home, "check", "bad.sb", "--message-format=json");
        Assert.Equal(1, result.ExitCode);
        Assert.Equal("", result.Errors);

        var messages = result.Output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(static l => JsonNode.Parse(l)!.AsObject()).ToList();
        var diagnostic = Assert.Single(messages, static m => m["type"]!.GetValue<string>() == "diagnostic");
        Assert.Equal("error", diagnostic["severity"]!.GetValue<string>());
        Assert.Equal("S3004", diagnostic["code"]!.GetValue<string>());
        Assert.Equal("bad.sb", diagnostic["file"]!.GetValue<string>());
        Assert.Equal(4, diagnostic["line"]!.GetValue<int>());
        Assert.Equal(18, diagnostic["column"]!.GetValue<int>());
        Assert.Contains("expected 'Int'", diagnostic["message"]!.GetValue<string>(), StringComparison.Ordinal);
        Assert.Contains("^^^", diagnostic["rendered"]!.GetValue<string>(), StringComparison.Ordinal);
    }

    [Fact]
    public void JsonMessagesForAManifestsErrorsAndStatusLines() {
        var output = new StringWriter();
        using (var writer = new JsonMessageWriter(output)) {
            writer.WriteLine("   Compiling app v1.0.0");
            writer.WriteLine("error: /p/sable.toml:3: package.version: '1.x' is not a version");
            writer.WriteLine();
        }

        var lines = output.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(static l => JsonNode.Parse(l)!.AsObject()).ToList();
        Assert.Equal(2, lines.Count);
        Assert.Equal("message", lines[0]["type"]!.GetValue<string>());
        Assert.Equal("   Compiling app v1.0.0", lines[0]["text"]!.GetValue<string>());
        Assert.Equal("/p/sable.toml", lines[1]["file"]!.GetValue<string>());
        Assert.Equal(3, lines[1]["line"]!.GetValue<int>());
        Assert.Equal("package.version: '1.x' is not a version", lines[1]["message"]!.GetValue<string>());
    }

    [Fact]
    public void ColourIsAskedForOrLeftOut() {
        Assert.Equal("\e[1;31merror[S3004]:\e[0m bad", ColorWriter.Colour("error[S3004]: bad"));
        Assert.Equal("\e[1;33mwarning:\e[0m odd", ColorWriter.Colour("warning: odd"));
        Assert.Equal("\e[1;32m   Compiling\e[0m app v1.0.0", ColorWriter.Colour("   Compiling app v1.0.0"));
        Assert.Equal("plain text", ColorWriter.Colour("plain text"));

        using var fixture = new PackageFixture();
        fixture.Write("bad.sb", "module M\n\nfn main() {\n    let x: Int = \"a\"\n}\n");
        Assert.Contains("\e[1;31merror", SableProcess.Run(fixture.Root, fixture.Home, "--color=always", "check", "bad.sb").Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("\e[", SableProcess.Run(fixture.Root, fixture.Home, "check", "bad.sb").Errors, StringComparison.Ordinal);
        Assert.DoesNotContain("\e[", SableProcess.Run(fixture.Root, fixture.Home, new Dictionary<string, string?> { ["NO_COLOR"] = "1" }, "--color=auto", "check", "bad.sb").Errors, StringComparison.Ordinal);
    }

    [Fact]
    public void QuietLeavesOutTheStatusLines() {
        using var fixture = new PackageFixture();
        Assert.Equal(0, SableProcess.Run(fixture.Root, fixture.Home, "new", "app", "--lib").ExitCode);
        var app = Path.Combine(fixture.Root, "app");
        Assert.Contains("Checking app", SableProcess.Run(app, fixture.Home, "check").Errors, StringComparison.Ordinal);
        var quiet = SableProcess.Run(app, fixture.Home, "check", "-q");
        Assert.Equal(0, quiet.ExitCode);
        Assert.Equal("", quiet.Errors);
    }

    [Fact]
    public void OfflineResolvesFromTheCacheOnly() {
        using var fixture = new PackageFixture();
        fixture.PublishLibrary("numbers", "1.0.0", value: "10");
        fixture.Package("app", "app", "1.0.0", "[dependencies]\nnumbers = \"1\"\n", ("src/lib.sb", "module App\n"));
        var offline = fixture.Environment with { Offline = true };

        var error = Assert.ThrowsAny<Exception>(() => PackageGraph.Resolve(fixture.Load("app"), offline));
        Assert.Contains("--offline", error.Message, StringComparison.Ordinal);

        // Once it is in the cache, offline is enough.
        PackageGraph.Resolve(fixture.Load("app"), fixture.Environment);
        Assert.Equal("numbers", PackageGraph.Resolve(fixture.Load("app"), offline).Packages["numbers"].Name);

        var adding = Assert.Throws<PackageException>(() => PackageOperations.Add(fixture.Load("app"), offline, fixture.Load("app").Members[0], "other", false, null));
        Assert.Contains("--offline", adding.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void CompletionsNameEveryCommandAndItsOptions() {
        using var fixture = new PackageFixture();
        foreach (var shell in (string[])["bash", "zsh", "fish"]) {
            var script = SableProcess.Run(fixture.Root, fixture.Home, "completions", shell);
            Assert.Equal(0, script.ExitCode);
            foreach (var command in Command.All) {
                Assert.Contains(command.Name, script.Output, StringComparison.Ordinal);
            }

            // fish names a long option without its dashes.
            Assert.Contains(shell == "fish" ? "-l 'release'" : "--release", script.Output, StringComparison.Ordinal);
            Assert.Contains(shell == "fish" ? "-l 'offline'" : "--offline", script.Output, StringComparison.Ordinal);
        }

        Assert.Equal(2, SableProcess.Run(fixture.Root, fixture.Home, "completions", "powershell").ExitCode);

        // bash can read what it is given.
        if (File.Exists("/bin/bash")) {
            var path = fixture.Write("sable.bash", SableProcess.Run(fixture.Root, fixture.Home, "completions", "bash").Output);
            using var bash = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("/bin/bash", ["-n", path]) { RedirectStandardError = true })!;
            var errors = bash.StandardError.ReadToEnd();
            bash.WaitForExit();
            Assert.True(bash.ExitCode == 0, errors);
        }
    }

    [Fact]
    public void ToolchainsInstallListAndPin() {
        if (OperatingSystem.IsWindows()) {
            return;
        }

        using var fixture = new PackageFixture();

        // A stand-in toolchain: a 'sable' that says who it is and what it was asked.
        var build = Path.Combine(fixture.Root, "build-9.9.9");
        var fake = fixture.Write("build-9.9.9/sable", "#!/bin/sh\necho \"toolchain 9.9.9: $*\"\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var installed = SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "install", "9.9.9", "--from", build);
        Assert.True(installed.ExitCode == 0, installed.Errors);
        Assert.True(File.Exists(Path.Combine(fixture.Home, "toolchains", "9.9.9", "sable")));
        Assert.Equal(1, SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "install", "9.9.9", "--from", build).ExitCode);
        // A release that is not there, from a release server that is a directory: never the network.
        var noReleases = new Dictionary<string, string?> { [Toolchains.ReleasesVariable] = Directory.CreateDirectory(Path.Combine(fixture.Root, "no-releases")).FullName };
        var absent = SableProcess.Run(fixture.Root, fixture.Home, noReleases, "toolchain", "install", "1.2.3");
        Assert.Equal(1, absent.ExitCode);
        Assert.Contains("there is no toolchain 1.2.3", absent.Errors, StringComparison.Ordinal);

        var list = SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "list");
        Assert.Contains($"{Toolchains.RunningVersion} (this one)", list.Output, StringComparison.Ordinal);
        Assert.Contains("9.9.9", list.Output, StringComparison.Ordinal);

        // A pinned package is built by its toolchain.
        Assert.Equal(0, SableProcess.Run(fixture.Root, fixture.Home, "new", "app").ExitCode);
        var app = Path.Combine(fixture.Root, "app");
        Assert.Equal(0, SableProcess.Run(Path.Combine(app, "src"), fixture.Home, "toolchain", "pin", "9.9.9").ExitCode);
        Assert.Equal("9.9.9\n", File.ReadAllText(Path.Combine(app, Toolchains.PinFile)));
        var redirected = SableProcess.Run(app, fixture.Home, "build", "--release");
        Assert.Equal(0, redirected.ExitCode);
        Assert.Equal("toolchain 9.9.9: build --release\n", redirected.Output);
        Assert.Contains("9.9.9 (pinned here)", SableProcess.Run(app, fixture.Home, "toolchain", "list").Output, StringComparison.Ordinal);

        // A pin on a toolchain that is not there stops the build, and says how to get it.
        Assert.Equal(0, SableProcess.Run(app, fixture.Home, "toolchain", "uninstall", "9.9.9").ExitCode);
        var missing = SableProcess.Run(app, fixture.Home, "check");
        Assert.Equal(1, missing.ExitCode);
        Assert.Contains("pins toolchain 9.9.9, which is not installed", missing.Errors, StringComparison.Ordinal);

        Assert.Equal(0, SableProcess.Run(app, fixture.Home, "toolchain", "pin", Toolchains.RunningVersion).ExitCode);
        Assert.Equal(0, SableProcess.Run(app, fixture.Home, "check").ExitCode);
    }

    /// <summary>
    ///     <c>sable toolchain install &lt;version&gt;</c> from a release server —
    ///     here a directory laid out as GitHub's releases are, as
    ///     release.yml publishes them — checked against its SHA256SUMS.
    /// </summary>
    [Fact]
    public void ToolchainsInstallFromARelease() {
        // No toolchain is released for Windows or Intel Macs yet.
        if (OperatingSystem.IsWindows() || Toolchains.ReleasePlatform is not { } platform) {
            return;
        }

        using var fixture = new PackageFixture();
        var name = $"sable-9.9.8-{platform}";
        var fake = fixture.Write($"staging/{name}/sable", "#!/bin/sh\necho \"toolchain 9.9.8: $*\"\n");
        File.SetUnixFileMode(fake, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var releases = Path.Combine(fixture.Root, "releases");
        var release = Directory.CreateDirectory(Path.Combine(releases, "v9.9.8")).FullName;
        var archive = Path.Combine(release, name + ".tar.gz");
        using (var file = File.Create(archive))
        using (var gzip = new System.IO.Compression.GZipStream(file, System.IO.Compression.CompressionLevel.Fastest)) {
            System.Formats.Tar.TarFile.CreateFromDirectory(Path.Combine(fixture.Root, "staging"), gzip, includeBaseDirectory: false);
        }

        var sum = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(archive)));
        var environment = new Dictionary<string, string?> { [Toolchains.ReleasesVariable] = releases };

        // A checksum that does not match installs nothing.
        File.WriteAllText(Path.Combine(release, "SHA256SUMS"), $"{new string('0', 64)}  {name}.tar.gz\n");
        var tampered = SableProcess.Run(fixture.Root, fixture.Home, environment, "toolchain", "install", "9.9.8");
        Assert.Equal(1, tampered.ExitCode);
        Assert.Contains("does not match its checksum", tampered.Errors, StringComparison.Ordinal);
        Assert.False(Directory.Exists(Path.Combine(fixture.Home, "toolchains", "9.9.8")));

        File.WriteAllText(Path.Combine(release, "SHA256SUMS"), $"{new string('1', 64)}  other.tar.gz\n{sum}  {name}.tar.gz\n");
        var installed = SableProcess.Run(fixture.Root, fixture.Home, environment, "toolchain", "install", "9.9.8");
        Assert.True(installed.ExitCode == 0, installed.Errors);
        Assert.True(File.Exists(Path.Combine(fixture.Home, "toolchains", "9.9.8", "sable")));
        Assert.Contains("9.9.8", SableProcess.Run(fixture.Root, fixture.Home, "toolchain", "list").Output, StringComparison.Ordinal);

        var again = SableProcess.Run(fixture.Root, fixture.Home, environment, "toolchain", "install", "9.9.8");
        Assert.Equal(1, again.ExitCode);
        Assert.Contains("already installed", again.Errors, StringComparison.Ordinal);
    }

    const string Header = """
                          #include <stdint.h>
                          #include <stddef.h>
                          #define SCALE 3
                          #define MASK 0x10
                          typedef struct { int32_t x, y; } Point;
                          struct Size { double w; double h; };
                          enum Colour { RED, GREEN = 5, BLUE };
                          typedef struct { int *items; } Holder;
                          int add(int a, int b);
                          double area(struct Size s);
                          Point scale_point(Point p, int64_t by);
                          size_t length(void);
                          const char *name(int id);
                          int sum(int count, ...);
                          int hold(Holder h);
                          _Bool is_red(enum Colour c);
                          int match(int in);
                          struct sealed;
                          typedef struct Size Extent;
                          double wide(Extent e);
                          void (*(*finder)(int))(void);
                          void *find(void (*(*finder)(int))(void));
                          struct Bits { int low : 4; };
                          typedef struct Node { struct Node *next; long value; } Node;
                          typedef int visit(void *context, const Node *node);
                          struct sealed *open_sealed(const char *path, unsigned long flags);
                          int walk(const Node *first, visit *each, void *context);
                          void each(int (*call)(int, void *), void *context);
                          void blank(struct Bits *bits);
                          union Either { int i; float f; };
                          int either(union Either e);
                          static inline int helper(int x) { return x; }
                          typedef unsigned int TFlags;
                          typedef enum TFlagBits { T_A = 1, T_B = 2, T_C = 4 } TFlagBits;
                          TFlags flip(TFlags f);
                          typedef struct Quad { float q[4]; } Quad;
                          Quad doubled(Quad q);
                          typedef struct Rgba { float c[4]; int n; } Rgba;
                          void brighten(Rgba *c);
                          struct Packed2 { unsigned lo : 3; int hi : 5; unsigned rest : 24; };
                          int packed_sum(struct Packed2 p);
                          #define T_DEFINE_HANDLE(object) typedef struct object##_T *object;
                          T_DEFINE_HANDLE(Box)
                          Box make_box(int v);
                          int box_value(Box b);
                          int box_twice(Box b);
                          typedef void (*TVoidFunction)(void);
                          TVoidFunction tGetBoxProcAddr(Box b, const char *name);
                          typedef enum TStructureType { T_STRUCTURE_TYPE_LINK_INFO = 7 } TStructureType;
                          typedef struct TLinkInfo { TStructureType sType; const void *pNext; int value; } TLinkInfo;
                          int link_sum(const TLinkInfo *first);
                          """;

    const string Implementation = """
                                  #include "shapes.h"
                                  int add(int a, int b) { return a + b; }
                                  double area(struct Size s) { return s.w * s.h; }
                                  Point scale_point(Point p, int64_t by) { Point r = { p.x * (int32_t)by, p.y * (int32_t)by }; return r; }
                                  size_t length(void) { return 7; }
                                  const char *name(int id) { return "x"; }
                                  int sum(int count, ...) { return 0; }
                                  int hold(Holder h) { return 0; }
                                  _Bool is_red(enum Colour c) { return c == RED; }
                                  int match(int in) { return in * 2; }
                                  struct sealed *open_sealed(const char *path, unsigned long flags) { return 0; }
                                  int walk(const Node *first, visit *each, void *context) {
                                      int total = 0;
                                      for (; first; first = first->next) { total += each(context, first); }
                                      return total;
                                  }
                                  void each(int (*call)(int, void *), void *context) { call(1, context); call(2, context); }
                                  double wide(Extent e) { return e.w; }
                                  void *find(void (*(*finder)(int))(void)) { return 0; }
                                  void blank(struct Bits *bits) { }
                                  int either(union Either e) { return e.i; }
                                  #include <string.h>
                                  TFlags flip(TFlags f) { return f ^ (T_A | T_C); }
                                  Quad doubled(Quad q) { for (int i = 0; i < 4; i++) q.q[i] *= 2; return q; }
                                  void brighten(Rgba *c) { for (int i = 0; i < 4; i++) c->c[i] *= 2; c->n += 1; }
                                  int packed_sum(struct Packed2 p) { return (int)p.lo + p.hi + (int)p.rest; }
                                  struct Box_T { int v; };
                                  static struct Box_T box;
                                  Box make_box(int v) { box.v = v; return &box; }
                                  int box_value(Box b) { return b->v; }
                                  int box_twice(Box b) { return 2 * b->v; }
                                  TVoidFunction tGetBoxProcAddr(Box b, const char *name) { return strcmp(name, "box_twice") == 0 ? (TVoidFunction)box_twice : 0; }
                                  int link_sum(const TLinkInfo *first) {
                                      int total = 0;
                                      for (; first; first = first->pNext) { total += first->sType == T_STRUCTURE_TYPE_LINK_INFO ? first->value : 1000; }
                                      return total;
                                  }
                                  """;

    [Fact]
    public void BindgenBindsWhatCanCrossAndSaysWhatCannot() {
        if (!Programs.CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        var header = fixture.Write("shapes.h", Header);
        var bound = Bindgen.Generate(header, Bindgen.ModuleNameFor(header), []);

        Assert.Contains("module Shapes", bound, StringComparison.Ordinal);
        Assert.Contains("public struct Point {\n    public var x: I32 = 0\n    public var y: I32 = 0\n}", bound, StringComparison.Ordinal);
        Assert.Contains("public struct Size {", bound, StringComparison.Ordinal);
        // A C enum is a struct of its integer, which may be any; its constants are static members.
        Assert.Contains("public struct Colour: Equatable {\n    public var rawValue: CInt", bound, StringComparison.Ordinal);
        Assert.Contains("public static var GREEN: Colour => Colour(rawValue: 5)\n    public static var BLUE: Colour => Colour(rawValue: 6)", bound, StringComparison.Ordinal);
        Assert.Contains("public let SCALE: Int = 3", bound, StringComparison.Ordinal);
        Assert.Contains("public let MASK: Int = 16", bound, StringComparison.Ordinal);
        Assert.Contains("@extern(\"c\")\npublic fn add(_ a: CInt, _ b: CInt) -> CInt", bound, StringComparison.Ordinal);
        Assert.Contains("public fn scale_point(_ p: Point, _ by: I64) -> Point", bound, StringComparison.Ordinal);
        Assert.Contains("public fn length() -> CSize", bound, StringComparison.Ordinal);
        Assert.Contains("public fn is_red(_ c: Colour) -> Bool", bound, StringComparison.Ordinal);
        // A Sable keyword as a C name is renamed, and the C name kept.
        Assert.Contains("@extern(\"c\", \"match\")\npublic fn match_(_ in_: CInt) -> CInt", bound, StringComparison.Ordinal);
        Assert.Contains("import Sable.Interop", bound, StringComparison.Ordinal);
        Assert.Contains("public fn name(_ id: CInt) -> RawPtr<CChar>", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn sum(_ count: CInt, _ rest: CVarArg...) -> CInt", bound, StringComparison.Ordinal);
        Assert.Contains("public struct Holder {\n    public var items: RawPtr<CInt> = RawPtr<CInt>.null\n}", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn hold(_ h: Holder) -> CInt", bound, StringComparison.Ordinal);
        Assert.Contains("public struct Node {\n    public var next: RawPtr<Node> = RawPtr<Node>.null\n    public var value: CLong = 0\n}", bound, StringComparison.Ordinal);
        Assert.Contains("public enum sealed_ { }", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn open_sealed(_ path: RawPtr<CChar>, _ flags: CUnsignedLong) -> RawPtr<sealed_>", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn walk(_ first: RawPtr<Node>, _ each: CFunction<(RawPtr<Opaque>, RawPtr<Node>) -> CInt>, _ context: RawPtr<Opaque>) -> CInt", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn each(_ call: CFunction<(CInt, RawPtr<Opaque>) -> CInt>, _ context: RawPtr<Opaque>)", bound, StringComparison.Ordinal);
        Assert.Contains("public alias Extent = Size", bound, StringComparison.Ordinal);
        Assert.Contains("public unsafe fn find(_ finder: RawPtr<Opaque>) -> RawPtr<Opaque>", bound, StringComparison.Ordinal);
        // Bit-fields are the unit C packs them in, and a property each; a union its storage, and a property each.
        Assert.Contains("public struct Bits {\n    public var bits0: U32 = 0\n", bound, StringComparison.Ordinal);
        Assert.Contains("public var low: CInt {", bound, StringComparison.Ordinal);
        Assert.Contains("public struct Either {\n    public var storage: U32[1]", bound, StringComparison.Ordinal);
        // A union, and a struct with an array in it, cross by value as C's (#398).
        Assert.Contains("public fn either(_ e: Either) -> CInt", bound, StringComparison.Ordinal);
        Assert.Contains("public fn doubled(_ q: Quad) -> Quad", bound, StringComparison.Ordinal);
        // Flags, arrays, handles, chains and a dispatch table.
        Assert.Contains("@flags\npublic enum TFlagBits: U32 {", bound, StringComparison.Ordinal);
        Assert.Contains("public alias TFlags = TFlagBits", bound, StringComparison.Ordinal);
        Assert.Contains("public fn flip(_ f: TFlags) -> TFlags", bound, StringComparison.Ordinal);
        Assert.Contains("public var q: CFloat[4] = [0.0, 0.0, 0.0, 0.0]", bound, StringComparison.Ordinal);
        Assert.Contains("public struct Box: Equatable {\n    public var raw: RawPtr<Opaque>", bound, StringComparison.Ordinal);
        Assert.Contains("public alias TVoidFunction = CFunction<() -> ()>", bound, StringComparison.Ordinal);
        Assert.Contains("public struct TLinkInfo: Chainable {\n    public var sType: TStructureType = .T_STRUCTURE_TYPE_LINK_INFO", bound, StringComparison.Ordinal);
        Assert.Contains("public struct BoxDispatch {", bound, StringComparison.Ordinal);
        Assert.Contains("public var PFN_box_twice: ((Box) -> CInt)?", bound, StringComparison.Ordinal);

        Assert.DoesNotContain("helper", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("int8_t", bound, StringComparison.Ordinal);

        // What it wrote compiles, and calls the C it describes.
        fixture.Write("shapes.c", Implementation);
        var program = $$"""
                        module Main

                        import Sable.Interop
                        import Shapes

                        fn main() {
                            print(add(2, 3))
                            print(area(Size(w: 2.0, h: 4.5)))
                            let p = scale_point(Point(x: 2, y: -3), I64(SCALE))
                            print("\(p.x) \(p.y)")
                            print(length())
                            print(is_red(.RED))
                            print(flip([.T_A, .T_B]) == [.T_B, .T_C])
                            var rgba = Rgba(c: [0.5, 1.0, 1.5, 2.0], n: 1)
                            let brightened = Memory.withPointer(to: &rgba) { (p: RawPtr<Rgba>) -> Rgba in
                                unsafe {
                                    brighten(p)
                                    return p.load()
                                }
                            }
                            print("\(brightened.c[3]) \(brightened.n)")
                            var packed = Packed2()
                            packed.lo = 5
                            packed.hi = -3
                            packed.rest = 1000
                            print("\(packed_sum(packed)) \(packed.hi) \(packed.lo)")
                            print(either(Either(i: 9)))
                            print(doubled(Quad(q: [1.0, 2.0, 3.0, 4.0])).q[3])
                            var either = Either(i: 7)
                            print("\(either.i) \(either.f > 0.0)")
                            either.f = 1.0
                            print(either.storage[0])
                            print(match_(21))
                            unsafe {
                                print(CStr.viewing(name(1)).string)
                                var seen = 0
                                withCallback({ (n: CInt, context: RawPtr<Opaque>) -> CInt in
                                    seen += Int(n)
                                    return n
                                }) { call, context in
                                    unsafe { each(call, context) }
                                }
                                print(seen)
                                var node = Node(next: RawPtr<Node>.null, value: 5)
                                let walked = Memory.withPointer(to: &node) { (first: RawPtr<Node>) -> CInt in
                                    unsafe {
                                        return walk(first, cFunction { (context: RawPtr<Opaque>, node: RawPtr<Node>) -> CInt in
                                            unsafe { return CInt(node.load().value * 2) }
                                        }, RawPtr<Opaque>.null)
                                    }
                                }
                                print(walked)
                                let box = make_box(21)
                                print(box_value(box))
                                let table = BoxDispatch(box, tGetBoxProcAddr)
                                print("\(table.box_twice(box)) \(table.PFN_box_value == none)")
                                var second = TLinkInfo(value: 2)
                                let linked = Memory.withPointer(to: &second) { (next: RawPtr<TLinkInfo>) -> CInt in
                                    var head = TLinkInfo(value: 1)
                                    head.chain(next)
                                    return Memory.withPointer(to: &head) { (first: RawPtr<TLinkInfo>) -> CInt in
                                        unsafe { return link_sum(first) }
                                    }
                                }
                                print(linked)
                            }
                        }
                        """;
        Assert.Equal("5\n9.0\n6 -9\n7\ntrue\ntrue\n4.0 2\n1002 -3 5\n9\n8.0\n7 true\n1065353216\n42\nx\n3\n10\n21\n42 true\n3\n", RunWithC(fixture, program, bound, "shapes"));
    }

    /// <summary>What <paramref name="program" /> prints, built with the binding <paramref name="bound" /> and the C of '<paramref name="name" />.c'.</summary>
    static string RunWithC(PackageFixture fixture, string program, string bound, string name) {
        var result = Pipeline.Compile(
            [SyntaxTree.Parse(new SourceText(program, "main.sb")), SyntaxTree.Parse(new SourceText(bound, name + ".sb"))], null, false);
        Assert.True(result.Succeeded, string.Join("\n", result.Errors));

        var directory = fixture.Root;
        var cObject = Path.Combine(directory, name + ".o");
        using (var compile = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(NativeBuild.CompilerPath, ["-c", Path.Combine(directory, name + ".c"), "-o", cObject]) { RedirectStandardError = true })!) {
            var errors = compile.StandardError.ReadToEnd();
            compile.WaitForExit();
            Assert.True(compile.ExitCode == 0, errors);
        }

        var objectFile = Path.Combine(directory, "main.o");
        Assert.True(NativeObjects.CompileIr(result.LlvmIr!, objectFile, false, false).Succeeded);
        var runtime = Path.Combine(directory, "runtime.o");
        Assert.True(NativeObjects.CompileRuntime(runtime, false, false).Succeeded);
        var executable = Path.Combine(directory, "main");
        var linked = NativeObjects.Link([objectFile, runtime, cObject], executable);
        Assert.True(linked.Succeeded, linked.Output);
        return PackageFixture.Execute(executable).Output;
    }

    /// <summary>The shapes of webgpu.h and jni.h, trimmed: flags of 'static const' values, chains by 'nextInChain', typedefs of handles.</summary>
    const string GpuHeader = """
                             #include <stdint.h>
                             #include <stddef.h>
                             typedef uint64_t WGPUFlags;
                             typedef uint32_t TFlags;
                             typedef struct WGPUStringView { char const * data; size_t length; } WGPUStringView;
                             typedef enum WGPUSType { WGPUSType_ShaderSourceSPIRV = 1, WGPUSType_ShaderSourceWGSL = 2, WGPUSType_Force32 = 0x7FFFFFFF } WGPUSType;
                             typedef struct WGPUChainedStruct { struct WGPUChainedStruct const * next; WGPUSType sType; } WGPUChainedStruct;
                             typedef WGPUFlags WGPUBufferUsage;
                             static const WGPUBufferUsage WGPUBufferUsage_None = 0x0000000000000000;
                             static const WGPUBufferUsage WGPUBufferUsage_MapRead = 0x0000000000000001;
                             static const WGPUBufferUsage WGPUBufferUsage_Vertex = 0x0000000000000020;
                             static const WGPUBufferUsage WGPUBufferUsage_Huge = 0x8000000000000000;
                             typedef TFlags TMode;
                             static const TMode TMode_Read = 1;
                             static const TMode TMode_Write = 4;
                             static const int not_flags = 3;
                             typedef struct WGPUShaderSourceWGSL { WGPUChainedStruct chain; WGPUStringView code; } WGPUShaderSourceWGSL;
                             typedef struct WGPUShaderSourceSPIRV { WGPUChainedStruct chain; uint32_t codeSize; } WGPUShaderSourceSPIRV;
                             typedef struct WGPUBufferDescriptor { WGPUChainedStruct const * nextInChain; WGPUBufferUsage usage; TMode mode; } WGPUBufferDescriptor;
                             uint64_t describe(WGPUBufferDescriptor const * descriptor);

                             typedef int32_t jint;
                             typedef struct _jobject* jobject;
                             typedef jobject jclass;
                             typedef jclass jthrowable;
                             struct JNINativeInterface_;
                             typedef const struct JNINativeInterface_ *JNIEnv;
                             struct JNINativeInterface_ {
                                 void *reserved0;
                                 jint (*GetVersion)(JNIEnv *env);
                                 jclass (*FindClass)(JNIEnv *env, const char *name);
                             };
                             JNIEnv *make_env(void);
                             jobject make_object(void);
                             int same(jobject object, jthrowable thrown);
                             """;

    const string GpuImplementation = """
                                     #include "gpu.h"
                                     #include <string.h>
                                     uint64_t describe(WGPUBufferDescriptor const * descriptor) {
                                         uint64_t total = descriptor->usage * 1000 + descriptor->mode * 100;
                                         for (const WGPUChainedStruct *link = descriptor->nextInChain; link; link = link->next) {
                                             total += link->sType == WGPUSType_ShaderSourceWGSL ? ((const WGPUShaderSourceWGSL *)link)->code.length
                                                    : link->sType == WGPUSType_ShaderSourceSPIRV ? ((const WGPUShaderSourceSPIRV *)link)->codeSize * 10 : 90000;
                                         }
                                         return total;
                                     }
                                     static struct _jobject { int v; } object;
                                     static jint get_version(JNIEnv *env) { return 0x00150000; }
                                     static jclass find_class(JNIEnv *env, const char *name) { return strcmp(name, "java/lang/Object") == 0 ? &object : 0; }
                                     static const struct JNINativeInterface_ table = { 0, get_version, find_class };
                                     static JNIEnv env = &table;
                                     JNIEnv *make_env(void) { return &env; }
                                     jobject make_object(void) { return &object; }
                                     int same(jobject object, jthrowable thrown) { return object == thrown; }
                                     """;

    [Fact]
    public void BindgenBindsWebGpuFlagsAndChainsAndJniHandles() {
        if (!Programs.CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        var header = fixture.Write("gpu.h", GpuHeader);
        var bound = Bindgen.Generate(header, Bindgen.ModuleNameFor(header), []);

        // 'static const' values of a typedef of the header's '…Flags' integer are flags, as wide as it.
        Assert.Contains("@flags\npublic enum WGPUBufferUsage: U64 {\n    WGPUBufferUsage_None = 0\n", bound, StringComparison.Ordinal);
        Assert.Contains("    WGPUBufferUsage_Huge = 9223372036854775808\n", bound, StringComparison.Ordinal);
        Assert.Contains("@flags\npublic enum TMode: U32 {\n    TMode_Read = 1\n    TMode_Write = 4\n}", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("not_flags", bound, StringComparison.Ordinal);
        Assert.Contains("public var usage: WGPUBufferUsage = []", bound, StringComparison.Ordinal);
        // A struct starting with the chain's header is held by a chain, its 'sType' the one its name says.
        Assert.Contains("public struct WGPUShaderSourceWGSL: Chainable {\n    public var chain: WGPUChainedStruct = WGPUChainedStruct(sType: .WGPUSType_ShaderSourceWGSL)", bound, StringComparison.Ordinal);
        Assert.Contains("public struct WGPUShaderSourceSPIRV: Chainable {\n    public var chain: WGPUChainedStruct = WGPUChainedStruct(sType: .WGPUSType_ShaderSourceSPIRV)", bound, StringComparison.Ordinal);
        Assert.Contains("public struct WGPUChainedStruct {", bound, StringComparison.Ordinal);
        Assert.Contains("public struct WGPUBufferDescriptor {", bound, StringComparison.Ordinal);
        Assert.Contains("nextInChain = next.cast(to: WGPUChainedStruct.self)", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("pNext =", bound, StringComparison.Ordinal);
        // A typedef of a handle is the handle, under its other name.
        Assert.Contains("public alias jclass = jobject", bound, StringComparison.Ordinal);
        Assert.Contains("public alias jthrowable = jclass", bound, StringComparison.Ordinal);
        Assert.Contains("RawPtr<CChar>) -> jclass>", bound, StringComparison.Ordinal);
        Assert.DoesNotContain("_jobject", bound, StringComparison.Ordinal);

        fixture.Write("gpu.c", GpuImplementation);
        const string program = """
                               module Main

                               import Sable.Interop
                               import Gpu

                               fn main() {
                                   var wgsl = WGPUShaderSourceWGSL(code: WGPUStringView(data: RawPtr<CChar>.null, length: 7))
                                   var spirv = WGPUShaderSourceSPIRV(codeSize: 5)
                                   let described = Memory.withPointer(to: &spirv) { (second: RawPtr<WGPUShaderSourceSPIRV>) -> U64 in
                                       wgsl.chain.next = second.cast(to: WGPUChainedStruct.self)
                                       return Memory.withPointer(to: &wgsl) { (first: RawPtr<WGPUShaderSourceWGSL>) -> U64 in
                                           var descriptor = WGPUBufferDescriptor(usage: [.WGPUBufferUsage_MapRead, .WGPUBufferUsage_Vertex], mode: [.TMode_Write])
                                           descriptor.chain(first)
                                           return Memory.withPointer(to: &descriptor) { (d: RawPtr<WGPUBufferDescriptor>) -> U64 in
                                               unsafe { return describe(d) }
                                           }
                                       }
                                   }
                                   print(described)
                                   print(WGPUBufferDescriptor().usage == [])
                                   unsafe {
                                       let env = make_env()
                                       let table = env.load().load()
                                       print(table.GetVersion.function()(env))
                                       let found = "java/lang/Object".withCString { (name: CStr) -> jclass in
                                           unsafe { return table.FindClass.function()(env, name.pointer) }
                                       }
                                       print("\(found == make_object()) \(same(make_object(), found)) \(jthrowable.null.isNull)")
                                   }
                               }
                               """;
        Assert.Equal("33457\ntrue\n1376256\ntrue 1 true\n", RunWithC(fixture, program, bound, "gpu"));
    }

    [Fact]
    public void BindgenOnTheCommandLine() {
        if (!Programs.CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        fixture.Write("include/limits_here.h", "#define TOP 9\nint top(void);\n");
        fixture.Write("app.h", "#include \"limits_here.h\"\nint twice(int x);\n");
        var result = SableProcess.Run(fixture.Root, fixture.Home, "bindgen", "app.h", "--module", "AppC", "-o", "app.sb", "--", "-I", "include");
        Assert.True(result.ExitCode == 0, result.Errors);
        var bound = File.ReadAllText(Path.Combine(fixture.Root, "app.sb"));
        Assert.Contains("module AppC", bound, StringComparison.Ordinal);
        Assert.Contains("public fn twice(_ x: CInt) -> CInt", bound, StringComparison.Ordinal);
        // The included header's declarations are its own to bind.
        Assert.DoesNotContain("top", bound, StringComparison.Ordinal);

        var missing = SableProcess.Run(fixture.Root, fixture.Home, "bindgen", "app.h");
        Assert.Equal(1, missing.ExitCode);
        Assert.Contains("clang could not read", missing.Errors, StringComparison.Ordinal);
    }
}

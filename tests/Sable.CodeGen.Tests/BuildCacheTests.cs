using System.Text.RegularExpressions;
using Sable.Driver.Packages;

namespace Sable.CodeGen.Tests;

/// <summary>
///     The build cache under <c>$SABLE_HOME/cache</c> (#182): entries keyed by
///     everything that makes them, the compiler's own build among it, written
///     whole for builds running at once, shared by every project, and
///     collected by <c>sable cache</c>.
/// </summary>
public sealed class BuildCacheTests {
    static readonly bool CanBuild = NativeBuild.IsAvailable();

    static CacheKey KeyFor(BuildCache cache, string source = "source") =>
        cache.Key("library", "sable-std", "0.5.0", CacheKey.Checksum(source), "x86_64-unknown-linux-gnu", ["opt=0", "debug=True"]);

    static NativeBuildResult Make(string directory, string text = "archive") {
        File.WriteAllText(Path.Combine(directory, "libsable_std.a"), text);
        return new(true, "");
    }

    [Fact]
    public void TheCompilerIdentityIsAHashOfEveryPartOfTheCompiler() {
        (string, byte[])[] parts = [("version", "0.5.0"u8.ToArray()), ("sable", [1, 2, 3]), ("sable:lib/Sable.IO/File.sb", "fn a()"u8.ToArray()), ("Sable.CodeGen:Sable.CodeGen.runtime/memory.c", "int x;"u8.ToArray())];
        var identity = CompilerIdentity.Of(parts);
        Assert.Equal(identity, CompilerIdentity.Of([..parts]));

        // An assembly rebuilt, a file of lib/ or of the runtime changed, the
        // same version number: each is another compiler.
        for (var i = 0; i < parts.Length; i++) {
            var changed = parts.ToArray();
            changed[i] = (parts[i].Item1, [..parts[i].Item2, 0]);
            Assert.NotEqual(identity, CompilerIdentity.Of(changed));
        }

        Assert.Matches("^[0-9a-f]{64}$", CompilerIdentity.Current);
        Assert.Equal(CompilerIdentity.Current, new BuildCache(Path.GetTempPath()).Identity);
    }

    /// <summary>
    ///     A rebuilt compiler — whose identity is another, whatever its version
    ///     says — finds none of the entries an earlier build of it wrote, makes
    ///     its own, and prunes the earlier one's.
    /// </summary>
    [Fact]
    public void ARebuiltCompilerIgnoresEveryEntryAnEarlierBuildWrote() {
        var root = Directory.CreateTempSubdirectory("sable-build-cache-");
        try {
            var earlier = new BuildCache(root.FullName, identity: CompilerIdentity.Of([("sable", [1])]));
            var rebuilt = new BuildCache(root.FullName, identity: CompilerIdentity.Of([("sable", [2])]));
            var (old, made) = earlier.GetOrCreate(KeyFor(earlier), "dev", d => Make(d, "old"));
            Assert.True(made.Succeeded);

            var calls = 0;
            var (current, _) = rebuilt.GetOrCreate(KeyFor(rebuilt), "dev", d => {
                calls++;
                return Make(d, "new");
            });
            Assert.Equal(1, calls);
            Assert.NotEqual(old, current);
            Assert.Equal("new", File.ReadAllText(Path.Combine(current, "libsable_std.a")));

            // Built again, it is found.
            rebuilt.GetOrCreate(KeyFor(rebuilt), "dev", _ => throw new InvalidOperationException("made twice"));

            var entries = rebuilt.Entries();
            Assert.Equal(2, entries.Count);
            Assert.False(entries.Single(e => e.Directory == old).Current);
            Assert.Equal(("library", "sable-std", "dev"), (entries[0].Kind, entries[0].Package, entries[0].Profile));

            var (removed, bytes) = rebuilt.Prune(TimeSpan.FromDays(30));
            Assert.Equal(old, Assert.Single(removed));
            Assert.True(bytes > 0);
            Assert.Equal(current, Assert.Single(rebuilt.Entries()).Directory);
            Assert.False(Directory.Exists(old));
        } finally {
            root.Delete(true);
        }
    }

    [Fact]
    public void EveryPartOfTheKeyNamesAnotherEntry() {
        var cache = new BuildCache(Path.GetTempPath(), identity: "a");
        var key = KeyFor(cache);
        CacheKey[] others = [
            key with { Kind = "runtime" }, key with { Package = "other" }, key with { Version = "0.6.0" },
            key with { SourceChecksum = CacheKey.Checksum("edited") }, key with { CompilerIdentity = "b" },
            key with { Target = "aarch64-apple-darwin" }, key with { Options = ["opt=3", "debug=True"] },
            key with { Features = ["fancy"] }, key with { Dependencies = ["0123"] },
        ];
        Assert.Equal(others.Length + 1, others.Select(static k => k.Hash).Append(key.Hash).Distinct().Count());
    }

    /// <summary>
    ///     Builds running at once that each need an entry each make it, in
    ///     directories of their own; the first to rename its into place keeps
    ///     it, the others' are thrown away, and nothing half-made is left.
    /// </summary>
    [Fact]
    public void BuildsRunningAtOnceShareAnEntryWrittenWhole() {
        var root = Directory.CreateTempSubdirectory("sable-build-cache-");
        try {
            var cache = new BuildCache(root.FullName, identity: "a");
            var key = KeyFor(cache);
            var results = new (string Directory, NativeBuildResult Result)[8];
            Parallel.For(0, results.Length, new ParallelOptions { MaxDegreeOfParallelism = 8 }, i =>
                results[i] = cache.GetOrCreate(key, "dev", d => {
                    File.WriteAllText(Path.Combine(d, "part1"), i.ToString());
                    Thread.Sleep(20);
                    File.WriteAllText(Path.Combine(d, "part2"), i.ToString());
                    return new(true, "");
                }));

            Assert.All(results, static r => Assert.True(r.Result.Succeeded));
            var directory = Assert.Single(results.Select(static r => r.Directory).Distinct());
            Assert.Equal(File.ReadAllText(Path.Combine(directory, "part1")), File.ReadAllText(Path.Combine(directory, "part2")));
            Assert.Equal(directory, Assert.Single(Directory.GetDirectories(root.FullName)));
        } finally {
            root.Delete(true);
        }
    }

    [Fact]
    public void AnEntryThatFailedIsNotKept() {
        var root = Directory.CreateTempSubdirectory("sable-build-cache-");
        try {
            var cache = new BuildCache(root.FullName, identity: "a");
            var (_, result) = cache.GetOrCreate(KeyFor(cache), "dev", d => {
                Make(d);
                return new(false, "clang failed");
            });
            Assert.False(result.Succeeded);
            Assert.Empty(Directory.GetDirectories(root.FullName));
        } finally {
            root.Delete(true);
        }
    }

    [Fact]
    public void PruneRemovesWhatNoBuildUsedAndWhatAStoppedBuildLeft() {
        var root = Directory.CreateTempSubdirectory("sable-build-cache-");
        try {
            var cache = new BuildCache(root.FullName, identity: "a");
            var (stale, _) = cache.GetOrCreate(KeyFor(cache, "stale"), "dev", d => Make(d));
            var (used, _) = cache.GetOrCreate(KeyFor(cache, "used"), "release", d => Make(d));
            File.SetLastWriteTimeUtc(Path.Combine(stale, ".used"), DateTime.UtcNow.AddDays(-40));

            // A build stopped half-way through making an entry, two hours ago.
            var interrupted = AtomicDirectory.TemporaryFor(Path.Combine(root.FullName, KeyFor(cache, "stopped").Hash));
            Directory.CreateDirectory(interrupted);
            Directory.SetLastWriteTimeUtc(interrupted, DateTime.UtcNow.AddHours(-2));

            // And a fetched package, which is the package cache's to collect.
            Directory.CreateDirectory(Path.Combine(root.FullName, "numbers-1.0.0"));

            var (removed, _) = cache.Prune(TimeSpan.FromDays(30));
            Assert.Equal(new[] { stale, interrupted }.Order(StringComparer.Ordinal), removed.Order(StringComparer.Ordinal));
            Assert.True(Directory.Exists(used));
            Assert.True(Directory.Exists(Path.Combine(root.FullName, "numbers-1.0.0")));

            Assert.True(cache.Clean() > 0);
            Assert.Empty(cache.Entries());
            Assert.True(Directory.Exists(Path.Combine(root.FullName, "numbers-1.0.0")));
        } finally {
            root.Delete(true);
        }
    }

    /// <summary>
    ///     The records that the standard library checks cleanly
    ///     (<c>library-checked</c>) are kept per compiler: <c>prune</c> drops
    ///     another build's, and what an earlier layout left at the top, and
    ///     keeps this compiler's; <c>clean</c> drops every one.
    /// </summary>
    [Fact]
    public void PruneDropsAnotherCompilersLibraryCheckedRecordsAndCleanDropsAll() {
        var root = Directory.CreateTempSubdirectory("sable-build-cache-");
        try {
            var records = Path.Combine(root.FullName, Library.CheckedDirectory);
            var own = Library.RecordsOf(records);
            var other = Path.Combine(records, new string('0', 64));
            var legacy = Path.Combine(records, "0123abcd");
            Directory.CreateDirectory(own);
            Directory.CreateDirectory(other);
            File.WriteAllText(Path.Combine(own, "a"), "");
            File.WriteAllText(Path.Combine(other, "a"), "");
            File.WriteAllText(legacy, "");

            Assert.Equal(new[] { other, legacy }.Order(StringComparer.Ordinal), Library.PruneChecked(root.FullName).Order(StringComparer.Ordinal));
            Assert.True(File.Exists(Path.Combine(own, "a")));

            Assert.Equal([own], Library.CleanChecked(root.FullName));
            Assert.False(Directory.Exists(records));
        } finally {
            root.Delete(true);
        }
    }

    /// <summary>A release's prebuilt entries, beside the compiler, are used as they are and never written.</summary>
    [Fact]
    public void APrebuiltEntryIsReadAndNeverWritten() {
        var root = Directory.CreateTempSubdirectory("sable-build-cache-");
        try {
            var prebuilt = new BuildCache(Path.Combine(root.FullName, "release", "cache"), identity: "a");
            var (shipped, _) = prebuilt.GetOrCreate(KeyFor(prebuilt), "dev", d => Make(d));

            var user = new BuildCache(Path.Combine(root.FullName, "home", "cache"), identity: "a", prebuilt: [prebuilt.Root]);
            var (found, result) = user.GetOrCreate(KeyFor(user), "dev", _ => throw new InvalidOperationException("built again"));
            Assert.True(result.Succeeded);
            Assert.Equal(shipped, found);
            Assert.False(Directory.Exists(user.Root));
        } finally {
            root.Delete(true);
        }
    }

    /// <summary>
    ///     The standard library is compiled once for a target and profile, and
    ///     every project built after links that archive: its first build
    ///     compiles only its own unit. (#182's "a library used by two projects
    ///     is built once", for the standard library.)
    /// </summary>
    [Fact]
    public void TheStandardLibraryIsCompiledOnceForEveryProject() {
        if (!CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        foreach (var name in (string[])["first", "second"]) {
            fixture.Package(name, name, "0.1.0", "", ("src/main.sb", $"module App\n\nimport Sable.Text\n\n@main\nfn main() {{\n    print(\"{name}: \" + \"a,b\".split(\",\").joined(\"+\"))\n}}\n"));
        }

        Assert.Equal(("first: a+b\n", 2, 0), Build(fixture, "first"));
        Assert.Equal(("second: a+b\n", 1, 1), Build(fixture, "second"));

        var entries = fixture.Environment.BuildCache.Entries();
        Assert.Contains(entries, static e => e is { Package: "sable-std", Kind: "library", Profile: "dev", Current: true });
        Assert.Contains(entries, static e => e is { Package: "sable-runtime", Kind: "runtime" });
        Assert.All(entries, e => Assert.StartsWith(fixture.Environment.CacheDirectory, e.Directory, StringComparison.Ordinal));

        // Beside its archive, the entry keeps the unit's interface (#182),
        // which this compiler reads back: the core's and the imported
        // module's symbols, and — built unspecialised — the generic code its
        // archive compiled once, and the SIL of what of it other units may
        // copy to specialise (#297 stage 7).
        var std = entries.First(static e => e is { Package: "sable-std", Current: true });
        var face = LibraryInterface.Read(File.ReadAllBytes(Path.Combine(std.Directory, "std.sbi")), Pipeline.CompilerIdentity);
        Assert.NotNull(face);
        Assert.Equal(["Sable.Core", "Sable.Text"], face.Modules);
        Assert.Equal(face.Modules, face.ReadSymbols().Select(static m => m.Name));
        if (SilGen.Generics == GenericsMode.Unspecialised) {
            Assert.NotEmpty(face.Generics);
            var sil = face.ReadSil();
            Assert.All(face.Inlinable, name => Assert.NotNull(sil.Find(name + "$generic")));
        } else {
            Assert.Empty(face.Generics);
            Assert.Empty(face.SilText);
        }

        // And that the library checks cleanly is recorded beside it: a fresh
        // process — a build of one file, 'sable check', the language
        // server — checks none of it again (LibraryCheck).
        Assert.Single(Directory.GetFiles(Library.RecordsOf(Path.Combine(fixture.Environment.CacheDirectory, Library.CheckedDirectory))));
    }

    /// <summary>
    ///     A registry dependency is built once (#182): into an entry of the
    ///     shared cache holding its archive and its interface, keyed by its
    ///     package, version, source and the entries of what it depends on.
    ///     A second project that uses it compiles only its own unit, and
    ///     reads the dependency's interface rather than working it out.
    /// </summary>
    [Fact]
    public void ADependencySharedByTwoProjectsIsBuiltOnce() {
        if (!CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        fixture.PublishLibrary("base", "1.0.0", value: "7");
        fixture.PublishLibrary("numbers", "1.0.0", "base = \"1\"", value: "5");
        foreach (var name in (string[])["first", "second"]) {
            fixture.Package(name, name, "0.1.0", "[dependencies]\nnumbers = \"1\"\nbase = \"1\"\n",
                ("src/main.sb", $"module App\n\nimport Numbers\nimport Base\n\n@main\nfn main() {{\n    print(\"{name}: \\(numbersValue() + baseValue())\")\n}}\n"));
        }

        // The binary's unit, the two dependencies' and the standard library's.
        Assert.Equal(("first: 12\n", 4, 0), Build(fixture, "first"));
        Assert.Equal(("second: 12\n", 1, 3), Build(fixture, "second"));

        var entries = fixture.Environment.BuildCache.Entries();
        var numbers = Assert.Single(entries, static e => e is { Package: "numbers", Kind: "library", Current: true });
        Assert.Single(entries, static e => e is { Package: "base", Kind: "library" });
        Assert.Single(entries, static e => e is { Package: "numbers", Kind: "interface" });

        // Its key names the entries it was compiled against: base's, and the standard library's.
        var key = File.ReadAllLines(Path.Combine(numbers.Directory, BuildCache.EntryFile));
        Assert.Equal(2, key.Count(static l => l.StartsWith("dependency ", StringComparison.Ordinal)));
        Assert.Contains("version=1.0.0", key);

        Assert.True(File.Exists(Path.Combine(numbers.Directory, NativeBuild.LibraryFileName("sable_numbers", LibraryKind.Static, NativeTarget.Host))));
        var face = LibraryInterface.Read(File.ReadAllBytes(Path.Combine(numbers.Directory, "numbers.sbi")), Pipeline.CompilerIdentity);
        Assert.NotNull(face);
        Assert.Equal(["Numbers"], face.Modules);

        // Built again from scratch, the second project still finds it, and
        // parses both dependencies from their interfaces in the shared cache.
        Directory.Delete(Path.Combine(fixture.Root, "second", "target"), true);
        Assert.Equal(("second: 12\n", 1, 3), Build(fixture, "second"));
        Assert.Matches(@"files parsed from interfaces\s+2\b", fixture.Errors.ToString());
    }

    /// <summary>
    ///     <c>sable cache warm</c> fills the cache for a target and profile
    ///     ahead of a build, which then compiles only the program's own unit;
    ///     <c>list</c> shows the entries, and <c>clean</c> removes them.
    /// </summary>
    [Fact]
    public void WarmingTheCacheLeavesABuildOnlyItsOwnUnit() {
        if (!CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        fixture.Package("app", "app", "0.1.0", "", ("src/main.sb", "module App\n\nimport Sable.Text\n\n@main\nfn main() {\n    print(\"a-b\".split(\"-\").joined(\",\"))\n}\n"));
        var warmed = SableProcess.Run(fixture.Root, fixture.Home, "cache", "warm", "--profile", "dev", "--import", "Sable.Text");
        Assert.True(warmed.ExitCode == 0, warmed.Errors);

        var listed = SableProcess.Run(fixture.Root, fixture.Home, "cache", "list");
        Assert.Contains("sable-std library for", listed.Output, StringComparison.Ordinal);
        Assert.Contains("(dev)", listed.Output, StringComparison.Ordinal);

        Assert.Equal(("a,b\n", 1, 1), Build(fixture, "app"));

        Assert.True(Directory.Exists(Path.Combine(fixture.Environment.CacheDirectory, Library.CheckedDirectory)));
        Assert.Equal(0, SableProcess.Run(fixture.Root, fixture.Home, "cache", "clean").ExitCode);
        Assert.Empty(fixture.Environment.BuildCache.Entries());
        Assert.False(Directory.Exists(Path.Combine(fixture.Environment.CacheDirectory, Library.CheckedDirectory)));

        Assert.NotEqual(0, SableProcess.Run(fixture.Root, fixture.Home, "cache", "warm", "--import", "Sable.Nothing").ExitCode);
    }

    /// <summary>
    ///     A main that throws calls the library's <c>uncaughtError</c>, which
    ///     it is lowered before: the unit declares it all the same.
    /// </summary>
    [Fact]
    public void AMainThatThrowsIsAUnitOfItsOwn() {
        if (!CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        fixture.Package("app", "app", "0.1.0", "", ("src/main.sb", """
            module App

            enum Failure: Error { Any }

            fn checked(_ x: Int) throws(Failure) -> Int {
                if x > 5 {
                    throw Failure.Any
                }
                return x
            }

            @main
            fn main() throws(Failure) {
                print(try checked(3))
            }

            """));
        Assert.Equal("3\n", Build(fixture, "app").Output);
    }

    /// <summary>
    ///     A small program built with the standard library in the cache reads
    ///     none of the library's source (#182): its declarations come from the
    ///     entry's symbols, its code from the archive. One extending a type of
    ///     the library's, or told to with <c>SABLE_LIBRARY_SYMBOLS=source</c>,
    ///     declares the library from its source, and builds the same.
    /// </summary>
    [Fact]
    public void AWarmBuildParsesNoFileOfTheStandardLibrary() {
        if (!CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        const string program = "module App\n\nfn main() {\n    let name = \"world\"\n    print(\"hi \\(name) \\(1 + 2)\")\n}\n";
        fixture.Package("first", "app", "0.1.0", "", ("src/main.sb", program));
        fixture.Package("second", "app", "0.1.0", "", ("src/main.sb", program));
        fixture.Package("extending", "app", "0.1.0", "", ("src/main.sb", "module App\n\nextension Int {\n    fn twice() -> Int => self * 2\n}\n\nfn main() { print(2.twice()) }\n"));
        Built("first");

        // In processes of their own, as a process parses each file once.
        Assert.Equal(0, Parsed(Built("second")));
        Directory.Delete(Path.Combine(fixture.Root, "second", "target"), true);
        var source = Built("second", new() { ["SABLE_LIBRARY_SYMBOLS"] = "source" });
        Assert.True(Parsed(source) > 100, source);

        Built("extending");
        Directory.Delete(Path.Combine(fixture.Root, "extending", "target"), true);
        var extending = Built("extending");
        Assert.True(Parsed(extending) > 100, extending);

        string Built(string directory, Dictionary<string, string?>? environment = null) {
            var built = SableProcess.Run(Path.Combine(fixture.Root, directory), fixture.Home, environment, "build", "--timings");
            Assert.True(built.ExitCode == 0, built.Errors);
            var output = PackageFixture.Execute(Path.Combine(fixture.Root, directory, "target", "dev", "app" + NativeTarget.Host.ExecutableSuffix)).Output;
            Assert.Equal(directory == "extending" ? "4\n" : "hi world 3\n", output);
            return built.Output + built.Errors;
        }

        static int Parsed(string timings) => int.Parse(Regex.Match(timings, @"library files parsed\s+(\d+)").Groups[1].Value);
    }

    /// <summary>
    ///     A dependency kept in the cache gives a program its declarations
    ///     from the symbols its entry has, as the standard library does
    ///     (#471): the declarations its own source generator wrote among them.
    ///     A second project using it declares none of its files, and parses
    ///     only those a body it compiles needs: none, for this program; its
    ///     generator's run over the same files is kept, and not run again.
    /// </summary>
    [Fact]
    public void AWarmBuildParsesNoFileOfAKeptDependency() {
        if (!CanBuild) {
            return;
        }

        using var fixture = new PackageFixture();
        fixture.Package("published/shapes-1.0.0", "shapes", "1.0.0", "",
            ("src/lib.sb", "module Shapes\n\n@describe\npublic struct Point {\n    public var x: Int\n    public var y: Int\n}\n\npublic fn origin() -> Point { return Point(x: 0, y: 0) }\n\npublic fn label(_ point: Point) -> String { return point.describe() }\n"),
            ("generators/describe.sb", SourceGeneratorTests.Describer));
        fixture.Publish("published/shapes-1.0.0");
        foreach (var name in (string[])["first", "second"]) {
            fixture.Package(name, name, "0.1.0", "[dependencies]\nshapes = \"1\"\n",
                ("src/main.sb", $"module App\n\nimport Shapes\n\n@main\nfn main() {{\n    print(\"{name}: \\(label(origin()))\")\n}}\n"));
        }

        Built("first");
        var shapes = Assert.Single(fixture.Environment.BuildCache.Entries(), static e => e is { Package: "shapes", Kind: "library", Current: true });
        Assert.True(File.Exists(Path.Combine(shapes.Directory, "shapes.symbols")));

        // In processes of their own, as a process parses each file once. Nor
        // is it parsed for its generator, whose run over the same files is kept.
        var second = Built("second");
        Assert.Equal(0, Count(second, "kept dependencies' files parsed"));
        // Nor a file of the standard library's for the dependency's
        // `extension Point`, its own type, which that cannot declare (#479).
        Assert.Equal(0, Count(second, "library files parsed"));
        Assert.True(Count(second, "packages' generated files kept") > 0, second);

        // Told to declare the libraries from their source, it parses them.
        Directory.Delete(Path.Combine(fixture.Root, "second", "target"), true);
        var source = Built("second", new() { ["SABLE_LIBRARY_SYMBOLS"] = "source" });
        Assert.True(Count(source, "kept dependencies' files parsed") > 0, source);

        string Built(string directory, Dictionary<string, string?>? environment = null) {
            var built = SableProcess.Run(Path.Combine(fixture.Root, directory), fixture.Home, environment, "build", "--timings");
            Assert.True(built.ExitCode == 0, built.Errors);
            var output = PackageFixture.Execute(Path.Combine(fixture.Root, directory, "target", "dev", directory + NativeTarget.Host.ExecutableSuffix)).Output;
            Assert.Equal($"{directory}: Point {{ x: 0, y: 0 }}\n", output);
            return built.Output + built.Errors;
        }

        static int Count(string timings, string name) {
            var found = Regex.Match(timings, Regex.Escape(name) + @"\s+(\d+)");
            Assert.True(found.Success, timings);
            return int.Parse(found.Groups[1].Value);
        }
    }

    /// <summary>
    ///     <c>sable build --target</c> for another machine fills the cache for
    ///     it on first use, beside the host's, and reuses it afterwards (#182).
    ///     On macOS, whose SDK links for both of its architectures; elsewhere
    ///     there is nothing to link another machine's program with.
    /// </summary>
    [Fact]
    public void ABuildForAnotherTargetFillsTheCacheAndReusesIt() {
        if (!CanBuild || !OperatingSystem.IsMacOS()) {
            return;
        }

        var other = NativeTarget.Host.Triple.StartsWith("x86_64", StringComparison.Ordinal) ? "aarch64-apple-darwin" : "x86_64-apple-darwin";
        using var fixture = new PackageFixture();
        foreach (var name in (string[])["first", "second"]) {
            fixture.Package(name, "app", "0.1.0", "", ("src/main.sb", "module App\n\nfn main() { print(Platform.arch) }\n"));
        }

        Assert.Equal((2, 0), Built("first", "--target", other));
        var entries = fixture.Environment.BuildCache.Entries();
        var std = Assert.Single(entries, static e => e is { Package: "sable-std", Kind: "library" });
        Assert.Contains(entries, e => e.Kind == "runtime" && e.Target == std.Target);

        // The host's is another entry; the other target's is found again.
        Assert.Equal((2, 0), Built("second"));
        Assert.Equal((1, 1), Built("second", "--target", other));
        var libraries = fixture.Environment.BuildCache.Entries().Where(static e => e is { Package: "sable-std", Kind: "library" }).ToList();
        Assert.Equal(2, libraries.Count);
        Assert.Equal(2, libraries.Select(static e => e.Target).Distinct().Count());

        (int Compiled, int Reused) Built(string directory, params string[] arguments) {
            var built = SableProcess.Run(Path.Combine(fixture.Root, directory), fixture.Home, ["build", "--timings", ..arguments]);
            Assert.True(built.ExitCode == 0, built.Errors);
            var report = Regex.Match(built.Output + built.Errors, @"(\d+) unit\(s\) compiled, (\d+) reused");
            Assert.True(report.Success, built.Output + built.Errors);
            return (int.Parse(report.Groups[1].Value), int.Parse(report.Groups[2].Value));
        }
    }

    /// <summary>
    ///     An archive smaller than its objects together lacks one, and is not
    ///     kept: Apple's ar, given a newer LLVM's bitcode than its own, warns,
    ///     writes the symbol table alone and succeeds, and every program linked
    ///     against that runtime then lacked all of it.
    /// </summary>
    [Fact]
    public void AnArchiveThatLeftAnObjectOutIsRefused() {
        var directory = Directory.CreateTempSubdirectory("sable-archive-test-");
        try {
            var objects = new[] { Path.Combine(directory.FullName, "a.o"), Path.Combine(directory.FullName, "b.o") };
            foreach (var path in objects) {
                File.WriteAllBytes(path, new byte[300]);
            }

            var archive = Path.Combine(directory.FullName, "lib.a");
            File.WriteAllBytes(archive, new byte[96]);
            Assert.True(NativeBuild.IsShort(archive, objects));
            File.WriteAllBytes(archive, new byte[700]);
            Assert.False(NativeBuild.IsShort(archive, objects));

            // The llvm-ar clang names, when it names a path to one.
            Assert.Null(NativeBuild.ArchiverIn("llvm-ar\n"));
            Assert.Null(NativeBuild.ArchiverIn(Path.Combine(directory.FullName, "llvm-ar")));
            Assert.Equal(objects[0], NativeBuild.ArchiverIn(objects[0] + "\n"));
            // Windows's clang leaves the .exe off: C:\Program Files\LLVM\bin\llvm-ar.
            File.WriteAllBytes(Path.Combine(directory.FullName, "llvm-ar.exe"), []);
            Assert.Equal(OperatingSystem.IsWindows() ? Path.Combine(directory.FullName, "llvm-ar.exe") : null, NativeBuild.ArchiverIn(Path.Combine(directory.FullName, "llvm-ar")));
        } finally {
            directory.Delete(true);
        }
    }

    /// <summary>The runtime of an optimised build, its bitcode where the link takes it, is whole in its archive.</summary>
    [Fact]
    public void TheRuntimesArchiveHoldsItsObjects() {
        if (!CanBuild) {
            return;
        }

        var root = Directory.CreateTempSubdirectory("sable-build-cache-");
        try {
            var options = new NativeOptions { OptLevel = "2" };
            var lto = NativeBuild.LtoFlags(options, NativeTarget.Host.Platform, NativeBuild.LinksBitcode);
            var runtime = NativeBuild.Runtime(options, lto, new BuildCache(root.FullName));
            Assert.True(runtime.Result.Succeeded, runtime.Result.Output);
            Assert.False(NativeBuild.IsShort(runtime.Archive, runtime.Objects));
        } finally {
            root.Delete(true);
        }
    }

    /// <summary>Builds a package's binary with timings; what it printed, and how many units it compiled and reused.</summary>
    static (string Output, int Compiled, int Reused) Build(PackageFixture fixture, string directory) {
        fixture.Errors.GetStringBuilder().Clear();
        var binaries = PackageBuilder.Build(fixture.Load(directory), fixture.Environment, new() { Timings = true });
        Assert.True(binaries is [_], fixture.Errors.ToString());
        Assert.False(fixture.Errors.ToString().Contains("compiling the program whole", StringComparison.Ordinal), fixture.Errors.ToString());
        var report = Regex.Match(fixture.Errors.ToString(), @"Built \w+: (\w+), (\d+) unit\(s\) compiled, (\d+) reused");
        Assert.True(report.Success, fixture.Errors.ToString());
        var (output, exitCode) = PackageFixture.Execute(binaries[0].Path);
        Assert.Equal(0, exitCode);
        return (output, int.Parse(report.Groups[2].Value), int.Parse(report.Groups[3].Value));
    }
}

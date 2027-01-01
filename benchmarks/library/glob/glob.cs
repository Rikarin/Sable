using Microsoft.Extensions.FileSystemGlobbing;

// Port of glob.sb, with the Matcher of Microsoft.Extensions, which goes
// through a directory it makes of the one path it is asked about.
[Benchmark("library/glob")]
static class LibraryGlob {
    public static Func<string> Setup() {
        var all = new List<string>();
        for (var i = 0; i < 100; i++) {
            var directory = $"lib/Sable.Collections/Internal/Part{i % 7}";
            all.Add($"{directory}/SomethingLong{i}.sb");
            all.Add($"{directory}/native/something_long{i}.c");
            all.Add($"{directory}/readme {i}.md");
            all.Add($"tests/unit/part{i % 7}/Test{i}.sb");
            all.Add($"build/out/debug/part{i % 7}/object{i}.o");
            all.Add($"notes{i}.txt");
        }

        var matcher = new Matcher(StringComparison.Ordinal);
        matcher.AddInclude("lib/**/*.sb").AddInclude("lib/**/native/*").AddInclude("*.txt").AddExclude("**/Part3/**");
        return () => Run(matcher, all);
    }

    static string Run(Matcher matcher, List<string> all) {
        checked {
            var taken = 0;
            foreach (var path in all) {
                taken += matcher.Match(path).HasMatches ? 1 : 0;
            }

            return $"{taken}";
        }
    }
}

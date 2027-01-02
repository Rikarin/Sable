using Microsoft.Extensions.DependencyInjection;

// Port of singleton-from-provider.sb.
[Benchmark("library/singleton-from-provider")]
static class LibrarySingletonFromProvider {
    sealed class Settings(int size) {
        public int Size => size;
    }

    public static Func<string> Setup() {
        var services = new ServiceCollection();
        services.AddSingleton(_ => new Settings(2));
        var provider = services.BuildServiceProvider();
        return () => Run(provider);
    }

    static string Run(ServiceProvider provider) {
        long total = 0;
        for (var i = 0; i < 1000000; i++) {
            total += provider.GetRequiredService<Settings>().Size;
        }

        return $"{total}";
    }
}

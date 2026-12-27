using System.Threading.RateLimiting;

// Port of rate-limiter.sb, with System.Threading.RateLimiting's limiters. The
// window is not replenished by a timer, as Sable's is not.
[Benchmark("library/rate-limiter", "window")]
[Benchmark("library/rate-limiter", "window-refused")]
[Benchmark("library/rate-limiter", "concurrency")]
static class LibraryRateLimiter {
    public static Func<string> Setup(string name) {
        if (name == "concurrency") {
            var concurrency = new ConcurrencyLimiter(new ConcurrencyLimiterOptions { PermitLimit = 4, QueueLimit = 0 });
            return () => Granted(concurrency);
        }

        var window = new FixedWindowRateLimiter(new FixedWindowRateLimiterOptions {
            PermitLimit = name == "window" ? 1_000_000_000 : 1,
            QueueLimit = 0,
            Window = TimeSpan.FromHours(24),
            AutoReplenishment = false,
        });
        if (name == "window-refused") {
            window.AttemptAcquire();
        }

        return () => Granted(window);
    }

    static string Granted(RateLimiter limiter) {
        long count = 0;
        for (var i = 0; i < 1000; i++) {
            using var lease = limiter.AttemptAcquire();
            count += lease.IsAcquired ? 1 : 0;
        }

        return count.ToString();
    }
}

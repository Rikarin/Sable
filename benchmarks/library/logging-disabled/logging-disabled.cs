// Port of logging-disabled.sb: a LoggerMessage.Define message with two
// values and a plain LogDebug, below a console logger's level.
using Microsoft.Extensions.Logging;

[Benchmark("library/logging-disabled")]
static class LibraryLoggingDisabled {
    static readonly ILoggerFactory Factory = LoggerFactory.Create(builder => builder.AddConsole().SetMinimumLevel(LogLevel.Information));
    static readonly Action<ILogger, int, int, Exception?> Shipped =
        LoggerMessage.Define<int, int>(LogLevel.Debug, new EventId(1), "Order {Id} shipped in {Elapsed}ms");

    public static string Run() {
        var log = Factory.CreateLogger("bench");
        long total = 0;
        for (var i = 0; i < 1_000_000; i++) {
            Shipped(log, i, i & 7, null);
            log.LogDebug("polled");
            total += log.IsEnabled(LogLevel.Debug) ? 0 : i & 3;
        }

        return total.ToString();
    }
}

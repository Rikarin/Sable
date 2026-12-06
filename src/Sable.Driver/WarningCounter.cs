using System.Text;
using System.Text.RegularExpressions;

namespace Sable.Driver;

/// <summary>
///     <c>--deny-warnings</c> of <c>check</c>, <c>build</c> and <c>test</c>
///     (#580): standard error passed through as it is, with its warnings
///     counted — every line that starts <c>warning:</c> or
///     <c>warning[S1234]:</c>, a lint's, the compiler's, a manifest's or a
///     generator's alike — so that a command which would have succeeded
///     fails when there were any. Lines are counted as they were written,
///     before <c>--color</c> or <c>--message-format=json</c> change them.
/// </summary>
public sealed partial class WarningCounter(TextWriter inner) : TextWriter {
    // "warning[S1234]:" is the longest start of a line that matters.
    const int Kept = 15;

    readonly StringBuilder _start = new(Kept);
    readonly Lock _gate = new();
    int _count;
    int _paused;

    [GeneratedRegex(@"^warning(\[S\d{4}\])?:")]
    private static partial Regex Warning();

    /// <summary>The counter of this process's standard error, when <c>--deny-warnings</c> was given.</summary>
    public static WarningCounter? Current { get; set; }

    /// <summary>The warnings written so far.</summary>
    public int Count => Volatile.Read(ref _count);

    public override Encoding Encoding => inner.Encoding;

    /// <summary>
    ///     Stops counting until disposed: what a test prints, run by
    ///     <c>sable test</c>, is the test's, not a warning of the build.
    /// </summary>
    public IDisposable Pause() {
        Interlocked.Increment(ref _paused);
        return new Resumed(this);
    }

    /// <summary>What a command that failed for its warnings says last.</summary>
    public static string Denied(int count) =>
        $"error: {count} warning{(count == 1 ? "" : "s")}, and --deny-warnings makes any warning an error";

    public override void Write(char value) {
        lock (_gate) {
            See(value);
            inner.Write(value);
        }
    }

    public override void Write(string? value) {
        lock (_gate) {
            foreach (var c in value ?? "") {
                See(c);
            }

            inner.Write(value);
        }
    }

    public override void Write(char[] buffer, int index, int count) {
        lock (_gate) {
            for (var i = index; i < index + count; i++) {
                See(buffer[i]);
            }

            inner.Write(buffer, index, count);
        }
    }

    public override void Flush() => inner.Flush();

    void See(char c) {
        if (c == '\n') {
            if (Volatile.Read(ref _paused) == 0 && Warning().IsMatch(_start.ToString())) {
                Interlocked.Increment(ref _count);
            }

            _start.Clear();
        } else if (_start.Length < Kept) {
            _start.Append(c);
        }
    }

    void Resume() => Interlocked.Decrement(ref _paused);

    sealed class Resumed(WarningCounter counter) : IDisposable {
        int _done;

        public void Dispose() {
            if (Interlocked.Exchange(ref _done, 1) == 0) {
                counter.Resume();
            }
        }
    }
}

namespace Sable.SIL.Tests;

/// <summary>The processor time of a thread, which the compiler fuzzer's hang limit measures (#365).</summary>
public sealed class ThreadCpuClockTests {
    [Fact]
    public void AThreadsTimeIsAskedFromAnotherAndGrowsWithItsWork() {
        ThreadCpuClock? clock = null;
        using var made = new ManualResetEventSlim();
        using var asked = new ManualResetEventSlim();
        using var worked = new ManualResetEventSlim();
        using var done = new ManualResetEventSlim();
        var thread = new Thread(() => {
            clock = ThreadCpuClock.ForCurrentThread();
            made.Set();
            asked.Wait();
            // Work until its own clock moves on: bounded by turns, not by time.
            var start = clock.Used;
            var sum = 0L;
            for (var turn = 0; turn < 100_000 && clock.Used == start; turn++) {
                for (var i = 0; i < 100_000; i++) {
                    sum += i ^ turn;
                }
            }

            GC.KeepAlive(sum);
            worked.Set();
            done.Wait();
        });
        thread.Start();
        made.Wait();
        using (clock) {
            var before = clock!.Used;
            asked.Set();
            worked.Wait();
            var after = clock.Used;
            done.Set();
            thread.Join();

            Assert.NotNull(before);
            Assert.NotNull(after);
            Assert.True(after > before, $"{before} then {after}");
        }
    }
}

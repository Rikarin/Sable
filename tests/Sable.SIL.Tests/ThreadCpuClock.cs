using System.Runtime.InteropServices;

namespace Sable.SIL.Tests;

/// <summary>
///     The processor time one thread has used, read from another: what a
///     fuzzer's hang limit measures, so that a machine busy with other work
///     (which stretches wall time, not this) does not make a hang of a slow
///     input (#365). Made on the thread to be measured; read from any.
/// </summary>
/// <remarks>
///     Linux reads <c>/proc/self/task/&lt;tid&gt;/stat</c>, macOS asks the
///     Mach kernel (<c>thread_info</c>), Windows <c>GetThreadTimes</c>.
///     Elsewhere, or where asking fails, <see cref="Used" /> is none and a
///     caller falls back to wall time.
/// </remarks>
sealed class ThreadCpuClock : IDisposable {
    readonly string? linuxStat;
    readonly uint machThread;
    readonly nint windowsThread;

    ThreadCpuClock(string? linuxStat, uint machThread, nint windowsThread) {
        this.linuxStat = linuxStat;
        this.machThread = machThread;
        this.windowsThread = windowsThread;
    }

    /// <summary>The clock of the thread this is called on.</summary>
    public static ThreadCpuClock ForCurrentThread() {
        if (OperatingSystem.IsLinux()) {
            // "/proc/thread-self" links to "<pid>/task/<tid>".
            var target = new FileInfo("/proc/thread-self").LinkTarget;
            return new ThreadCpuClock(target is null ? null : $"/proc/self/task/{Path.GetFileName(target)}/stat", 0, 0);
        }

        if (OperatingSystem.IsMacOS()) {
            return new ThreadCpuClock(null, mach_thread_self(), 0);
        }

        if (OperatingSystem.IsWindows()) {
            return new ThreadCpuClock(null, 0, OpenThread(ThreadQueryLimitedInformation, false, GetCurrentThreadId()));
        }

        return new ThreadCpuClock(null, 0, 0);
    }

    /// <summary>The processor time, user and system, the thread has used so far; none where it cannot be asked.</summary>
    public TimeSpan? Used {
        get {
            try {
                if (linuxStat is not null) {
                    // After the command's ")": state is field 3, utime 14, stime 15, in clock ticks (USER_HZ, 100).
                    var stat = File.ReadAllText(linuxStat);
                    var fields = stat[(stat.LastIndexOf(')') + 2)..].Split(' ');
                    return TimeSpan.FromMilliseconds((long.Parse(fields[11]) + long.Parse(fields[12])) * 10);
                }

                if (machThread != 0) {
                    var info = new int[ThreadBasicInfoCount];
                    var count = ThreadBasicInfoCount;
                    if (thread_info(machThread, ThreadBasicInfo, info, ref count) != 0) {
                        return null;
                    }

                    // user_time and system_time, each seconds then microseconds.
                    return TimeSpan.FromSeconds(info[0] + info[2]) + TimeSpan.FromMicroseconds(info[1] + info[3]);
                }

                if (windowsThread != 0 && GetThreadTimes(windowsThread, out _, out _, out var kernel, out var user)) {
                    return TimeSpan.FromTicks(kernel + user);
                }
            } catch (IOException) {
                // The thread has ended and its entry gone.
            } catch (FormatException) {
            }

            return null;
        }
    }

    public void Dispose() {
        if (machThread != 0) {
            _ = mach_port_deallocate(MachTaskSelf.Value, machThread);
        }

        if (windowsThread != 0) {
            _ = CloseHandle(windowsThread);
        }
    }

    const int ThreadBasicInfo = 3;
    const int ThreadBasicInfoCount = 10;
    const uint ThreadQueryLimitedInformation = 0x0800;
    const string LibSystem = "/usr/lib/libSystem.dylib";

    // mach_task_self() is a macro over this variable.
    static readonly Lazy<uint> MachTaskSelf = new(static () =>
        (uint)Marshal.ReadInt32(NativeLibrary.GetExport(NativeLibrary.Load(LibSystem), "mach_task_self_")));

    [DllImport(LibSystem)]
    static extern uint mach_thread_self();

    [DllImport(LibSystem)]
    static extern int thread_info(uint thread, int flavor, [Out] int[] info, ref int count);

    [DllImport(LibSystem)]
    static extern int mach_port_deallocate(uint task, uint name);

    [DllImport("kernel32")]
    static extern uint GetCurrentThreadId();

    [DllImport("kernel32")]
    static extern nint OpenThread(uint access, bool inherit, uint id);

    [DllImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool GetThreadTimes(nint thread, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32")]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool CloseHandle(nint handle);
}

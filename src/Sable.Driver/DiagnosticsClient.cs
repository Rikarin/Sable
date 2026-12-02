using System.Globalization;
using System.IO.Pipes;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Sable.Driver;

/// <summary>
///     The other end of a running program's diagnostics endpoint
///     (<c>runtime/diagnostics.c</c>): what <c>sable diag</c> asks. A program
///     run with <c>SABLE_DIAGNOSTICS</c> set listens on a Unix domain socket in
///     the temporary directory, or a named pipe on Windows, named for its
///     pid; each connection carries one command, a line, and its answer, read
///     to the end.
/// </summary>
public static class DiagnosticsClient {
    /// <summary>Where the program with the pid listens: a socket's path, or a pipe's name.</summary>
    public static string Endpoint(long pid) =>
        OperatingSystem.IsWindows()
            ? $"sable-diagnostics-{pid}"
            : Path.Combine(Path.GetTempPath(), $"sable-diagnostics-{pid}.sock");

    /// <summary>
    ///     The program's answer to the command: <c>counters</c>,
    ///     <c>trace-start</c>, <c>trace-stop</c> or <c>heap</c>.
    /// </summary>
    /// <exception cref="DiagnosticsUnavailableException">No program with the pid listens.</exception>
    public static string Ask(long pid, string command, int timeoutMilliseconds = 5000) {
        var request = Encoding.UTF8.GetBytes(command + "\n");
        var endpoint = Endpoint(pid);
        try {
            if (OperatingSystem.IsWindows()) {
                using var pipe = new NamedPipeClientStream(".", endpoint, PipeDirection.InOut);
                pipe.Connect(timeoutMilliseconds);
                pipe.Write(request);
                pipe.Flush();
                return ReadAll(pipe);
            }

            if (!File.Exists(endpoint)) {
                throw new DiagnosticsUnavailableException(pid, endpoint);
            }

            using var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            socket.ReceiveTimeout = timeoutMilliseconds;
            socket.SendTimeout = timeoutMilliseconds;
            socket.Connect(new UnixDomainSocketEndPoint(endpoint));
            using var stream = new NetworkStream(socket, ownsSocket: false);
            stream.Write(request);
            return ReadAll(stream);
        } catch (Exception e) when (e is TimeoutException or SocketException or IOException) {
            throw new DiagnosticsUnavailableException(pid, endpoint, e);
        }
    }

    static string ReadAll(Stream stream) {
        using var answer = new MemoryStream();
        stream.CopyTo(answer);
        return Encoding.UTF8.GetString(answer.ToArray());
    }

    /// <summary>The counters' "name value" lines, by name, in the order the program gave them.</summary>
    public static IReadOnlyList<(string Name, long Value)> ParseCounters(string answer) =>
        [
            ..answer.Split('\n', StringSplitOptions.RemoveEmptyEntries)
                .Select(static line => line.Split(' ', 2))
                .Where(static parts => parts.Length == 2 && long.TryParse(parts[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _))
                .Select(static parts => (parts[0], long.Parse(parts[1], CultureInfo.InvariantCulture))),
        ];

    /// <summary>
    ///     A trace in the Chrome trace format (what Perfetto, <c>chrome://tracing</c>
    ///     and speedscope open): the program's events, a JSON object a line, and
    ///     each sample of its counters as counter events at the time it was taken.
    /// </summary>
    public static string TraceFile(long pid, string events, IEnumerable<(double Microseconds, IReadOnlyList<(string Name, long Value)> Counters)> samples) {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer, new JsonWriterOptions { Indented = false })) {
            json.WriteStartObject();
            json.WriteString("displayTimeUnit", "ms");
            json.WriteStartArray("traceEvents");
            foreach (var line in events.Split('\n', StringSplitOptions.RemoveEmptyEntries).Where(static l => l.StartsWith('{'))) {
                using var parsed = JsonDocument.Parse(line);
                parsed.RootElement.WriteTo(json);
            }

            foreach (var (time, counters) in samples) {
                foreach (var group in counters.GroupBy(static c => c.Name.Split('.')[0])) {
                    json.WriteStartObject();
                    json.WriteString("ph", "C");
                    json.WriteString("name", group.Key);
                    json.WriteNumber("ts", time);
                    json.WriteNumber("pid", pid);
                    json.WriteStartObject("args");
                    foreach (var (name, value) in group) {
                        json.WriteNumber(name[(group.Key.Length + 1)..], value);
                    }

                    json.WriteEndObject();
                    json.WriteEndObject();
                }
            }

            json.WriteEndArray();
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}

/// <summary>The samples of a trace's answer: each named frame, and each sample's time and frames, the innermost first.</summary>
public sealed record TraceSamples(IReadOnlyDictionary<string, string> Frames, IReadOnlyList<(long Microseconds, IReadOnlyList<string> Frames)> Samples) {
    /// <summary>The "frame" and "sample" lines of a "trace-stop" answer (runtime/diagnostics.c's samples_write).</summary>
    public static TraceSamples Parse(string answer) {
        var frames = new Dictionary<string, string>(StringComparer.Ordinal);
        var samples = new List<(long, IReadOnlyList<string>)>();
        foreach (var line in answer.Split('\n', StringSplitOptions.RemoveEmptyEntries)) {
            var parts = line.Split('\t');
            if (parts is ["frame", var address, var name]) {
                frames[address] = name;
            } else if (parts.Length >= 3 && parts[0] == "sample" && long.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var time)) {
                samples.Add((time, parts[2..]));
            }
        }

        return new(frames, samples);
    }

    /// <summary>The calls a thread blocks in, waiting: a sample whose innermost frames are in one is of a thread that does nothing.</summary>
    static readonly string[] Waits = [
        "pthread_cond_wait", "pthread_cond_timedwait", "__psynch_cvwait", "epoll_wait", "kevent", "poll", "accept", "nanosleep", "__ulock_wait",
        "sem_wait", "read +", "recv", "SleepConditionVariable", "WaitForSingleObject", "WaitForMultipleObjects", "NtWait", "ZwWait",
        "NtDelayExecution", "ConnectNamedPipe", "ReadFile", "NtReadFile", "GetQueuedCompletionStatus", "NtRemoveIoCompletion",
    ];

    /// <summary>Whether a sample is of a thread waiting: one of its three innermost frames is a call that blocks.</summary>
    public bool IsWaiting((long Microseconds, IReadOnlyList<string> Frames) sample) =>
        sample.Frames.Take(3).Any(address => Frames.GetValueOrDefault(address) is { } name && Waits.Any(w => name.StartsWith(w, StringComparison.Ordinal)));

    /// <summary>
    ///     The samples as a speedscope file (https://www.speedscope.app): one
    ///     sampled profile, each sample's stack from its outermost frame, each
    ///     weighing the interval they were taken at; those of threads waiting
    ///     left out unless <paramref name="waiting" />.
    /// </summary>
    public string Speedscope(long pid, long interval, bool waiting = false) {
        var kept = Samples.Where(sample => waiting || !IsWaiting(sample)).ToList();
        var index = new Dictionary<string, int>(StringComparer.Ordinal);
        var names = new List<string>();
        int Frame(string address) {
            var name = Frames.GetValueOrDefault(address) ?? "0x" + address;
            if (!index.TryGetValue(name, out var at)) {
                at = names.Count;
                index[name] = at;
                names.Add(name);
            }

            return at;
        }

        var stacks = kept.Select(sample => sample.Frames.Reverse().Select(Frame).ToList()).ToList();
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer)) {
            json.WriteStartObject();
            json.WriteString("$schema", "https://www.speedscope.app/file-format-schema.json");
            json.WriteString("name", $"Sable program {pid}");
            json.WriteStartObject("shared");
            json.WriteStartArray("frames");
            foreach (var name in names) {
                json.WriteStartObject();
                json.WriteString("name", name);
                json.WriteEndObject();
            }

            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteStartArray("profiles");
            json.WriteStartObject();
            json.WriteString("type", "sampled");
            json.WriteString("name", $"every thread of {pid}");
            json.WriteString("unit", "microseconds");
            var start = kept.Count > 0 ? kept.Min(static s => s.Microseconds) : 0;
            var end = kept.Count > 0 ? kept.Max(static s => s.Microseconds) : 0;
            json.WriteNumber("startValue", start);
            json.WriteNumber("endValue", end);
            json.WriteStartArray("samples");
            foreach (var stack in stacks) {
                json.WriteStartArray();
                foreach (var frame in stack) {
                    json.WriteNumberValue(frame);
                }

                json.WriteEndArray();
            }

            json.WriteEndArray();
            json.WriteStartArray("weights");
            // Each sample stands for the time to the next of its thread: the interval.
            foreach (var _ in kept) {
                json.WriteNumberValue(interval);
            }

            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }
}

/// <summary>No program with the pid listens for diagnostics: none runs, or it was not run with <c>SABLE_DIAGNOSTICS</c> set.</summary>
public sealed class DiagnosticsUnavailableException(long pid, string endpoint, Exception? inner = null)
    : Exception($"no Sable program with pid {pid} listens for diagnostics at {endpoint}: run it with SABLE_DIAGNOSTICS=1", inner);

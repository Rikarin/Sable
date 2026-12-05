using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace Sable.CodeGen;

/// <summary>
///     Running a program built for a phone (docs/05 §5.2.13): iOS's on a booted
///     simulator, installed as an app with <c>xcrun simctl</c>, and Android's
///     on a device or an emulator, pushed and run with <c>adb</c>. Each gives
///     back the program's exit status and, when asked, what it wrote.
/// </summary>
/// <remarks>
///     <para>
///         An iOS program is packaged as an app (<see cref="AppBundle" />):
///         its executable and an <c>Info.plist</c>, signed ad hoc by Xcode's
///         <c>codesign</c>, which is all the simulator asks. It is installed,
///         and the executable the simulator installed is started with
///         <c>simctl spawn</c>, which waits for it and gives its status, as
///         <c>simctl launch</c> (<see cref="Launch" />) does not.
///         The app has a <c>main</c> that runs and returns: no
///         <c>UIApplication</c>, which is later work.
///     </para>
///     <para>
///         An Android program is an executable pushed to
///         <c>/data/local/tmp</c>, where the shell user may run what it puts,
///         and run by <c>adb shell</c>, whose status is the program's. An APK
///         with a JNI entry is later work (docs/05 §5.2.13 has the plan).
///     </para>
///     <para>
///         A WebAssembly module is run by wasmtime (<see cref="Wasmtime" />),
///         given this directory and the network, and with threads where
///         the target has them (<see cref="WasmtimeArguments" />).
///     </para>
///     <para>
///         A browser's module is run by Node (<see cref="Node" />), which
///         stands in for the page: the loader a page imports
///         (<c>runtime/browser/sable.mjs</c>) instantiates it, and
///         <c>run.mjs</c> calls its <c>main</c> and exits with what that
///         returns (<see cref="NodeArguments" />). It has the standard
///         streams, the clocks and random bytes, as a page does, and no
///         files; a JavaScript function it imports that no page is there
///         to give stops it when called.
///     </para>
/// </remarks>
public static class DeviceRun {
    /// <summary>What a run gave back: its status, and what it wrote when that was asked for.</summary>
    public sealed record Outcome(int ExitCode, string Stdout, string Stderr);

    /// <summary>
    ///     Runs <paramref name="executable" />, built for <paramref name="target" />,
    ///     on the simulator or device found for it, with <paramref name="arguments" />
    ///     and the variables <paramref name="environment" />. With
    ///     <paramref name="capture" /> what it writes is given back; without,
    ///     it is this process's output. Null, with why, when there is nowhere
    ///     to run it.
    /// </summary>
    public static Outcome? Run(NativeTarget target, string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment, bool capture, out string? error) {
        error = null;
        switch (target.Platform) {
            case NativePlatform.IOS when target.IsSimulator: {
                if (BootedSimulator() is not { } device) {
                    error = "running for the iOS simulator needs one booted: 'xcrun simctl boot <device>', or name it with SABLE_IOS_SIMULATOR";
                    return null;
                }

                var app = AppBundle(executable, target, out error);
                if (app is null) {
                    return null;
                }

                try {
                    return RunOnSimulator(device, app, arguments, environment, capture, out error);
                } finally {
                    Directory.Delete(app, true);
                }
            }
            case NativePlatform.IOS:
                error = "a program for an iOS device is installed by Xcode, signed with a team's certificate: build for arm64-apple-ios-simulator to run it here";
                return null;
            case NativePlatform.Android: {
                if (Adb() is not { } adb) {
                    error = "running for Android needs adb: the SDK's platform-tools (ANDROID_HOME), on the path, or named with ADB";
                    return null;
                }

                if (AndroidDevice(adb) is not { } serial) {
                    error = "running for Android needs a device or a booted emulator that adb lists: 'emulator -avd <name> -no-window', or name it with ANDROID_SERIAL";
                    return null;
                }

                if (AndroidAbis(adb, serial) is [var own, ..] abis && !abis.Contains(AndroidAbi(target))) {
                    error = $"{serial} runs {string.Join(", ", abis)}, not {AndroidAbi(target)}: build for {(own == "x86_64" ? "x86_64" : "aarch64")}-linux-android";
                    return null;
                }

                return RunOnAndroid(adb, serial, executable, arguments, environment, capture, out error);
            }
            case NativePlatform.Wasi: {
                if (Wasmtime() is not { } wasmtime) {
                    error = "running a WebAssembly module needs wasmtime: on the path, or named with WASMTIME";
                    return null;
                }

                var (exitCode, output, said) = Exec(wasmtime, [..WasmtimeArguments(target, environment), executable, ..arguments], null, capture);
                return new(exitCode, output, said);
            }
            case NativePlatform.Browser: {
                if (Node() is not { } node) {
                    error = "running a browser's module here needs Node, which stands in for the page: on the path, or named with NODE";
                    return null;
                }

                var directory = Directory.CreateTempSubdirectory("sable-browser-");
                try {
                    var runner = Path.Combine(directory.FullName, "run.mjs");
                    File.WriteAllText(runner, NativeBuild.BrowserRunner);
                    File.WriteAllText(Path.Combine(directory.FullName, NativeBuild.BrowserLoaderName), NativeBuild.BrowserLoader);
                    var (exitCode, output, said) = Exec(node, NodeArguments(runner, executable, arguments, environment), null, capture);
                    return new(exitCode, output, said);
                } finally {
                    directory.Delete(true);
                }
            }
            default:
                error = $"{target.Triple} runs on this machine, not on a device";
                return null;
        }
    }

    // =======================================================================
    // iOS
    // =======================================================================

    /// <summary>
    ///     The simulator to run on: <c>$SABLE_IOS_SIMULATOR</c> (a name or
    ///     UDID), else the first booted one <c>simctl</c> lists; null when none
    ///     is booted, or this is no Mac with Xcode.
    /// </summary>
    public static string? BootedSimulator() {
        if (Environment.GetEnvironmentVariable("SABLE_IOS_SIMULATOR") is { Length: > 0 } named) {
            return named;
        }

        if (!OperatingSystem.IsMacOS()) {
            return null;
        }

        try {
            var (exitCode, output, _) = Exec("xcrun", ["simctl", "list", "devices", "booted", "--json"], null, capture: true);
            if (exitCode != 0) {
                return null;
            }

            using var json = JsonDocument.Parse(output);
            foreach (var runtime in json.RootElement.GetProperty("devices").EnumerateObject()) {
                if (!runtime.Name.Contains("iOS", StringComparison.Ordinal)) {
                    continue;
                }

                foreach (var device in runtime.Value.EnumerateArray()) {
                    if (device.TryGetProperty("state", out var state) && state.GetString() == "Booted") {
                        return device.GetProperty("udid").GetString();
                    }
                }
            }
        } catch (Exception e) when (e is System.ComponentModel.Win32Exception or JsonException or KeyNotFoundException or InvalidOperationException) {
            // No Xcode, or simctl said something else: none.
        }

        return null;
    }

    /// <summary>The bundle identifier an executable's app is given: <c>dev.sable.</c> and its name, as an identifier may be written.</summary>
    public static string BundleIdentifier(string executable) {
        var name = new string([..Path.GetFileNameWithoutExtension(executable).Select(static c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.' ? c : '-')]);
        return "dev.sable." + (name.Trim('-', '.') is { Length: > 0 } trimmed ? trimmed : "program");
    }

    /// <summary>
    ///     An iOS app of <paramref name="executable" />, beside it:
    ///     <c>&lt;name&gt;.app/</c> with the executable and an <c>Info.plist</c>
    ///     that names it, its identifier (<see cref="BundleIdentifier" />), the
    ///     oldest iOS it is for and, for the simulator, that platform; signed
    ///     ad hoc with <c>codesign -s -</c>. Null, with why, when it cannot be made.
    /// </summary>
    public static string? AppBundle(string executable, NativeTarget target, out string? error) {
        error = null;
        var name = Path.GetFileNameWithoutExtension(executable);
        var app = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(executable))!, name + ".app");
        if (Directory.Exists(app)) {
            Directory.Delete(app, true);
        }

        Directory.CreateDirectory(app);
        File.Copy(executable, Path.Combine(app, name), overwrite: true);
        File.WriteAllText(Path.Combine(app, "Info.plist"), InfoPlist(name, BundleIdentifier(executable), target));
        try {
            var (exitCode, output, said) = Exec("codesign", ["--force", "--sign", "-", "--timestamp=none", app], null, capture: true);
            if (exitCode != 0) {
                error = $"codesign could not sign {app} ad hoc:\n{output}{said}";
                Directory.Delete(app, true);
                return null;
            }
        } catch (System.ComponentModel.Win32Exception) {
            error = "signing an iOS app needs Xcode's codesign";
            Directory.Delete(app, true);
            return null;
        }

        return app;
    }

    /// <summary>The app's <c>Info.plist</c>: what iOS reads of an app before it starts it.</summary>
    public static string InfoPlist(string name, string identifier, NativeTarget target) {
        var minimum = target.MinimumOs is { } version ? $"{version.Major}.{version.Minor}" : "17.0";
        var platform = target.IsSimulator ? "iPhoneSimulator" : "iPhoneOS";
        return $"""
            <?xml version="1.0" encoding="UTF-8"?>
            <!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
            <plist version="1.0">
            <dict>
            	<key>CFBundleExecutable</key>
            	<string>{Escape(name)}</string>
            	<key>CFBundleIdentifier</key>
            	<string>{Escape(identifier)}</string>
            	<key>CFBundleName</key>
            	<string>{Escape(name)}</string>
            	<key>CFBundlePackageType</key>
            	<string>APPL</string>
            	<key>CFBundleShortVersionString</key>
            	<string>1.0</string>
            	<key>CFBundleVersion</key>
            	<string>1</string>
            	<key>CFBundleSupportedPlatforms</key>
            	<array>
            		<string>{platform}</string>
            	</array>
            	<key>MinimumOSVersion</key>
            	<string>{minimum}</string>
            	<key>LSRequiresIPhoneOS</key>
            	<true/>
            	<key>UIDeviceFamily</key>
            	<array>
            		<integer>1</integer>
            		<integer>2</integer>
            	</array>
            </dict>
            </plist>

            """;
    }

    static string Escape(string text) => text.Replace("&", "&amp;").Replace("<", "&lt;").Replace(">", "&gt;");

    /// <summary>
    ///     Installs <paramref name="app" /> on the simulator and runs the
    ///     executable it installed, waiting for it: its status is the
    ///     program's. The variables reach it as <c>SIMCTL_CHILD_</c> ones,
    ///     the way simctl passes a variable on.
    /// </summary>
    static Outcome? RunOnSimulator(string device, string app, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment, bool capture, out string? error) {
        error = null;
        var installed = Install(device, app, out error);
        if (installed is null) {
            return null;
        }

        var executable = Path.Combine(installed, Path.GetFileNameWithoutExtension(app));
        var variables = environment?.ToDictionary(static p => "SIMCTL_CHILD_" + p.Key, static p => p.Value);
        var (exitCode, output, said) = Exec("xcrun", ["simctl", "spawn", device, executable, ..arguments], variables, capture);
        return new(exitCode, output, said);
    }

    /// <summary>Installs <paramref name="app" /> on the simulator <paramref name="device" />: where it went; null, with why, when it could not.</summary>
    public static string? Install(string device, string app, out string? error) {
        error = null;
        var identifier = BundleIdentifier(app);
        var (exitCode, output, said) = Exec("xcrun", ["simctl", "install", device, app], null, capture: true);
        if (exitCode != 0) {
            error = $"simctl could not install {app} on {device}:\n{output}{said}";
            return null;
        }

        (exitCode, output, said) = Exec("xcrun", ["simctl", "get_app_container", device, identifier, "app"], null, capture: true);
        if (exitCode != 0 || output.Trim() is not { Length: > 0 } container) {
            error = $"simctl installed {identifier} but cannot say where:\n{output}{said}";
            return null;
        }

        return container;
    }

    /// <summary>
    ///     Starts the installed app <paramref name="identifier" /> as iOS starts
    ///     an app, with <c>simctl launch</c>, and waits for it to end: what it
    ///     wrote, its output then its errors. (simctl says nothing of its status.)
    /// </summary>
    /// <remarks>
    ///     The app's output and errors go to files in its own data container,
    ///     the one place outside the bundle it may write; <c>--stdout</c> and
    ///     <c>--stderr</c> set them as the process is spawned, so nothing it
    ///     writes is lost. <c>--console</c> attached to the app after it had
    ///     started, and lost the output of one that ended at once. The app has
    ///     ended when the simulator's <c>launchctl</c> no longer lists the pid
    ///     the launch gave; that is asked a bounded number of times, and an
    ///     app still running after <see cref="LaunchWait" /> is terminated.
    /// </remarks>
    public static string Launch(string device, string identifier, IReadOnlyList<string> arguments) {
        var (exitCode, output, said) = Exec("xcrun", ["simctl", "get_app_container", device, identifier, "data"], null, capture: true);
        if (exitCode != 0 || output.Trim() is not { Length: > 0 } container) {
            return $"simctl cannot say where {identifier}'s data is:\n{output}{said}";
        }

        var directory = Path.Combine(container, "tmp");
        Directory.CreateDirectory(directory);
        var name = $"sable-launch-{Guid.NewGuid():N}";
        var stdout = Path.Combine(directory, name + ".out");
        var stderr = Path.Combine(directory, name + ".err");
        try {
            (exitCode, output, said) = Exec("xcrun", ["simctl", "launch", "--terminate-running-process", $"--stdout={stdout}", $"--stderr={stderr}", device, identifier, ..arguments], null, capture: true);
            // 'dev.sable.app: 1234'
            if (exitCode != 0 || output.Trim() is not { } line || !int.TryParse(line[(line.LastIndexOf(':') + 1)..], out var pid)) {
                return $"simctl could not launch {identifier}:\n{output}{said}";
            }

            var ended = false;
            for (var asked = 0; asked < LaunchWait.TotalMilliseconds / 100 && !(ended = !IsRunning(device, pid)); asked++) {
                Thread.Sleep(100);
            }

            if (!ended) {
                Exec("xcrun", ["simctl", "terminate", device, identifier], null, capture: true);
            }

            var wrote = (File.Exists(stdout) ? File.ReadAllText(stdout, Encoding.UTF8) : "") + (File.Exists(stderr) ? File.ReadAllText(stderr, Encoding.UTF8) : "");
            return ended ? wrote : wrote + $"\n{identifier} was still running after {LaunchWait.TotalSeconds} seconds, and was terminated\n";
        } finally {
            File.Delete(stdout);
            File.Delete(stderr);
        }
    }

    /// <summary>How long <see cref="Launch" /> waits for an app to end.</summary>
    static readonly TimeSpan LaunchWait = TimeSpan.FromMinutes(2);

    /// <summary>Whether the simulator's <c>launchctl list</c>, whose first column is a job's pid, lists <paramref name="pid" />.</summary>
    static bool IsRunning(string device, int pid) {
        var (exitCode, output, _) = Exec("xcrun", ["simctl", "spawn", device, "launchctl", "list"], null, capture: true);
        var text = pid.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return exitCode != 0 || output.Split('\n').Any(line => line.Split('\t')[0] == text);
    }

    // =======================================================================
    // WASI
    // =======================================================================

    /// <summary>wasmtime, as <c>$WASMTIME</c> names it or found on the path; null when there is none.</summary>
    public static string? Wasmtime() {
        if (Environment.GetEnvironmentVariable("WASMTIME") is { Length: > 0 } named) {
            return named;
        }

        var name = OperatingSystem.IsWindows() ? "wasmtime.exe" : "wasmtime";
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, name))
            .FirstOrDefault(File.Exists);
    }

    /// <summary>
    ///     What <c>wasmtime run</c> is told before the module: this directory,
    ///     where a test finds its data by relative paths; the network, which a
    ///     module has none of unless given (wasi:sockets, for
    ///     <c>wasm32-wasip2</c>), and names to look up; threads on a shared
    ///     memory where the target has them, which wasmtime makes only when
    ///     asked; and the variables <paramref name="environment" />.
    /// </summary>
    public static IReadOnlyList<string> WasmtimeArguments(NativeTarget target, IReadOnlyDictionary<string, string>? environment) => [
        "run", "--dir=.",
        "-S", "inherit-network=y,allow-ip-name-lookup=y",
        ..target.HasThreads ? new[] { "-W", "threads=y,shared-memory=y", "-S", "threads=y" } : [],
        ..(environment ?? new Dictionary<string, string>()).SelectMany(static p => new[] { "--env", $"{p.Key}={p.Value}" }),
    ];

    // =======================================================================
    // The browser
    // =======================================================================

    /// <summary>Node, as <c>$NODE</c> names it or found on the path; null when there is none.</summary>
    public static string? Node() {
        if (Environment.GetEnvironmentVariable("NODE") is { Length: > 0 } named) {
            return named;
        }

        var name = OperatingSystem.IsWindows() ? "node.exe" : "node";
        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, name))
            .FirstOrDefault(File.Exists);
    }

    /// <summary>
    ///     What Node is told: the runner, each variable the module is given
    ///     (<c>--env NAME=value</c>, as wasmtime is), the module, and the
    ///     program's arguments after it.
    /// </summary>
    public static IReadOnlyList<string> NodeArguments(string runner, string module, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment) => [
        runner,
        ..(environment ?? new Dictionary<string, string>()).SelectMany(static p => new[] { "--env", $"{p.Key}={p.Value}" }),
        module, ..arguments,
    ];

    // =======================================================================
    // Android
    // =======================================================================

    /// <summary>adb: <c>$ADB</c>, the SDK's platform-tools, or on the path; null when there is none.</summary>
    public static string? Adb() {
        if (Environment.GetEnvironmentVariable("ADB") is { Length: > 0 } named) {
            return named;
        }

        var name = OperatingSystem.IsWindows() ? "adb.exe" : "adb";
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string?[] sdks = [
            Environment.GetEnvironmentVariable("ANDROID_HOME"), Environment.GetEnvironmentVariable("ANDROID_SDK_ROOT"),
            Path.Combine(home, "Library", "Android", "sdk"), Path.Combine(home, "Android", "Sdk"),
        ];
        foreach (var sdk in sdks) {
            if (sdk is { Length: > 0 } && Path.Combine(sdk, "platform-tools", name) is var path && File.Exists(path)) {
                return path;
            }
        }

        return (Environment.GetEnvironmentVariable("PATH") ?? "")
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, name))
            .FirstOrDefault(File.Exists);
    }

    /// <summary>
    ///     The device to run on: <c>$ANDROID_SERIAL</c>, else the first that
    ///     <c>adb devices</c> lists as ready, an emulator or a phone; null for none.
    /// </summary>
    public static string? AndroidDevice(string adb) {
        if (Environment.GetEnvironmentVariable("ANDROID_SERIAL") is { Length: > 0 } named) {
            return named;
        }

        try {
            var (exitCode, output, _) = Exec(adb, ["devices"], null, capture: true);
            if (exitCode != 0) {
                return null;
            }

            return output.Split('\n').Skip(1).Select(static line => line.Trim().Split('\t'))
                .FirstOrDefault(static parts => parts.Length == 2 && parts[1] == "device")?[0];
        } catch (System.ComponentModel.Win32Exception) {
            return null;
        }
    }

    /// <summary>
    ///     The Android ABI a target's code is, as an APK's <c>lib/</c> and a
    ///     device's <c>ro.product.cpu.abilist</c> name it: <c>arm64-v8a</c>,
    ///     or <c>x86_64</c> (the emulator's on an x86-64 host).
    /// </summary>
    public static string AndroidAbi(NativeTarget target) => target.Arch == "x86_64" ? "x86_64" : "arm64-v8a";

    /// <summary>The ABIs a device runs, its own first (<c>ro.product.cpu.abilist</c>); empty when adb cannot say.</summary>
    public static string[] AndroidAbis(string adb, string serial) {
        try {
            var (exitCode, output, _) = Exec(adb, ["-s", serial, "shell", "getprop", "ro.product.cpu.abilist"], null, capture: true);
            return exitCode == 0 ? output.Trim().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) : [];
        } catch (System.ComponentModel.Win32Exception) {
            return [];
        }
    }

    /// <summary>
    ///     Pushes the executable to <c>/data/local/tmp</c>, runs it there with
    ///     <c>adb shell</c> — whose status is the program's, and which keeps
    ///     its output and errors apart — and removes it.
    /// </summary>
    static Outcome? RunOnAndroid(string adb, string serial, string executable, IReadOnlyList<string> arguments, IReadOnlyDictionary<string, string>? environment, bool capture, out string? error) {
        error = null;
        var remote = $"/data/local/tmp/sable-{Guid.NewGuid():N}";
        var (exitCode, output, said) = Exec(adb, ["-s", serial, "push", executable, remote], null, capture: true);
        if (exitCode != 0) {
            error = $"adb could not push {executable} to {serial}:\n{output}{said}";
            return null;
        }

        try {
            var command = new StringBuilder($"cd /data/local/tmp && chmod 700 {remote} && ");
            foreach (var (name, value) in environment ?? new Dictionary<string, string>()) {
                command.Append(name).Append('=').Append(ShellQuote(value)).Append(' ');
            }

            command.Append(remote);
            foreach (var argument in arguments) {
                command.Append(' ').Append(ShellQuote(argument));
            }

            (exitCode, output, said) = Exec(adb, ["-s", serial, "shell", command.ToString()], null, capture);
            return new(exitCode, output, said);
        } finally {
            Exec(adb, ["-s", serial, "shell", "rm", "-f", remote], null, capture: true);
        }
    }

    /// <summary>A word for Android's shell, <c>mksh</c>: in single quotes, a quote in it closed, escaped and opened again.</summary>
    public static string ShellQuote(string text) => "'" + text.Replace("'", "'\\''") + "'";

    static (int ExitCode, string Stdout, string Stderr) Exec(string program, IEnumerable<string> arguments, IReadOnlyDictionary<string, string>? environment, bool capture) {
        var start = new ProcessStartInfo(program) {
            RedirectStandardOutput = capture,
            RedirectStandardError = capture,
        };
        if (capture) {
            start.StandardOutputEncoding = Encoding.UTF8;
            start.StandardErrorEncoding = Encoding.UTF8;
        }

        foreach (var argument in arguments) {
            start.ArgumentList.Add(argument);
        }

        foreach (var (name, value) in environment ?? new Dictionary<string, string>()) {
            start.Environment[name] = value;
        }

        using var process = Process.Start(start) ?? throw new InvalidOperationException($"could not start {program}");
        if (!capture) {
            process.WaitForExit();
            return (process.ExitCode, "", "");
        }

        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEnd();
        process.WaitForExit();
        return (process.ExitCode, stdout.Result, stderr);
    }
}

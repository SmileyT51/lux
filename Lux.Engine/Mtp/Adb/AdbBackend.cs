using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace Lux.Engine.Mtp.Adb;

/// <summary>Camera backend over adb (Android Debug Bridge), for an L16 with USB debugging turned on. It needs the <c>adb</c> program
/// (Android platform tools). It works where PTP/MTP does not, such as macOS, and it also reaches the camera's trash folder. Read-only like
/// the other backends: it only runs <c>devices</c>, <c>stat</c>, <c>cat</c>, <c>dd</c>, <c>getprop</c> and <c>dumpsys battery</c>.</summary>
public sealed class AdbBackend : IMtpBackend
{
    /// <summary>The port prefix of an adb camera ("adb:LFCLHMB811700040").</summary>
    public const string PortPrefix = "adb:";

    public string Name => "adb";

    public bool IsAvailable => Adb.Path is not null;

    public IReadOnlyList<IMtpDevice> Detect()
    {
        var devices = new List<IMtpDevice>();
        foreach (var c in Autodetect())
        {
            try { devices.Add(Open(c)); break; }
            catch (MtpException) { }
        }
        return devices;
    }

    public IReadOnlyList<MtpCandidate> Autodetect()
    {
        if (Adb.Path is null) return Array.Empty<MtpCandidate>();
        var (code, text) = Adb.RunText(null, 10_000, "devices", "-l");
        return code == 0 ? ParseDevices(text) : Array.Empty<MtpCandidate>();
    }

    public IMtpDevice Open(MtpCandidate candidate)
    {
        if (!candidate.Port.StartsWith(PortPrefix, StringComparison.Ordinal))
            throw new MtpException(MtpErrorKind.NotFound, 0, "The camera is no longer connected.");
        string serial = candidate.Port[PortPrefix.Length..];
        var (code, text) = Adb.RunText(null, 10_000, "devices", "-l");
        var line = code == 0 ? ParseDeviceLines(text).FirstOrDefault(d => d.Serial == serial) : default;
        if (line.Serial is null) throw new MtpException(MtpErrorKind.NotFound, 0, "The camera is no longer connected.");
        if (line.State == "unauthorized")
            throw new MtpException(MtpErrorKind.Busy, 0, "Allow USB debugging on the camera: tap \"Allow\" on its screen.");
        if (line.State != "device") throw new MtpException(MtpErrorKind.Failed, 0, $"The camera is {line.State} over adb.");
        return new AdbDevice(serial, candidate.Model, candidate.Port);
    }

    /// <summary>The cameras in the output of <c>adb devices -l</c>, ready or waiting for the "Allow USB debugging" answer.</summary>
    internal static IReadOnlyList<MtpCandidate> ParseDevices(string text) =>
        ParseDeviceLines(text).Where(d => d.State is "device" or "unauthorized")
                              .Select(d => new MtpCandidate(d.Model is { Length: > 0 } m ? m.Replace('_', ' ') : "Android device", PortPrefix + d.Serial))
                              .ToList();

    internal static IEnumerable<(string Serial, string State, string? Model)> ParseDeviceLines(string text)
    {
        foreach (var raw in text.Split('\n'))
        {
            var parts = raw.Trim().Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || raw.StartsWith("List of devices", StringComparison.Ordinal) || raw.StartsWith('*')) continue;
            string? model = parts.Skip(2).FirstOrDefault(p => p.StartsWith("model:", StringComparison.Ordinal))?["model:".Length..];
            yield return (parts[0], parts[1], model);
        }
    }
}

/// <summary>Finds and runs the adb program.</summary>
internal static class Adb
{
    static readonly Lazy<string?> _path = new(Find);

    /// <summary>The adb program: $LUX_ADB, the copy next to the app, then PATH, then the usual install places (Homebrew, Android Studio). Null when none is there.</summary>
    public static string? Path => _path.Value;

    static string? Find()
    {
        string exe = OperatingSystem.IsWindows() ? "adb.exe" : "adb";
        if (Environment.GetEnvironmentVariable("LUX_ADB") is { Length: > 0 } env && File.Exists(env)) return env;
        // the adb that ships inside the app (macOS bundle: next to lux-app)
        string own = System.IO.Path.Combine(AppContext.BaseDirectory, exe);
        if (File.Exists(own)) return own;
        var dirs = (Environment.GetEnvironmentVariable("PATH") ?? "").Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries).ToList();
        // an app started from the Finder or the Dock has a short PATH without Homebrew
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        dirs.AddRange(new[]
        {
            "/opt/homebrew/bin", "/usr/local/bin",
            System.IO.Path.Combine(home, "Library/Android/sdk/platform-tools"),
            System.IO.Path.Combine(home, "Android/Sdk/platform-tools"),
            System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Android", "Sdk", "platform-tools"),
        });
        foreach (var d in dirs)
        {
            string p = System.IO.Path.Combine(d, exe);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public static ProcessStartInfo Start(string? serial, params string[] args)
    {
        var psi = new ProcessStartInfo(Path ?? throw new MtpException(MtpErrorKind.Failed, 0, "adb is not installed."))
        {
            RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false, CreateNoWindow = true,
        };
        if (serial is not null) { psi.ArgumentList.Add("-s"); psi.ArgumentList.Add(serial); }
        foreach (var a in args) psi.ArgumentList.Add(a);
        return psi;
    }

    /// <summary>Runs adb and returns its exit code and its output as text (stdout, then stderr).</summary>
    public static (int Code, string Text) RunText(string? serial, int timeoutMs, params string[] args)
    {
        var (code, bytes, err) = RunBytes(serial, timeoutMs, args);
        return (code, Encoding.UTF8.GetString(bytes) + err);
    }

    public static (int Code, byte[] Out, string Err) RunBytes(string? serial, int timeoutMs, params string[] args)
    {
        using var p = Process.Start(Start(serial, args)) ?? throw new MtpException(MtpErrorKind.Failed, 0, "adb could not start.");
        var errTask = p.StandardError.ReadToEndAsync();
        using var ms = new MemoryStream();
        var copy = p.StandardOutput.BaseStream.CopyToAsync(ms);
        if (!p.WaitForExit(timeoutMs) || !copy.Wait(timeoutMs))
        {
            try { p.Kill(true); } catch (InvalidOperationException) { }
            throw new MtpException(MtpErrorKind.Disconnected, 0, "The camera stopped answering over adb.");
        }
        return (p.ExitCode, ms.ToArray(), errTask.Result);
    }

    /// <summary>A path quoted for the camera's shell.</summary>
    public static string Quote(string path) => "'" + path.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    public static MtpException Failure(string what, int code, string text)
    {
        if (text.Contains("no devices", StringComparison.OrdinalIgnoreCase) || text.Contains("not found", StringComparison.OrdinalIgnoreCase) && text.Contains("device", StringComparison.OrdinalIgnoreCase))
            return new MtpException(MtpErrorKind.Disconnected, code, "The camera is no longer connected.");
        if (text.Contains("No such file", StringComparison.OrdinalIgnoreCase))
            return new MtpException(MtpErrorKind.NotFound, code, $"{what}: the file is not on the camera.");
        return new MtpException(MtpErrorKind.Failed, code, $"{what}: {text.Trim()}");
    }

    public static string Num(long n) => n.ToString(CultureInfo.InvariantCulture);
}

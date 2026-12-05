using System.Diagnostics;
using System.Globalization;

namespace Lux.Engine.Mtp.Adb;

/// <summary>An L16 over adb. Its folders are shown under "/" as the camera's shared storage (<c>/sdcard</c>) shows them, limited to the
/// folders that hold captures: <c>DCIM</c> and the camera's trash (<c>Trash</c>). Each folder is listed with one <c>stat</c> call, which also
/// gives every file's size and time, so <see cref="GetItem"/> needs no further call for a listed file.</summary>
public sealed class AdbDevice : IMtpDevice
{
    /// <summary>The camera's shared storage, where the camera app keeps DCIM/Camera and Trash.</summary>
    internal const string StorageRoot = "/sdcard";
    /// <summary>The top folders shown; nothing else on the storage holds captures.</summary>
    internal static readonly string[] TopFolders = { "DCIM", "Trash" };

    readonly string _serial;
    readonly Dictionary<string, MtpItem> _known = new(StringComparer.Ordinal);
    MtpDeviceInfo? _info;

    internal AdbDevice(string serial, string name, string port) { _serial = serial; Name = name; Port = port; }

    public string Name { get; }
    public string Port { get; }
    public IReadOnlyList<MtpStorage> Storages { get; } = new[] { new MtpStorage("/", "Internal shared storage") };

    public MtpDeviceInfo Info => _info ??= ReadInfo();

    MtpDeviceInfo ReadInfo()
    {
        var (code, text) = Adb.RunText(_serial, 15_000, "shell",
            "getprop ro.product.manufacturer; getprop ro.product.model; getprop ro.serialno; getprop ro.build.display.id; dumpsys battery | grep level");
        if (code != 0) return new MtpDeviceInfo("", Name, _serial, "", null);
        return ParseInfo(text, Name, _serial);
    }

    internal static MtpDeviceInfo ParseInfo(string text, string fallbackModel, string fallbackSerial)
    {
        var lines = text.Replace("\r", "", StringComparison.Ordinal).Split('\n');
        string L(int i) => i < lines.Length ? lines[i].Trim() : "";
        int? battery = null;
        foreach (var l in lines.Skip(4))
            if (l.Trim().StartsWith("level:", StringComparison.Ordinal) && int.TryParse(l.Trim()[6..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int b))
                battery = b;
        return new MtpDeviceInfo(L(0), L(1).Length > 0 ? L(1) : fallbackModel, L(2).Length > 0 ? L(2) : fallbackSerial, L(3), battery);
    }

    static string Real(string folder) => StorageRoot + "/" + folder.Trim('/');

    /// <summary>The folders and files of one folder, from one <c>stat</c> call.</summary>
    (List<string> Folders, List<MtpItem> Files) List(string folder)
    {
        string dir = folder.Trim('/').Length == 0 ? StorageRoot : Real(folder);
        // exit 3: the folder is not there; an empty folder gives no lines (the unexpanded '*' only writes to stderr)
        var (code, text) = Adb.RunText(_serial, 60_000, "shell",
            $"cd {Adb.Quote(dir)} 2>/dev/null || exit 3; stat -c '%F|%s|%Y|%n' * 2>/dev/null; exit 0");
        if (code == 3) throw new MtpException(MtpErrorKind.NotFound, code, $"The folder {folder} is not on the camera.");
        if (code != 0) throw Adb.Failure("Listing " + folder, code, text);
        var (folders, files) = ParseStat(text, folder);
        if (folder.Trim('/').Length == 0)
        {
            folders = folders.Where(f => TopFolders.Contains(f, StringComparer.Ordinal)).ToList();
            files.Clear();
        }
        foreach (var f in files) _known[f.FullPath] = f;
        return (folders, files);
    }

    /// <summary>Lines of <c>stat -c '%F|%s|%Y|%n'</c>: type, size, modification time (Unix seconds), name.</summary>
    internal static (List<string> Folders, List<MtpItem> Files) ParseStat(string text, string folder)
    {
        var folders = new List<string>();
        var files = new List<MtpItem>();
        string f = "/" + folder.Trim('/');
        foreach (var raw in text.Split('\n'))
        {
            var parts = raw.TrimEnd('\r').Split('|', 4);
            if (parts.Length < 4 || parts[3].Length == 0) continue;
            string name = parts[3].Contains('/') ? parts[3][(parts[3].LastIndexOf('/') + 1)..] : parts[3];
            if (parts[0] == "directory") { folders.Add(name); continue; }
            if (!parts[0].StartsWith("regular", StringComparison.Ordinal)) continue;
            long.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long size);
            DateTimeOffset? modified = long.TryParse(parts[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out long t) ? DateTimeOffset.FromUnixTimeSeconds(t) : null;
            files.Add(new MtpItem(f, name, size, modified));
        }
        return (folders, files);
    }

    public IReadOnlyList<string> ListFolders(string folder) => List(folder).Folders;

    public IReadOnlyList<string> ListFiles(string folder) => List(folder).Files.Select(i => i.Name).ToList();

    public MtpItem GetItem(string folder, string name)
    {
        string key = "/" + folder.Trim('/') + "/" + name;
        if (folder.Trim('/').Length == 0) key = "/" + name;
        if (_known.TryGetValue(key, out var hit)) return hit;
        var (code, text) = Adb.RunText(_serial, 15_000, "shell", $"stat -c '%F|%s|%Y|%n' {Adb.Quote(Real(folder) + "/" + name)}");
        if (code != 0) throw Adb.Failure("Reading " + name, code, text);
        var item = ParseStat(text, folder).Files.FirstOrDefault() ?? throw new MtpException(MtpErrorKind.NotFound, 0, $"{name} is not on the camera.");
        _known[item.FullPath] = item;
        return item;
    }

    public IEnumerable<MtpItem> EnumerateFiles() => EnumerateFiles((_, _) => true);

    public IEnumerable<MtpItem> EnumerateFiles(Func<string, string, bool> wanted)
    {
        var stack = new Stack<string>();
        stack.Push("/");
        while (stack.Count > 0)
        {
            string folder = stack.Pop();
            var (folders, files) = List(folder);
            foreach (var f in files.Where(f => wanted(f.Folder, f.Name))) yield return f;
            foreach (var s in folders) stack.Push(folder.TrimEnd('/') + "/" + s);
        }
    }

    public void Read(MtpItem item, Stream destination, IProgress<long>? progress = null, CancellationToken cancel = default)
    {
        using var p = Process.Start(Adb.Start(_serial, "exec-out", "cat " + Adb.Quote(Real(item.Folder) + "/" + item.Name) + " 2>/dev/null"))
                      ?? throw new MtpException(MtpErrorKind.Failed, 0, "adb could not start.");
        var err = p.StandardError.ReadToEndAsync(CancellationToken.None);
        long got = 0;
        var buf = new byte[1 << 20];
        try
        {
            var src = p.StandardOutput.BaseStream;
            int n;
            while ((n = src.Read(buf, 0, buf.Length)) > 0)
            {
                cancel.ThrowIfCancellationRequested();
                destination.Write(buf, 0, n);
                got += n;
                progress?.Report(got);
            }
            p.WaitForExit();
        }
        catch (OperationCanceledException)
        {
            try { p.Kill(true); } catch (InvalidOperationException) { }
            throw;
        }
        if (p.ExitCode != 0) throw Adb.Failure("Reading " + item.Name, p.ExitCode, err.Result);
        // a cable pulled mid-way ends the stream early; the caller learns it here (exec-out has no separate error channel)
        if (item.Size > 0 && got != item.Size) throw new IOException($"{item.Name}: {got} of {item.Size} bytes arrived.");
    }

    const int Block = 64 * 1024;

    public byte[] ReadRange(MtpItem item, long offset, int count)
    {
        if (count <= 0) return Array.Empty<byte>();
        long first = offset / Block;
        long blocks = (offset % Block + count + Block - 1) / Block;
        var (code, bytes, err) = Adb.RunBytes(_serial, 60_000, "exec-out",
            $"dd if={Adb.Quote(Real(item.Folder) + "/" + item.Name)} bs={Block} skip={Adb.Num(first)} count={Adb.Num(blocks)} 2>/dev/null");
        if (code != 0) throw Adb.Failure("Reading " + item.Name, code, err);
        int start = (int)(offset - first * Block);
        if (start >= bytes.Length) return Array.Empty<byte>();
        return bytes.AsSpan(start, Math.Min(count, bytes.Length - start)).ToArray();
    }

    public void Download(MtpItem item, string destPath, IProgress<long>? progress = null) =>
        ((IMtpDevice)this).Download(item, destPath, progress, CancellationToken.None);

    public void Dispose() { }
}

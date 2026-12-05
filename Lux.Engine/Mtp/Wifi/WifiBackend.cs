using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Lux.Engine.Mtp.Wifi;

/// <summary>Camera backend over Wi-Fi, for an L16 that runs the L16 Studio camera app with "Wi-Fi transfer" on. The app serves
/// <c>GET /api/shots</c> (a JSON list), <c>/raw/NAME.lri</c> and <c>/preview/NAME.jpg</c> (both with Range) on port 8016 and announces
/// itself as <c>_l16studio._tcp</c> over mDNS. A camera is found by that announcement, or at the address in <c>LUX_L16_WIFI</c>
/// ("192.168.1.20" or "192.168.1.20:8016"). Read-only: it only sends GET requests.</summary>
public sealed class WifiBackend : IMtpBackend
{
    public const string PortPrefix = "wifi:";
    internal const int DefaultPort = 8016;
    internal static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    readonly object _gate = new();
    IReadOnlyList<MtpCandidate> _found = Array.Empty<MtpCandidate>();
    DateTime _lastSearch = DateTime.MinValue;
    bool _searching;

    public string Name => "Wi-Fi";

    public bool IsAvailable => true;

    public IReadOnlyList<IMtpDevice> Detect()
    {
        foreach (var c in Autodetect())
        {
            try { return new[] { Open(c) }; }
            catch (MtpException) { }
        }
        return Array.Empty<IMtpDevice>();
    }

    /// <summary>The cameras found by the last search. A search runs in the background at most every 5 s, so this stays as cheap as the
    /// camera page's polling expects; a camera appears one poll after it starts announcing itself.</summary>
    public IReadOnlyList<MtpCandidate> Autodetect()
    {
        if (Environment.GetEnvironmentVariable("LUX_L16_WIFI") is { Length: > 0 } fixedAddress)
            return new[] { new MtpCandidate("Light L16 (Wi-Fi)", PortPrefix + WithPort(fixedAddress)) };
        lock (_gate)
        {
            if (!_searching && DateTime.UtcNow - _lastSearch > TimeSpan.FromSeconds(5))
            {
                _searching = true;
                _ = Task.Run(() =>
                {
                    IReadOnlyList<string> hosts;
                    try { hosts = Mdns.Find("_l16studio._tcp.local", TimeSpan.FromSeconds(1.5)); }
                    catch (SocketException) { hosts = Array.Empty<string>(); }
                    // shortcut: some networks drop the camera's mDNS replies; then ask every address of the local /24 networks, at most once a
                    // minute. A camera found that way is kept until it stops answering.
                    if (hosts.Count == 0 && _lastHost is { } last && Answers(last)) hosts = new[] { last };
                    if (hosts.Count == 0 && DateTime.UtcNow - _lastScan > TimeSpan.FromMinutes(1))
                    {
                        _lastScan = DateTime.UtcNow;
                        hosts = Scan();
                    }
                    _lastHost = hosts.FirstOrDefault() ?? _lastHost;
                    var found = hosts.Select(e => new MtpCandidate("Light L16 (Wi-Fi)", PortPrefix + e)).ToList();
                    lock (_gate) { _found = found; _lastSearch = DateTime.UtcNow; _searching = false; }
                });
            }
            return _found;
        }
    }

    public IMtpDevice Open(MtpCandidate candidate)
    {
        if (!candidate.Port.StartsWith(PortPrefix, StringComparison.Ordinal))
            throw new MtpException(MtpErrorKind.NotFound, 0, "The camera is no longer connected.");
        var dev = new WifiDevice(candidate.Port[PortPrefix.Length..], candidate.Model, candidate.Port);
        dev.Refresh();   // the first listing also proves the camera answers
        return dev;
    }

    string? _lastHost;
    DateTime _lastScan = DateTime.MinValue;

    /// <summary>True when the L16 Studio camera app answers at "address:port".</summary>
    static bool Answers(string host)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            using var resp = Http.GetAsync($"http://{host}/api/shots", HttpCompletionOption.ResponseHeadersRead, cts.Token).GetAwaiter().GetResult();
            return resp.IsSuccessStatusCode;
        }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { return false; }
    }

    /// <summary>The addresses of the local IPv4 networks (each limited to its /24) where port 8016 accepts a connection and the camera app
    /// answers. About one second for a /24.</summary>
    static IReadOnlyList<string> Scan()
    {
        var targets = new HashSet<string>();
        foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != System.Net.NetworkInformation.OperationalStatus.Up ||
                nic.NetworkInterfaceType == System.Net.NetworkInformation.NetworkInterfaceType.Loopback) continue;
            foreach (var u in nic.GetIPProperties().UnicastAddresses)
            {
                if (u.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                var b = u.Address.GetAddressBytes();
                if (b[0] == 169 && b[1] == 254) continue;   // link-local: no camera there
                for (int h = 1; h < 255; h++) if (h != b[3]) targets.Add($"{b[0]}.{b[1]}.{b[2]}.{h}");
            }
        }
        var open = new System.Collections.Concurrent.ConcurrentBag<string>();
        Parallel.ForEach(targets, new ParallelOptions { MaxDegreeOfParallelism = 64 }, ip =>
        {
            using var c = new TcpClient();
            try { if (c.ConnectAsync(ip, DefaultPort).Wait(400) && c.Connected) open.Add(ip + ":" + DefaultPort); }
            catch (AggregateException) { }
        });
        return open.Where(Answers).OrderBy(h => h, StringComparer.Ordinal).ToList();
    }

    internal static string WithPort(string address)
    {
        string a = address.Trim().Replace("http://", "", StringComparison.OrdinalIgnoreCase).Trim('/');
        return a.Contains(':') ? a : a + ":" + DefaultPort;
    }
}

/// <summary>An L16 over Wi-Fi. Its captures are shown in <c>/DCIM/Camera</c>, as over USB, so the camera page and the import treat them the
/// same way.</summary>
public sealed class WifiDevice : IMtpDevice
{
    internal const string Folder = "/DCIM/Camera";
    readonly string _host;
    Dictionary<string, MtpItem> _files = new(StringComparer.Ordinal);
    string _id = "";

    internal WifiDevice(string host, string name, string port) { _host = host; Name = name; Port = port; }

    public string Name { get; }
    public string Port { get; }
    public IReadOnlyList<MtpStorage> Storages { get; } = new[] { new MtpStorage("/", "Wi-Fi transfer") };
    public MtpDeviceInfo Info => new("Light", "L16", _id, "", null);

    Uri Url(string path) => new($"http://{_host}/{path}");

    internal void Refresh()
    {
        string json;
        try { json = WifiBackend.Http.GetStringAsync(Url("api/shots"), new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token).GetAwaiter().GetResult(); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            throw new MtpException(MtpErrorKind.Disconnected, 0, $"The camera at {_host} does not answer. Wake it and turn on Wi-Fi transfer in L16 Studio.");
        }
        (_id, var items) = ParseShots(json);
        _files = items.ToDictionary(i => i.Name, StringComparer.Ordinal);
    }

    /// <summary>The camera app's <c>/api/shots</c>: each capture as its <c>.lri</c> (when the raw is there) and its <c>.jpg</c> preview.</summary>
    internal static (string Id, List<MtpItem> Items) ParseShots(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string id = root.TryGetProperty("id", out var i) ? i.GetString() ?? "" : "";
        var items = new List<MtpItem>();
        foreach (var s in root.GetProperty("shots").EnumerateArray())
        {
            string name = s.GetProperty("name").GetString() ?? "";
            if (name.Length == 0 || name.Contains('/') || name.Contains("..", StringComparison.Ordinal)) continue;
            DateTimeOffset? modified = s.TryGetProperty("modified", out var m) && m.TryGetInt64(out long t) && t > 0 ? DateTimeOffset.FromUnixTimeSeconds(t) : null;
            long raw = s.TryGetProperty("rawSize", out var r) ? r.GetInt64() : 0;
            long preview = s.TryGetProperty("previewSize", out var p) ? p.GetInt64() : 0;
            if (raw > 0) items.Add(new MtpItem(Folder, name + ".lri", raw, modified));
            if (preview > 0) items.Add(new MtpItem(Folder, name + ".jpg", preview, modified));
        }
        return (id, items);
    }

    static bool IsRoot(string folder) => folder.Trim('/').Length == 0;
    static bool IsCamera(string folder) => "/" + folder.Trim('/') == Folder;

    public IReadOnlyList<string> ListFolders(string folder) =>
        IsRoot(folder) ? new[] { "DCIM" } : "/" + folder.Trim('/') == "/DCIM" ? new[] { "Camera" } : Array.Empty<string>();

    public IReadOnlyList<string> ListFiles(string folder)
    {
        if (!IsCamera(folder)) return Array.Empty<string>();
        Refresh();
        return _files.Keys.ToList();
    }

    public MtpItem GetItem(string folder, string name) =>
        IsCamera(folder) && _files.TryGetValue(name, out var it) ? it : throw new MtpException(MtpErrorKind.NotFound, 0, $"{name} is not on the camera.");

    public IEnumerable<MtpItem> EnumerateFiles() => EnumerateFiles((_, _) => true);

    public IEnumerable<MtpItem> EnumerateFiles(Func<string, string, bool> wanted)
    {
        Refresh();
        return _files.Values.Where(f => wanted(f.Folder, f.Name)).ToList();
    }

    string PathOf(MtpItem item) =>
        (item.Name.EndsWith(".lri", StringComparison.OrdinalIgnoreCase) ? "raw/" : "preview/") + Uri.EscapeDataString(item.Name);

    HttpResponseMessage Get(MtpItem item, long? from, long? to, CancellationToken cancel)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, Url(PathOf(item)));
        if (from is not null) req.Headers.Range = new System.Net.Http.Headers.RangeHeaderValue(from, to);
        HttpResponseMessage resp;
        try { resp = WifiBackend.Http.Send(req, HttpCompletionOption.ResponseHeadersRead, cancel); }
        catch (HttpRequestException e) { throw new MtpException(MtpErrorKind.Disconnected, 0, $"The camera at {_host} stopped answering: {e.Message}"); }
        if (resp.StatusCode == HttpStatusCode.NotFound) { resp.Dispose(); throw new MtpException(MtpErrorKind.NotFound, 404, $"{item.Name} is not on the camera."); }
        if (!resp.IsSuccessStatusCode) { resp.Dispose(); throw new MtpException(MtpErrorKind.Failed, (int)resp.StatusCode, $"The camera answered {(int)resp.StatusCode} for {item.Name}."); }
        return resp;
    }

    public void Read(MtpItem item, Stream destination, IProgress<long>? progress = null, CancellationToken cancel = default)
    {
        using var resp = Get(item, null, null, cancel);
        using var src = resp.Content.ReadAsStream(cancel);
        var buf = new byte[1 << 20];
        long got = 0;
        int n;
        try
        {
            while ((n = src.Read(buf, 0, buf.Length)) > 0)
            {
                cancel.ThrowIfCancellationRequested();
                destination.Write(buf, 0, n);
                got += n;
                progress?.Report(got);
            }
        }
        catch (IOException e) when (e is not MtpException) { throw new MtpException(MtpErrorKind.Disconnected, 0, $"The Wi-Fi transfer of {item.Name} broke off: {e.Message}"); }
        if (item.Size > 0 && got != item.Size) throw new IOException($"{item.Name}: {got} of {item.Size} bytes arrived.");
    }

    public byte[] ReadRange(MtpItem item, long offset, int count)
    {
        if (count <= 0) return Array.Empty<byte>();
        using var resp = Get(item, offset, offset + count - 1, CancellationToken.None);
        var bytes = resp.Content.ReadAsByteArrayAsync().GetAwaiter().GetResult();
        // a server that ignores Range sends the whole file (200); keep only the asked part
        if (resp.StatusCode == HttpStatusCode.OK && offset > 0)
            return offset >= bytes.Length ? Array.Empty<byte>() : bytes.AsSpan((int)offset, (int)Math.Min(count, bytes.Length - offset)).ToArray();
        return bytes.Length > count ? bytes[..count] : bytes;
    }

    public void Download(MtpItem item, string destPath, IProgress<long>? progress = null) =>
        ((IMtpDevice)this).Download(item, destPath, progress, CancellationToken.None);

    public void Dispose() { }
}

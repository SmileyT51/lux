using System.Net;
using System.Text;
using Lux.Engine.Mtp.Wifi;
using Xunit;

namespace Lux.App.Tests;

/// <summary>The Wi-Fi camera backend without a camera: the camera app's shot list, the camera address, and the mDNS reply that announces
/// the camera.</summary>
public sealed class WifiTests
{
    [Fact]
    public void Shot_list_gives_raws_and_previews_in_DCIM_Camera()
    {
        const string json = """{"camera":"Light L16","id":"700040","shots":[""" +
                            """{"name":"L16_01857","rawSize":178858314,"previewSize":433116,"modified":1796482756},""" +
                            """{"name":"L16_01858","rawSize":0,"previewSize":395926,"modified":0},""" +
                            """{"name":"../etc","rawSize":5,"previewSize":0,"modified":1}]}""";
        var (id, items) = WifiDevice.ParseShots(json);
        Assert.Equal("700040", id);
        Assert.Equal(new[] { "L16_01857.lri", "L16_01857.jpg", "L16_01858.jpg" }, items.Select(i => i.Name));
        Assert.All(items, i => Assert.Equal("/DCIM/Camera", i.Folder));
        Assert.Equal(178858314, items[0].Size);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1796482756), items[0].Modified);
        Assert.Null(items[2].Modified);
    }

    [Theory]
    [InlineData("192.168.178.166", "192.168.178.166:8016")]
    [InlineData("http://192.168.178.166:9000/", "192.168.178.166:9000")]
    public void Address_gets_the_default_port(string given, string expected) => Assert.Equal(expected, WifiBackend.WithPort(given));

    static void Name(List<byte> b, string name)
    {
        foreach (var l in name.Split('.')) { b.Add((byte)l.Length); b.AddRange(Encoding.ASCII.GetBytes(l)); }
        b.Add(0);
    }

    static void Record(List<byte> b, string name, int type, byte[] data)
    {
        Name(b, name);
        b.AddRange(new byte[] { 0, (byte)type, 0x80, 1, 0, 0, 0, 120, (byte)(data.Length >> 8), (byte)data.Length });
        b.AddRange(data);
    }

    [Fact]
    public void Mdns_reply_gives_address_and_port()
    {
        const string service = "_l16studio._tcp.local";
        var b = new List<byte> { 0, 0, 0x84, 0, 0, 0, 0, 3, 0, 0, 0, 0 };   // a response with three answers
        int instanceAt = b.Count + service.Length + 2 + 10;   // where the PTR data (the instance name) starts
        var ptr = new List<byte>(); Name(ptr, "L16 Studio." + service);
        Record(b, service, 12, ptr.ToArray());
        var srv = new List<byte> { 0, 0, 0, 0, 0x1F, 0x50 }; Name(srv, "lfc.local");   // port 8016
        b.AddRange(new byte[] { 0xC0, (byte)instanceAt });   // the instance name by compression pointer
        b.AddRange(new byte[] { 0, 33, 0x80, 1, 0, 0, 0, 120, 0, (byte)srv.Count }); b.AddRange(srv);
        Record(b, "lfc.local", 1, new byte[] { 192, 168, 178, 166 });
        Assert.Equal(new[] { "192.168.178.166:8016" }, Mdns.Parse(b.ToArray(), service, IPAddress.Loopback));
        Assert.Empty(Mdns.Parse(b.ToArray(), "_other._tcp.local", IPAddress.Loopback));
        Assert.Empty(Mdns.Parse(new byte[] { 1, 2, 3 }, service, null));
    }

    [Fact]
    public void Query_asks_for_the_PTR_record()
    {
        var q = Mdns.Query("_l16studio._tcp.local");
        Assert.Equal(1, q[5]);
        Assert.Equal(new byte[] { 0, 0, 12, 0x80, 1 }, q[^5..]);
    }
}

/// <summary>The Wi-Fi backend on a real L16 with Wi-Fi transfer on (LUX_WIFI_REAL=1; skipped otherwise): found by mDNS, listed, and the
/// newest capture read whole and by range.</summary>
public sealed class RealWifiTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task Real_wifi_find_list_and_read()
    {
        if (Environment.GetEnvironmentVariable("LUX_WIFI_REAL") != "1") { output.WriteLine("LUX_WIFI_REAL not set: skipped"); return; }
        var backend = new WifiBackend();
        backend.Autodetect();
        var wait = System.Diagnostics.Stopwatch.StartNew(); while (backend.Autodetect().Count == 0 && wait.ElapsedMilliseconds < 15_000) await Task.Delay(250);
        var cand = Assert.Single(backend.Autodetect());
        output.WriteLine($"found {cand.Port}");
        using var dev = backend.Open(cand);
        var files = dev.ListFiles("/DCIM/Camera");
        output.WriteLine($"{files.Count} files, id {dev.Info.Serial}");
        var lri = dev.GetItem("/DCIM/Camera", files.Where(f => f.EndsWith(".lri")).Max()!);
        var head = dev.ReadRange(lri, 100, 16);
        using var ms = new MemoryStream();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        dev.Read(lri, ms);
        output.WriteLine($"{lri.Name}: {ms.Length / 1e6:0} MB in {sw.Elapsed.TotalSeconds:0.0} s, md5 {Convert.ToHexString(System.Security.Cryptography.MD5.HashData(ms.ToArray())).ToLowerInvariant()}");
        Assert.Equal(lri.Size, ms.Length);
        Assert.Equal(ms.ToArray().AsSpan(100, 16).ToArray(), head);
    }
}

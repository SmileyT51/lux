using Lux.Engine.Mtp;
using Lux.Engine.Mtp.Adb;
using Xunit;

namespace Lux.App.Tests;

/// <summary>The adb camera backend without a camera: the parsing of <c>adb devices -l</c>, of <c>stat</c> listings and of the device
/// information, and the choice of backend in <see cref="CompositeBackend"/>. Outputs as an L16 (LightOS 1.3.5.1) writes them.</summary>
public sealed class AdbTests
{
    [Fact]
    public void Devices_ready_and_unauthorized_cameras_are_listed()
    {
        const string text = "List of devices attached\n" +
                            "LFCLHMB811700040       device usb:2162688X product:LFC_0002_FIH01 model:L16 device:LFC transport_id:1\n" +
                            "ABC123                 unauthorized usb:1-1 transport_id:2\n" +
                            "XYZ                    offline transport_id:3\n\n";
        var c = AdbBackend.ParseDevices(text);
        Assert.Equal(2, c.Count);
        Assert.Equal(new MtpCandidate("L16", "adb:LFCLHMB811700040"), c[0]);
        Assert.Equal(new MtpCandidate("Android device", "adb:ABC123"), c[1]);
    }

    [Fact]
    public void Stat_listing_gives_folders_and_files_with_size_and_time()
    {
        const string text = "regular empty file|0|1530380147|L16_-1515600741.tmp\n" +
                            "regular file|162625866|1570713820|L16_01564.lri\n" +
                            "regular file|433116|1570713820|L16_01564.jpg\r\n" +
                            "directory|4096|1796482761|lightcal\n" +
                            "regular file|12|1|name with | bar.txt\n";
        var (folders, files) = AdbDevice.ParseStat(text, "/DCIM/Camera/");
        Assert.Equal(new[] { "lightcal" }, folders);
        Assert.Equal(4, files.Count);
        var lri = files.Single(f => f.Name == "L16_01564.lri");
        Assert.Equal("/DCIM/Camera", lri.Folder);
        Assert.Equal(162625866, lri.Size);
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1570713820), lri.Modified);
        Assert.Contains(files, f => f.Name == "name with | bar.txt");
    }

    [Fact]
    public void Device_info_reads_the_properties_and_the_battery()
    {
        var info = AdbDevice.ParseInfo("Light\nL16\nLFCLHMB811700040\n00WW_1_341\n  level: 99\n", "L16", "x");
        Assert.True(info.IsLightL16);
        Assert.Equal("LFCLHMB811700040", info.Serial);
        Assert.Equal(99, info.BatteryPercent);
        Assert.Equal("Light L16", info.DisplayName);
    }

    sealed class StubBackend(string name, params MtpCandidate[] found) : IMtpBackend
    {
        public string Name => name;
        public bool IsAvailable => true;
        public IReadOnlyList<IMtpDevice> Detect() => Array.Empty<IMtpDevice>();
        public IReadOnlyList<MtpCandidate> Autodetect() => found;
    }

    [Fact]
    public void Composite_keeps_the_first_backends_camera_only()
    {
        var gp = new StubBackend("gp", new MtpCandidate("USB PTP Class Camera", "usb:004,005"));
        Assert.Single(new CompositeBackend(gp).Autodetect());
        var both = new CompositeBackend(new StubBackend("first", new MtpCandidate("L16", "adb:S")), gp);
        Assert.Equal("adb:S", Assert.Single(both.Autodetect()).Port);
    }
}

/// <summary>The camera service on a real L16 over adb (LUX_M5_REAL=1; skipped otherwise): the trash is hidden, then listed when asked.</summary>
public sealed class RealAdbTests(Xunit.Abstractions.ITestOutputHelper output)
{
    [Fact]
    public async Task Real_trash_appears_only_when_asked()
    {
        if (!M5.Real) { output.WriteLine("LUX_M5_REAL not set: skipped"); return; }
        var root = M5.Fresh("real/trash");
        await using var lib = Lux.Library.LuxLibrary.Open(new Lux.Library.LibraryOpenOptions { DatabasePath = Path.Combine(root, "library.luxlib"), StartWorkers = false, WatchFolders = false });
        using var cam = new Lux.Library.Camera.CameraService(lib, MtpFactory.Backend, new Lux.Library.Camera.CameraServiceOptions { Log = output.WriteLine });
        async Task<int> Listed(Func<bool> done) { var sw = System.Diagnostics.Stopwatch.StartNew(); while (sw.ElapsedMilliseconds < 60_000 && !done()) await Task.Delay(200); return cam.Captures.Count; }
        int without = await Listed(() => cam.Status.State == Lux.Library.CameraState.Connected && cam.Captures.Count > 0);
        Assert.DoesNotContain(cam.Captures, c => c.Folder.EndsWith("/Trash", StringComparison.Ordinal));
        cam.IncludeTrash = true;
        int with = await Listed(() => cam.Captures.Any(c => c.Folder.EndsWith("/Trash", StringComparison.Ordinal)) && cam.Status.State == Lux.Library.CameraState.Connected);
        output.WriteLine($"without trash {without}, with trash {with}");
        Assert.True(with > without);
    }
}

using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless.XUnit;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using Lux.App.Fake;
using Lux.App.ViewModels;
using Lux.Engine.Mtp;
using Lux.Engine.Mtp.Adb;
using Lux.Library;
using Xunit;

namespace Lux.App.Tests;

/// <summary>The Camera page's Live mode (beta) on a fake adb camera: it polls only in Live, on the Camera page and over USB; one adb call at a
/// time; the shutter presses the camera key only while the camera app is in front; the self-timer waits before it fires. Screens: under
/// <c>M5.Shots</c>, or <c>$LUX_LIVE_SHOTS</c> with the camera screen <c>$LUX_LIVE_SAMPLE</c>.</summary>
public sealed class LiveTests
{
    /// <summary>A camera over adb that answers at once and records every call.</summary>
    sealed class FakeLive : ILiveCamera
    {
        public byte[] Png = MakeScreen();
        public bool InFront = true;
        public MtpException? FindError;
        public readonly List<string> Calls = new();
        int _busy;
        public bool Overlapped;

        T Call<T>(string what, Func<T> f)
        {
            if (Interlocked.Increment(ref _busy) > 1) Overlapped = true;
            try { lock (Calls) Calls.Add(what); Thread.Sleep(3); return f(); }
            finally { Interlocked.Decrement(ref _busy); }
        }

        public int Count(string what) { lock (Calls) return Calls.Count(c => c == what); }
        public string Find(string? preferred) => Call("find", () => FindError is { } e ? throw e : "SERIAL1");
        public void WakeScreen(string serial) => Call("wake", () => 0);
        public bool IsCameraAppInFront(string serial) => Call("front", () => InFront);
        public void StartCameraApp(string serial) => Call("start", () => InFront = true);
        public byte[] Screen(string serial) => Call("screen", () => Png);
        public void PressShutter(string serial) => Call("shutter", () => 0);
    }

    /// <summary>A 1920 × 1080 screen: dark side strips, a grey picture between them.</summary>
    static byte[] MakeScreen()
    {
        using var bmp = new WriteableBitmap(new Avalonia.PixelSize(1920, 1080), new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        var row = new int[1920];
        for (int x = 0; x < 1920; x++) row[x] = unchecked((int)(x < 240 || x >= 1680 ? 0xFF202020u : 0xFF707070u));
        var marked = (int[])row.Clone();
        for (int x = 240; x < 250; x++) marked[x] = unchecked((int)0xFFFFFFFFu);   // a white mark at the picture's top left
        using (var fb = bmp.Lock())
            for (int y = 0; y < 1080; y++) System.Runtime.InteropServices.Marshal.Copy(y < 10 ? marked : row, 0, fb.Address + y * fb.RowBytes, 1920);
        using var ms = new MemoryStream();
        bmp.Save(ms);
        return ms.ToArray();
    }

    static readonly CameraStatus Usb = new() { State = CameraState.Connected, Serial = "SERIAL1" };
    static readonly CameraStatus Wifi = new() { State = CameraState.Connected, Serial = "SERIAL1", OverWifi = true };

    static async Task<bool> Until(Func<bool> cond, int timeoutMs = 5000)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (cond()) return true;
            await Task.Delay(10);
        }
        return cond();
    }

    static readonly Func<TimeSpan, CancellationToken, Task> Fast = (_, ct) => Task.Delay(5, ct);

    [AvaloniaFact]
    public async Task Frames_come_only_in_Live_on_the_Camera_page_and_stop_when_leaving()
    {
        var adb = new FakeLive();
        using var live = new LiveViewModel(adb, Fast);
        live.SetStatus(Usb);
        live.OnPage = true;
        await Task.Delay(50);
        Assert.Equal(0, adb.Count("screen"));   // Import mode: nothing is asked of the camera

        live.IsSelected = true;
        Assert.True(await Until(() => live.Frames >= 3));
        Assert.True(live.HasFrame && live.CanShoot && !live.ShowEmpty);
        // the side strips are cut off: the picture is the middle 1440 × 1080
        Assert.Equal(new Avalonia.PixelRect(240, 0, 1440, 1080), LiveViewModel.PictureArea(new Avalonia.PixelSize(1920, 1080)));

        live.IsSelected = false;   // back to Import
        Assert.False(live.IsRunning);
        Assert.False(live.HasFrame);
        await Task.Delay(30); Dispatcher.UIThread.RunJobs();
        int n = adb.Count("screen");
        await Task.Delay(100); Dispatcher.UIThread.RunJobs();
        Assert.Equal(n, adb.Count("screen"));

        live.IsSelected = true;
        Assert.True(await Until(() => adb.Count("screen") > n));
        live.OnPage = false;   // another page
        Assert.False(live.IsRunning);
        live.OnPage = true;
        Assert.True(live.IsRunning);
        live.Dispose();        // the app closes
        Assert.False(live.IsRunning);
        Assert.False(adb.Overlapped);
    }

    [AvaloniaFact]
    public void The_picture_is_cut_from_the_screen_and_turned_upright()
    {
        using var frame = LiveViewModel.Decode(MakeScreen());
        Assert.Equal(new Avalonia.PixelSize(1080, 1440), frame.PixelSize);
        var px = new int[1080 * 1440];
        var pin = System.Runtime.InteropServices.GCHandle.Alloc(px, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { frame.CopyPixels(new Avalonia.PixelRect(0, 0, 1080, 1440), pin.AddrOfPinnedObject(), px.Length * 4, 1080 * 4); }
        finally { pin.Free(); }
        uint At(int x, int y) => unchecked((uint)px[y * 1080 + x]) & 0xFFFFFFu;
        // the picture's top left (the screen's x 240, y 0) is the frame's top right after a quarter turn clockwise; no grey strip is left
        Assert.Equal(0xFFFFFFu, At(1079, 0));
        Assert.Equal(0x707070u, At(0, 0));
        Assert.Equal(0x707070u, At(540, 1439));
    }

    [Fact]
    public void The_camera_is_picked_from_adb_devices()
    {
        var list = new List<(string, string, string?)> { ("OTHER", "device", "Pixel"), ("SERIAL1", "device", "L16") };
        Assert.Equal("SERIAL1", AdbLive.Pick(list, "SERIAL1"));
        Assert.Equal("OTHER", AdbLive.Pick(list, null));   // the serial the camera service knows may differ from adb's: the first ready device
        var e = Assert.Throws<MtpException>(() => AdbLive.Pick(new List<(string, string, string?)> { ("SERIAL1", "unauthorized", null) }, "SERIAL1"));
        Assert.Contains("Allow USB debugging", e.Message);
        Assert.Throws<MtpException>(() => AdbLive.Pick(new List<(string, string, string?)>(), null));
    }

    [AvaloniaFact]
    public async Task Only_over_USB()
    {
        var adb = new FakeLive();
        using var live = new LiveViewModel(adb, Fast) { OnPage = true, IsSelected = true };
        live.SetStatus(Wifi);
        await Task.Delay(50); Dispatcher.UIThread.RunJobs();
        Assert.False(live.IsRunning);
        Assert.Empty(adb.Calls);
        Assert.Equal("Live view needs the USB cable", live.EmptyTitle);
        Assert.Contains("Over Wi-Fi", live.EmptyText);

        live.SetStatus(new CameraStatus { State = CameraState.NotConnected });
        Assert.False(live.IsRunning);
        Assert.Equal("Live view needs the USB cable", live.EmptyTitle);

        live.SetStatus(Usb);
        Assert.True(live.IsRunning);
        Assert.True(await Until(() => live.HasFrame));
        live.SetStatus(Wifi);   // the cable pulled, Wi-Fi took over
        Assert.False(live.IsRunning);

        // no adb at all (the fake camera, or a copy without adb)
        using var none = new LiveViewModel(null) { OnPage = true, IsSelected = true };
        none.SetStatus(Usb);
        Assert.False(none.IsRunning);
        Assert.Equal("Live view is not available here", none.EmptyTitle);
    }

    [AvaloniaFact]
    public async Task Problems_show_calmly_and_the_camera_app_is_opened_once()
    {
        var adb = new FakeLive { FindError = new MtpException(MtpErrorKind.Busy, 0, "Allow USB debugging on the camera: tap \"Allow\" on its screen.") };
        using var live = new LiveViewModel(adb, Fast) { OnPage = true };
        live.SetStatus(Usb);
        live.IsSelected = true;
        Assert.True(await Until(() => live.Problem is not null));
        Assert.True(live.ShowEmpty);
        Assert.Contains("Allow USB debugging", live.EmptyText);

        // adb answers; the camera app is not in front: Lux opens it, then shows frames
        adb.InFront = false;
        adb.FindError = null;
        Assert.True(await Until(() => live.HasFrame));
        Assert.Equal(1, adb.Count("start"));

        // the user opens another app on the camera: Lux does not fight it, it asks
        adb.InFront = false;
        Assert.True(await Until(() => live.CanOpenCameraApp));
        Assert.Contains("another app", live.EmptyText);
        Assert.Equal(1, adb.Count("start"));
        await live.OpenCameraAppCommand.ExecuteAsync(null);
        Assert.Equal(2, adb.Count("start"));
        Assert.True(await Until(() => live.HasFrame));
    }

    [AvaloniaFact]
    public async Task Shutter_presses_the_camera_key_after_the_self_timer()
    {
        var adb = new FakeLive();
        var waits = new List<TimeSpan>();
        var timerGate = new TaskCompletionSource();
        using var live = new LiveViewModel(adb, (t, ct) => { if (t == TimeSpan.FromSeconds(1) && !timerGate.Task.IsCompleted) lock (waits) waits.Add(t); return Task.Delay(5, ct); })
        { OnPage = true };
        live.SetStatus(Usb);
        live.IsSelected = true;
        Assert.True(await Until(() => live.HasFrame));

        await live.Shoot();
        Assert.Equal(1, adb.Count("shutter"));
        Assert.Equal(1, live.ShotsTaken);
        Assert.Equal("1 photo taken in this session", live.ShotsText);

        lock (waits) waits.Clear();
        live.SetTimerCommand.Execute("5");
        Assert.Equal("5 s", live.TimerLabel);
        await live.Shoot();
        timerGate.SetResult();
        Assert.Equal(2, adb.Count("shutter"));
        // five one-second steps before the shot (the frame loop's own waits are shorter: it waits what is left of its second)
        lock (waits) Assert.True(waits.Count >= 5, $"{waits.Count} waits");
        Assert.Equal(0, live.Countdown);

        // never a key press into another app
        adb.InFront = false;
        live.SetTimerCommand.Execute("0");
        await live.Shoot();
        Assert.Equal(2, adb.Count("shutter"));
        Assert.False(adb.Overlapped);
    }

    [AvaloniaFact]
    public async Task Leaving_cancels_a_running_self_timer()
    {
        var adb = new FakeLive();
        using var live = new LiveViewModel(adb, (t, ct) => Task.Delay(t == TimeSpan.FromSeconds(1) ? 200 : 5, ct)) { OnPage = true };
        live.SetStatus(Usb);
        live.IsSelected = true;
        Assert.True(await Until(() => live.HasFrame));
        live.SetTimerCommand.Execute("10");
        var shot = live.Shoot();
        Assert.True(await Until(() => live.Countdown > 0));
        live.IsSelected = false;
        await shot;
        Assert.Equal(0, adb.Count("shutter"));
        Assert.Equal(0, live.Countdown);
    }

    [AvaloniaFact]
    public async Task Live_page_screens()
    {
        string? sample = Environment.GetEnvironmentVariable("LUX_LIVE_SAMPLE");
        string shots = Environment.GetEnvironmentVariable("LUX_LIVE_SHOTS") is { Length: > 0 } d ? d : M5.Shots;
        var adb = new FakeLive();
        if (sample is { Length: > 0 } && File.Exists(sample)) adb.Png = File.ReadAllBytes(sample);

        await using (var r = await CameraTests.OpenAsync("live-empty", plugged: false, live: adb))
        {
            r.Vm.ShowLiveCommand.Execute(null);
            await r.H.SettleAsync();
            Assert.Equal("Live view needs the USB cable", r.Vm.Live.EmptyTitle);
            Assert.True(r.View.FindControl<Avalonia.Controls.Control>("LivePanel")!.IsEffectivelyVisible);
            Assert.False(r.View.FindControl<Avalonia.Controls.Control>("ImportButton")!.IsEffectivelyVisible);
            Harness.Capture(r.H.Window, "live-01-needs-usb", shots);
        }

        await using (var r = await CameraTests.OpenAsync("live-frame", live: adb))
        {
            r.Vm.ShowLiveCommand.Execute(null);
            await r.H.SettleAsync(() => r.Vm.Live.Frames >= 2, 8000);
            Assert.True(r.Vm.Live.HasFrame);
            Harness.Capture(r.H.Window, "live-02-frame", shots);

            // Space takes a photo
            r.View.FindControl<Avalonia.Controls.Button>("ModeLive")!.Focus();   // a focused button must not take the Space as its own click
            Avalonia.Headless.HeadlessWindowExtensions.KeyPress(r.H.Window, Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.None,
                                                                Avalonia.Input.PhysicalKey.Space, " ");
            await r.H.SettleAsync(() => adb.Count("shutter") == 1, 3000);
            Assert.Equal(1, adb.Count("shutter"));
            await r.H.SettleAsync(() => r.Vm.Live.JustShot, 2000);
            Harness.Capture(r.H.Window, "live-03-shot-taken", shots);

            // leaving the page stops the polling; Space elsewhere takes no photo
            r.H.Vm.CurrentPage = Page.Library;
            await r.H.SettleAsync();
            Assert.False(r.Vm.Live.IsRunning);
            Avalonia.Headless.HeadlessWindowExtensions.KeyPress(r.H.Window, Avalonia.Input.Key.Space, Avalonia.Input.RawInputModifiers.None,
                                                                Avalonia.Input.PhysicalKey.Space, " ");
            await r.H.SettleAsync();
            Assert.Equal(1, adb.Count("shutter"));
            Assert.True(r.Vm.IsLiveMode);
        }
    }

    /// <summary>On the real L16 over USB (LUX_LIVE_REAL=1; skipped otherwise): the live view's own loop wakes the camera, opens its camera app
    /// and reads frames; the last one goes into <c>$LUX_LIVE_SHOTS</c>. With LUX_LIVE_SHOT=1 it also takes one photo.</summary>
    [AvaloniaFact]
    public async Task Real_camera_frames_and_shutter()
    {
        if (Environment.GetEnvironmentVariable("LUX_LIVE_REAL") != "1") return;
        string shots = Environment.GetEnvironmentVariable("LUX_LIVE_SHOTS") is { Length: > 0 } d ? d : M5.Shots;
        using var live = new LiveViewModel(new AdbLive()) { OnPage = true };
        live.SetStatus(new CameraStatus { State = CameraState.Connected });
        var sw = Stopwatch.StartNew();
        live.IsSelected = true;
        Assert.True(await Until(() => live.Frames >= 5, 30_000), live.Problem ?? "no frames");
        string log = $"5 frames in {sw.Elapsed.TotalSeconds:0.0} s";
        if (Environment.GetEnvironmentVariable("LUX_LIVE_SHOT") == "1")
        {
            await live.Shoot();
            log += $"; shot: {live.ShotsTaken}, problem: {live.Problem ?? "none"}";
            await Until(() => false, 2500);   // a frame after the shot
        }
        ((WriteableBitmap)live.Frame!).Save(Path.Combine(shots, "real-frame.png"));
        File.WriteAllText(Path.Combine(shots, "real-frame.txt"), log + "\n");
        live.IsSelected = false;
    }
}

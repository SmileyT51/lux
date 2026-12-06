using System.Diagnostics;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Lux.Engine.Mtp;
using Lux.Engine.Mtp.Adb;
using Lux.Library;

namespace Lux.App.ViewModels;

/// <summary>
/// The Camera page's Live mode (beta): the L16's screen about once a second and its shutter, over a USB cable (adb). It polls only while Live
/// is chosen, the Camera page shows and the camera is open over USB; one adb call at a time. Taking a photo is the only thing it changes on the
/// camera; the photo lands on the camera and is imported as usual.
/// </summary>
public sealed partial class LiveViewModel : ObservableObject, IDisposable
{
    /// <summary>The time between the starts of two frames (a frame itself takes 0.5 to 2.6 s on the L16).</summary>
    public static readonly TimeSpan FrameInterval = TimeSpan.FromSeconds(1);
    public static readonly int[] TimerChoices = { 0, 2, 5, 10 };

    readonly ILiveCamera? _adb;
    readonly Func<TimeSpan, CancellationToken, Task> _delay;
    readonly SemaphoreSlim _gate = new(1, 1);   // never two adb calls at once
    CameraStatus _status = new();
    bool _selected, _onPage;
    CancellationTokenSource? _cts;
    string? _serial;
    Bitmap? _screen;

    public LiveViewModel(ILiveCamera? adb, Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _adb = adb;
        _delay = delay ?? Task.Delay;
    }

    // ============================================================================================================ when it runs

    /// <summary>Live is the chosen mode of the Camera page.</summary>
    public bool IsSelected { get => _selected; set { _selected = value; Update(); } }
    /// <summary>The Camera page is the page shown.</summary>
    public bool OnPage { get => _onPage; set { _onPage = value; Update(); } }
    public void SetStatus(CameraStatus s) { _status = s; Update(); }

    public bool IsAvailable => _adb is not null;
    public bool OverUsb => _status.IsOpen && !_status.OverWifi;
    /// <summary>The frame loop runs.</summary>
    public bool IsRunning => _cts is not null;
    /// <summary>Frames shown since the app started (tests).</summary>
    public int Frames { get; private set; }

    void Update()
    {
        bool want = _selected && _onPage && OverUsb && _adb is not null;
        if (want && _cts is null)
        {
            _cts = new CancellationTokenSource();
            _ = RunAsync(_cts.Token);
        }
        else if (!want && _cts is not null)
        {
            _cts.Cancel();
            _cts = null;
            Countdown = 0;
            SetFrame(null);
        }
        Raise();
    }

    public void Dispose() { _selected = false; Update(); }

    // ============================================================================================================ the frames

    /// <summary>The picture area of the last frame (the camera app's side strips cut off); the view turns it upright.</summary>
    [ObservableProperty] IImage? _frame;
    [ObservableProperty] string? _problem;
    [ObservableProperty] bool _canOpenCameraApp;

    public bool HasFrame => Frame is not null;

    async Task RunAsync(CancellationToken ct)
    {
        bool launched = false;
        Problem = null;
        while (!ct.IsCancellationRequested)
        {
            var sw = Stopwatch.StartNew();
            try
            {
                var png = await OnAdb(() =>
                {
                    string serial = _serial = _adb!.Find(_status.Serial);
                    _adb.WakeScreen(serial);
                    if (!_adb.IsCameraAppInFront(serial))
                    {
                        // opened once per session; later the user may have left it on purpose, so the page asks instead
                        if (launched) return null;
                        launched = true;
                        _adb.StartCameraApp(serial);
                        return Array.Empty<byte>();
                    }
                    launched = true;
                    return _adb.Screen(serial);
                }, ct);
                if (png is null)
                {
                    Problem = "The L16 shows another app. Open its camera app to see the live view.";
                    CanOpenCameraApp = true;
                    SetFrame(null);
                }
                else if (png.Length == 0) { await _delay(TimeSpan.FromSeconds(1.5), ct); continue; }   // the camera app is starting
                else
                {
                    var picture = await Task.Run(() => Decode(png), ct);
                    if (ct.IsCancellationRequested) { picture.Dispose(); break; }
                    SetFrame(picture);
                    Problem = null;
                    CanOpenCameraApp = false;
                    Frames++;
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception e)
            {
                if (ct.IsCancellationRequested) break;
                Problem = e is MtpException ? e.Message : "The camera's screen could not be read: " + e.Message;
                CanOpenCameraApp = false;
                SetFrame(null);
                await Wait(TimeSpan.FromSeconds(3), ct);
                continue;
            }
            await Wait(FrameInterval - sw.Elapsed, ct);
        }
    }

    async Task Wait(TimeSpan t, CancellationToken ct)
    {
        try { if (t > TimeSpan.Zero) await _delay(t, ct); else await Task.Yield(); }
        catch (OperationCanceledException) { }
    }

    /// <summary>Runs <paramref name="work"/> off the UI thread, after any other adb call has ended.</summary>
    async Task<T> OnAdb<T>(Func<T> work, CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try { return await Task.Run(work, ct); }
        finally { _gate.Release(); }
    }

    /// <summary>The picture area of the camera's screen, turned a quarter clockwise so it stands upright.
    /// shortcut: one fixed turn, as measured on the sample frames; other ways of holding the camera are not checked. Upgrade by reading the
    /// camera's orientation if a picture shows sideways.</summary>
    internal static WriteableBitmap Decode(byte[] png)
    {
        using var ms = new MemoryStream(png);
        using var screen = new Bitmap(ms);
        var area = PictureArea(screen.PixelSize);
        int w = area.Width, h = area.Height;
        var src = new int[w * h];
        var pin = System.Runtime.InteropServices.GCHandle.Alloc(src, System.Runtime.InteropServices.GCHandleType.Pinned);
        try { screen.CopyPixels(area, pin.AddrOfPinnedObject(), src.Length * 4, w * 4); }
        finally { pin.Free(); }
        // (x, y) of the picture goes to (h - 1 - y, x) of the upright frame (h wide, w high)
        var dst = new int[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
                dst[x * h + (h - 1 - y)] = src[y * w + x];
        var frame = new WriteableBitmap(new Avalonia.PixelSize(h, w), screen.Dpi, screen.Format ?? Avalonia.Platform.PixelFormat.Bgra8888,
                                        screen.AlphaFormat ?? Avalonia.Platform.AlphaFormat.Premul);
        using (var fb = frame.Lock())
            for (int row = 0; row < w; row++) System.Runtime.InteropServices.Marshal.Copy(dst, row * h, fb.Address + row * fb.RowBytes, h);
        return frame;
    }

    void SetFrame(Bitmap? frame)
    {
        var old = _screen;
        _screen = frame;
        Frame = frame;
        old?.Dispose();
        OnPropertyChanged(nameof(HasFrame));
        Raise();
    }

    /// <summary>The picture inside the camera app's screen: the L16 (1920 × 1080) has a 240-pixel strip of readouts at the left and one of
    /// buttons at the right.</summary>
    public static Avalonia.PixelRect PictureArea(Avalonia.PixelSize screen)
    {
        int strip = screen.Width * 240 / 1920;
        return new Avalonia.PixelRect(strip, 0, screen.Width - 2 * strip, screen.Height);
    }

    [RelayCommand]
    async Task OpenCameraApp()
    {
        if (_cts is not { } cts || _serial is not { } serial) return;
        CanOpenCameraApp = false;
        try { await OnAdb(() => { _adb!.StartCameraApp(serial); return 0; }, cts.Token); }
        catch (Exception e) when (e is MtpException or OperationCanceledException) { }
    }

    // ============================================================================================================ the shutter

    /// <summary>The self-timer, seconds (0 = off).</summary>
    [ObservableProperty] int _timerSeconds;
    /// <summary>Seconds left of a running self-timer (0 = none).</summary>
    [ObservableProperty] int _countdown;
    /// <summary>"Shot taken" for a moment after a shot.</summary>
    [ObservableProperty] bool _justShot;
    [ObservableProperty] int _shotsTaken;

    public bool CanShoot => HasFrame && Countdown == 0;
    public bool IsCounting => Countdown > 0;
    public string TimerLabel => TimerSeconds == 0 ? "Off" : $"{TimerSeconds} s";
    public bool IsTimerOff => TimerSeconds == 0;
    public bool IsTimer2 => TimerSeconds == 2;
    public bool IsTimer5 => TimerSeconds == 5;
    public bool IsTimer10 => TimerSeconds == 10;
    public string ShotsText => ShotsTaken == 0 ? "No photos taken yet" : Text.Count(ShotsTaken, "photo", "photos") + " taken in this session";

    partial void OnTimerSecondsChanged(int value) => Raise();
    partial void OnCountdownChanged(int value) => Raise();
    partial void OnShotsTakenChanged(int value) => OnPropertyChanged(nameof(ShotsText));

    [RelayCommand] void SetTimer(string seconds) => TimerSeconds = int.TryParse(seconds, out int s) && TimerChoices.Contains(s) ? s : 0;

    /// <summary>Takes a photo, after the self-timer when one is set. Space and the round button.</summary>
    [RelayCommand]
    public async Task Shoot()
    {
        if (!CanShoot || _cts is not { } cts) return;
        var ct = cts.Token;
        try
        {
            for (int left = TimerSeconds; left > 0; left--)
            {
                Countdown = left;
                await _delay(TimeSpan.FromSeconds(1), ct);
            }
            Countdown = 0;
            bool shot = await OnAdb(() =>
            {
                string serial = _serial ?? _adb!.Find(_status.Serial);
                _adb!.WakeScreen(serial);
                if (!_adb!.IsCameraAppInFront(serial)) return false;   // a key press must never reach another app
                _adb.PressShutter(serial);
                return true;
            }, ct);
            if (!shot) { Problem = "The L16 shows another app, so no photo was taken."; return; }
            ShotsTaken++;
            JustShot = true;
            await _delay(TimeSpan.FromSeconds(1.5), ct);
            JustShot = false;
        }
        catch (OperationCanceledException) { Countdown = 0; JustShot = false; }
        catch (MtpException e) { Countdown = 0; Problem = e.Message; }
    }

    // ============================================================================================================ what the page shows

    /// <summary>The calm card instead of the picture: no USB, no adb, or a problem.</summary>
    public bool ShowEmpty => !HasFrame;
    public string EmptyTitle =>
        !IsAvailable ? "Live view is not available here"
        : !OverUsb ? "Live view needs the USB cable"
        : Problem is not null ? "Live view is waiting for the camera"
        : "Starting the live view…";
    public string EmptyText =>
        !IsAvailable ? "Live view uses adb, which this copy of Lux does not have (the demo camera has no screen to show)."
        : !OverUsb ? "Connect the L16 with its USB cable and turn on USB debugging. Over Wi-Fi the camera does not allow remote control."
        : Problem ?? "Lux opens the camera app on the L16 and shows its screen in a moment.";

    void Raise()
    {
        OnPropertyChanged(nameof(IsRunning)); OnPropertyChanged(nameof(OverUsb)); OnPropertyChanged(nameof(CanShoot)); OnPropertyChanged(nameof(IsCounting)); OnPropertyChanged(nameof(TimerLabel));
        OnPropertyChanged(nameof(IsTimerOff)); OnPropertyChanged(nameof(IsTimer2)); OnPropertyChanged(nameof(IsTimer5)); OnPropertyChanged(nameof(IsTimer10));
        OnPropertyChanged(nameof(ShowEmpty)); OnPropertyChanged(nameof(EmptyTitle)); OnPropertyChanged(nameof(EmptyText));
        ShootCommand.NotifyCanExecuteChanged();
    }

    partial void OnProblemChanged(string? value) => Raise();
}

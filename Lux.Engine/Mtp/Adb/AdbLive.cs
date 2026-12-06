namespace Lux.Engine.Mtp.Adb;

/// <summary>Remote control of the L16's camera app (the Camera page's Live mode, beta): its screen as a picture and its shutter. Only over
/// a USB cable with USB debugging on; the L16's adbd does not listen on Wi-Fi. Every call blocks and throws <see cref="MtpException"/> with a
/// plain-language reason.</summary>
public interface ILiveCamera
{
    /// <summary>The adb serial of the camera to use: <paramref name="preferred"/> when adb lists it, else the only ready device.</summary>
    string Find(string? preferred);
    /// <summary>Turns the camera's screen on when it is off (a dark screen gives black frames); nothing when it is on.</summary>
    void WakeScreen(string serial);
    bool IsCameraAppInFront(string serial);
    void StartCameraApp(string serial);
    /// <summary>The whole screen as a PNG (1920 × 1080 on the L16; 0.5 to 2.6 s).</summary>
    byte[] Screen(string serial);
    /// <summary>Presses the shutter (the camera key, so no screen position is involved).</summary>
    void PressShutter(string serial);
}

/// <summary><see cref="ILiveCamera"/> over the adb program.</summary>
public sealed class AdbLive : ILiveCamera
{
    public const string CameraPackage = "light.co.lightcamera";

    public string Find(string? preferred)
    {
        if (Adb.Path is null)
            throw new MtpException(MtpErrorKind.Failed, 0, "Live view needs adb, the Android platform tools (on a Mac: brew install android-platform-tools).");
        var (code, text) = Adb.RunText(null, 10_000, "devices", "-l");
        if (code != 0) throw new MtpException(MtpErrorKind.Failed, code, "adb did not answer: " + text.Trim());
        return Pick(AdbBackend.ParseDeviceLines(text).ToList(), preferred);
    }

    internal static string Pick(IReadOnlyList<(string Serial, string State, string? Model)> devices, string? preferred)
    {
        var mine = devices.Where(d => d.Serial == preferred).ToList();
        var list = mine.Count > 0 ? mine : devices;
        if (list.FirstOrDefault(d => d.State == "device") is { Serial: { } s }) return s;
        if (list.Any(d => d.State == "unauthorized"))
            throw new MtpException(MtpErrorKind.Busy, 0, "Allow USB debugging on the camera: tap \"Allow\" on its screen.");
        throw new MtpException(MtpErrorKind.NotFound, 0, "The camera does not answer over USB. Turn on USB debugging on the L16 and check the cable.");
    }

    // KEYCODE_WAKEUP only wakes; unlike the power key it never turns the screen off
    public void WakeScreen(string serial) =>
        Run(serial, "Waking the camera", "shell", "dumpsys power | grep -q 'Display Power: state=ON' || input keyevent 224");

    public bool IsCameraAppInFront(string serial)
    {
        var (code, text) = Adb.RunText(serial, 10_000, "shell", "dumpsys window | grep mCurrentFocus");
        if (code != 0 && text.Length > 0 && !text.Contains("mCurrentFocus", StringComparison.Ordinal)) throw Adb.Failure("Checking the camera app", code, text);
        return text.Contains(CameraPackage + "/", StringComparison.Ordinal);
    }

    public void StartCameraApp(string serial) =>
        Run(serial, "Opening the camera app", "shell", $"monkey -p {CameraPackage} -c android.intent.category.LAUNCHER 1");

    public byte[] Screen(string serial)
    {
        var (code, bytes, err) = Adb.RunBytes(serial, 15_000, "exec-out", "screencap -p");
        if (code != 0 || bytes.Length < 8) throw Adb.Failure("Reading the camera's screen", code, err);
        return bytes;
    }

    public void PressShutter(string serial) => Run(serial, "Pressing the shutter", "shell", "input keyevent 27");

    static void Run(string serial, string what, params string[] args)
    {
        var (code, text) = Adb.RunText(serial, 15_000, args);
        if (code != 0) throw Adb.Failure(what, code, text);
    }
}

using Lux.Engine.Mtp.GPhoto2;
using Lux.Engine.Mtp.Wpd;

namespace Lux.Engine.Mtp;

/// <summary>Selects the camera-transfer backend for the current platform.</summary>
public static class MtpFactory
{
    /// <summary>adb first (an L16 with USB debugging on, on any platform), then Wi-Fi (the L16 Studio camera app), then libgphoto2 on Linux
    /// and macOS or Windows Portable Devices on Windows.</summary>
    public static IMtpBackend Backend { get; } =
        new CompositeBackend(new Adb.AdbBackend(), new Wifi.WifiBackend(), OperatingSystem.IsWindows() ? new WpdBackend() : new GPhoto2Backend());
}

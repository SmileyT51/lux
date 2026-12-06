using System.Diagnostics;

namespace Lux.Engine.Mtp.Adb;

/// <summary>Looks at the USB bus without adb: is an Android device plugged in even though adb lists none? (macOS only; elsewhere false.)</summary>
public static class UsbProbe
{
    /// <summary>True when the Mac's USB list has a device named "Android" (what the L16 calls itself).</summary>
    public static bool AndroidDevicePresent()
    {
        if (!OperatingSystem.IsMacOS()) return false;
        try
        {
            var psi = new ProcessStartInfo("/usr/sbin/ioreg", "-p IOUSB -w0") { RedirectStandardOutput = true, UseShellExecute = false };
            using var p = Process.Start(psi)!;
            string text = p.StandardOutput.ReadToEnd();
            if (!p.WaitForExit(3000)) { try { p.Kill(); } catch (InvalidOperationException) { } return false; }
            return text.Contains("+-o Android@", StringComparison.Ordinal);
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or System.ComponentModel.Win32Exception) { return false; }
    }
}

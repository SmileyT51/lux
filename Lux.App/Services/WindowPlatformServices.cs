using System.Diagnostics;
using Avalonia.Controls;
using Avalonia.Platform.Storage;

namespace Lux.App.Services;

/// <summary>Folder picker through the window's storage provider; "show file" through the system's file manager.</summary>
public sealed class WindowPlatformServices : IPlatformServices
{
    public Window? Window { get; set; }

    public async Task<string?> PickFolderAsync(string title)
    {
        if (Window?.StorageProvider is not { CanPickFolder: true } sp) return null;
        var result = await sp.OpenFolderPickerAsync(new FolderPickerOpenOptions { Title = title, AllowMultiple = false });
        return result.Count > 0 ? result[0].TryGetLocalPath() : null;
    }

    public void Reveal(string path)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{path}\"") { UseShellExecute = false });
            else
            {
                var dir = File.Exists(path) ? Path.GetDirectoryName(path)! : Directory.Exists(path) ? path : Path.GetDirectoryName(path)!;
                if (!Directory.Exists(dir)) return;
                Process.Start(new ProcessStartInfo(OperatingSystem.IsMacOS() ? "open" : "xdg-open", $"\"{dir}\"") { UseShellExecute = false });
            }
        }
        catch (Exception) { /* no file manager: nothing to show */ }
    }
}

/// <summary>
/// The number of new captures on the connected camera as the badge of Lux's icon in the macOS Dock ("38"), cleared when there are none or no
/// camera is open. Avalonia has no Dock badge, so it is AppKit's <c>[[NSApp dockTile] setBadgeLabel:]</c> through the Objective-C runtime.
/// The app wires it up (never the headless tests, whose UI thread is not the main thread AppKit wants); elsewhere, or if AppKit refuses, it
/// does nothing.
/// </summary>
public static class DockBadge
{
    const string ObjC = "/usr/lib/libobjc.A.dylib";
    [System.Runtime.InteropServices.DllImport(ObjC)] static extern IntPtr objc_getClass(string name);
    [System.Runtime.InteropServices.DllImport(ObjC)] static extern IntPtr sel_registerName(string name);
    [System.Runtime.InteropServices.DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr Send(IntPtr receiver, IntPtr selector);
    [System.Runtime.InteropServices.DllImport(ObjC, EntryPoint = "objc_msgSend")] static extern IntPtr Send(IntPtr receiver, IntPtr selector, IntPtr arg);
    [System.Runtime.InteropServices.DllImport(ObjC, EntryPoint = "objc_msgSend")]
    static extern IntPtr Send(IntPtr receiver, IntPtr selector, [System.Runtime.InteropServices.MarshalAs(System.Runtime.InteropServices.UnmanagedType.LPUTF8Str)] string arg);

    /// <summary>Keep the badge in step with the camera's status (on the UI thread).</summary>
    public static void Follow(Lux.Library.ICameraService camera)
    {
        if (!OperatingSystem.IsMacOS()) return;
        int? shown = null;
        void Update()
        {
            var st = camera.Status;
            int? n = st.IsOpen && st.New > 0 ? st.New : null;
            if (n == shown) return;
            shown = n;
            Set(n?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        camera.StatusChanged += (_, _) => Avalonia.Threading.Dispatcher.UIThread.Post(Update);
        Avalonia.Threading.Dispatcher.UIThread.Post(Update);
    }

    static void Set(string? label)
    {
        try
        {
            IntPtr app = Send(objc_getClass("NSApplication"), sel_registerName("sharedApplication"));
            IntPtr tile = app == IntPtr.Zero ? IntPtr.Zero : Send(app, sel_registerName("dockTile"));
            if (tile == IntPtr.Zero) return;
            IntPtr text = label is null ? IntPtr.Zero : Send(objc_getClass("NSString"), sel_registerName("stringWithUTF8String:"), label);
            Send(tile, sel_registerName("setBadgeLabel:"), text);
        }
        catch (Exception e) when (e is DllNotFoundException or EntryPointNotFoundException) { }
    }
}

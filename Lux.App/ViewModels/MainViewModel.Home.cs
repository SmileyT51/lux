using CommunityToolkit.Mvvm.Input;
using Lux.App.Services;
using Lux.Library;

namespace Lux.App.ViewModels;

/// <summary>A camera preview on the Home page's camera card (the Camera page's preview cache, by capture key).</summary>
public sealed record HomeCameraThumb(string Key, int Rotation);

/// <summary>The Home page: the start screen. It says what the user can do now: import from the camera, add a folder, bring Lumen edits,
/// continue with recent photos.</summary>
public sealed partial class MainViewModel
{
    public string Greeting => DateTime.Now.Hour switch { < 12 => "Good morning", < 18 => "Good afternoon", _ => "Good evening" };

    public string HomeSubtitle =>
        HomeCameraNew ? $"Your L16 has {Text.Count(_homeNew, "new photo", "new photos")}. Bring them in, then refocus and play with depth."
        : !IsFirstRun && _stats.Captures > 0 ? $"Your library has {Text.Count(_stats.Captures, "photo", "photos")}. Pick one up again, or add more."
        : "Add your Light L16 photos to get started.";

    public string HomeBrowseText => OperatingSystem.IsMacOS() ? "browse your Mac" : "browse your computer";

    // ---- the camera card: a snapshot taken when the camera's state changes, not in the getters (the status bar re-reads them often)

    int _homeNew, _homeDays;
    long _homeBytes;
    HomeCameraThumb? _homeBackground;
    IReadOnlyList<HomeCameraThumb> _homeThumbs = Array.Empty<HomeCameraThumb>();

    /// <summary>The camera is listed and holds captures not in the library (only when listed: while listing, counts and sizes are partial).</summary>
    public bool HomeCameraNew => Camera.Status.State == CameraState.Connected && _homeNew > 0;
    public bool HomeCameraNoNew => Camera.Status.IsOpen && !HomeCameraNew;
    public bool HomeNoCamera => !Camera.Status.IsOpen;
    public string HomeCameraPill => $"{Camera.Status.DeviceName ?? "Light L16"} · connected";
    public string HomeHeroTitle =>
        HomeCameraNew ? $"{Text.Count(_homeNew, "new photo", "new photos")}\nready to import"
        : Camera.Status.State is CameraState.Connecting or CameraState.Busy or CameraState.Error ? CameraDeviceStatus.Describe(Camera.Status)
        : HomeNoCamera ? "Connect your L16"
        : Camera.Status.State == CameraState.Connected ? "All photos from your L16 are in the library" : "Reading your L16…";
    public string HomeHeroLine =>
        HomeCameraNew ? $"From {Text.Count(_homeDays, "day", "days")} · {Text.Mb(_homeBytes)} · the camera stays untouched."
        : Camera.Status.State is CameraState.Connecting or CameraState.Busy or CameraState.Error ? "Lux tries again in a moment. The Camera page says more."
        : HomeNoCamera ? "Plug it in by USB, or turn on Wi-Fi transfer on the camera."
        : Camera.Status.State == CameraState.Connected ? $"{Text.Count(Camera.Status.Captures, "photo", "photos")} on the camera, nothing new."
        : "Lux is listing the photos on the camera.";
    public string HomeImportAllText => $"Import all {Text.Number(_homeNew)}";
    public HomeCameraThumb? HomeBackground => HomeCameraNew ? _homeBackground : null;
    public IReadOnlyList<HomeCameraThumb> HomeThumbs => HomeCameraNew ? _homeThumbs : Array.Empty<HomeCameraThumb>();
    public string? HomeMoreText => HomeCameraNew && _homeNew - 1 - _homeThumbs.Count is > 0 and var more ? "+" + Text.Number(more) : null;

    void RaiseHomeCamera()
    {
        var fresh = _s.Camera.Captures.Where(c => !c.InLibrary).ToList();
        _homeNew = fresh.Count;
        _homeDays = fresh.Select(c => c.Day).Distinct().Count();
        _homeBytes = fresh.Sum(c => Math.Max(0, c.Size));
        bool held = _s.Library.Settings.ShowPhotosAsHeld;
        var newest = fresh.Where(c => c.PreviewFile != null).OrderByDescending(c => c.Modified).Take(3)
            .Select(c => new HomeCameraThumb(c.Key, held && c.HeldDegrees is 90 or 180 or 270 ? c.HeldDegrees.Value : 0)).ToList();
        _homeBackground = newest.FirstOrDefault();
        _homeThumbs = newest.Skip(1).ToList();
        foreach (var n in new[] { nameof(HomeCameraNew), nameof(HomeCameraNoNew), nameof(HomeNoCamera), nameof(HomeCameraPill), nameof(HomeHeroTitle),
                                  nameof(HomeHeroLine), nameof(HomeImportAllText), nameof(HomeBackground), nameof(HomeThumbs), nameof(HomeMoreText), nameof(HomeSubtitle) })
            OnPropertyChanged(n);
    }

    void RaiseHomeLibrary() => OnPropertyChanged(nameof(HomeSubtitle));

    /// <summary>"Import all": the Camera page with every new capture selected, and the import started with the page's destination and
    /// options. A problem with the destination (no space, not writable) stays on the Camera page for the user to see.</summary>
    [RelayCommand]
    async Task ImportAll()
    {
        CurrentPage = Page.Camera;
        Camera.SelectAllNew();
        await Camera.UpdatePlanAsync().ConfigureAwait(true);
        if (Camera.CanImport) Camera.ImportCommand.Execute(null);
    }

    // ---- continue editing

    IReadOnlyList<CaptureItemViewModel> _homeRecent = Array.Empty<CaptureItemViewModel>();
    /// <summary>The newest captures (the library keeps no time of the last edit, so: capture time).</summary>
    public IReadOnlyList<CaptureItemViewModel> HomeRecent => _homeRecent;
    public bool HasHomeRecent => _homeRecent.Count > 0;

    async Task RefreshRecentAsync()
    {
        var page = await _s.Library.QueryAsync(new CaptureQuery { Sort = CaptureSort.CaptureTime, Descending = true, Limit = 5 }).ConfigureAwait(true);
        _homeRecent = page.Items.Select(i => Library.Items.FirstOrDefault(v => v.Id == i.Id) ?? new CaptureItemViewModel(i, Queue)).ToList();
        OnPropertyChanged(nameof(HomeRecent)); OnPropertyChanged(nameof(HasHomeRecent));
    }

    [RelayCommand] void OpenRecent(CaptureItemViewModel item) => OpenInDevelop(item);
}

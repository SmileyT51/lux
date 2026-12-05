using System.Diagnostics;
using Lux.App.Fake;
using Lux.App.Services;
using Lux.Library;
using Lux.Library.Camera;
using SkiaSharp;
using Xunit;
using Xunit.Abstractions;

namespace Lux.App.Tests;

/// <summary>
/// The camera's preview JPEG as the first picture of a capture: the import copies it beside the copy under the copy's name (also when a name
/// clash gives the copy a "-2"), and the library answers a capture without a thumbnail of its own with a provisional one made from it at once,
/// never stored, replaced by the rendered one when that is made. The real-library part uses a copy of a local sample under the test output
/// folder and is skipped where the sample is not there.
/// </summary>
public sealed class CameraPreviewThumbnailTests
{
    readonly ITestOutputHelper _out;
    public CameraPreviewThumbnailTests(ITestOutputHelper output) => _out = output;

    static string Fresh(string name)
    {
        var dir = Path.Combine(AppContext.BaseDirectory, "preview-thumbs", name);
        if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        Directory.CreateDirectory(dir);
        return dir;
    }

    static async Task<bool> Until(Func<bool> cond, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs) { if (cond()) return true; await Task.Delay(50); }
        return cond();
    }

    [Fact]
    public async Task Import_copies_the_camera_preview_beside_each_capture_under_the_same_name()
    {
        string dest = Path.Combine(Fresh("import"), "Light");
        using var lib = new FakeLibrary(new FakeLibraryOptions { SeedJobs = false, AutoTick = false });
        var fc = new FakeCamera(new FakeCameraOptions { SmallFiles = true }, lib);
        using var svc = new CameraService(lib, new FakeMtpBackend(fc), new CameraServiceOptions { StartPolling = false, ReadHeldTurn = false });
        svc.Poll();
        Assert.True(await Until(() => svc.Status.State == CameraState.Connected, 15_000));
        var pick = svc.Captures.Where(c => !c.InLibrary && c.PreviewFile != null).Take(2).ToList();
        Assert.Equal(2, pick.Count);
        // a different file of the same name is already there: the copy becomes "-2", and so does its preview
        Directory.CreateDirectory(dest);
        File.WriteAllBytes(Path.Combine(dest, pick[1].FileName), new byte[5]);

        long id = svc.StartImport(pick, new CameraImportOptions(dest, false, CameraAfterImport.CopyOnly));
        lib.FakeJobs.Tick(0.1);
        Assert.True(await Until(() => lib.Jobs.Get(id)?.IsFinished ?? true, 30_000));
        var done = lib.Jobs.Get(id)!;
        Assert.Equal(JobState.Done, done.State);

        string a = Path.Combine(dest, pick[0].FileName), b = Path.Combine(dest, pick[1].Name + "-2.lri");
        Assert.Equal(new[] { a, b }.Order(), done.ResultFiles.Order());
        foreach (var lri in new[] { a, b })
        {
            string jpg = Path.ChangeExtension(lri, ".jpg");
            Assert.True(File.Exists(jpg), jpg);
            using var bmp = SKBitmap.Decode(jpg);
            Assert.NotNull(bmp);
        }
        Assert.False(File.Exists(Path.Combine(dest, pick[1].Name + ".jpg")));   // the clashing file gets no preview of another capture
        Assert.Empty(Directory.EnumerateFiles(dest, "*.part"));
        Assert.Equal(2, fc.CaptureReads);

        // again: everything is there, nothing is read twice, the previews are kept as they are
        int previews = fc.PreviewReads;
        long again = svc.StartImport(pick, new CameraImportOptions(dest, false, CameraAfterImport.CopyOnly));
        lib.FakeJobs.Tick(0.1);
        Assert.True(await Until(() => lib.Jobs.Get(again)?.IsFinished ?? true, 30_000));
        Assert.Equal(JobState.Done, lib.Jobs.Get(again)!.State);
        Assert.Equal(previews, fc.PreviewReads);
        Assert.Equal(2, fc.CaptureReads);
    }

    [Fact]
    public async Task A_capture_with_the_camera_jpg_beside_it_shows_it_at_once_until_its_own_thumbnail_is_made()
    {
        var sample = new[] { Path.Combine(Paths.Captures, "L16_01858.lri"), Path.Combine(Fix1.Workspace, "Light", "L16_01858.lri") }.FirstOrDefault(File.Exists);
        if (sample is null) { _out.WriteLine("no local sample: skipped"); return; }
        string root = Fresh("library");
        string photos = Path.Combine(root, "photos");
        Directory.CreateDirectory(photos);
        File.Copy(sample, Path.Combine(photos, "L16_01858.lri"));
        // a stand-in for the camera's JPEG: plain red, 800 × 600
        using (var bmp = new SKBitmap(800, 600))
        {
            bmp.Erase(SKColors.Red);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Jpeg, 90);
            File.WriteAllBytes(Path.Combine(photos, "L16_01858.jpg"), data.ToArray());
        }

        await using var lib = LuxLibrary.Open(new LibraryOpenOptions
        {
            DatabasePath = Path.Combine(root, "lib", "library.luxlib"), WatchFolders = false, MakeThumbnailsAfterScan = false, ShrinkPreview = CameraPreviews.Shrink,
        });
        lib.Settings.AnalyseNewCaptures = false;
        var folder = await lib.AddFolderAsync(photos);
        if (folder.ScanJobId is long scan) await lib.Jobs.WaitAsync(scan);
        string id = (await lib.QueryAsync(new CaptureQuery { Limit = 5 })).Items.Single().Id;
        int changes = 0;
        lib.CapturesChanged += (_, e) => { if (e.Reset || e.Changed.Contains(id) || e.Added.Contains(id)) Interlocked.Increment(ref changes); };

        // at once, with the queue paused (no render can happen): the provisional one from the JPEG, marked stale, not stored
        lib.Jobs.PauseAll();
        var sw = Stopwatch.StartNew();
        var first = await lib.GetThumbnailAsync(id);
        sw.Stop();
        _out.WriteLine($"provisional in {sw.ElapsedMilliseconds} ms");
        Assert.NotNull(first);
        Assert.True(first!.IsStale);
        Assert.Equal((CameraPreviews.Width, 360), (first.Width, first.Height));
        using (var p = SKBitmap.Decode(first.Data))
        {
            Assert.Equal(first.Width, p.Width);
            var c = p.GetPixel(p.Width / 2, p.Height / 2);
            Assert.True(c.Red > 200 && c.Green < 60 && c.Blue < 60, c.ToString());
        }
        Assert.Null(lib.TryGetStoredThumbnail(id));
        Assert.False(lib.Get(id)!.HasThumbnail);

        lib.Jobs.ResumeAll();
        // the rendered one is made in the background, raises the change the browse views refresh on, and replaces it
        Assert.True(await Until(() => lib.Get(id)!.HasThumbnail, 180_000), "the rendered thumbnail was made");
        Assert.True(await Until(() => Volatile.Read(ref changes) > 0, 5_000), "a change was raised");
        var stored = lib.TryGetStoredThumbnail(id);
        Assert.NotNull(stored);
        Assert.False(stored!.IsStale);
        var now = await lib.GetThumbnailAsync(id);
        Assert.False(now!.IsStale);
        Assert.Equal(stored.Data, now.Data);
        Assert.NotEqual(first.Data, now.Data);
        Assert.True(lib.Get(id)!.ThumbnailCurrent);
        _out.WriteLine($"rendered {now.Width} × {now.Height}");
    }
}

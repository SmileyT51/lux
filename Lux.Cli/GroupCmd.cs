using System.Diagnostics;
using System.Globalization;
using Lux.Engine.Pipeline.Export;
using Lux.Engine.Pipeline.Group;
using Lux.Engine.Pipeline.Parallax;

namespace Lux.Cli;

/// <summary>
/// `group &lt;lri…&gt;` — register several captures of one scene to each other (<see cref="GroupRegistration"/>) and write the group
/// file. `--formats group-sweep` also writes an aligned sweep through the registered captures (<see cref="GroupSweep"/>) with the
/// writers that `animate` uses.
/// </summary>
internal static class GroupCmd
{
    const string SweepFormat = "group-sweep";

    public static int Run(List<string> files, Options o)
    {
        if (files.Count < 2) { Console.Error.WriteLine("error: group needs two or more captures"); return 2; }
        bool sweep = false;
        foreach (string f in (o.Formats ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (f.ToLowerInvariant() != SweepFormat) { Console.Error.WriteLine($"error: --formats for group takes {SweepFormat} (not '{f}')"); return 2; }
            sweep = true;
        }
        if (o.OutFile is not null) { Console.Error.WriteLine("error: group names its files <first capture>_group.<ext>; use -o <dir>"); return 2; }
        string container = o.AnimContainer ?? "gif";
        bool video = container is "mp4" or "webm";
        if (!video && !AnimationEncoder.TryParse(container, out _)) { Console.Error.WriteLine("error: --anim-container must be gif, apng, webp, mp4 or webm"); return 2; }
        string? ffmpeg = video ? VideoEncoder.FindFfmpeg() : null;
        if (sweep && video && ffmpeg is null) { Console.Error.WriteLine("error: MP4 and WebM are written by ffmpeg, which is not installed (GIF, APNG and WebP need nothing extra). Nothing has been written."); return 2; }
        if (o.AnimLoop is not null and not ("pingpong" or "forward")) { Console.Error.WriteLine("error: --anim-loop must be pingpong or forward"); return 2; }
        if (o.AnimGifDither is not null and not ("ordered" or "diffusion" or "none")) { Console.Error.WriteLine("error: --anim-gif-dither must be ordered, diffusion or none"); return 2; }
        if (o.AnimGifPalette is not null and not ("global" or "frame")) { Console.Error.WriteLine("error: --anim-gif-palette must be global or frame"); return 2; }
        double? convergeMm = null;   // null = the median depth of the scene
        if (o.AnimConverge is { } gc && gc != "auto")
        {
            if (double.TryParse(gc, NumberStyles.Float, CultureInfo.InvariantCulture, out double meters) && meters > 0) convergeMm = meters * 1000;
            else { Console.Error.WriteLine("error: --anim-converge must be auto or a distance in meters"); return 2; }
        }

        int threads = o.RenderThreads ?? Environment.ProcessorCount;
        Lux.Engine.Pipeline.BayerFusion.BlockFlow.Threads = threads;
        string first = Path.GetFileNameWithoutExtension(files[0]);
        string outDir = o.OutDirectory ?? Path.Combine(Path.GetDirectoryName(files[0]) ?? ".", "lux_group");
        bool verbose = Environment.GetEnvironmentVariable("LUX_VERBOSE") == "1";
        Console.WriteLine($"lux-light group: {files.Count} captures -> {outDir}");
        var options = new GroupOptions();
        var total = Stopwatch.StartNew();
        var members = new List<GroupMember>();
        try
        {
            for (int i = 0; i < files.Count; i++)
            {
                string path = files[i], stem = Path.GetFileNameWithoutExtension(path);
                var sw = Stopwatch.StartNew();
                Action<string>? log = verbose ? m => Console.Error.WriteLine($"  [{stem}] {m}") : null;
                var ctx = new Lux.Store.StoreCaptureContext(path);
                using var s = CaptureSession.Open(path, new SessionOptions
                {
                    Context = ctx, Threads = threads, KeepGeometry = !o.NoCache, UseCache = !o.NoCache, DisplayCacheBytes = 0, Log = log,
                });
                var m = CaptureGroup.Load(s, options, ctx.Context.ContentHash);
                members.Add(m);
                Progress.Line(i + 1, files.Count, string.Format(CultureInfo.InvariantCulture, "{0}  {1} mm, {2} features, blur {3:0.00} px ({4:F1}s)",
                    stem, m.FocalLengthMm, m.View.Features.Count, m.View.BlurSigma, sw.Elapsed.TotalSeconds));
            }
            var swr = Stopwatch.StartNew();
            int pairs = files.Count * (files.Count - 1) / 2;
            var result = GroupRegistration.Run(members.Select(m => m.View).ToList(), options, threads,
                verbose ? m => Console.Error.WriteLine("  " + m) : null,
                (done, all) => { if (!verbose && (done == all || done % Math.Max(1, all / 10) == 0)) Progress.Line(done, all, "pairs registered"); });
            Directory.CreateDirectory(outDir);
            string groupFile = Path.Combine(outDir, first + "_group.json");
            File.WriteAllText(groupFile, CaptureGroup.GroupFile(members, result));
            Console.WriteLine();
            foreach (string line in CaptureGroup.Table(result)) Console.WriteLine("  " + line);
            Console.WriteLine();
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "  {0} of {1} captures registered, {2} pairs, {3} points ({4} in three or more captures), median error {5:0.00} px ({6:F1}s)",
                result.RegisteredCount, files.Count, pairs, result.Points, result.LongPoints, result.ReprojectionMedian, swr.Elapsed.TotalSeconds));
            Console.WriteLine("  " + result.ScaleNote());
            Console.WriteLine($"  {first} -> {Path.GetFileName(groupFile)}");
            if (sweep)
            {
                if (result.RegisteredCount < 2) Console.WriteLine($"  {SweepFormat}: not written, no captures are registered");
                else WriteSweep(members, result, options, o, convergeMm, container, video, ffmpeg, outDir, first, threads);
            }
            Console.WriteLine($"  total {total.Elapsed.TotalSeconds:F1}s");
            return result.RegisteredCount >= 2 ? 0 : 1;
        }
        catch (Exception ex) when (ex is ExportRequestException or InvalidOperationException or IOException)
        {
            Console.Error.WriteLine($"  group FAILED: {ex.Message}");
            if (verbose) Console.Error.WriteLine(ex);
            return 1;
        }
    }

    static void WriteSweep(List<GroupMember> members, GroupResult result, GroupOptions options, Options o, double? convergeMm, string container, bool video,
                           string? ffmpeg, string outDir, string first, int threads)
    {
        var sw = Stopwatch.StartNew();
        double hold = convergeMm ?? CaptureGroup.MedianDistanceMm(members[result.Reference], options);
        var r = GroupSweep.Render(CaptureGroup.SweepViews(members, result), new SweepOptions { LongEdge = o.AnimSize ?? 1040, ConvergeMm = hold }, threads);
        bool pingPong = o.AnimLoop != "forward";
        var played = pingPong ? Animation.Boomerang(r.Frames) : r.Frames;
        int ms = Math.Max(10, o.AnimMs ?? 120);
        var delays = Enumerable.Repeat(ms, played.Count).ToArray();
        string ext = video ? VideoEncoder.Extension(container == "mp4" ? VideoContainer.Mp4 : VideoContainer.WebM)
                           : AnimationEncoder.Extension(AnimationEncoder.TryParse(container, out var cc) ? cc : AnimationContainer.Gif);
        string file = Path.Combine(outDir, $"{first}_{SweepFormat}{ext}");
        long bytes;
        if (video) bytes = VideoEncoder.Write(file, container == "mp4" ? VideoContainer.Mp4 : VideoContainer.WebM, played, ms, o.AnimRepeat ?? 0, default, ffmpeg);
        else
        {
            var enc = new AnimationEncodeOptions
            {
                Loops = o.AnimRepeat ?? 0, FrameDifferencing = !o.AnimNoDiff,
                GifDither = o.AnimGifDither switch { "none" => GifDither.None, "diffusion" => GifDither.Diffusion, _ => GifDither.Ordered },
                GifPalette = o.AnimGifPalette == "frame" ? GifPalette.PerFrame : GifPalette.Global,
            };
            AnimationEncoder.TryParse(container, out var c);
            bytes = AnimationEncoder.WriteFile(file, c, played, delays, enc).Bytes;
        }
        if (o.AnimKeepFrames is { } keep)
        {
            Directory.CreateDirectory(keep);
            for (int k = 0; k < r.Frames.Count; k++) Png.Write(Path.Combine(keep, $"{first}_{SweepFormat}_{k:D3}.png"), r.Frames[k]);
        }
        string held = string.Format(CultureInfo.InvariantCulture, "{0:0.0} m", hold / 1000);
        Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "  {0}: {1} frames over {2:0} mm, {3}x{4}, {5} holds its place ({6})",
            SweepFormat, r.Frames.Count, r.PathMm[^1], r.Crop.W, r.Crop.H, held, string.Join(" ", r.Order.Select(Path.GetFileNameWithoutExtension))));
        if (Environment.GetEnvironmentVariable("LUX_VERBOSE") == "1")
            Console.Error.WriteLine("  row shifts (middle row, top to bottom), px: " + string.Join("  ", r.Settle.Select(t => string.Format(CultureInfo.InvariantCulture, "{0:+0.0;-0.0} {1:+0.0;-0.0}", t.Shift, t.Shear))));
        Console.WriteLine($"  {first} -> {Path.GetFileName(file)} ({bytes / 1e6:F2} MB, {sw.Elapsed.TotalSeconds:F1}s)");
    }
}

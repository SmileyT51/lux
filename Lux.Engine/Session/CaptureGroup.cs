using System.Globalization;
using System.Reflection;
using System.Text;
using System.Text.Json;
using Lux.Engine.Pipeline.Export;
using Lux.Engine.Pipeline.Group;
using Lux.Engine.Pipeline.Parallax;

namespace Lux.Engine.Session;

/// <summary>One capture of a group, loaded for registration: the view the registration works on and the picture it came from.</summary>
public sealed class GroupMember
{
    public required string Path { get; init; }
    /// <summary>The SHA-256 of the capture file, as lower-case hex (empty when the caller gives none).</summary>
    public string ContentHash { get; init; } = "";
    public required GroupView View { get; init; }
    /// <summary>The picture that was matched.</summary>
    public required Rgba Picture { get; init; }
    public required int FocalLengthMm { get; init; }
}

/// <summary>
/// A capture group: several captures of one scene, registered to each other
/// (<see cref="GroupRegistration"/>). This class loads what the registration needs from each capture and writes the group
/// file.
/// <para>The registration matches the merged picture of export level 2 (2000 to 2600 pixels wide), rendered as the
/// JPG export renders it, against the capture's own depth map on the same grid. The picture needs only the reference
/// lens, and the depth map comes from the analysis, which the analysis cache keeps. Saved edits of a capture (crop,
/// rotation, tone, depth edits) are not used: the registration needs the capture as recorded.</para>
/// </summary>
public static class CaptureGroup
{
    /// <summary>The export level of the matched picture.</summary>
    public const int MatchLevel = 2;
    /// <summary>The version of the registration method. It changes when the same captures can give another result.</summary>
    public const int RegistrationVersion = 1;

    /// <summary>Load one capture for registration: the level-2 picture, its features, its blur, the depth map on the same
    /// grid and the camera of the picture. Runs the capture's analysis when the analysis cache does not hold it.</summary>
    public static GroupMember Load(CaptureSession s, GroupOptions o, string contentHash = "", CancellationToken cancel = default)
    {
        s.EnsureAnalysisAsync(cancel).GetAwaiter().GetResult();
        var es = s.PrepareExportSession(new ExportRequest
        {
            Formats = Array.Empty<ExportImageFormat>(), Level = MatchLevel, UseSavedEdits = false, DepthEffectNeedsDepth = true,
        }, cancel);
        var src = es.ParallaxSource();
        var g = src.Geometry;
        int refId = (int)s.Lri.Modules[s.Lri.ReferenceModule].Module.Id;
        var k = es.Registration().Pairs[refId].First.K;
        // the view camera is in module pixels; the picture is a window of the canvas, which is the module frame enlarged
        double e = g.ExportToCanvas, cf = g.CanvasFactor;
        var camera = new Pinhole(k[0] * cf / e, ((k[2] + 0.5) * cf - g.Origin0.X) / e - 0.5, ((k[5] + 0.5) * cf - g.Origin0.Y) / e - 0.5);
        int threads = s.Options.Threads;
        var gray = GroupImage.Luma(src.Colour);
        var features = ScaleSpaceFeatures.Detect(gray, src.W, src.H, o.Features, threads);
        var view = new GroupView
        {
            Name = System.IO.Path.GetFileName(s.Path), Width = src.W, Height = src.H, Camera = camera, Features = features, Depth = src.Depth.V,
            BlurSigma = Sharpness.BlurSigma(gray, src.W, src.H, threads),
        };
        view.PrepareDepth(o.MinDepthMm, o.MaxDepthMm);
        return new GroupMember { Path = s.Path, ContentHash = contentHash, View = view, Picture = src.Colour, FocalLengthMm = s.Info.FocalLengthMm };
    }

    /// <summary>The registered captures of a result as the views of a sweep, in input order.</summary>
    public static List<SweepView> SweepViews(IReadOnlyList<GroupMember> members, GroupResult result)
    {
        var list = new List<SweepView>();
        for (int i = 0; i < members.Count; i++)
            if (result.Captures[i].Registered)
                list.Add(new SweepView(result.Captures[i].Name, members[i].Picture, members[i].View.Camera, result.Captures[i].Pose!, members[i].View.Depth));
        return list;
    }

    /// <summary>The distance that an aligned sweep holds in place by default: the median of the usable depths of a capture,
    /// in millimeters.</summary>
    public static double MedianDistanceMm(GroupMember m, GroupOptions o)
    {
        var d = m.View.Depth;
        var v = new List<double>();
        for (int i = 0; i < d.Length; i += 7) if (d[i] > o.MinDepthMm && d[i] < o.MaxDepthMm) v.Add(d[i]);
        if (v.Count == 0) return o.MaxDepthMm;
        v.Sort();
        return v[v.Count / 2];
    }

    static string EngineVersion()
    {
        string? info = typeof(CaptureGroup).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (info is null) return typeof(CaptureGroup).Assembly.GetName().Version?.ToString() ?? "";
        int plus = info.IndexOf('+');
        return plus >= 0 ? info[..plus] : info;
    }

    static string PairStatusText(PairStatus s) => s switch
    {
        PairStatus.Accepted => "accepted",
        PairStatus.TooFewMatches => "too few matches",
        PairStatus.TooFar => "moved too far for this version",
        PairStatus.DifferentZoom => "different zoom across a baseline",
        PairStatus.Inconsistent => "inconsistent with the group",
        PairStatus.Unconfirmed => "pose not confirmed",
        _ => "not tried",
    };

    /// <summary>
    /// The group file as JSON text: the engine version, each capture with its file name, content hash, status, reason and
    /// pose, the evidence of each pair, and a note on the scale. The pose of a registered capture is the rotation from the
    /// group frame to its camera frame (row-major 3×3) and the camera position in the group frame in meters. The group
    /// frame is the camera frame of the first registered capture: x to the right, y down, z forward. The text is the same
    /// for the same captures on every platform.
    /// </summary>
    public static string GroupFile(IReadOnlyList<GroupMember> members, GroupResult result)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            w.WriteString("format", "lux-capture-group");
            w.WriteString("engine", EngineVersion());
            w.WriteNumber("registration_version", RegistrationVersion);
            w.WriteStartObject("group");
            w.WriteNumber("captures", members.Count);
            w.WriteNumber("registered", result.RegisteredCount);
            if (result.Reference >= 0) w.WriteString("reference", result.Captures[result.Reference].Name); else w.WriteNull("reference");
            w.WriteString("frame", "the camera frame of the reference capture: x right, y down, z forward");
            w.WriteNumber("points", result.Points);
            w.WriteNumber("points_in_three_or_more", result.LongPoints);
            w.WriteNumber("measurements", result.Measurements);
            w.WriteNumber("reprojection_px", result.ReprojectionMedian);
            w.WriteString("scale_note", result.ScaleNote());
            w.WriteNumber("matched_level", MatchLevel);
            w.WriteEndObject();
            w.WriteStartArray("captures");
            for (int i = 0; i < members.Count; i++)
            {
                var c = result.Captures[i]; var m = members[i];
                w.WriteStartObject();
                w.WriteString("file", c.Name);
                w.WriteString("sha256", m.ContentHash);
                w.WriteString("status", c.Registered ? "registered" : "refused");
                if (c.Registered) w.WriteNull("reason"); else w.WriteString("reason", c.ReasonText);
                if (c.Pose is { } pose)
                {
                    w.WriteStartArray("rotation"); foreach (double v in pose.R) w.WriteNumberValue(v); w.WriteEndArray();
                    w.WriteStartArray("position_m"); foreach (double v in c.PositionMeters()!) w.WriteNumberValue(v); w.WriteEndArray();
                }
                else { w.WriteNull("rotation"); w.WriteNull("position_m"); }
                w.WriteNumber("focal_length_mm", m.FocalLengthMm);
                w.WriteStartObject("picture");
                w.WriteNumber("width", m.View.Width); w.WriteNumber("height", m.View.Height);
                w.WriteNumber("focal_px", m.View.Camera.F); w.WriteNumber("center_x", m.View.Camera.Cx); w.WriteNumber("center_y", m.View.Camera.Cy);
                w.WriteEndObject();
                w.WriteNumber("blur_sigma_px", c.BlurSigma);
                w.WriteNumber("features", c.Features);
                w.WriteNumber("group_points", c.GroupPoints);
                w.WriteNumber("reprojection_px", c.GroupError);
                w.WriteNumber("depth_scale", c.DepthScale);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteStartArray("pairs");
            foreach (var p in result.Pairs)
            {
                w.WriteStartObject();
                w.WriteString("a", result.Captures[p.A].Name);
                w.WriteString("b", result.Captures[p.B].Name);
                w.WriteString("status", PairStatusText(p.Status));
                w.WriteNumber("matches", p.Matches);
                w.WriteNumber("matches_with_depth", p.MatchesWithDepth);
                w.WriteNumber("pose_inliers", p.PoseInliers);
                w.WriteNumber("pose_inliers_reverse", p.PoseInliersReverse);
                w.WriteString("start", p.Bootstrap);
                w.WriteNumber("epipolar_inliers", p.Support);
                w.WriteBoolean("confirmed", p.Confirmed);
                w.WriteNumber("guided_matches", p.GuidedMatches);
                w.WriteNumber("points", p.Points);
                w.WriteNumber("points_kept", p.AdjustedPoints);
                w.WriteNumber("reprojection_px", p.ReprojectionMedian);
                if (p.Pose is not null) { w.WriteNumber("baseline_mm", p.BaselineMm); w.WriteNumber("rotation_deg", p.RotationDeg); }
                else { w.WriteNull("baseline_mm"); w.WriteNull("rotation_deg"); }
                if (p.GroupPositionDifferenceMm is double dm) w.WriteNumber("difference_to_group_mm", dm); else w.WriteNull("difference_to_group_mm");
                if (p.GroupRotationDifferenceDeg is double dd) w.WriteNumber("difference_to_group_deg", dd); else w.WriteNull("difference_to_group_deg");
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray()) + "\n";
    }

    /// <summary>One line for each capture: status, position in millimeters, turn in degrees, or the reason.</summary>
    public static List<string> Table(GroupResult result)
    {
        var inv = CultureInfo.InvariantCulture;
        int wide = Math.Max(7, result.Captures.Max(c => c.Name.Length));
        var lines = new List<string> { string.Format(inv, "{0}  {1,-10}  {2,9} {3,9} {4,9}  {5,7}  {6,6}  {7,5}  {8}", "capture".PadRight(wide), "status", "x mm", "y mm", "z mm", "turn °", "points", "px", "reason") };
        foreach (var c in result.Captures)
        {
            if (c.Pose is { } p)
            {
                var pos = p.Center();
                lines.Add(string.Format(inv, "{0}  {1,-10}  {2,9:0.0} {3,9:0.0} {4,9:0.0}  {5,7:0.00}  {6,6}  {7,5:0.00}  ", c.Name.PadRight(wide), "registered", pos[0], pos[1], pos[2], p.RotationDegrees(), c.GroupPoints, c.GroupError).TrimEnd());
            }
            else
                lines.Add(string.Format(inv, "{0}  {1,-10}  {2,9} {3,9} {4,9}  {5,7}  {6,6}  {7,5}  {8}", c.Name.PadRight(wide), "refused", "-", "-", "-", "-", "-", "-", c.ReasonText));
        }
        return lines;
    }
}

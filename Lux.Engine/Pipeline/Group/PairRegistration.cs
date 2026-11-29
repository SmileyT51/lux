using System.Globalization;

namespace Lux.Engine.Pipeline.Group;

/// <summary>Settings of the group registration. Pixel values are in pixels of the matched picture.</summary>
public sealed record GroupOptions
{
    public FeatureOptions Features { get; init; } = new();
    /// <summary>A match is kept when its nearest descriptor is closer than this times the second nearest.</summary>
    public double MatchRatio { get; init; } = 0.8;
    /// <summary>Reprojection error of a match that agrees with a pose from depth, and the wider value that is tried when
    /// few matches agree.</summary>
    public double PoseThreshold { get; init; } = 1.25;
    public double PoseWideThreshold { get; init; } = 5.0;
    /// <summary>Epipolar distance of a match that agrees with a pose.</summary>
    public double EpipolarThreshold { get; init; } = 0.95;
    /// <summary>Guided matching: search radius, distance from the epipolar line, descriptor ratio and largest squared
    /// descriptor distance.</summary>
    public double GuidedRadius { get; init; } = 38;
    public double GuidedLine { get; init; } = 1.6;
    public double GuidedRatio { get; init; } = 0.9;
    public float GuidedMaxDistance2 { get; init; } = 350f * 350f;
    /// <summary>Error above which the bundle adjustment treats a measurement as doubtful.</summary>
    public double LossScale { get; init; } = 0.95;
    /// <summary>Depths outside this range are not used.</summary>
    public double MinDepthMm { get; init; } = 200;
    public double MaxDepthMm { get; init; } = 60000;
    /// <summary>A pair needs this many matches that agree with its pose on the epipolar test.</summary>
    public int MinSupport { get; init; } = 40;
    /// <summary>A pose from depth needs this many agreeing matches.</summary>
    public int MinPoseInliers { get; init; } = 12;
    /// <summary>A pair needs this many points that fit after its adjustment.</summary>
    public int MinAdjustedPoints { get; init; } = 30;
    /// <summary>Largest distance between two captures that this version registers.</summary>
    public double MaxBaselineMm { get; init; } = 500;
    /// <summary>Captures whose focal lengths differ by more than this factor register only when they are closer than
    /// <see cref="ZoomBaselineMm"/>.</summary>
    public double MaxZoomRatio { get; init; } = 1.5;
    public double ZoomBaselineMm { get; init; } = 100;
    /// <summary>A capture with more blur than this is refused before matching.</summary>
    public double MaxBlurSigma { get; init; } = 2.5;
    /// <summary>A capture with more blur than this that fails to register is reported as blurred.</summary>
    public double SoftBlurSigma { get; init; } = 1.2;
    /// <summary>The consistency gate: a pair must agree with the pose that the stronger pairs give, within this rotation,
    /// this direction and this share of the distance. Pairs closer than <see cref="GateNearMm"/> must agree within
    /// <see cref="GatePositionMm"/> in position.</summary>
    public double GateRotationDeg { get; init; } = 2.5;
    public double GateDirectionDeg { get; init; } = 5.0;
    public double GateLength { get; init; } = 0.20;
    public double GateNearMm { get; init; } = 100;
    public double GatePositionMm { get; init; } = 30;
    /// <summary>Two independent estimates of a pair's pose must agree on the direction of the move within this angle.</summary>
    public double ConfirmDirectionDeg { get; init; } = 10;
    /// <summary>Largest median reprojection error of a pair after its adjustment.</summary>
    public double MaxPairError { get; init; } = 2.0;
    /// <summary>Largest median reprojection error of a capture in the group adjustment. A capture taken while the camera moved
    /// fast is distorted by the sensor readout and fits less well than a pair alone does.</summary>
    public double MaxGroupError { get; init; } = 3.0;
    /// <summary>The group adjustment uses at most this many points. Points seen by three or more captures are all kept.</summary>
    public int MaxGroupPoints { get; init; } = 6000;
}

/// <summary>What became of one pair of captures.</summary>
public enum PairStatus
{
    /// <summary>The pair has a pose that passed every check.</summary>
    Accepted,
    /// <summary>Too few matches agree on a pose.</summary>
    TooFewMatches,
    /// <summary>The captures are farther apart than this version registers.</summary>
    TooFar,
    /// <summary>The captures have different zoom and are not at the same place.</summary>
    DifferentZoom,
    /// <summary>The pose of the pair disagrees with the poses that the stronger pairs give.</summary>
    Inconsistent,
    /// <summary>The estimate from one capture's depth is not confirmed by the estimate from the other capture's depth, or the
    /// adjustment moved away from both.</summary>
    Unconfirmed,
    /// <summary>One of the captures was refused before matching.</summary>
    NotTried,
}

/// <summary>The evidence for one pair of captures.</summary>
public sealed class PairEvidence
{
    public int A, B;
    public PairStatus Status = PairStatus.NotTried;
    /// <summary>Descriptor matches that passed the ratio and mutual checks.</summary>
    public int Matches;
    /// <summary>Matches whose feature in the first capture has a usable depth.</summary>
    public int MatchesWithDepth;
    /// <summary>Matches that agree with the pose from the first capture's depth, and from the second capture's depth.</summary>
    public int PoseInliers, PoseInliersReverse;
    /// <summary>The estimate that started the pair: "depth" (first capture's depth) or "depth-reverse".</summary>
    public string Bootstrap = "";
    /// <summary>Matches that agree with the starting pose on the epipolar test. This test uses no depth.</summary>
    public int Support;
    /// <summary>A second, independent estimate agrees with the starting pose.</summary>
    public bool Confirmed;
    /// <summary>Matches found with the pose known.</summary>
    public int GuidedMatches;
    /// <summary>Points in the adjustment of the pair, and those that fit after it.</summary>
    public int Points, AdjustedPoints;
    /// <summary>Median reprojection error after the adjustment, pixels.</summary>
    public double ReprojectionMedian;
    /// <summary>Distance between the two captures and the rotation between them, from the pair alone.</summary>
    public double BaselineMm, RotationDeg;
    /// <summary>Difference between the pose of the pair and the pose of the group, when both captures are registered.</summary>
    public double? GroupPositionDifferenceMm, GroupRotationDifferenceDeg;

    /// <summary>The pose from the first to the second capture (null without one).</summary>
    public RigidPose? Pose;
    /// <summary>The matches that fit after the adjustment, and their points in the first capture's frame.</summary>
    public int[] KeptA = Array.Empty<int>(), KeptB = Array.Empty<int>();
    public double[] KeptPoints = Array.Empty<double>();
}

/// <summary>What a starting estimate works with.</summary>
public sealed class PairInput
{
    public required GroupView A, B;
    public required IReadOnlyList<FeatureMatch> Matches;
    public required GroupOptions Options;
}

/// <summary>A first estimate of the pose between two captures. The pair registration asks every bootstrap, and continues
/// with the estimate that the most matches agree with on the epipolar test.</summary>
public interface IPairBootstrap
{
    string Name { get; }
    /// <summary>The pose from the first to the second capture and the number of matches behind it, or null.</summary>
    (RigidPose Pose, int Inliers)? Estimate(PairInput input);
}

/// <summary>
/// The pose of one capture against the other capture's own depth: the matched features of one capture become 3-D points
/// through its depth map, and the second camera is placed so that the points project onto their matches. Right for small
/// moves. For larger moves the depth errors of one capture become large pixel errors in the other.
/// </summary>
public sealed class DepthPoseBootstrap : IPairBootstrap
{
    readonly bool _reverse;
    public DepthPoseBootstrap(bool reverse) { _reverse = reverse; }
    public string Name => _reverse ? "depth-reverse" : "depth";

    public (RigidPose Pose, int Inliers)? Estimate(PairInput input)
    {
        GroupView from = _reverse ? input.B : input.A, to = _reverse ? input.A : input.B;
        var o = input.Options;
        var pts = new double[3 * input.Matches.Count];
        var px = new double[2 * input.Matches.Count];
        int n = 0;
        foreach (var m in input.Matches)
        {
            int f = _reverse ? m.B : m.A, t = _reverse ? m.A : m.B;
            if (!from.FeatureDepthValid[f]) continue;
            from.PointOf(f, pts.AsSpan(3 * n, 3));
            px[2 * n] = to.Features.X[t]; px[2 * n + 1] = to.Features.Y[t];
            n++;
        }
        var est = PoseSolvers.RobustPose(pts, px, n, to.Camera, o.PoseThreshold, o.MinPoseInliers);
        if (est is null || est.Inliers.Length < Math.Max(30, 0.25 * n))
        {
            // few agree: the depth errors may exceed the threshold, so try a wider one
            var wide = PoseSolvers.RobustPose(pts, px, n, to.Camera, o.PoseWideThreshold, o.MinPoseInliers);
            if (wide is not null && (est is null || wide.Inliers.Length > est.Inliers.Length)) est = wide;
        }
        if (est is null) return null;
        return (_reverse ? est.Pose.Inverse() : est.Pose, est.Inliers.Length);
    }
}

/// <summary>
/// Registers two captures to each other: descriptor matches, a starting pose, more matches found with that pose, and a
/// bundle adjustment of the two cameras with depth priors from both depth maps.
/// </summary>
public static class PairRegistration
{
    /// <summary>The starting estimates, in the order they are asked. An estimate that needs no depth can be added here.</summary>
    public static IReadOnlyList<IPairBootstrap> DefaultBootstraps { get; } = new IPairBootstrap[] { new DepthPoseBootstrap(false), new DepthPoseBootstrap(true) };

    /// <summary>The number of matches within <paramref name="threshold"/> pixels of the epipolar geometry of a pose.</summary>
    public static int Support(GroupView a, GroupView b, IReadOnlyList<FeatureMatch> matches, RigidPose ab, double threshold)
    {
        var f = PoseSolvers.Fundamental(a.Camera, b.Camera, ab);
        int n = 0;
        foreach (var m in matches)
            if (PoseSolvers.EpipolarDistance(f, a.Features.X[m.A], a.Features.Y[m.A], b.Features.X[m.B], b.Features.Y[m.B]) < threshold) n++;
        return n;
    }

    public static PairEvidence Register(GroupView a, GroupView b, int ia, int ib, GroupOptions o, int threads, IReadOnlyList<IPairBootstrap>? bootstraps = null, Action<string>? log = null)
    {
        var ev = new PairEvidence { A = ia, B = ib, Status = PairStatus.TooFewMatches };
        var matches = FeatureMatcher.Match(a.Features, b.Features, o.MatchRatio, true, threads);
        ev.Matches = matches.Count;
        foreach (var m in matches) if (a.FeatureDepthValid[m.A]) ev.MatchesWithDepth++;
        if (matches.Count < o.MinSupport) return ev;

        // the starting pose: the estimate with the most matches behind it on the depth-free epipolar test
        var input = new PairInput { A = a, B = b, Matches = matches, Options = o };
        var estimates = new List<RigidPose>();
        RigidPose? start = null;
        foreach (var boot in bootstraps ?? DefaultBootstraps)
        {
            if (boot.Estimate(input) is not { } estimate) continue;
            var (pose, inliers) = estimate;
            if (boot is DepthPoseBootstrap) { if (boot.Name == "depth") ev.PoseInliers = inliers; else ev.PoseInliersReverse = inliers; }
            int support = Support(a, b, matches, pose, o.EpipolarThreshold);
            log?.Invoke(string.Format(CultureInfo.InvariantCulture, "  start {0}: {1} inliers, support {2}, {3:0.0} mm, {4:0.00} deg", boot.Name, inliers, support, GroupMath.Norm(pose.Center()), pose.RotationDegrees()));
            estimates.Add(pose);
            if (support > ev.Support || start is null) { ev.Support = support; ev.Bootstrap = boot.Name; start = pose; }
        }
        if (start is null || ev.Support < o.MinSupport) return ev;
        // a second, independent estimate must confirm the start: one estimate alone can be wrong and still look good
        foreach (var other in estimates) ev.Confirmed |= !ReferenceEquals(other, start) && Agree(start, other, o);
        if (!ev.Confirmed) { ev.Status = PairStatus.Unconfirmed; return ev; }

        // more matches with the pose known: each feature with depth is searched for where the pose puts it
        var fund = PoseSolvers.Fundamental(a.Camera, b.Camera, start);
        var taken = new bool[a.Features.Count];
        foreach (var m in matches) taken[m.A] = true;
        var guides = new List<FeatureMatcher.Guide>();
        Span<double> x = stackalloc double[3];
        for (int i = 0; i < a.Features.Count; i++)
        {
            if (taken[i] || !a.FeatureDepthValid[i]) continue;
            a.PointOf(i, x);
            double cz = start.R[6] * x[0] + start.R[7] * x[1] + start.R[8] * x[2] + start.T[2];
            if (!(cz > 1)) continue;
            double u = b.Camera.F * (start.R[0] * x[0] + start.R[1] * x[1] + start.R[2] * x[2] + start.T[0]) / cz + b.Camera.Cx;
            double v = b.Camera.F * (start.R[3] * x[0] + start.R[4] * x[1] + start.R[5] * x[2] + start.T[1]) / cz + b.Camera.Cy;
            if (u < -o.GuidedRadius || v < -o.GuidedRadius || u > b.Width + o.GuidedRadius || v > b.Height + o.GuidedRadius) continue;
            double fx = a.Features.X[i], fy = a.Features.Y[i];
            double la = fund[0] * fx + fund[1] * fy + fund[2], lb = fund[3] * fx + fund[4] * fy + fund[5], lc = fund[6] * fx + fund[7] * fy + fund[8];
            double norm = Math.Sqrt(la * la + lb * lb);
            if (!(norm > 1e-300)) continue;
            guides.Add(new FeatureMatcher.Guide(i, u, v, la / norm, lb / norm, lc / norm));
        }
        var guided = FeatureMatcher.MatchGuided(a.Features, b.Features, guides, b.Width, b.Height, o.GuidedRadius, o.GuidedLine, o.GuidedRatio, o.GuidedMaxDistance2, threads);
        ev.GuidedMatches = guided.Count;

        // the adjustment: the matches with a usable depth in the first capture that pass the epipolar test of the start
        var ka = new List<int>(); var kb = new List<int>();
        foreach (var list in new[] { matches, guided })
            foreach (var m in list)
            {
                if (!a.FeatureDepthValid[m.A]) continue;
                if (PoseSolvers.EpipolarDistance(fund, a.Features.X[m.A], a.Features.Y[m.A], b.Features.X[m.B], b.Features.Y[m.B]) < o.EpipolarThreshold) { ka.Add(m.A); kb.Add(m.B); }
            }
        ev.Points = ka.Count;
        if (ev.Points < o.MinAdjustedPoints) return ev;
        var bundle = Bundle(a, b, ka, kb, start);
        bundle.Solve(RobustLoss.Cauchy, o.LossScale, 60);
        var result = bundle.Poses[1];
        int np = ev.Points;
        var err = bundle.PixelErrors();
        double limit = 3 * o.LossScale;
        var keptA = new List<int>(); var keptB = new List<int>(); var keptPoints = new List<double>();
        for (int p = 0; p < np; p++)
        {
            if (!(err[p] < limit && err[np + p] < limit)) continue;
            keptA.Add(ka[p]); keptB.Add(kb[p]);
            keptPoints.Add(bundle.Points[3 * p]); keptPoints.Add(bundle.Points[3 * p + 1]); keptPoints.Add(bundle.Points[3 * p + 2]);
        }
        ev.AdjustedPoints = keptA.Count;
        ev.ReprojectionMedian = GroupMath.Median(err, err.Length);
        ev.Pose = result;
        ev.BaselineMm = GroupMath.Norm(result.Center());
        ev.RotationDeg = result.RotationDegrees();
        ev.KeptA = keptA.ToArray(); ev.KeptB = keptB.ToArray(); ev.KeptPoints = keptPoints.ToArray();
        log?.Invoke(string.Format(CultureInfo.InvariantCulture, "  adjusted: {0} of {1} points, {2} depth priors, {3:0.0} mm, {4:0.00} deg", ev.AdjustedPoints, np, bundle.PriorCamera.Length, ev.BaselineMm, ev.RotationDeg));
        if (ev.AdjustedPoints < o.MinAdjustedPoints || !(ev.ReprojectionMedian <= o.MaxPairError)) return ev;
        // the adjusted pose must stay near its start and keep the support
        if (!Agree(result, start, o) || Support(a, b, matches, result, o.EpipolarThreshold) < o.MinSupport) { ev.Status = PairStatus.Unconfirmed; return ev; }
        double zoom = Math.Max(a.Camera.F / b.Camera.F, b.Camera.F / a.Camera.F);
        if (ev.BaselineMm > o.MaxBaselineMm) ev.Status = PairStatus.TooFar;
        else if (zoom > o.MaxZoomRatio && ev.BaselineMm > o.ZoomBaselineMm) ev.Status = PairStatus.DifferentZoom;
        else ev.Status = PairStatus.Accepted;
        return ev;
    }

    /// <summary>Whether two estimates of one pose agree: the rotations within the gate, and, when both captures moved more
    /// than the near limit, the directions of the move within <see cref="GroupOptions.ConfirmDirectionDeg"/>. The lengths are
    /// not compared: a pose from one depth map alone is not exact in length.</summary>
    static bool Agree(RigidPose p, RigidPose q, GroupOptions o)
    {
        if (GroupMath.RotationDegrees(GroupMath.Mul3(p.R, GroupMath.Transpose(q.R))) > o.GateRotationDeg) return false;
        double[] cp = p.Center(), cq = q.Center();
        if (Math.Min(GroupMath.Norm(cp), GroupMath.Norm(cq)) < o.GateNearMm) return Math.Max(GroupMath.Norm(cp), GroupMath.Norm(cq)) < 3 * o.GateNearMm;
        return GroupMath.AngleDegrees(cp, cq) <= o.ConfirmDirectionDeg;
    }

    /// <summary>The two-camera adjustment: points from the first capture's depth, seen in both pictures, with a depth prior
    /// from each depth map that has a usable value at the point.</summary>
    static GroupBundle Bundle(GroupView a, GroupView b, List<int> ka, List<int> kb, RigidPose start)
    {
        int np = ka.Count;
        var points = new double[3 * np];
        var oc = new int[2 * np]; var op = new int[2 * np];
        var ou = new double[2 * np]; var ov = new double[2 * np];
        var pc = new List<int>(); var pp = new List<int>(); var pz = new List<double>(); var ps = new List<double>();
        for (int p = 0; p < np; p++)
        {
            a.PointOf(ka[p], points.AsSpan(3 * p, 3));
            oc[p] = 0; op[p] = p; ou[p] = a.Features.X[ka[p]]; ov[p] = a.Features.Y[ka[p]];
            oc[np + p] = 1; op[np + p] = p; ou[np + p] = b.Features.X[kb[p]]; ov[np + p] = b.Features.Y[kb[p]];
            double za = a.FeatureDepth[ka[p]];
            pc.Add(0); pp.Add(p); pz.Add(za); ps.Add(DepthSigma(za));
            if (b.FeatureDepthValid[kb[p]])
            {
                double zb = b.FeatureDepth[kb[p]];
                pc.Add(1); pp.Add(p); pz.Add(zb); ps.Add(DepthSigma(zb));
            }
        }
        return new GroupBundle
        {
            Cameras = new[] { a.Camera, b.Camera }, Poses = new[] { RigidPose.Identity, start }, Points = points,
            ObsCamera = oc, ObsPoint = op, ObsU = ou, ObsV = ov,
            PriorCamera = pc.ToArray(), PriorPoint = pp.ToArray(), PriorZ = pz.ToArray(), PriorSigma = ps.ToArray(),
        };
    }

    /// <summary>The standard deviation of a depth-map value: 1 % of the distance, or the step between two neighboring depth
    /// planes of the stereo search when that is larger. The step grows with the square of the distance.</summary>
    public static double DepthSigma(double z) => Math.Max(0.01 * z, z * z * (1.3e-5 / 3.4641016151377544 * 1.5));
}

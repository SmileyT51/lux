using System.Globalization;

namespace Lux.Engine.Pipeline.Group;

/// <summary>Why a capture is not part of the registered group.</summary>
public enum RefusalReason
{
    None,
    TooFewMatches,
    Blurred,
    MovedTooFar,
    Inconsistent,
    DifferentZoom,
}

/// <summary>The result for one capture of a group.</summary>
public sealed class GroupCapture
{
    public required string Name { get; init; }
    public bool Registered;
    public RefusalReason Reason;
    /// <summary>From the group frame to this capture's camera frame. The group frame is the camera frame of the first
    /// registered capture. Null for a refused capture.</summary>
    public RigidPose? Pose;
    /// <summary>The blur of the matched picture (sigma in its pixels).</summary>
    public double BlurSigma;
    public int Features;
    /// <summary>Group adjustment: points this capture sees, and its median reprojection error in pixels.</summary>
    public int GroupPoints;
    public double GroupError;
    /// <summary>Median ratio of this capture's depth-map distances to the distances of the adjusted points. 1 means the
    /// depth map agrees with the group's scale.</summary>
    public double DepthScale = 1;

    /// <summary>The reason in plain words (empty for a registered capture).</summary>
    public string ReasonText => Reason switch
    {
        RefusalReason.TooFewMatches => "too few matches",
        RefusalReason.Blurred => "out of focus or blurred",
        RefusalReason.MovedTooFar => "moved too far for this version",
        RefusalReason.Inconsistent => "inconsistent with the group",
        RefusalReason.DifferentZoom => "different zoom across a baseline",
        _ => "",
    };

    /// <summary>The camera position in the group frame, in meters.</summary>
    public double[]? PositionMeters()
    {
        if (Pose is null) return null;
        var c = Pose.Center();
        return new[] { c[0] / 1000, c[1] / 1000, c[2] / 1000 };
    }
}

/// <summary>The result of a group registration.</summary>
public sealed class GroupResult
{
    public required GroupCapture[] Captures { get; init; }
    public required PairEvidence[] Pairs { get; init; }
    /// <summary>The index of the capture whose camera frame is the group frame, or −1 when nothing registered.</summary>
    public int Reference = -1;
    /// <summary>Group adjustment: number of points, number of points seen by three or more captures, measurements, and
    /// the median reprojection error in pixels.</summary>
    public int Points, LongPoints, Measurements;
    public double ReprojectionMedian;
    /// <summary>Smallest and largest <see cref="GroupCapture.DepthScale"/> of the registered captures.</summary>
    public double DepthScaleMin = 1, DepthScaleMax = 1;

    public int RegisteredCount => Captures.Count(c => c.Registered);

    /// <summary>Where the metric scale comes from and how well the captures agree on it.</summary>
    public string ScaleNote()
    {
        if (RegisteredCount == 0) return "No capture is registered.";
        var inv = CultureInfo.InvariantCulture;
        return string.Format(inv, "Lengths are metric. The scale comes from the depth maps of the captures, which agree on it within {0:0.0} % to {1:+0.0;-0.0} %. "
            + "The shape of the group is more exact than its size: expect an error of a few percent in absolute lengths.", (DepthScaleMin - 1) * 100, (DepthScaleMax - 1) * 100);
    }
}

/// <summary>
/// Registers several captures of one scene to each other. Each pair of captures is registered alone
/// (<see cref="PairRegistration"/>). The pairs form a graph: the strongest pairs connect the captures, and every other
/// pair must agree with the poses that the strongest pairs give. A bundle adjustment over all registered captures, with
/// points that three or more captures see, gives the final poses. Every capture ends as registered or refused with a
/// reason. A capture is refused when its pose is in doubt.
/// </summary>
public static class GroupRegistration
{
    /// <summary>Register the captures. <paramref name="progress"/> gets the number of pairs done and the number of all pairs.
    /// The result does not depend on <paramref name="threads"/>.</summary>
    public static GroupResult Run(IReadOnlyList<GroupView> views, GroupOptions o, int threads, Action<string>? log = null,
                                  Action<int, int>? progress = null, CancellationToken cancel = default)
    {
        int n = views.Count;
        var caps = new GroupCapture[n];
        var usable = new bool[n];
        for (int i = 0; i < n; i++)
        {
            caps[i] = new GroupCapture { Name = views[i].Name, BlurSigma = views[i].BlurSigma, Features = views[i].Features.Count, Reason = RefusalReason.TooFewMatches };
            usable[i] = views[i].BlurSigma <= o.MaxBlurSigma;
            if (!usable[i]) caps[i].Reason = RefusalReason.Blurred;
        }
        // every pair of usable captures
        var pairs = new List<PairEvidence>();
        int total = n * (n - 1) / 2, done = 0;
        for (int i = 0; i < n; i++)
            for (int j = i + 1; j < n; j++)
            {
                cancel.ThrowIfCancellationRequested();
                PairEvidence ev = usable[i] && usable[j] ? PairRegistration.Register(views[i], views[j], i, j, o, threads, null, log) : new PairEvidence { A = i, B = j };
                pairs.Add(ev);
                progress?.Invoke(++done, total);
                log?.Invoke(string.Format(CultureInfo.InvariantCulture,
                    "pair {0} {1}: {2}, {3} matches ({4} with depth), pose inliers {5}/{6}, start {7}, support {8}, guided {9}, points {10} -> {11}, error {12:0.00} px, {13:0.0} mm, {14:0.000} deg",
                    views[i].Name, views[j].Name, ev.Status, ev.Matches, ev.MatchesWithDepth, ev.PoseInliers, ev.PoseInliersReverse, ev.Bootstrap, ev.Support, ev.GuidedMatches,
                    ev.Points, ev.AdjustedPoints, ev.ReprojectionMedian, ev.BaselineMm, ev.RotationDeg));
            }
        var result = new GroupResult { Captures = caps, Pairs = pairs.ToArray() };

        var excluded = new bool[n];
        for (int round = 0; round <= n; round++)
        {
            foreach (var p in pairs) if (p.Status == PairStatus.Inconsistent) p.Status = PairStatus.Accepted;
            var member = Graph(pairs, n, excluded, o, out int root, out RigidPose[] chained, log);
            if (root < 0) break;
            // a capture with more pairs against it than for it is in doubt
            int doubt = -1;
            for (int i = 0; i < n && doubt < 0; i++)
            {
                if (!member[i]) continue;
                int kept = 0, against = 0;
                foreach (var p in pairs)
                {
                    if (p.A != i && p.B != i || !member[p.A] || !member[p.B]) continue;
                    if (p.Status == PairStatus.Accepted) kept++; else if (p.Status == PairStatus.Inconsistent) against++;
                }
                if (against > kept) doubt = i;
            }
            if (doubt >= 0)
            {
                log?.Invoke($"{views[doubt].Name}: more pairs disagree with the group than agree");
                excluded[doubt] = true; caps[doubt].Reason = RefusalReason.Inconsistent;
                continue;
            }
            int worst = Adjust(views, pairs, member, root, chained, o, result, log);
            if (worst >= 0)
            {
                log?.Invoke($"{views[worst].Name}: does not fit the group adjustment");
                excluded[worst] = true; caps[worst].Reason = RefusalReason.Inconsistent;
                foreach (var c in caps) { c.Registered = false; c.Pose = null; }
                continue;
            }
            result.Reference = caps[root].Registered ? root : -1;
            break;
        }
        Reasons(views, result, o);
        // how each pair compares with the group
        foreach (var p in pairs)
        {
            if (p.Pose is null || !caps[p.A].Registered || !caps[p.B].Registered) continue;
            var g = caps[p.A].Pose!.Inverse().Then(caps[p.B].Pose!);
            double[] cg = g.Center(), cp = p.Pose.Center();
            p.GroupPositionDifferenceMm = GroupMath.Norm(new[] { cg[0] - cp[0], cg[1] - cp[1], cg[2] - cp[2] });
            p.GroupRotationDifferenceDeg = GroupMath.RotationDegrees(GroupMath.Mul3(p.Pose.R, GroupMath.Transpose(g.R)));
        }
        return result;
    }

    /// <summary>
    /// The pose graph. The accepted pairs are taken from the strongest to the weakest. A pair that joins two parts that are
    /// not yet connected becomes a link. The largest connected part is the group, and the poses come from its links. Every
    /// other accepted pair inside the group must agree with those poses, or it is marked inconsistent.
    /// </summary>
    static bool[] Graph(List<PairEvidence> pairs, int n, bool[] excluded, GroupOptions o, out int root, out RigidPose[] poses, Action<string>? log)
    {
        var order = new List<PairEvidence>();
        foreach (var p in pairs) if (p.Status == PairStatus.Accepted && !excluded[p.A] && !excluded[p.B]) order.Add(p);
        order.Sort((x, y) => { int c = y.Support.CompareTo(x.Support); if (c != 0) return c; c = x.A.CompareTo(y.A); return c != 0 ? c : x.B.CompareTo(y.B); });
        var parent = new int[n];
        for (int i = 0; i < n; i++) parent[i] = i;
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        var links = new List<PairEvidence>(); var rest = new List<PairEvidence>();
        foreach (var p in order)
        {
            int a = Find(p.A), b = Find(p.B);
            if (a != b) { parent[Math.Max(a, b)] = Math.Min(a, b); links.Add(p); } else rest.Add(p);
        }
        // the largest part; between parts of one size, the one with the stronger links, then the one with the lower first index
        var size = new int[n]; var strength = new long[n];
        for (int i = 0; i < n; i++) size[Find(i)]++;
        foreach (var p in links) strength[Find(p.A)] += p.Support;
        root = -1;
        for (int i = 0; i < n; i++)
            if (size[i] >= 2 && (root < 0 || size[i] > size[root] || size[i] == size[root] && strength[i] > strength[root])) root = i;
        var member = new bool[n];
        poses = new RigidPose[n];
        if (root < 0) return member;
        for (int i = 0; i < n; i++) member[i] = Find(i) == root;
        // poses along the links, outward from the first capture of the group
        poses[root] = RigidPose.Identity;
        for (bool grew = true; grew;)
        {
            grew = false;
            foreach (var p in links)
            {
                if (!member[p.A]) continue;
                if (poses[p.A] is not null && poses[p.B] is null) { poses[p.B] = poses[p.A].Then(p.Pose!); grew = true; }
                else if (poses[p.B] is not null && poses[p.A] is null) { poses[p.A] = poses[p.B].Then(p.Pose!.Inverse()); grew = true; }
            }
        }
        foreach (var p in rest)
        {
            if (!member[p.A]) continue;
            var g = poses[p.A].Inverse().Then(poses[p.B]);
            double rot = GroupMath.RotationDegrees(GroupMath.Mul3(p.Pose!.R, GroupMath.Transpose(g.R)));
            double[] cg = g.Center(), cp = p.Pose.Center();
            double lg = GroupMath.Norm(cg), lp = GroupMath.Norm(cp);
            bool ok;
            if (Math.Max(lg, lp) < o.GateNearMm)
                ok = rot <= o.GateRotationDeg && GroupMath.Norm(new[] { cg[0] - cp[0], cg[1] - cp[1], cg[2] - cp[2] }) <= o.GatePositionMm;
            else
                ok = rot <= o.GateRotationDeg && GroupMath.AngleDegrees(cg, cp) <= o.GateDirectionDeg && Math.Abs(lp / Math.Max(lg, 1e-9) - 1) <= o.GateLength;
            if (ok) continue;
            p.Status = PairStatus.Inconsistent;
            log?.Invoke(string.Format(CultureInfo.InvariantCulture, "pair {0}-{1} disagrees with the group: rotation {2:0.00} deg, {3:0.0} mm against {4:0.0} mm", p.A, p.B, rot, lp, lg));
        }
        return member;
    }

    /// <summary>
    /// The group adjustment. Matches of the kept pairs that share a feature form one point seen by several captures. The
    /// loss starts wide, because the pairs disagree on the scale by a few percent, and ends narrow. Returns the index of a
    /// capture that does not fit, or −1.
    /// </summary>
    static int Adjust(IReadOnlyList<GroupView> views, List<PairEvidence> pairs, bool[] member, int root, RigidPose[] chained, GroupOptions o, GroupResult result, Action<string>? log)
    {
        int n = views.Count;
        // cameras of the adjustment: the reference first, then the other members in input order
        var camOf = new int[n]; var viewOf = new List<int> { root };
        Array.Fill(camOf, -1);
        camOf[root] = 0;
        for (int i = 0; i < n; i++) if (member[i] && i != root) { camOf[i] = viewOf.Count; viewOf.Add(i); }
        int nc = viewOf.Count;
        // one node for each feature of each member; matches join nodes
        var offset = new int[n + 1];
        for (int i = 0; i < n; i++) offset[i + 1] = offset[i] + (member[i] ? views[i].Features.Count : 0);
        var parent = new int[offset[n]];
        for (int i = 0; i < parent.Length; i++) parent[i] = i;
        int Find(int x) { while (parent[x] != x) { parent[x] = parent[parent[x]]; x = parent[x]; } return x; }
        var sum = new double[3 * parent.Length]; var count = new int[parent.Length];
        var used = new bool[parent.Length];
        Span<double> w = stackalloc double[3];
        foreach (var p in pairs)
        {
            // a pair that failed the consistency gate still gives matches: its own pose was off, mostly in length, but its matches
            // passed the epipolar test, and the robust loss drops the ones that do not fit
            if (p.Status is not (PairStatus.Accepted or PairStatus.Inconsistent) || !member[p.A] || !member[p.B]) continue;
            var toWorld = chained[p.A].Inverse();
            for (int k = 0; k < p.KeptA.Length; k++)
            {
                int a = offset[p.A] + p.KeptA[k], b = offset[p.B] + p.KeptB[k];
                used[a] = used[b] = true;
                double x = p.KeptPoints[3 * k], y = p.KeptPoints[3 * k + 1], z = p.KeptPoints[3 * k + 2];
                for (int q = 0; q < 3; q++) w[q] = toWorld.R[3 * q] * x + toWorld.R[3 * q + 1] * y + toWorld.R[3 * q + 2] * z + toWorld.T[q];
                // the estimate is stored at the first node for now and gathered at the track root below
                sum[3 * a] += w[0]; sum[3 * a + 1] += w[1]; sum[3 * a + 2] += w[2]; count[a]++;
                int ra = Find(a), rb = Find(b);
                if (ra != rb) parent[Math.Max(ra, rb)] = Math.Min(ra, rb);
            }
        }
        // tracks: the nodes of each joined set, in node order. A track with two features of one capture is dropped.
        var trackOf = new int[parent.Length];
        Array.Fill(trackOf, -1);
        var tracks = new List<List<int>>();
        for (int v = 0, node = 0; v < n; v++)
            for (; node < offset[v + 1]; node++)
            {
                if (!used[node]) continue;
                int r = Find(node);
                if (trackOf[r] < 0) { trackOf[r] = tracks.Count; tracks.Add(new List<int>()); }
                tracks[trackOf[r]].Add(node);
            }
        int ViewOfNode(int node) { int v = 0; while (offset[v + 1] <= node) v++; return v; }
        var good = new List<List<int>>();
        int longTracks = 0;
        foreach (var t in tracks)
        {
            if (t.Count < 2) continue;
            bool twice = false;
            for (int i = 1; i < t.Count && !twice; i++) twice = ViewOfNode(t[i]) == ViewOfNode(t[i - 1]);
            if (twice) continue;
            good.Add(t);
            if (t.Count >= 3) longTracks++;
        }
        if (good.Count > o.MaxGroupPoints)
        {
            // every long track, and an even selection of the two-capture tracks
            int room = Math.Max(0, o.MaxGroupPoints - longTracks), shortTracks = good.Count - longTracks, seen = 0, taken = 0;
            var pick = new List<List<int>>();
            foreach (var t in good)
            {
                if (t.Count >= 3) { pick.Add(t); continue; }
                if ((long)(seen + 1) * room / shortTracks > taken) { pick.Add(t); taken++; }
                seen++;
            }
            good = pick;
        }
        int np = good.Count;
        if (np < o.MinAdjustedPoints) return -1;
        var points = new double[3 * np];
        var oc = new List<int>(); var op = new List<int>(); var ou = new List<double>(); var ov = new List<double>();
        var pc = new List<int>(); var pp = new List<int>(); var pz = new List<double>(); var ps = new List<double>();
        for (int p = 0; p < np; p++)
        {
            double sx = 0, sy = 0, sz = 0; int m = 0;
            foreach (int node in good[p])
            {
                sx += sum[3 * node]; sy += sum[3 * node + 1]; sz += sum[3 * node + 2]; m += count[node];
                int v = ViewOfNode(node), f = node - offset[v];
                oc.Add(camOf[v]); op.Add(p); ou.Add(views[v].Features.X[f]); ov.Add(views[v].Features.Y[f]);
                if (views[v].FeatureDepthValid[f])
                {
                    double z = views[v].FeatureDepth[f];
                    pc.Add(camOf[v]); pp.Add(p); pz.Add(z); ps.Add(PairRegistration.DepthSigma(z));
                }
            }
            points[3 * p] = sx / m; points[3 * p + 1] = sy / m; points[3 * p + 2] = sz / m;
        }
        var bundle = new GroupBundle
        {
            Cameras = viewOf.Select(v => views[v].Camera).ToArray(), Poses = viewOf.Select(v => chained[v]).ToArray(), Points = points,
            ObsCamera = oc.ToArray(), ObsPoint = op.ToArray(), ObsU = ou.ToArray(), ObsV = ov.ToArray(),
            PriorCamera = pc.ToArray(), PriorPoint = pp.ToArray(), PriorZ = pz.ToArray(), PriorSigma = ps.ToArray(),
        };
        foreach (var (loss, scale) in new[] { (RobustLoss.SoftL1, 5.3), (RobustLoss.SoftL1, 2.0), (RobustLoss.Cauchy, 1.0), (RobustLoss.Cauchy, 1.0), (RobustLoss.Cauchy, 1.0) })
        {
            double factor = bundle.ScaleToPriors();
            int its = bundle.Solve(loss, scale * o.LossScale, 40);
            log?.Invoke(string.Format(CultureInfo.InvariantCulture, "group adjustment: {0} at {1:0.00} px, scale factor {2:0.00000}, {3} iterations", loss, scale * o.LossScale, factor, its));
        }
        bundle.ScaleToPriors();

        // per capture: error, points and how its depth map compares with the adjusted points
        var err = bundle.PixelErrors();
        var perCam = new List<double>[nc];
        for (int c = 0; c < nc; c++) perCam[c] = new List<double>();
        for (int i = 0; i < err.Length; i++) perCam[bundle.ObsCamera[i]].Add(err[i]);
        var ratios = new List<double>[nc];
        for (int c = 0; c < nc; c++) ratios[c] = new List<double>();
        for (int i = 0; i < bundle.PriorCamera.Length; i++)
        {
            double z = bundle.DepthOf(bundle.PriorCamera[i], bundle.PriorPoint[i]);
            if (z > 100) ratios[bundle.PriorCamera[i]].Add(bundle.PriorZ[i] / z);
        }
        int worst = -1; double worstError = o.MaxGroupError;
        result.DepthScaleMin = double.MaxValue; result.DepthScaleMax = 0;
        for (int c = 0; c < nc; c++)
        {
            var cap = result.Captures[viewOf[c]];
            var e = perCam[c].ToArray();
            cap.GroupPoints = e.Length;
            cap.GroupError = GroupMath.Median(e, e.Length);
            var r = ratios[c].ToArray();
            cap.DepthScale = r.Length > 0 ? GroupMath.Median(r, r.Length) : 1;
            cap.Registered = true; cap.Reason = RefusalReason.None; cap.Pose = bundle.Poses[c];
            result.DepthScaleMin = Math.Min(result.DepthScaleMin, cap.DepthScale); result.DepthScaleMax = Math.Max(result.DepthScaleMax, cap.DepthScale);
            if (c > 0 && (cap.GroupError > worstError || e.Length < o.MinAdjustedPoints)) { worst = viewOf[c]; worstError = Math.Max(cap.GroupError, worstError); }
        }
        result.Points = np; result.LongPoints = good.Count(t => t.Count >= 3); result.Measurements = err.Length;
        result.ReprojectionMedian = GroupMath.Median(err, err.Length);
        return worst;
    }

    /// <summary>The reason of each refused capture, from its own picture and from its pairs.</summary>
    static void Reasons(IReadOnlyList<GroupView> views, GroupResult result, GroupOptions o)
    {
        var caps = result.Captures;
        bool any = caps.Any(c => c.Registered);
        for (int i = 0; i < caps.Length; i++)
        {
            var c = caps[i];
            if (c.Registered || c.Reason is RefusalReason.Blurred or RefusalReason.Inconsistent) continue;
            bool far = false, zoom = false, against = false, sameZoom = false;
            foreach (var p in result.Pairs)
            {
                if (p.A != i && p.B != i) continue;
                int other = p.A == i ? p.B : p.A;
                if (any && !caps[other].Registered) continue;
                // a pair with enough matches whose pose is not confirmed: the usual cause is a move too large for a start from depth
                far |= p.Status is PairStatus.TooFar or PairStatus.Unconfirmed;
                zoom |= p.Status == PairStatus.DifferentZoom;
                against |= p.Status == PairStatus.Inconsistent;
                double ratio = Math.Max(views[i].Camera.F / views[other].Camera.F, views[other].Camera.F / views[i].Camera.F);
                sameZoom |= ratio <= o.MaxZoomRatio;
            }
            c.Reason = far ? RefusalReason.MovedTooFar
                     : zoom || !sameZoom && caps.Length > 1 ? RefusalReason.DifferentZoom
                     : against ? RefusalReason.Inconsistent
                     : c.BlurSigma > o.SoftBlurSigma ? RefusalReason.Blurred
                     : RefusalReason.TooFewMatches;
        }
    }
}

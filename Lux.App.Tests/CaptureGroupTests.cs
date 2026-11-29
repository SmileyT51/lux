using System.Text.Json;
using Lux.Engine.Pipeline.Group;
using Lux.Engine.Pipeline.Parallax;
using Lux.Engine.Session;
using Xunit;
using Xunit.Abstractions;

namespace Lux.App.Tests;

/// <summary>
/// Tests of the capture-group registration. The detector, the matcher, the pose solvers, the bundle adjustment, the group
/// registration and the aligned sweep run on synthetic data with known answers. The tests with real captures run when
/// <c>LUX_TEST_GROUP_CAPTURES</c> names a folder with the group test captures, and skip without it.
/// </summary>
public sealed class CaptureGroupTests
{
    readonly ITestOutputHelper _out;
    public CaptureGroupTests(ITestOutputHelper output) { _out = output; }

    static int Threads => Math.Min(10, Environment.ProcessorCount);

    // ================================================================================================================ synthetic pictures

    /// <summary>A repeatable generator for the test data.</summary>
    sealed class Lcg
    {
        uint _s;
        public Lcg(uint seed) { _s = seed; }
        public double Next() { _s = _s * 1664525u + 1013904223u; return (_s >> 8) / 16777216.0; }
        public double Range(double a, double b) => a + (b - a) * Next();
    }

    /// <summary>A texture of soft blobs of several sizes: a function of the position, so that a moved copy needs no resampling.</summary>
    sealed class Texture
    {
        readonly double[] _x, _y, _s, _a;
        public Texture(int blobs, double size, uint seed)
        {
            var r = new Lcg(seed);
            _x = new double[blobs]; _y = new double[blobs]; _s = new double[blobs]; _a = new double[blobs];
            for (int k = 0; k < blobs; k++) { _x[k] = r.Range(0, size); _y[k] = r.Range(0, size); _s[k] = r.Range(1.6, 6); _a[k] = r.Range(-70, 70); }
        }
        public double At(double x, double y)
        {
            double v = 128;
            for (int k = 0; k < _x.Length; k++)
            {
                double dx = x - _x[k], dy = y - _y[k], q = (dx * dx + dy * dy) / (2 * _s[k] * _s[k]);
                if (q < 12) v += _a[k] * Math.Exp(-q);
            }
            return v;
        }
        public byte[] Render(int w, int h, Func<double, double, (double X, double Y)> map, double gain = 1, double offset = 0)
        {
            var g = new byte[w * h];
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    var (tx, ty) = map(x, y);
                    g[y * w + x] = (byte)Math.Clamp(Math.Round(At(tx, ty) * gain + offset), 0, 255);
                }
            return g;
        }
    }

    // ================================================================================================================ detector

    [Fact]
    public void The_detector_finds_blobs_at_their_position_and_size()
    {
        const int w = 240, h = 200;
        (double X, double Y, double S)[] blobs = { (60.3, 50.7, 3.0), (170.6, 60.2, 5.0), (70.4, 140.5, 4.0), (175.2, 145.8, 2.5) };
        var g = new byte[w * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                double v = 60;
                foreach (var b in blobs) v += 150 * Math.Exp(-((x - b.X) * (x - b.X) + (y - b.Y) * (y - b.Y)) / (2 * b.S * b.S));
                g[y * w + x] = (byte)Math.Round(v);
            }
        var f = ScaleSpaceFeatures.Detect(g, w, h, new FeatureOptions { Equalize = false }, Threads);
        _out.WriteLine($"{f.Count} features");
        foreach (var b in blobs)
        {
            int best = -1; double bestD = double.MaxValue;
            for (int i = 0; i < f.Count; i++)
            {
                double d = Math.Sqrt((f.X[i] - b.X) * (f.X[i] - b.X) + (f.Y[i] - b.Y) * (f.Y[i] - b.Y));
                if (d < bestD) { bestD = d; best = i; }
            }
            _out.WriteLine($"blob ({b.X}, {b.Y}) sigma {b.S}: feature at ({f.X[best]:0.00}, {f.Y[best]:0.00}) scale {f.Scale[best]:0.00}");
            Assert.True(bestD < 0.5, $"the nearest feature is {bestD:0.00} px from the blob");
            Assert.InRange(f.Scale[best] / b.S, 0.7, 1.4);
        }
    }

    [Fact]
    public void Features_match_across_a_turn_a_resize_and_a_brightness_change()
    {
        const int w = 360, h = 280;
        var tex = new Texture(1100, 520, 7);
        // the second picture: turned by 25 degrees, 1.3 times larger, moved, darker
        double ang = 25 * Math.PI / 180, sc = 1.3, c = Math.Cos(ang), s = Math.Sin(ang);
        (double X, double Y) First(double x, double y) => (x + 80, y + 120);
        (double X, double Y) Second(double x, double y)
        {
            double dx = (x - w / 2.0) / sc, dy = (y - h / 2.0) / sc;
            return (c * dx - s * dy + w / 2.0 + 80, s * dx + c * dy + h / 2.0 + 120);
        }
        var a = ScaleSpaceFeatures.Detect(tex.Render(w, h, First), w, h, new FeatureOptions(), Threads);
        var b = ScaleSpaceFeatures.Detect(tex.Render(w, h, Second, 0.8, -10), w, h, new FeatureOptions(), Threads);
        var m = FeatureMatcher.Match(a, b, 0.8, true, Threads);
        int good = 0;
        foreach (var k in m)
        {
            // where the feature of the first picture lies in the second
            double px = a.X[k.A] - w / 2.0, py = a.Y[k.A] - h / 2.0;
            double ex = sc * (c * px + s * py) + w / 2.0, ey = sc * (-s * px + c * py) + h / 2.0;
            if (Math.Sqrt((ex - b.X[k.B]) * (ex - b.X[k.B]) + (ey - b.Y[k.B]) * (ey - b.Y[k.B])) < 1.5) good++;
        }
        _out.WriteLine($"{a.Count} and {b.Count} features, {m.Count} matches, {good} at the right place");
        Assert.True(m.Count >= 100, $"{m.Count} matches");
        Assert.True(good >= 0.9 * m.Count, $"{good} of {m.Count} matches are right");
    }

    [Fact]
    public void The_detector_gives_the_same_features_for_any_number_of_threads()
    {
        const int w = 300, h = 220;
        var g = new Texture(700, 340, 3).Render(w, h, (x, y) => (x + 10, y + 20));
        var one = ScaleSpaceFeatures.Detect(g, w, h, new FeatureOptions(), 1);
        var many = ScaleSpaceFeatures.Detect(g, w, h, new FeatureOptions(), 5);
        Assert.True(one.Count > 200);
        Assert.Equal(one.Count, many.Count);
        Assert.Equal(one.X, many.X); Assert.Equal(one.Y, many.Y); Assert.Equal(one.Scale, many.Scale); Assert.Equal(one.Angle, many.Angle);
        Assert.Equal(one.Descriptors, many.Descriptors);
        // descriptor values are whole numbers from 0 to 255
        Assert.All(one.Descriptors, v => Assert.True(v >= 0 && v <= 255 && v == Math.Floor(v)));
    }

    // ================================================================================================================ matcher

    static FeatureSet Set(params (float X, float Y, float[] D)[] f)
    {
        var s = new FeatureSet
        {
            Count = f.Length, X = f.Select(t => t.X).ToArray(), Y = f.Select(t => t.Y).ToArray(), Scale = new float[f.Length], Angle = new float[f.Length],
            Strength = new float[f.Length], Descriptors = new float[f.Length * FeatureSet.DescriptorLength],
        };
        for (int i = 0; i < f.Length; i++) Array.Copy(f[i].D, 0, s.Descriptors, i * FeatureSet.DescriptorLength, FeatureSet.DescriptorLength);
        return s;
    }

    /// <summary>A descriptor with the value <paramref name="v"/> at <paramref name="at"/> and 10 elsewhere.</summary>
    static float[] Desc(int at, float v = 200, int second = -1, float v2 = 0)
    {
        var d = new float[FeatureSet.DescriptorLength];
        Array.Fill(d, 10f);
        d[at] = v;
        if (second >= 0) d[second] = v2;
        return d;
    }

    [Fact]
    public void The_matcher_applies_the_ratio_and_the_mutual_check()
    {
        var a = Set((1, 1, Desc(0)), (2, 2, Desc(5)), (3, 3, Desc(9)), (4, 4, Desc(20, 200, 21, 60)));
        // b0 matches a0; b1 and b2 are equally near a1 (the ratio check drops it); b3 is nearer to a3 than to a2, so a2 loses the mutual check
        var b = Set((1, 1, Desc(0)), (2, 2, Desc(5, 190)), (2, 3, Desc(5, 190)), (3, 3, Desc(9, 120, 20, 150)), (9, 9, Desc(40)));
        var plain = FeatureMatcher.Match(a, b, 0.8, false, 2);
        Assert.Contains(plain, m => m.A == 0 && m.B == 0 && m.Distance2 == 0);
        Assert.DoesNotContain(plain, m => m.A == 1);
        var mutual = FeatureMatcher.Match(a, b, 0.99, true, 2);
        Assert.Contains(mutual, m => m.A == 0 && m.B == 0);
        Assert.Contains(mutual, m => m.A == 3 && m.B == 3);
        Assert.DoesNotContain(mutual, m => m.A == 2 && m.B == 3);
        // the same result for any number of threads
        Assert.Equal(FeatureMatcher.Match(a, b, 0.99, true, 1), mutual);
    }

    [Fact]
    public void The_guided_matcher_searches_only_near_the_predicted_place_and_line()
    {
        var a = Set((10, 10, Desc(0)), (20, 20, Desc(3)));
        // two features of b have the descriptor of a0: one at the predicted place, one far away; a1's partner is off its line
        var b = Set((100, 50, Desc(0)), (300, 200, Desc(0)), (150, 80, Desc(3)));
        var guides = new[]
        {
            new FeatureMatcher.Guide(0, 102, 51, 0, 1, -50),    // the line y = 50
            new FeatureMatcher.Guide(1, 150, 70, 0, 1, -70),    // the line y = 70: the partner is 10 px off it
        };
        var m = FeatureMatcher.MatchGuided(a, b, guides, 400, 300, 30, 2, 0.9, 350f * 350f, 2);
        Assert.Single(m);
        Assert.Equal(new FeatureMatch(0, 0, 0), m[0]);
    }

    // ================================================================================================================ solvers

    static RigidPose Pose(double rx, double ry, double rz, double cx, double cy, double cz)
    {
        var r = GroupMath.Rotation(rx, ry, rz);
        var t = GroupMath.Mul(r, new[] { cx, cy, cz });
        return new RigidPose(r, new[] { -t[0], -t[1], -t[2] });
    }

    static double CenterDistance(RigidPose a, RigidPose b)
    {
        double[] p = a.Center(), q = b.Center();
        return Math.Sqrt((p[0] - q[0]) * (p[0] - q[0]) + (p[1] - q[1]) * (p[1] - q[1]) + (p[2] - q[2]) * (p[2] - q[2]));
    }

    static double RotationBetween(RigidPose a, RigidPose b) => GroupMath.RotationDegrees(GroupMath.Mul3(a.R, GroupMath.Transpose(b.R)));

    [Fact]
    public void The_polynomial_solver_finds_the_real_roots()
    {
        // (x + 2)(x − 1)(x − 3)(x − 7) = x⁴ − 9x³ + 9x² + 41x − 42
        Span<double> roots = stackalloc double[4];
        int n = GroupMath.RealRoots(new double[] { -42, 41, 9, -9, 1 }, roots);
        Assert.Equal(4, n);
        Assert.Equal(-2, roots[0], 9); Assert.Equal(1, roots[1], 9); Assert.Equal(3, roots[2], 9); Assert.Equal(7, roots[3], 9);
        // (x² + 1)(x − 2)(x + 5): two real roots
        n = GroupMath.RealRoots(new double[] { -10, 3, -9, 3, 1 }, roots);
        Assert.Equal(2, n);
        Assert.Equal(-5, roots[0], 9); Assert.Equal(2, roots[1], 9);
    }

    [Fact]
    public void The_three_point_solver_returns_the_true_pose()
    {
        var rnd = new Lcg(11);
        for (int trial = 0; trial < 50; trial++)
        {
            var truth = Pose(rnd.Range(-0.2, 0.2), rnd.Range(-0.2, 0.2), rnd.Range(-0.2, 0.2), rnd.Range(-300, 300), rnd.Range(-300, 300), rnd.Range(-300, 300));
            var world = new double[9]; var rays = new double[9];
            for (int k = 0; k < 3; k++)
            {
                double[] x = { rnd.Range(-2000, 2000), rnd.Range(-1500, 1500), rnd.Range(3000, 9000) };
                var c = GroupMath.Mul(truth.R, x);
                for (int q = 0; q < 3; q++) c[q] += truth.T[q];
                double len = GroupMath.Norm(c);
                for (int q = 0; q < 3; q++) { world[3 * k + q] = x[q]; rays[3 * k + q] = c[q] / len; }
            }
            var found = new double[48];
            int n = PoseSolvers.ThreePoint(world, rays, found);
            Assert.True(n >= 1, "no solution");
            double best = double.MaxValue;
            for (int i = 0; i < n; i++)
            {
                var pose = new RigidPose(found[(12 * i)..(12 * i + 9)], found[(12 * i + 9)..(12 * i + 12)]);
                best = Math.Min(best, CenterDistance(pose, truth) + 1000 * RotationBetween(pose, truth));
            }
            Assert.True(best < 1e-3, $"trial {trial}: the nearest solution is off by {best}");
        }
    }

    [Fact]
    public void The_robust_pose_ignores_wrong_matches_and_repeats_itself()
    {
        var rnd = new Lcg(5);
        var cam = new Pinhole(1000, 400, 300);
        var truth = Pose(0.01, -0.02, 0.005, 120, -15, 30);
        const int n = 300;
        var pts = new double[3 * n]; var px = new double[2 * n];
        for (int i = 0; i < n; i++)
        {
            double[] x = { rnd.Range(-1500, 1500), rnd.Range(-1100, 1100), rnd.Range(3000, 8000) };
            var c = GroupMath.Mul(truth.R, x);
            for (int q = 0; q < 3; q++) { pts[3 * i + q] = x[q]; c[q] += truth.T[q]; }
            px[2 * i] = cam.F * c[0] / c[2] + cam.Cx + rnd.Range(-0.3, 0.3); px[2 * i + 1] = cam.F * c[1] / c[2] + cam.Cy + rnd.Range(-0.3, 0.3);
            if (i % 5 < 2) { px[2 * i] = rnd.Range(0, 800); px[2 * i + 1] = rnd.Range(0, 600); }   // 40 % wrong matches
        }
        var est = PoseSolvers.RobustPose(pts, px, n, cam, 1.25, 12)!;
        _out.WriteLine($"{est.Inliers.Length} inliers, center off by {CenterDistance(est.Pose, truth):0.000} mm, rotation off by {RotationBetween(est.Pose, truth):0.0000} deg");
        Assert.InRange(est.Inliers.Length, 170, 190);
        Assert.True(CenterDistance(est.Pose, truth) < 1.0);
        Assert.True(RotationBetween(est.Pose, truth) < 0.01);
        var again = PoseSolvers.RobustPose(pts, px, n, cam, 1.25, 12)!;
        Assert.Equal(est.Pose.R, again.Pose.R); Assert.Equal(est.Pose.T, again.Pose.T); Assert.Equal(est.Inliers, again.Inliers);
        // too few right matches: no pose
        Assert.Null(PoseSolvers.RobustPose(pts, px, 6, cam, 1.25, 12));
    }

    [Fact]
    public void The_epipolar_distance_is_zero_for_a_true_match()
    {
        var a = new Pinhole(1000, 400, 300); var b = new Pinhole(1400, 380, 310);
        var pose = Pose(0.02, -0.03, 0.01, 200, 20, -40);
        var f = PoseSolvers.Fundamental(a, b, pose);
        double[] x = { 300, -200, 5000 };
        var c = GroupMath.Mul(pose.R, x);
        for (int q = 0; q < 3; q++) c[q] += pose.T[q];
        double ua = a.F * x[0] / x[2] + a.Cx, va = a.F * x[1] / x[2] + a.Cy, ub = b.F * c[0] / c[2] + b.Cx, vb = b.F * c[1] / c[2] + b.Cy;
        Assert.True(PoseSolvers.EpipolarDistance(f, ua, va, ub, vb) < 1e-9);
        Assert.InRange(PoseSolvers.EpipolarDistance(f, ua, va, ub, vb + 3), 1.5, 3.01);
    }

    [Fact]
    public void The_bundle_adjustment_recovers_poses_points_and_scale()
    {
        var rnd = new Lcg(21);
        var cam = new Pinhole(1000, 400, 300);
        RigidPose[] truth = { RigidPose.Identity, Pose(0.004, -0.01, 0.002, 150, 5, -10), Pose(-0.006, 0.012, 0.0, 310, -8, 12) };
        const int np = 400;
        var points = new double[3 * np];
        var oc = new List<int>(); var op = new List<int>(); var ou = new List<double>(); var ov = new List<double>();
        var pc = new List<int>(); var pp = new List<int>(); var pz = new List<double>(); var ps = new List<double>();
        for (int p = 0; p < np; p++)
        {
            double[] x = { rnd.Range(-1500, 1500), rnd.Range(-1000, 1000), rnd.Range(3000, 9000) };
            for (int c = 0; c < 3; c++)
            {
                var q = GroupMath.Mul(truth[c].R, x);
                for (int k = 0; k < 3; k++) q[k] += truth[c].T[k];
                oc.Add(c); op.Add(p); ou.Add(cam.F * q[0] / q[2] + cam.Cx + rnd.Range(-0.2, 0.2)); ov.Add(cam.F * q[1] / q[2] + cam.Cy + rnd.Range(-0.2, 0.2));
                // depth priors with 1 % noise; a few are far off
                double z = q[2] * (1 + rnd.Range(-0.01, 0.01));
                if (p % 37 == 0) z *= 1.6;
                pc.Add(c); pp.Add(p); pz.Add(z); ps.Add(PairRegistration.DepthSigma(z));
            }
            // the start: the true point 3 % off, in a frame that is 10 % too small
            for (int k = 0; k < 3; k++) points[3 * p + k] = x[k] * (1 + rnd.Range(-0.03, 0.03)) * 0.9;
        }
        var start = new[] { RigidPose.Identity, Pose(0.0, -0.005, 0.0, 120, 0, 0), Pose(0.0, 0.006, 0.0, 260, 0, 0) };
        var b = new GroupBundle
        {
            Cameras = new[] { cam, cam, cam }, Poses = start, Points = points,
            ObsCamera = oc.ToArray(), ObsPoint = op.ToArray(), ObsU = ou.ToArray(), ObsV = ov.ToArray(),
            PriorCamera = pc.ToArray(), PriorPoint = pp.ToArray(), PriorZ = pz.ToArray(), PriorSigma = ps.ToArray(),
        };
        double factor = b.ScaleToPriors();
        Assert.InRange(factor, 1.05, 1.17);
        b.Solve(RobustLoss.SoftL1, 3.0, 50);
        b.Solve(RobustLoss.Cauchy, 1.0, 50);
        for (int c = 1; c < 3; c++)
        {
            _out.WriteLine($"camera {c}: center off by {CenterDistance(b.Poses[c], truth[c]):0.000} mm, rotation off by {RotationBetween(b.Poses[c], truth[c]):0.0000} deg");
            Assert.True(CenterDistance(b.Poses[c], truth[c]) < 1.5);
            Assert.True(RotationBetween(b.Poses[c], truth[c]) < 0.01);
        }
        var err = b.PixelErrors();
        Array.Sort(err);
        Assert.True(err[err.Length / 2] < 0.3);
    }

    // ================================================================================================================ a synthetic group

    /// <summary>A scene of points on a slanted plane, seen by cameras with known poses. Each point has its own descriptor, the same in
    /// every view. The depth map of a view is the plane as that camera sees it.</summary>
    sealed class Scene
    {
        public const int W = 800, H = 600;
        readonly double[] _n = { 0.148, -0.099, 0.984 };
        const double D0 = 4500;
        readonly double[][] _points; readonly float[][] _desc;

        public Scene(int points, uint seed)
        {
            var rnd = new Lcg(seed);
            _points = new double[points][]; _desc = new float[points][];
            for (int i = 0; i < points; i++)
            {
                // a ray of a wide reference camera, cut with the plane
                double x = rnd.Range(-0.55, 0.55), y = rnd.Range(-0.42, 0.42), z = D0 / (_n[0] * x + _n[1] * y + _n[2]);
                _points[i] = new[] { x * z, y * z, z };
                _desc[i] = new float[FeatureSet.DescriptorLength];
                for (int k = 0; k < _desc[i].Length; k++) _desc[i][k] = (float)Math.Floor(rnd.Range(0, 120));
            }
        }

        /// <summary>The view of a camera. <paramref name="own"/> gives the view descriptors of its own (an unrelated picture).</summary>
        public GroupView View(string name, RigidPose pose, double focal = 1000, double blur = 0.4, double depthScale = 1, uint noise = 1, bool own = false)
        {
            var cam = new Pinhole(focal, W / 2.0 - 0.5, H / 2.0 - 0.5);
            var rnd = new Lcg(noise);
            var x = new List<float>(); var y = new List<float>(); var d = new List<float>();
            for (int i = 0; i < _points.Length; i++)
            {
                var c = GroupMath.Mul(pose.R, _points[i]);
                for (int k = 0; k < 3; k++) c[k] += pose.T[k];
                double u = cam.F * c[0] / c[2] + cam.Cx + rnd.Range(-0.2, 0.2), v = cam.F * c[1] / c[2] + cam.Cy + rnd.Range(-0.2, 0.2);
                if (u < 8 || v < 8 || u > W - 9 || v > H - 9) continue;
                x.Add((float)u); y.Add((float)v);
                if (own) for (int k = 0; k < FeatureSet.DescriptorLength; k++) d.Add((float)Math.Floor(rnd.Range(0, 120)));
                else d.AddRange(_desc[i]);
            }
            // the plane in this camera's frame: n'·X = d'
            var n = GroupMath.Mul(pose.R, _n);
            double dc = D0 + n[0] * pose.T[0] + n[1] * pose.T[1] + n[2] * pose.T[2];
            var depth = new float[W * H];
            for (int py = 0; py < H; py++)
                for (int px = 0; px < W; px++)
                    depth[py * W + px] = (float)(depthScale * dc / (n[0] * (px - cam.Cx) / cam.F + n[1] * (py - cam.Cy) / cam.F + n[2]));
            var f = new FeatureSet
            {
                Count = x.Count, X = x.ToArray(), Y = y.ToArray(), Scale = new float[x.Count], Angle = new float[x.Count], Strength = new float[x.Count],
                Descriptors = d.ToArray(),
            };
            var view = new GroupView { Name = name, Width = W, Height = H, Camera = cam, Features = f, Depth = depth, BlurSigma = blur };
            view.PrepareDepth(200, 60000);
            return view;
        }
    }

    [Fact]
    public void A_synthetic_group_registers_at_the_true_poses()
    {
        var scene = new Scene(1500, 9);
        RigidPose[] truth = { RigidPose.Identity, Pose(0.002, -0.006, 0.001, 40, 2, -3), Pose(-0.004, 0.008, 0.0, 95, -4, 6), Pose(0.006, 0.015, -0.002, 160, 5, 10) };
        var views = truth.Select((p, i) => scene.View($"view{i}", p, noise: (uint)(i + 1))).ToList();
        var result = GroupRegistration.Run(views, new GroupOptions(), Threads, s => _out.WriteLine(s));
        Assert.Equal(4, result.RegisteredCount);
        Assert.Equal(0, result.Reference);
        for (int i = 0; i < 4; i++)
        {
            var c = result.Captures[i];
            _out.WriteLine($"{c.Name}: center off by {CenterDistance(c.Pose!, truth[i]):0.000} mm, rotation off by {RotationBetween(c.Pose!, truth[i]):0.0000} deg, error {c.GroupError:0.00} px");
            Assert.True(CenterDistance(c.Pose!, truth[i]) < 1.5);
            Assert.True(RotationBetween(c.Pose!, truth[i]) < 0.02);
            Assert.InRange(c.DepthScale, 0.995, 1.005);
        }
        Assert.All(result.Pairs, p => Assert.Equal(PairStatus.Accepted, p.Status));
        Assert.All(result.Pairs, p => Assert.True(p.Confirmed && p.Support >= 40 && p.GroupPositionDifferenceMm < 3));
        Assert.True(result.LongPoints > 300);
        // the same result for another number of threads
        var again = GroupRegistration.Run(views, new GroupOptions(), 1);
        for (int i = 0; i < 4; i++) { Assert.Equal(result.Captures[i].Pose!.R, again.Captures[i].Pose!.R); Assert.Equal(result.Captures[i].Pose!.T, again.Captures[i].Pose!.T); }
    }

    [Fact]
    public void A_group_refuses_what_it_cannot_register_and_gives_the_reason()
    {
        var scene = new Scene(1500, 9);
        var views = new List<GroupView>
        {
            scene.View("near0", RigidPose.Identity),
            scene.View("near1", Pose(0.002, -0.006, 0.001, 60, 2, -3), noise: 2),
            scene.View("blurred", Pose(0, 0, 0, 30, 0, 0), blur: 3.5, noise: 3),
            scene.View("unrelated", Pose(0, 0, 0, 20, 0, 0), noise: 4, own: true),
            scene.View("far", Pose(0, 0.01, 0, 800, 0, 0), noise: 5),
            scene.View("zoomed", Pose(0, 0, 0, 300, 0, 0), focal: 2200, noise: 6),
        };
        var result = GroupRegistration.Run(views, new GroupOptions(), Threads, s => _out.WriteLine(s));
        foreach (var c in result.Captures) _out.WriteLine($"{c.Name}: {(c.Registered ? "registered" : c.ReasonText)}");
        Assert.True(result.Captures[0].Registered && result.Captures[1].Registered);
        Assert.Equal(2, result.RegisteredCount);
        Assert.Equal(RefusalReason.Blurred, result.Captures[2].Reason);
        Assert.Equal("out of focus or blurred", result.Captures[2].ReasonText);
        Assert.Equal(RefusalReason.TooFewMatches, result.Captures[3].Reason);
        Assert.Equal(RefusalReason.MovedTooFar, result.Captures[4].Reason);
        Assert.Equal("moved too far for this version", result.Captures[4].ReasonText);
        Assert.Equal(RefusalReason.DifferentZoom, result.Captures[5].Reason);
        Assert.All(result.Captures.Skip(2), c => Assert.Null(c.Pose));
        // the pair with the far view has a pose, and the pose is the reason
        var far = result.Pairs.First(p => p.A == 0 && p.B == 4);
        Assert.Equal(PairStatus.TooFar, far.Status);
        Assert.InRange(far.BaselineMm, 790, 810);
        Assert.Equal(PairStatus.NotTried, result.Pairs.First(p => p.A == 0 && p.B == 2).Status);
    }

    [Fact]
    public void A_zoomed_view_at_the_same_place_registers()
    {
        var scene = new Scene(2500, 9);
        var views = new List<GroupView> { scene.View("wide", RigidPose.Identity), scene.View("zoomed", Pose(0.001, 0.002, 0, 12, -3, 5), focal: 2200, noise: 2) };
        var result = GroupRegistration.Run(views, new GroupOptions(), Threads, s => _out.WriteLine(s));
        Assert.Equal(2, result.RegisteredCount);
        _out.WriteLine($"center off by {CenterDistance(result.Captures[1].Pose!, Pose(0.001, 0.002, 0, 12, -3, 5)):0.000} mm");
        // the zoomed view sees a small part of the scene: its place along the view axis is less exact
        Assert.True(CenterDistance(result.Captures[1].Pose!, Pose(0.001, 0.002, 0, 12, -3, 5)) < 8);
    }

    [Fact]
    public void A_depth_map_with_another_scale_shows_in_the_depth_scale()
    {
        var scene = new Scene(1500, 9);
        var views = new List<GroupView>
        {
            scene.View("a", RigidPose.Identity), scene.View("b", Pose(0, -0.004, 0, 50, 0, 0), noise: 2), scene.View("c", Pose(0, 0.004, 0, 110, 0, 0), depthScale: 1.06, noise: 3),
        };
        var result = GroupRegistration.Run(views, new GroupOptions(), Threads);
        Assert.Equal(3, result.RegisteredCount);
        _out.WriteLine(result.ScaleNote());
        Assert.True(result.DepthScaleMax - result.DepthScaleMin > 0.04);
        Assert.Contains("metric", result.ScaleNote());
    }

    [Fact]
    public void The_group_file_holds_every_capture_and_pair()
    {
        var scene = new Scene(1500, 9);
        var views = new List<GroupView> { scene.View("a.lri", RigidPose.Identity), scene.View("b.lri", Pose(0, -0.004, 0, 50, 0, 0), noise: 2), scene.View("c.lri", Pose(0, 0, 0, 20, 0, 0), noise: 3, own: true) };
        var result = GroupRegistration.Run(views, new GroupOptions(), Threads);
        var members = views.Select((v, i) => new GroupMember { Path = "/x/" + v.Name, ContentHash = "hash" + i, View = v, Picture = new Rgba(2, 2), FocalLengthMm = 28 }).ToList();
        string text = CaptureGroup.GroupFile(members, result);
        Assert.Equal(text, CaptureGroup.GroupFile(members, result));
        using var doc = JsonDocument.Parse(text);
        var root = doc.RootElement;
        Assert.Equal("lux-capture-group", root.GetProperty("format").GetString());
        Assert.False(string.IsNullOrEmpty(root.GetProperty("engine").GetString()));
        Assert.Equal(2, root.GetProperty("group").GetProperty("registered").GetInt32());
        Assert.Equal("a.lri", root.GetProperty("group").GetProperty("reference").GetString());
        Assert.False(string.IsNullOrEmpty(root.GetProperty("group").GetProperty("scale_note").GetString()));
        var caps = root.GetProperty("captures");
        Assert.Equal(3, caps.GetArrayLength());
        Assert.Equal("hash1", caps[1].GetProperty("sha256").GetString());
        Assert.Equal("registered", caps[1].GetProperty("status").GetString());
        Assert.Equal(9, caps[1].GetProperty("rotation").GetArrayLength());
        Assert.InRange(caps[1].GetProperty("position_m")[0].GetDouble(), 0.049, 0.051);
        Assert.Equal("refused", caps[2].GetProperty("status").GetString());
        Assert.Equal("too few matches", caps[2].GetProperty("reason").GetString());
        Assert.Equal(JsonValueKind.Null, caps[2].GetProperty("rotation").ValueKind);
        var pairs = root.GetProperty("pairs");
        Assert.Equal(3, pairs.GetArrayLength());
        Assert.Equal("accepted", pairs[0].GetProperty("status").GetString());
        Assert.True(pairs[0].GetProperty("epipolar_inliers").GetInt32() >= 40);
        var table = CaptureGroup.Table(result);
        Assert.Equal(4, table.Count);
        Assert.Contains("too few matches", table[3]);
    }

    // ================================================================================================================ sharpness and sweep

    [Fact]
    public void The_blur_measure_follows_the_blur_of_the_picture()
    {
        const int w = 400, h = 300;
        var rnd = new Lcg(2);
        var sharp = new float[w * h];
        Array.Fill(sharp, 60f);
        for (int k = 0; k < 40; k++)
        {
            int x0 = (int)rnd.Range(0, w - 40), y0 = (int)rnd.Range(0, h - 40), x1 = x0 + (int)rnd.Range(15, 80), y1 = y0 + (int)rnd.Range(15, 80);
            float v = (float)rnd.Range(30, 220);
            for (int y = y0; y < Math.Min(h, y1); y++) for (int x = x0; x < Math.Min(w, x1); x++) sharp[y * w + x] = v;
        }
        double Measure(double sigma)
        {
            var f = (float[])sharp.Clone();
            if (sigma > 0) GroupImage.Blur(f, f, new float[w * h], w, h, sigma, new ParallelOptions());
            return Sharpness.BlurSigma(f.Select(v => (byte)Math.Round(v)).ToArray(), w, h, 2);
        }
        double b0 = Measure(0), b2 = Measure(2), b4 = Measure(4);
        _out.WriteLine($"measured {b0:0.00}, {b2:0.00}, {b4:0.00} for a blur of 0, 2 and 4");
        Assert.True(b0 < 0.8);
        Assert.InRange(b2, 1.5, 2.6);
        Assert.InRange(b4, 3.2, 5.0);
    }

    [Fact]
    public void The_sweep_holds_a_plane_still_and_orders_the_captures_along_the_path()
    {
        const int w = 320, h = 240;
        const double f = 400, depth = 3000;
        var tex = new Texture(900, 900, 4);
        var cam = new Pinhole(f, w / 2.0 - 0.5, h / 2.0 - 0.5);
        // three captures of a textured wall at 3 m, given out of order, each turned a little
        (string Name, RigidPose Pose)[] caps = { ("right", Pose(0.004, -0.02, 0.01, 120, 4, 0)), ("left", Pose(0, 0.015, 0, -110, 0, 0)), ("middle", Pose(-0.003, 0.0, -0.008, 10, -3, 0)) };
        Rgba Picture(RigidPose pose, double shear)
        {
            var back = pose.Inverse();
            var g = tex.Render(w, h, (x, y) =>
            {
                // the view ray in the world, cut with the wall; a shear moves each row sideways, as a turning camera does
                double[] d = GroupMath.Mul(back.R, new[] { (x + shear * (y / (double)h - 0.5) - cam.Cx) / f, (y - cam.Cy) / f, 1.0 });
                double k = (depth - back.T[2]) / d[2];
                return ((back.T[0] + k * d[0]) * 0.1 + 450, (back.T[1] + k * d[1]) * 0.1 + 450);
            });
            var pic = new Rgba(w, h);
            for (int i = 0; i < g.Length; i++) { pic.P[4 * i] = pic.P[4 * i + 1] = pic.P[4 * i + 2] = g[i]; pic.P[4 * i + 3] = 255; }
            return pic;
        }
        var views = caps.Select(c => new SweepView(c.Name, Picture(c.Pose, 0), cam, c.Pose)).ToList();
        var held = GroupSweep.Render(views, new SweepOptions { LongEdge = 320, ConvergeMm = depth, MatchBrightness = false }, 2);
        // the order follows the camera path, and the capture that was given first comes first
        Assert.Equal(new[] { "right", "middle", "left" }, held.Order);
        Assert.Equal("middle", held.Anchor);
        Assert.InRange(held.PathMm[2], 225, 235);
        Assert.True(held.Crop.W > 200 && held.Crop.H > 180);
        double Difference(SweepResult r)
        {
            double sum = 0; var a = r.Frames[0].P; var b = r.Frames[2].P;
            for (int i = 0; i < a.Length; i += 4) sum += Math.Abs(a[i] - b[i]);
            return sum / (a.Length / 4);
        }
        // with the wall held, the frames are the same picture; with only the rotation removed, the wall moves
        var loose = GroupSweep.Render(views, new SweepOptions { LongEdge = 320, MatchBrightness = false }, 2);
        _out.WriteLine($"mean difference of the end frames: {Difference(held):0.00} with the wall held, {Difference(loose):0.00} without");
        Assert.True(Difference(held) < 2.5);
        Assert.True(Difference(loose) > 4 * Difference(held));
        // the same frames for another number of threads
        var again = GroupSweep.Render(views, new SweepOptions { LongEdge = 320, ConvergeMm = depth, MatchBrightness = false }, 1);
        for (int k = 0; k < 3; k++) Assert.Equal(held.Frames[k].P, again.Frames[k].P);

        // one capture sheared by 6 px from top to bottom: with the depth map given, the sweep takes the shear out
        var wall = new float[w * h];
        Array.Fill(wall, (float)depth);
        var sheared = caps.Select(c => new SweepView(c.Name, Picture(c.Pose, c.Name == "left" ? 6 : 0), cam, c.Pose, wall)).ToList();
        var settled = GroupSweep.Render(sheared, new SweepOptions { LongEdge = 320, ConvergeMm = depth, MatchBrightness = false }, 2);
        var unsettled = GroupSweep.Render(sheared, new SweepOptions { LongEdge = 320, ConvergeMm = depth, MatchBrightness = false, Settle = false }, 2);
        _out.WriteLine($"sheared capture: row shift {settled.Settle[2].Shift:0.00} px, shear {settled.Settle[2].Shear:0.00} px; difference {Difference(settled):0.00} settled, {Difference(unsettled):0.00} not settled");
        Assert.InRange(Math.Abs(settled.Settle[2].Shear), 4.5, 7.5);
        Assert.InRange(Math.Abs(settled.Settle[0].Shear) + Math.Abs(settled.Settle[1].Shear), 0, 0.8);
        Assert.True(Difference(settled) < 0.5 * Difference(unsettled));
    }

    [Fact]
    public void The_largest_rectangle_lies_inside_the_mask()
    {
        const int w = 12, h = 9;
        var mask = new bool[w * h];
        for (int y = 2; y < 8; y++) for (int x = 1; x < 10; x++) mask[y * w + x] = true;
        mask[3 * w + 5] = false;   // a hole in row 3
        var r = GroupSweep.LargestRectangle(mask, w, h);
        Assert.Equal((1, 4, 9, 4), r);
    }

    // ================================================================================================================ real captures

    /// <summary>The loaded captures, shared by the tests of this class (loading runs the capture's analysis).</summary>
    static readonly Dictionary<int, GroupMember> Loaded = new();
    static readonly object LoadGate = new();

    static string File_(int number) => Path.Combine(Paths.GroupCaptures, $"L16_{number:D5}.lri");

    bool Present(params int[] numbers)
    {
        if (Paths.GroupCaptures.Length > 0 && numbers.All(n => File.Exists(File_(n)))) return true;
        _out.WriteLine($"LUX_TEST_GROUP_CAPTURES has not all of L16_{string.Join(", ", numbers.Select(n => n.ToString("D5")))}: skipped");
        return false;
    }

    static List<GroupMember> Load(params int[] numbers)
    {
        lock (LoadGate)
        {
            Lux.Engine.Pipeline.Color.LumenComponents.EnsureRegistered();
            foreach (int n in numbers)
            {
                if (Loaded.ContainsKey(n)) continue;
                // no capture context: nothing is read from or written to the capture's folder
                using var s = CaptureSession.Open(File_(n), new SessionOptions { Threads = Threads, UseCache = false, KeepGeometry = false, DisplayCacheBytes = 0 });
                Loaded[n] = CaptureGroup.Load(s, new GroupOptions());
            }
            return numbers.Select(n => Loaded[n]).ToList();
        }
    }

    GroupResult Register(List<GroupMember> members)
    {
        var result = GroupRegistration.Run(members.Select(m => m.View).ToList(), new GroupOptions(), Threads);
        foreach (string line in CaptureGroup.Table(result)) _out.WriteLine(line);
        return result;
    }

    static double Distance(GroupCapture c) => GroupMath.Norm(c.Pose!.Center());

    [Fact]
    public void A_burst_with_a_sideways_move_registers_every_capture()
    {
        if (!Present(650, 651, 652, 653, 654, 655)) return;
        var members = Load(650, 651, 652, 653, 654, 655);
        var result = Register(members);
        Assert.Equal(6, result.RegisteredCount);
        // the camera moved 237 mm in one direction: the positions rise from capture to capture
        double[] expected = { 0, 51, 86, 107, 170, 237 };
        for (int i = 0; i < 6; i++) Assert.InRange(Distance(result.Captures[i]), expected[i] - 15, expected[i] + 15);
        for (int i = 1; i < 6; i++) Assert.True(result.Captures[i].Pose!.Center()[0] > result.Captures[i - 1].Pose!.Center()[0] + 15);
        Assert.InRange(Distance(result.Captures[5]), 228, 246);
        Assert.All(result.Captures, c => Assert.True(c.Pose!.RotationDegrees() < 2.5 && c.GroupError < 2.5));
        Assert.True(result.LongPoints > 1000);

        // the sweep: six frames in capture order, and the scene at the held distance stays in place
        var sweep = GroupSweep.Render(CaptureGroup.SweepViews(members, result), new SweepOptions { LongEdge = 1040, ConvergeMm = CaptureGroup.MedianDistanceMm(members[0], new GroupOptions()) }, Threads);
        Assert.Equal(6, sweep.Frames.Count);
        Assert.Equal(members.Select(m => Path.GetFileName(m.Path)), sweep.Order);
        Assert.True(sweep.Crop.W > 900 && sweep.Crop.H > 680, $"crop {sweep.Crop.W} x {sweep.Crop.H}");
        Assert.All(sweep.Frames, fr => Assert.True(fr.W == sweep.Crop.W && fr.H == sweep.Crop.H));
    }

    [Fact]
    public void A_burst_that_hardly_moves_registers_every_capture()
    {
        if (!Present(644, 645, 646, 647, 648, 649)) return;
        var result = Register(Load(644, 645, 646, 647, 648, 649));
        Assert.Equal(6, result.RegisteredCount);
        double[] expected = { 0, 1, 2.5, 6, 15, 25 };
        for (int i = 0; i < 6; i++) Assert.InRange(Distance(result.Captures[i]), expected[i] - 3, expected[i] + 3);
        Assert.All(result.Pairs, p => Assert.Equal(PairStatus.Accepted, p.Status));
    }

    [Theory]
    [InlineData(640, 641, 20, 33)]     // two hand-held captures from nearly the same place
    [InlineData(623, 631, 10, 30)]     // the same mark at 28 mm and at 35 mm
    [InlineData(626, 634, 15, 40)]
    [InlineData(630, 638, 8, 35)]      // 35 mm and 75 mm from the same place
    public void Near_duplicates_register(int a, int b, double nearest, double farthest)
    {
        if (!Present(a, b)) return;
        var result = Register(Load(a, b));
        Assert.Equal(2, result.RegisteredCount);
        Assert.InRange(Distance(result.Captures[1]), nearest, farthest);
        Assert.True(result.Pairs[0].Confirmed);
    }

    [Fact]
    public void A_capture_that_is_out_of_focus_is_refused()
    {
        if (!Present(622, 623, 624)) return;
        var members = Load(622, 623, 624);
        Assert.True(members[0].View.BlurSigma > new GroupOptions().MaxBlurSigma);
        Assert.True(members[2].View.BlurSigma < 0.8);
        var result = Register(members);
        Assert.False(result.Captures[0].Registered);
        Assert.Equal(RefusalReason.Blurred, result.Captures[0].Reason);
    }

    [Theory]
    [InlineData(624, 625)]     // 0.7 m apart
    [InlineData(628, 629)]     // 0.7 m apart
    [InlineData(624, 627)]     // 2.1 m apart
    [InlineData(626, 629)]     // 2.1 m apart
    [InlineData(656, 657)]     // an orbit step of about 20 degrees around a plain object
    [InlineData(660, 661)]
    public void Captures_that_moved_too_far_are_refused(int a, int b)
    {
        if (!Present(a, b)) return;
        var result = Register(Load(a, b));
        Assert.Equal(0, result.RegisteredCount);
        Assert.Equal(-1, result.Reference);
        Assert.All(result.Captures, c => Assert.True(c.Pose is null && c.Reason != RefusalReason.None));
        // a pair that has a pose has the right length: the positions of the line are 700 mm apart
        if (result.Pairs[0].Status == PairStatus.TooFar && b - a == 1 && a < 640) Assert.InRange(result.Pairs[0].BaselineMm, 630, 770);
    }

    [Fact]
    public void An_unrelated_capture_in_a_group_is_refused_and_the_rest_registers()
    {
        if (!Present(650, 651, 652, 660)) return;
        var result = Register(Load(650, 651, 660, 652));
        Assert.Equal(3, result.RegisteredCount);
        Assert.False(result.Captures[2].Registered);
        Assert.Equal(RefusalReason.TooFewMatches, result.Captures[2].Reason);
        Assert.InRange(Distance(result.Captures[3]), 75, 97);
    }

    [Fact]
    public void A_real_group_gives_the_same_file_for_any_number_of_threads()
    {
        if (!Present(650, 651, 652)) return;
        var members = Load(650, 651, 652);
        var views = members.Select(m => m.View).ToList();
        string a = CaptureGroup.GroupFile(members, GroupRegistration.Run(views, new GroupOptions(), 2));
        string b = CaptureGroup.GroupFile(members, GroupRegistration.Run(views, new GroupOptions(), 7));
        Assert.Equal(a, b);
    }
}

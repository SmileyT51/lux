using System.Runtime.CompilerServices;

namespace Lux.Engine.Pipeline.Group;

/// <summary>The result of a robust pose estimate.</summary>
public sealed class PoseEstimate
{
    public required RigidPose Pose;
    /// <summary>The indices of the matches that agree with the pose.</summary>
    public required int[] Inliers;
    /// <summary>The median reprojection error of the inliers, in pixels.</summary>
    public double MedianError;
}

/// <summary>
/// Camera pose from points with known 3-D positions and their pixel positions in a second picture: a three-point solver,
/// a random-sample search that tolerates wrong matches, and a least-squares refinement. Also the epipolar test, which
/// checks a pose with matches alone, without 3-D positions.
/// </summary>
public static class PoseSolvers
{
    /// <summary>
    /// The camera poses that see three known points along three given directions. <paramref name="world"/> holds the three
    /// points (9 values) and <paramref name="rays"/> the three unit directions in the camera frame (9 values). Up to four
    /// poses fit. Each one is written to <paramref name="poses"/> as 12 values: the rotation in row order, then the
    /// translation. Returns their number.
    /// </summary>
    public static int ThreePoint(ReadOnlySpan<double> world, ReadOnlySpan<double> rays, Span<double> poses)
    {
        double a2 = Dist2(world, 1, 2), b2 = Dist2(world, 0, 2), c2 = Dist2(world, 0, 1);
        if (a2 < 1e-12 || b2 < 1e-12 || c2 < 1e-12) return 0;
        double ca = Dot(rays, 1, 2), cb = Dot(rays, 0, 2), cg = Dot(rays, 0, 1);
        // distances along the rays: s2 = u·s1, s3 = v·s1. u = N(v) / M(v); the second law of cosines then gives a quartic in v.
        double k = (a2 - c2) / b2;
        Span<double> nv = stackalloc double[] { 1 + k, -2 * k * cb, k - 1 };
        Span<double> mv = stackalloc double[] { 2 * cg, -2 * ca };
        Span<double> m2 = stackalloc double[3], n2 = stackalloc double[5], nm = stackalloc double[4], q = stackalloc double[5];
        MulPoly(mv, mv, m2); MulPoly(nv, nv, n2); MulPoly(nv, mv, nm);
        Span<double> w = stackalloc double[] { 1, -2 * cb, 1 };
        Span<double> wm = stackalloc double[5];
        MulPoly(w, m2, wm);
        double r = c2 / b2;
        for (int i = 0; i < 5; i++)
            q[i] = (i < 3 ? m2[i] : 0) + n2[i] - 2 * cg * (i < 4 ? nm[i] : 0) - r * wm[i];
        Span<double> roots = stackalloc double[4];
        int nr = GroupMath.RealRoots(q, roots), count = 0;
        Span<double> cam = stackalloc double[9];
        for (int i = 0; i < nr; i++)
        {
            double v = roots[i];
            if (!(v > 0)) continue;
            double den = mv[0] + mv[1] * v;
            if (Math.Abs(den) < 1e-12) continue;
            double u = (nv[0] + nv[1] * v + nv[2] * v * v) / den;
            if (!(u > 0)) continue;
            double s = 1 + v * v - 2 * v * cb;
            if (!(s > 1e-18)) continue;
            double s1 = Math.Sqrt(b2 / s), s2 = u * s1, s3 = v * s1;
            for (int j = 0; j < 3; j++) { cam[j] = s1 * rays[j]; cam[3 + j] = s2 * rays[3 + j]; cam[6 + j] = s3 * rays[6 + j]; }
            if (Align(world, cam, poses.Slice(12 * count, 12))) count++;
        }
        return count;
    }

    static void MulPoly(ReadOnlySpan<double> a, ReadOnlySpan<double> b, Span<double> o)
    {
        o.Clear();
        for (int i = 0; i < a.Length; i++)
            for (int j = 0; j < b.Length; j++) o[i + j] += a[i] * b[j];
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static double Dist2(ReadOnlySpan<double> p, int i, int j)
    {
        double x = p[3 * i] - p[3 * j], y = p[3 * i + 1] - p[3 * j + 1], z = p[3 * i + 2] - p[3 * j + 2];
        return x * x + y * y + z * z;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static double Dot(ReadOnlySpan<double> p, int i, int j) => p[3 * i] * p[3 * j] + p[3 * i + 1] * p[3 * j + 1] + p[3 * i + 2] * p[3 * j + 2];

    /// <summary>The rigid transform that takes three points to three other points (same triangle, other frame): the
    /// rotation in row order, then the translation.</summary>
    static bool Align(ReadOnlySpan<double> from, ReadOnlySpan<double> to, Span<double> pose)
    {
        Span<double> fa = stackalloc double[9], fb = stackalloc double[9];
        if (!Frame(from, fa) || !Frame(to, fb)) return false;
        // R = Fb·Faᵀ with the frame axes as columns
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                pose[3 * i + j] = fb[i] * fa[j] + fb[3 + i] * fa[3 + j] + fb[6 + i] * fa[6 + j];
        for (int i = 0; i < 3; i++) pose[9 + i] = to[i] - (pose[3 * i] * from[0] + pose[3 * i + 1] * from[1] + pose[3 * i + 2] * from[2]);
        return true;
    }

    /// <summary>An orthonormal frame on a triangle: the axes as three rows of <paramref name="f"/>.</summary>
    static bool Frame(ReadOnlySpan<double> p, Span<double> f)
    {
        double ax = p[3] - p[0], ay = p[4] - p[1], az = p[5] - p[2];
        double bx = p[6] - p[0], by = p[7] - p[1], bz = p[8] - p[2];
        double n = Math.Sqrt(ax * ax + ay * ay + az * az);
        if (!(n > 1e-12)) return false;
        ax /= n; ay /= n; az /= n;
        double cx = ay * bz - az * by, cy = az * bx - ax * bz, cz = ax * by - ay * bx;
        n = Math.Sqrt(cx * cx + cy * cy + cz * cz);
        if (!(n > 1e-12)) return false;
        cx /= n; cy /= n; cz /= n;
        f[0] = ax; f[1] = ay; f[2] = az;
        f[3] = cy * az - cz * ay; f[4] = cz * ax - cx * az; f[5] = cx * ay - cy * ax;
        f[6] = cx; f[7] = cy; f[8] = cz;
        return true;
    }

    /// <summary>The squared reprojection error of a point, or a very large value when the point is behind the camera.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static double Error2(ReadOnlySpan<double> p, in Pinhole cam, double x, double y, double z, double u, double v)
    {
        double cz = p[6] * x + p[7] * y + p[8] * z + p[11];
        if (!(cz > 1e-6)) return 1e30;
        double cx = p[0] * x + p[1] * y + p[2] * z + p[9], cy = p[3] * x + p[4] * y + p[5] * z + p[10];
        double du = cam.F * cx / cz + cam.Cx - u, dv = cam.F * cy / cz + cam.Cy - v;
        return du * du + dv * dv;
    }

    /// <summary>
    /// The pose of a camera from matches between 3-D points and pixels, some of which are wrong. Random samples of three
    /// matches give candidate poses. The pose that the most matches agree with (within <paramref name="threshold"/> pixels)
    /// is refined on those matches. The samples come from a fixed seed, so the result is repeatable. Returns null when
    /// fewer than <paramref name="minInliers"/> matches agree.
    /// </summary>
    /// <param name="points">3-D points in the first frame, three values each.</param>
    /// <param name="pixels">Their positions in the second picture, two values each.</param>
    public static PoseEstimate? RobustPose(double[] points, double[] pixels, int n, Pinhole cam, double threshold, int minInliers,
                                           int maxIterations = 20000, ulong seed = 1)
    {
        if (n < Math.Max(4, minInliers)) return null;
        var rnd = new SeededRandom(seed);
        double thr2 = threshold * threshold;
        var rays = new double[3 * n];
        for (int i = 0; i < n; i++)
        {
            double x = (pixels[2 * i] - cam.Cx) / cam.F, y = (pixels[2 * i + 1] - cam.Cy) / cam.F, inv = 1.0 / Math.Sqrt(x * x + y * y + 1);
            rays[3 * i] = x * inv; rays[3 * i + 1] = y * inv; rays[3 * i + 2] = inv;
        }
        Span<double> cand = stackalloc double[48], bestPose = stackalloc double[12];
        int bestCount = 0;
        long needed = maxIterations;
        Span<double> w3 = stackalloc double[9], r3 = stackalloc double[9];
        for (long it = 0; it < needed; it++)
        {
            int i0 = rnd.Next(n), i1 = rnd.Next(n), i2 = rnd.Next(n);
            if (i0 == i1 || i0 == i2 || i1 == i2) continue;
            points.AsSpan(3 * i0, 3).CopyTo(w3); points.AsSpan(3 * i1, 3).CopyTo(w3[3..]); points.AsSpan(3 * i2, 3).CopyTo(w3[6..]);
            rays.AsSpan(3 * i0, 3).CopyTo(r3); rays.AsSpan(3 * i1, 3).CopyTo(r3[3..]); rays.AsSpan(3 * i2, 3).CopyTo(r3[6..]);
            int nc = ThreePoint(w3, r3, cand);
            for (int c = 0; c < nc; c++)
            {
                var p = cand.Slice(12 * c, 12);
                int count = 0;
                for (int i = 0; i < n; i++)
                    if (Error2(p, cam, points[3 * i], points[3 * i + 1], points[3 * i + 2], pixels[2 * i], pixels[2 * i + 1]) < thr2) count++;
                if (count <= bestCount) continue;
                bestCount = count; p.CopyTo(bestPose);
                // enough samples to draw an all-correct one with probability 0.99999
                double share = (double)count / n, miss = 1.0 - share * share * share;
                if (miss < 1e-12) needed = Math.Min(needed, it + 1);
                else needed = Math.Min(needed, Math.Max(it + 1, (long)Math.Ceiling(WineCrt.Log(1e-5) / WineCrt.Log(miss))));
            }
        }
        if (bestCount < minInliers) return null;
        var best = new RigidPose(bestPose[..9].ToArray(), bestPose[9..].ToArray());
        // refine on the agreeing matches and select again, three times
        int[] inliers = Array.Empty<int>();
        for (int round = 0; round < 3; round++)
        {
            inliers = Select(best, points, pixels, n, cam, thr2);
            if (inliers.Length < Math.Max(4, minInliers)) return null;
            best = RefinePose(best, points, pixels, inliers, cam, threshold);
        }
        inliers = Select(best, points, pixels, n, cam, thr2);
        if (inliers.Length < Math.Max(4, minInliers)) return null;
        var e = new double[inliers.Length];
        var flat = Flat(best);
        for (int q = 0; q < inliers.Length; q++)
        {
            int i = inliers[q];
            e[q] = Math.Sqrt(Error2(flat, cam, points[3 * i], points[3 * i + 1], points[3 * i + 2], pixels[2 * i], pixels[2 * i + 1]));
        }
        return new PoseEstimate { Pose = best, Inliers = inliers, MedianError = GroupMath.Median(e, e.Length) };
    }

    static double[] Flat(RigidPose p)
    {
        var f = new double[12];
        p.R.CopyTo(f, 0); p.T.CopyTo(f, 9);
        return f;
    }

    static int[] Select(RigidPose pose, double[] points, double[] pixels, int n, in Pinhole cam, double thr2)
    {
        var p = Flat(pose);
        var list = new List<int>();
        for (int i = 0; i < n; i++)
            if (Error2(p, cam, points[3 * i], points[3 * i + 1], points[3 * i + 2], pixels[2 * i], pixels[2 * i + 1]) < thr2) list.Add(i);
        return list.ToArray();
    }

    /// <summary>Least-squares refinement of a pose on the given matches (Gauss–Newton with Cauchy weights of scale
    /// <paramref name="scale"/> pixels).</summary>
    public static RigidPose RefinePose(RigidPose start, double[] points, double[] pixels, int[] use, Pinhole cam, double scale, int iterations = 10)
    {
        double[] r = (double[])start.R.Clone(), t = (double[])start.T.Clone();
        var h = new double[36]; var g = new double[6];
        Span<double> ju = stackalloc double[6], jv = stackalloc double[6];
        double s2 = scale * scale;
        for (int it = 0; it < iterations; it++)
        {
            Array.Clear(h); Array.Clear(g);
            foreach (int i in use)
            {
                double x = points[3 * i], y = points[3 * i + 1], z = points[3 * i + 2];
                double ax = r[0] * x + r[1] * y + r[2] * z, ay = r[3] * x + r[4] * y + r[5] * z, az = r[6] * x + r[7] * y + r[8] * z;
                double cx = ax + t[0], cy = ay + t[1], cz = az + t[2];
                if (!(cz > 1e-6)) continue;
                double iz = 1.0 / cz, fu = cam.F * iz, du = cam.F * cx * iz + cam.Cx - pixels[2 * i], dv = cam.F * cy * iz + cam.Cy - pixels[2 * i + 1];
                // gradient of u and v by the camera-frame point, then by the rotation (a × g) and the translation (g)
                double gux = fu, guz = -fu * cx * iz, gvy = fu, gvz = -fu * cy * iz;
                ju[0] = ay * guz; ju[1] = az * gux - ax * guz; ju[2] = -ay * gux; ju[3] = gux; ju[4] = 0; ju[5] = guz;
                jv[0] = ay * gvz - az * gvy; jv[1] = -ax * gvz; jv[2] = ax * gvy; jv[3] = 0; jv[4] = gvy; jv[5] = gvz;
                double wu = 1.0 / (1.0 + du * du / s2), wv = 1.0 / (1.0 + dv * dv / s2);
                for (int a = 0; a < 6; a++)
                {
                    g[a] += wu * ju[a] * du + wv * jv[a] * dv;
                    for (int b = a; b < 6; b++) h[a * 6 + b] += wu * ju[a] * ju[b] + wv * jv[a] * jv[b];
                }
            }
            for (int a = 0; a < 6; a++)
            {
                h[a * 6 + a] *= 1.0 + 1e-9;
                for (int b = 0; b < a; b++) h[a * 6 + b] = h[b * 6 + a];
            }
            if (!GroupMath.SolveSymmetric(h, g, 6)) break;
            var dr = GroupMath.Rotation(-g[0], -g[1], -g[2]);
            r = GroupMath.Mul3(dr, r);
            t[0] -= g[3]; t[1] -= g[4]; t[2] -= g[5];
            double step = Math.Abs(g[0]) + Math.Abs(g[1]) + Math.Abs(g[2]);
            if (step < 1e-10 && Math.Abs(g[3]) + Math.Abs(g[4]) + Math.Abs(g[5]) < 1e-6) break;
        }
        return new RigidPose(r, t);
    }

    /// <summary>The fundamental matrix of two pinhole cameras with the pose <paramref name="ab"/> from the first to the
    /// second: <c>xbᵀ·F·xa = 0</c> for pixel positions of the same point.</summary>
    public static double[] Fundamental(in Pinhole a, in Pinhole b, RigidPose ab)
    {
        double[] r = ab.R, t = ab.T;
        // E = [t]×·R
        var e = new double[9];
        for (int j = 0; j < 3; j++)
        {
            e[j] = t[1] * r[6 + j] - t[2] * r[3 + j];
            e[3 + j] = t[2] * r[j] - t[0] * r[6 + j];
            e[6 + j] = t[0] * r[3 + j] - t[1] * r[j];
        }
        // F = Kb⁻ᵀ·E·Ka⁻¹ with K⁻¹ = [1/f 0 −cx/f; 0 1/f −cy/f; 0 0 1]
        var m = new double[9];
        for (int i = 0; i < 3; i++)
        {
            m[3 * i] = e[3 * i] / a.F; m[3 * i + 1] = e[3 * i + 1] / a.F;
            m[3 * i + 2] = e[3 * i + 2] - (e[3 * i] * a.Cx + e[3 * i + 1] * a.Cy) / a.F;
        }
        var f = new double[9];
        for (int j = 0; j < 3; j++)
        {
            f[j] = m[j] / b.F; f[3 + j] = m[3 + j] / b.F;
            f[6 + j] = m[6 + j] - (m[j] * b.Cx + m[3 + j] * b.Cy) / b.F;
        }
        return f;
    }

    /// <summary>The first-order distance of a match from the epipolar geometry, in pixels (the Sampson distance).</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static double EpipolarDistance(double[] f, double xa, double ya, double xb, double yb)
    {
        double l0 = f[0] * xa + f[1] * ya + f[2], l1 = f[3] * xa + f[4] * ya + f[5], l2 = f[6] * xa + f[7] * ya + f[8];
        double m0 = f[0] * xb + f[3] * yb + f[6], m1 = f[1] * xb + f[4] * yb + f[7];
        double num = xb * l0 + yb * l1 + l2, den = l0 * l0 + l1 * l1 + m0 * m0 + m1 * m1;
        return Math.Abs(num) / Math.Sqrt(den + 1e-300);
    }
}

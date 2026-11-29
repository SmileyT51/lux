using System.Runtime.CompilerServices;

namespace Lux.Engine.Pipeline.Group;

/// <summary>The robust loss of the bundle adjustment. Both grow more slowly than the square for large errors.</summary>
public enum RobustLoss
{
    /// <summary>Linear growth for large errors. Tolerates a start that is far off.</summary>
    SoftL1,
    /// <summary>Logarithmic growth for large errors. Ignores wrong matches almost completely.</summary>
    Cauchy,
}

/// <summary>
/// A bundle adjustment over several captures: the camera poses and the 3-D points move until the points project onto
/// their measured pixel positions. A depth prior pulls the distance of a point from a camera towards the value of that
/// capture's depth map. The priors give the result its metric scale. The first camera is fixed and defines the frame.
/// </summary>
public sealed class GroupBundle
{
    public required Pinhole[] Cameras;
    /// <summary>World to camera, one for each camera. The solver replaces them. The first is not changed.</summary>
    public required RigidPose[] Poses;
    /// <summary>The points in the world frame, three values each. The solver changes them in place.</summary>
    public required double[] Points;
    /// <summary>Pixel measurements: camera, point and position.</summary>
    public required int[] ObsCamera, ObsPoint;
    public required double[] ObsU, ObsV;
    /// <summary>Depth priors: camera, point, the distance along the camera's view axis in millimeters, and its standard
    /// deviation. A prior of one standard deviation weighs as much as a pixel error of one pixel.</summary>
    public int[] PriorCamera = Array.Empty<int>(), PriorPoint = Array.Empty<int>();
    public double[] PriorZ = Array.Empty<double>(), PriorSigma = Array.Empty<double>();

    int PointCount => Points.Length / 3;

    /// <summary>The pixel error of each measurement at the current state. A very large value for a point behind its camera.</summary>
    public double[] PixelErrors()
    {
        var e = new double[ObsCamera.Length];
        for (int i = 0; i < e.Length; i++)
        {
            Project(ObsCamera[i], ObsPoint[i], out double u, out double v, out double z);
            if (!(z > 1e-6)) { e[i] = 1e15; continue; }
            double du = u - ObsU[i], dv = v - ObsV[i];
            e[i] = Math.Sqrt(du * du + dv * dv);
        }
        return e;
    }

    /// <summary>The distance of a point along a camera's view axis.</summary>
    public double DepthOf(int camera, int point)
    {
        var p = Poses[camera];
        return p.R[6] * Points[3 * point] + p.R[7] * Points[3 * point + 1] + p.R[8] * Points[3 * point + 2] + p.T[2];
    }

    void Project(int c, int p, out double u, out double v, out double z)
    {
        double[] r = Poses[c].R, t = Poses[c].T;
        double x = Points[3 * p], y = Points[3 * p + 1], zz = Points[3 * p + 2];
        double cx = r[0] * x + r[1] * y + r[2] * zz + t[0], cy = r[3] * x + r[4] * y + r[5] * zz + t[1];
        z = r[6] * x + r[7] * y + r[8] * zz + t[2];
        double iz = z > 1e-6 ? 1.0 / z : 0;
        u = Cameras[c].F * cx * iz + Cameras[c].Cx; v = Cameras[c].F * cy * iz + Cameras[c].Cy;
    }

    /// <summary>
    /// Set the overall size from the depth priors in closed form: every position and point is multiplied by the median
    /// ratio of the prior distance to the current distance. The iterative solver finds this one direction only slowly.
    /// Returns the factor (1 without priors).
    /// </summary>
    public double ScaleToPriors()
    {
        var ratio = new double[PriorCamera.Length];
        int n = 0;
        for (int i = 0; i < PriorCamera.Length; i++)
        {
            double z = DepthOf(PriorCamera[i], PriorPoint[i]);
            if (z > 100) ratio[n++] = PriorZ[i] / z;
        }
        if (n < 3) return 1;
        double s = GroupMath.Median(ratio, n);
        if (!(s > 0)) return 1;
        for (int i = 0; i < Points.Length; i++) Points[i] *= s;
        for (int c = 1; c < Poses.Length; c++)
            Poses[c] = new RigidPose(Poses[c].R, new[] { Poses[c].T[0] * s, Poses[c].T[1] * s, Poses[c].T[2] * s });
        return s;
    }

    static double Rho(double z, RobustLoss loss) => loss == RobustLoss.Cauchy ? WineCrt.Log(1.0 + z) : 2.0 * (Math.Sqrt(1.0 + z) - 1.0);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static double Weight(double z, RobustLoss loss) => loss == RobustLoss.Cauchy ? 1.0 / (1.0 + z) : 1.0 / Math.Sqrt(1.0 + z);

    /// <summary>The robust cost of the current state.</summary>
    double Cost(RobustLoss loss, double scale)
    {
        double s2 = scale * scale, cost = 0;
        for (int i = 0; i < ObsCamera.Length; i++)
        {
            Project(ObsCamera[i], ObsPoint[i], out double u, out double v, out double z);
            if (!(z > 1e-6)) { cost += 2 * s2 * Rho(1e6, loss); continue; }
            double du = u - ObsU[i], dv = v - ObsV[i];
            cost += s2 * (Rho(du * du / s2, loss) + Rho(dv * dv / s2, loss));
        }
        for (int i = 0; i < PriorCamera.Length; i++)
        {
            double d = (DepthOf(PriorCamera[i], PriorPoint[i]) - PriorZ[i]) / PriorSigma[i];
            cost += s2 * Rho(d * d / s2, loss);
        }
        return cost;
    }

    /// <summary>
    /// Minimize the robust cost (Levenberg–Marquardt; the points are eliminated from the linear system, so its size is six
    /// values for each free camera). <paramref name="scale"/> is the error, in pixels, above which a measurement counts as
    /// doubtful. Returns the number of iterations.
    /// </summary>
    public int Solve(RobustLoss loss, double scale, int maxIterations)
    {
        int nc = Cameras.Length, np = PointCount, nf = 6 * (nc - 1), no = ObsCamera.Length, nd = PriorCamera.Length;
        if (nf == 0 || np == 0) return 0;
        // the rows of each point: measurements first, then priors, each in input order
        var first = new int[np + 1];
        for (int i = 0; i < no; i++) first[ObsPoint[i] + 1]++;
        for (int i = 0; i < nd; i++) first[PriorPoint[i] + 1]++;
        for (int p = 0; p < np; p++) first[p + 1] += first[p];
        var rows = new int[no + nd];
        var fill = new int[np];
        for (int i = 0; i < no; i++) rows[first[ObsPoint[i]] + fill[ObsPoint[i]]++] = i;
        for (int i = 0; i < nd; i++) rows[first[PriorPoint[i]] + fill[PriorPoint[i]]++] = no + i;

        double s2 = scale * scale, lambda = 1e-4;
        var hcc = new double[nf * nf]; var gc = new double[nf];
        var hpp = new double[6 * np]; var gp = new double[3 * np];
        var w = new double[18 * (no + nd)];            // camera–point block of each row's camera, summed over the rows of that camera
        var s = new double[nf * nf]; var bs = new double[nf];
        var dp = new double[3 * np];
        var savedPoints = new double[Points.Length];
        var savedPoses = new RigidPose[nc];
        Span<double> jc = stackalloc double[12], jp = stackalloc double[6], inv = stackalloc double[6], wi = stackalloc double[18];
        double cost = Cost(loss, scale);
        int iterations = 0;
        for (; iterations < maxIterations; iterations++)
        {
            Array.Clear(hcc); Array.Clear(gc); Array.Clear(hpp); Array.Clear(gp); Array.Clear(w);
            for (int p = 0; p < np; p++)
            {
                double x = Points[3 * p], y = Points[3 * p + 1], z = Points[3 * p + 2];
                for (int q = first[p]; q < first[p + 1]; q++)
                {
                    int row = rows[q];
                    bool prior = row >= no;
                    int c = prior ? PriorCamera[row - no] : ObsCamera[row];
                    double[] r = Poses[c].R, t = Poses[c].T;
                    double ax = r[0] * x + r[1] * y + r[2] * z, ay = r[3] * x + r[4] * y + r[5] * z, az = r[6] * x + r[7] * y + r[8] * z;
                    double cx = ax + t[0], cy = ay + t[1], cz = az + t[2];
                    int nr;
                    double r0, r1 = 0, w0, w1 = 0;
                    if (prior)
                    {
                        double isig = 1.0 / PriorSigma[row - no];
                        r0 = (cz - PriorZ[row - no]) * isig;
                        w0 = Weight(r0 * r0 / s2, loss);
                        // gradient (0, 0, 1/sigma): rotation part a × g, translation part g, point part gᵀ·R
                        jc[0] = ay * isig; jc[1] = -ax * isig; jc[2] = 0; jc[3] = 0; jc[4] = 0; jc[5] = isig;
                        jp[0] = r[6] * isig; jp[1] = r[7] * isig; jp[2] = r[8] * isig;
                        nr = 1;
                    }
                    else
                    {
                        if (!(cz > 1e-6)) continue;
                        double f = Cameras[c].F, iz = 1.0 / cz, fu = f * iz;
                        r0 = f * cx * iz + Cameras[c].Cx - ObsU[row]; r1 = f * cy * iz + Cameras[c].Cy - ObsV[row];
                        w0 = Weight(r0 * r0 / s2, loss); w1 = Weight(r1 * r1 / s2, loss);
                        double guz = -fu * cx * iz, gvz = -fu * cy * iz;
                        jc[0] = ay * guz; jc[1] = az * fu - ax * guz; jc[2] = -ay * fu; jc[3] = fu; jc[4] = 0; jc[5] = guz;
                        jc[6] = ay * gvz - az * fu; jc[7] = -ax * gvz; jc[8] = ax * fu; jc[9] = 0; jc[10] = fu; jc[11] = gvz;
                        jp[0] = fu * r[0] + guz * r[6]; jp[1] = fu * r[1] + guz * r[7]; jp[2] = fu * r[2] + guz * r[8];
                        jp[3] = fu * r[3] + gvz * r[6]; jp[4] = fu * r[4] + gvz * r[7]; jp[5] = fu * r[5] + gvz * r[8];
                        nr = 2;
                    }
                    int co = 6 * (c - 1);
                    for (int k = 0; k < nr; k++)
                    {
                        double wk = k == 0 ? w0 : w1, rk = k == 0 ? r0 : r1;
                        int jo = 6 * k, po = 3 * k;
                        hpp[6 * p] += wk * jp[po] * jp[po]; hpp[6 * p + 1] += wk * jp[po] * jp[po + 1]; hpp[6 * p + 2] += wk * jp[po] * jp[po + 2];
                        hpp[6 * p + 3] += wk * jp[po + 1] * jp[po + 1]; hpp[6 * p + 4] += wk * jp[po + 1] * jp[po + 2]; hpp[6 * p + 5] += wk * jp[po + 2] * jp[po + 2];
                        gp[3 * p] += wk * jp[po] * rk; gp[3 * p + 1] += wk * jp[po + 1] * rk; gp[3 * p + 2] += wk * jp[po + 2] * rk;
                        if (c == 0) continue;
                        for (int a = 0; a < 6; a++)
                        {
                            double ja = wk * jc[jo + a];
                            gc[co + a] += ja * rk;
                            for (int b = a; b < 6; b++) hcc[(co + a) * nf + co + b] += ja * jc[jo + b];
                            w[18 * q + 3 * a] += ja * jp[po]; w[18 * q + 3 * a + 1] += ja * jp[po + 1]; w[18 * q + 3 * a + 2] += ja * jp[po + 2];
                        }
                    }
                }
            }
            for (int a = 0; a < nf; a++) for (int b = 0; b < a; b++) hcc[a * nf + b] = hcc[b * nf + a];

            bool improved = false;
            for (int attempt = 0; attempt < 12 && !improved; attempt++)
            {
                // reduced system: S = Hcc − Σ W·Hpp⁻¹·Wᵀ, with the damping on both diagonals
                Array.Copy(hcc, s, nf * nf);
                for (int a = 0; a < nf; a++) { s[a * nf + a] += lambda * hcc[a * nf + a] + 1e-12; bs[a] = gc[a]; }
                for (int p = 0; p < np; p++)
                {
                    if (!InversePoint(hpp, p, lambda, inv)) continue;
                    double g0 = gp[3 * p], g1 = gp[3 * p + 1], g2 = gp[3 * p + 2];
                    for (int q = first[p]; q < first[p + 1]; q++)
                    {
                        int c1 = Camera(rows[q], no);
                        if (c1 == 0) continue;
                        int o1 = 6 * (c1 - 1);
                        for (int a = 0; a < 6; a++)
                        {
                            double w0 = w[18 * q + 3 * a], w1 = w[18 * q + 3 * a + 1], w2 = w[18 * q + 3 * a + 2];
                            wi[3 * a] = w0 * inv[0] + w1 * inv[1] + w2 * inv[2];
                            wi[3 * a + 1] = w0 * inv[1] + w1 * inv[3] + w2 * inv[4];
                            wi[3 * a + 2] = w0 * inv[2] + w1 * inv[4] + w2 * inv[5];
                            bs[o1 + a] -= wi[3 * a] * g0 + wi[3 * a + 1] * g1 + wi[3 * a + 2] * g2;
                        }
                        for (int q2 = first[p]; q2 < first[p + 1]; q2++)
                        {
                            int c2 = Camera(rows[q2], no);
                            if (c2 == 0) continue;
                            int o2 = 6 * (c2 - 1);
                            for (int a = 0; a < 6; a++)
                                for (int b = 0; b < 6; b++)
                                    s[(o1 + a) * nf + o2 + b] -= wi[3 * a] * w[18 * q2 + 3 * b] + wi[3 * a + 1] * w[18 * q2 + 3 * b + 1] + wi[3 * a + 2] * w[18 * q2 + 3 * b + 2];
                        }
                    }
                }
                if (!GroupMath.SolveSymmetric(s, bs, nf)) { lambda *= 10; continue; }
                // bs is now the camera step (to subtract); the point steps follow from it
                for (int p = 0; p < np; p++)
                {
                    dp[3 * p] = dp[3 * p + 1] = dp[3 * p + 2] = 0;
                    if (!InversePoint(hpp, p, lambda, inv)) continue;
                    double g0 = gp[3 * p], g1 = gp[3 * p + 1], g2 = gp[3 * p + 2];
                    for (int q = first[p]; q < first[p + 1]; q++)
                    {
                        int c1 = Camera(rows[q], no);
                        if (c1 == 0) continue;
                        int o1 = 6 * (c1 - 1);
                        for (int a = 0; a < 6; a++)
                        {
                            double d = bs[o1 + a];
                            g0 -= w[18 * q + 3 * a] * d; g1 -= w[18 * q + 3 * a + 1] * d; g2 -= w[18 * q + 3 * a + 2] * d;
                        }
                    }
                    dp[3 * p] = inv[0] * g0 + inv[1] * g1 + inv[2] * g2;
                    dp[3 * p + 1] = inv[1] * g0 + inv[3] * g1 + inv[4] * g2;
                    dp[3 * p + 2] = inv[2] * g0 + inv[4] * g1 + inv[5] * g2;
                }
                Array.Copy(Points, savedPoints, Points.Length);
                Array.Copy(Poses, savedPoses, nc);
                for (int i = 0; i < Points.Length; i++) Points[i] -= dp[i];
                for (int c = 1; c < nc; c++)
                {
                    int o = 6 * (c - 1);
                    var dr = GroupMath.Rotation(-bs[o], -bs[o + 1], -bs[o + 2]);
                    var t = Poses[c].T;
                    Poses[c] = new RigidPose(GroupMath.Mul3(dr, Poses[c].R), new[] { t[0] - bs[o + 3], t[1] - bs[o + 4], t[2] - bs[o + 5] });
                }
                double next = Cost(loss, scale);
                if (next < cost)
                {
                    improved = true;
                    double gain = (cost - next) / Math.Max(cost, 1e-300);
                    cost = next;
                    lambda = Math.Max(lambda / 3, 1e-10);
                    if (gain < 1e-7) return iterations + 1;
                }
                else
                {
                    Array.Copy(savedPoints, Points, Points.Length);
                    Array.Copy(savedPoses, Poses, nc);
                    lambda *= 4;
                }
            }
            if (!improved) break;
        }
        return iterations;
    }

    /// <summary>The camera of a row: measurements come first, then priors.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    int Camera(int row, int no) => row >= no ? PriorCamera[row - no] : ObsCamera[row];

    /// <summary>The inverse of a point's damped 3×3 block (six distinct values).</summary>
    static bool InversePoint(double[] hpp, int p, double lambda, Span<double> inv)
    {
        double d = 1 + lambda;
        return GroupMath.InvertSymmetric3(hpp[6 * p] * d + 1e-18, hpp[6 * p + 1], hpp[6 * p + 2], hpp[6 * p + 3] * d + 1e-18, hpp[6 * p + 4], hpp[6 * p + 5] * d + 1e-18, inv);
    }
}

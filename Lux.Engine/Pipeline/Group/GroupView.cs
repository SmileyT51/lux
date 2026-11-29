namespace Lux.Engine.Pipeline.Group;

/// <summary>
/// One capture as the group registration sees it: a picture with its features, the metric depth of each picture pixel,
/// and the pinhole camera of the picture. Positions are in picture pixels. Depths are distances along the view axis in
/// millimeters.
/// </summary>
public sealed class GroupView
{
    public required string Name { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required Pinhole Camera { get; init; }
    public required FeatureSet Features { get; init; }
    /// <summary>The depth map on the picture grid, millimeters.</summary>
    public required float[] Depth { get; init; }
    /// <summary>The blur of the picture, as the sigma of a Gaussian in picture pixels (<see cref="Sharpness.BlurSigma"/>).</summary>
    public double BlurSigma { get; init; }

    /// <summary>The depth at each feature, and whether it can be trusted (<see cref="PrepareDepth"/>).</summary>
    public double[] FeatureDepth { get; private set; } = Array.Empty<double>();
    public bool[] FeatureDepthValid { get; private set; } = Array.Empty<bool>();

    /// <summary>
    /// Read the depth at each feature. A depth is not used when it is outside the given range, or when a depth step lies
    /// within <paramref name="edgeDistance"/> pixels: the depth map is not reliable beside a step. A step is a change of the
    /// inverse depth by more than 8 % inside a 5×5 window.
    /// </summary>
    public void PrepareDepth(double minMm, double maxMm, int edgeDistance = 3)
    {
        int n = Features.Count;
        FeatureDepth = new double[n];
        FeatureDepthValid = new bool[n];
        for (int i = 0; i < n; i++)
        {
            int x = (int)Math.Round(Features.X[i]), y = (int)Math.Round(Features.Y[i]);
            if (x < 0 || y < 0 || x >= Width || y >= Height) continue;
            double z = Depth[y * Width + x];
            FeatureDepth[i] = z;
            if (!(z > minMm && z < maxMm)) continue;
            FeatureDepthValid[i] = !NearStep(x, y, edgeDistance);
        }
    }

    bool NearStep(int x, int y, int distance)
    {
        int d2 = distance * distance;
        for (int dy = -distance; dy <= distance; dy++)
            for (int dx = -distance; dx <= distance; dx++)
            {
                if (dx * dx + dy * dy > d2) continue;
                int px = x + dx, py = y + dy;
                if (px < 0 || py < 0 || px >= Width || py >= Height) continue;
                float lo = float.MaxValue, hi = 0;
                for (int wy = Math.Max(0, py - 2); wy <= Math.Min(Height - 1, py + 2); wy++)
                {
                    int row = wy * Width;
                    for (int wx = Math.Max(0, px - 2); wx <= Math.Min(Width - 1, px + 2); wx++)
                    {
                        float z = Depth[row + wx];
                        float inv = 1f / (z > 1f ? z : 1f);
                        if (inv < lo) lo = inv;
                        if (inv > hi) hi = inv;
                    }
                }
                if (hi - lo > 0.08f * hi) return true;
            }
        return false;
    }

    /// <summary>The 3-D position of a feature in this capture's camera frame, from its depth.</summary>
    public void PointOf(int feature, Span<double> xyz)
    {
        double z = FeatureDepth[feature];
        xyz[0] = (Features.X[feature] - Camera.Cx) / Camera.F * z;
        xyz[1] = (Features.Y[feature] - Camera.Cy) / Camera.F * z;
        xyz[2] = z;
    }
}

/// <summary>Measures how sharp a picture is.</summary>
public static class Sharpness
{
    /// <summary>
    /// The blur of a gray picture as the sigma of a Gaussian, in pixels. The strongest edges of the picture are blurred
    /// with sigma 1 and with sigma 4. A sharp edge loses much more of its gradient between the two than an edge that is
    /// already soft, so the ratio of the two gradients gives the blur of the picture itself. The two axes are measured
    /// separately (a camera shake blurs one direction only) and the larger value is returned.
    /// </summary>
    public static double BlurSigma(byte[] gray, int w, int h, int threads)
    {
        var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) };
        int n = w * h;
        float[] b1 = ScratchPool.Rent<float>(n), b4 = ScratchPool.Rent<float>(n), tmp = ScratchPool.Rent<float>(n);
        float[] g1 = ScratchPool.Rent<float>(n), g4 = ScratchPool.Rent<float>(n);
        try
        {
            for (int i = 0; i < n; i++) b1[i] = gray[i];
            GroupImage.Blur(b1, b4, tmp, w, h, 4.0, po);
            GroupImage.Blur(b1, b1, tmp, w, h, 1.0, po);
            double worst = 0;
            for (int axis = 0; axis < 2; axis++)
            {
                Gradient(b1, g1, w, h, axis, po);
                Gradient(b4, g4, w, h, axis, po);
                worst = Math.Max(worst, AxisBlur(g1, g4, w, h, axis));
            }
            return worst;
        }
        finally
        {
            ScratchPool.Return(b1); ScratchPool.Return(b4); ScratchPool.Return(tmp); ScratchPool.Return(g1); ScratchPool.Return(g4);
        }
    }

    /// <summary>The absolute Sobel gradient along one axis (0 = x). The border is 0.</summary>
    static void Gradient(float[] s, float[] g, int w, int h, int axis, ParallelOptions po)
    {
        Parallel.For(0, h, po, y =>
        {
            int row = y * w;
            if (y == 0 || y == h - 1) { Array.Clear(g, row, w); return; }
            g[row] = 0; g[row + w - 1] = 0;
            for (int x = 1; x < w - 1; x++)
            {
                int p = row + x;
                float v = axis == 0
                    ? (s[p - w + 1] - s[p - w - 1]) + 2 * (s[p + 1] - s[p - 1]) + (s[p + w + 1] - s[p + w - 1])
                    : (s[p + w - 1] - s[p - w - 1]) + 2 * (s[p + w] - s[p - w]) + (s[p + w + 1] - s[p - w + 1]);
                g[p] = Math.Abs(v);
            }
        });
    }

    static double AxisBlur(float[] g1, float[] g4, int w, int h, int axis)
    {
        int n = w * h;
        // the strongest 1 % of the coarse gradient, from a histogram
        float max = 0;
        for (int i = 0; i < n; i++) if (g4[i] > max) max = g4[i];
        if (!(max > 0)) return 99;
        const int Bins = 4096;
        var hist = new int[Bins];
        float k = (Bins - 1) / max;
        for (int i = 0; i < n; i++) hist[(int)(g4[i] * k)]++;
        int want = n / 100, sum = 0, bin = Bins - 1;
        for (; bin > 0; bin--) { sum += hist[bin]; if (sum >= want) break; }
        float limit = bin / k;
        // at each of them: the largest fine and coarse gradient within 4 pixels along the axis
        int step = axis == 0 ? 1 : w;
        var ratios = new double[sum + 1];
        int m = 0;
        for (int y = 4; y < h - 4; y++)
            for (int x = 4; x < w - 4; x++)
            {
                int p = y * w + x;
                if (!(g4[p] >= limit) || m >= ratios.Length) continue;
                float m1 = 0, m4 = 0;
                for (int d = -4; d <= 4; d++)
                {
                    float a = g1[p + d * step], b = g4[p + d * step];
                    if (a > m1) m1 = a;
                    if (b > m4) m4 = b;
                }
                ratios[m++] = m1 / Math.Max(m4, 1e-6f);
            }
        if (m == 0) return 99;
        double r = GroupMath.Median(ratios, m);
        if (r <= 1.0001) return 99;
        // peak gradient of a blurred step ∝ 1/sqrt(blur² + s² + a): r² = (blur² + 16 + a) / (blur² + 1 + a)
        const double a0 = 0.5;
        double b2 = (16 + a0 - r * r * (1 + a0)) / (r * r - 1);
        return Math.Sqrt(Math.Max(b2, 0));
    }
}

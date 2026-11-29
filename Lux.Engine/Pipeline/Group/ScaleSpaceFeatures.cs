using System.Runtime.CompilerServices;

namespace Lux.Engine.Pipeline.Group;

/// <summary>Settings of the feature detector.</summary>
public sealed record FeatureOptions
{
    /// <summary>Double the picture before the first octave. This finds the smallest structures too.</summary>
    public bool DoubleSize { get; init; } = true;
    /// <summary>Equalize the local contrast before detection.</summary>
    public bool Equalize { get; init; } = true;
    /// <summary>Scale steps per octave.</summary>
    public int Layers { get; init; } = 3;
    /// <summary>Blur of the first image of each octave.</summary>
    public double Sigma { get; init; } = 1.6;
    /// <summary>Smallest contrast of a feature, as a fraction of the full range.</summary>
    public double Contrast { get; init; } = 0.015;
    /// <summary>Largest ratio of the two principal curvatures. Features on straight edges exceed it.</summary>
    public double EdgeRatio { get; init; } = 10;
    /// <summary>The strongest features are kept, up to this number.</summary>
    public int MaxFeatures { get; init; } = 24000;
}

/// <summary>The features of one picture: positions in picture pixels, the scale, the orientation and a 128-value descriptor
/// for each feature. Descriptor values are whole numbers from 0 to 255.</summary>
public sealed class FeatureSet
{
    public const int DescriptorLength = 128;
    public int Count;
    public float[] X = Array.Empty<float>(), Y = Array.Empty<float>();
    /// <summary>The blur radius at which the feature was found, in picture pixels.</summary>
    public float[] Scale = Array.Empty<float>();
    /// <summary>The main gradient direction in radians (x to the right, y down).</summary>
    public float[] Angle = Array.Empty<float>();
    public float[] Strength = Array.Empty<float>();
    public float[] Descriptors = Array.Empty<float>();
}

/// <summary>
/// A scale-space feature detector with a gradient-histogram descriptor. Features are the extrema of the difference of
/// Gaussian-blurred copies of the picture over position and scale. Each feature gets the direction of the strongest local
/// gradient, and a descriptor: 4×4 cells around the feature, each with a histogram of gradient directions in 8 bins,
/// measured relative to the feature's direction and scale. A feature keeps its descriptor when the picture is moved,
/// turned, resized or changes brightness.
/// </summary>
public static class ScaleSpaceFeatures
{
    const int Border = 5, OriBins = 36, Cells = 4, Bins = 8, BandRows = 32;
    const double LayerStep = 1.2599210498948732;   // 2^(1/3)

    struct Key { public float X, Y, Scl, Response, Angle; public int Layer; }

    /// <summary>Detect and describe the features of a gray picture.</summary>
    public static FeatureSet Detect(byte[] gray, int w, int h, FeatureOptions o, int threads)
    {
        if (o.Layers != 3) throw new ArgumentException("the detector uses three layers per octave");
        var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) };
        int bw = o.DoubleSize ? 2 * w : w, bh = o.DoubleSize ? 2 * h : h;
        int planes = o.Layers + 3, n0 = bw * bh;
        var g = new float[planes][];
        for (int i = 0; i < planes; i++) g[i] = ScratchPool.Rent<float>(n0);
        var tmp = ScratchPool.Rent<float>(n0);
        byte[]? equalized = o.Equalize ? ScratchPool.Rent<byte>(w * h) : null;
        var all = new List<(Key K, int Octave)>();
        var descs = new List<float[]>();
        try
        {
            var src = gray;
            if (equalized is not null) { GroupImage.EqualizeLocal(gray, equalized, w, h); src = equalized; }
            // the first image: the picture has a blur of about 0.5 px of its own
            if (o.DoubleSize)
            {
                GroupImage.Upsample2(src, w, h, g[0], po);
                GroupImage.Blur(g[0], g[0], tmp, bw, bh, Math.Sqrt(o.Sigma * o.Sigma - 1.0), po);
            }
            else
            {
                for (int i = 0; i < n0; i++) g[0][i] = src[i];
                GroupImage.Blur(g[0], g[0], tmp, bw, bh, Math.Sqrt(o.Sigma * o.Sigma - 0.25), po);
            }
            var steps = new double[planes];
            for (int i = 1; i < planes; i++)
            {
                double prev = o.Sigma * Pow(LayerStep, i - 1), total = prev * LayerStep;
                steps[i] = Math.Sqrt(total * total - prev * prev);
            }
            float pre = (float)(0.5 * o.Contrast / o.Layers * 255), contrast = (float)(o.Contrast / o.Layers * 255);
            float edge = (float)((o.EdgeRatio + 1) * (o.EdgeRatio + 1) / o.EdgeRatio);
            int ow = bw, oh = bh;
            for (int oct = 0; Math.Min(ow, oh) >= 4 * Border; oct++)
            {
                for (int i = 1; i < planes; i++) GroupImage.Blur(g[i - 1], g[i], tmp, ow, oh, steps[i], po);
                // bands of rows, each with its own list; the lists are joined in band order
                int cw = ow, ch = oh, bandCount = (oh + BandRows - 1) / BandRows;
                var bands = new List<Key>?[bandCount];
                Parallel.For(0, bandCount, po, band =>
                {
                    List<Key>? found = null;
                    int y1 = Math.Min(ch - Border, (band + 1) * BandRows);
                    for (int y = Math.Max(Border, band * BandRows); y < y1; y++) ScanRow(g, cw, ch, y, o, pre, contrast, edge, ref found);
                    bands[band] = found;
                });
                var keys = new List<Key>();
                for (int band = 0; band < bandCount; band++) if (bands[band] is { } r) keys.AddRange(r);
                if (keys.Count > o.MaxFeatures) keys = Strongest(keys, o.MaxFeatures);
                var d = new float[keys.Count * FeatureSet.DescriptorLength];
                var kk = keys;
                Parallel.For(0, keys.Count, po, i => Describe(g[kk[i].Layer], cw, ch, kk[i], d.AsSpan(i * FeatureSet.DescriptorLength, FeatureSet.DescriptorLength)));
                foreach (var k in keys) all.Add((k, oct));
                descs.Add(d);
                // the next octave starts from the image with twice the blur
                GroupImage.Decimate2(g[o.Layers], ow, oh, tmp);
                ow /= 2; oh /= 2;
                Array.Copy(tmp, g[0], ow * oh);
            }
        }
        finally
        {
            for (int i = 0; i < planes; i++) ScratchPool.Return(g[i]);
            ScratchPool.Return(tmp);
            ScratchPool.Return(equalized);
        }
        return Collect(all, descs, o);
    }

    /// <summary>The strongest features in a fixed order: by strength, then by their place in the list.</summary>
    static List<Key> Strongest(List<Key> keys, int max)
    {
        var idx = new int[keys.Count];
        for (int i = 0; i < idx.Length; i++) idx[i] = i;
        Array.Sort(idx, (a, b) => { int c = keys[b].Response.CompareTo(keys[a].Response); return c != 0 ? c : a.CompareTo(b); });
        Array.Sort(idx, 0, max);
        var o = new List<Key>(max);
        for (int i = 0; i < max; i++) o.Add(keys[idx[i]]);
        return o;
    }

    static FeatureSet Collect(List<(Key K, int Octave)> all, List<float[]> descs, FeatureOptions o)
    {
        int n = all.Count;
        // the place of each feature's descriptor: octave block and index inside it
        var block = new int[n]; var inside = new int[n];
        for (int i = 0, oct = -1, k = 0; i < n; i++)
        {
            if (all[i].Octave != oct) { oct = all[i].Octave; k = 0; }
            block[i] = oct; inside[i] = k++;
        }
        var order = new int[n];
        for (int i = 0; i < n; i++) order[i] = i;
        Array.Sort(order, (a, b) => { int c = all[b].K.Response.CompareTo(all[a].K.Response); return c != 0 ? c : a.CompareTo(b); });
        int keep = Math.Min(n, o.MaxFeatures);
        var f = new FeatureSet
        {
            X = new float[keep], Y = new float[keep], Scale = new float[keep], Angle = new float[keep], Strength = new float[keep],
            Descriptors = new float[keep * FeatureSet.DescriptorLength],
        };
        int m = 0;
        for (int q = 0; q < n && m < keep; q++)
        {
            int i = order[q];
            var k = all[i].K;
            float s = 1 << all[i].Octave;
            float x = k.X * s, y = k.Y * s, scl = k.Scl * s;
            if (o.DoubleSize) { x = 0.5f * x - 0.25f; y = 0.5f * y - 0.25f; scl *= 0.5f; }
            if (m > 0 && f.X[m - 1] == x && f.Y[m - 1] == y && f.Scale[m - 1] == scl && f.Angle[m - 1] == k.Angle) continue;
            f.X[m] = x; f.Y[m] = y; f.Scale[m] = scl; f.Angle[m] = k.Angle; f.Strength[m] = k.Response;
            Array.Copy(descs[block[i]], inside[i] * FeatureSet.DescriptorLength, f.Descriptors, m * FeatureSet.DescriptorLength, FeatureSet.DescriptorLength);
            m++;
        }
        f.Count = m;
        return f;
    }

    static double Pow(double b, int e) { double v = 1; for (int i = 0; i < e; i++) v *= b; return v; }

    /// <summary>The difference of two neighboring blur levels at one pixel.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float D(float[][] g, int layer, int idx) => g[layer + 1][idx] - g[layer][idx];

    /// <summary>Add the features whose first estimate lies in row <paramref name="y"/>, in layer and column order.</summary>
    static void ScanRow(float[][] g, int w, int h, int y, FeatureOptions o, float pre, float contrast, float edge, ref List<Key>? found)
    {
        Span<float> hist = stackalloc float[OriBins];
        for (int layer = 1; layer <= o.Layers; layer++)
        {
            float[] lo = g[layer], hi = g[layer + 1];
            for (int x = Border; x < w - Border; x++)
            {
                int idx = y * w + x;
                float v = hi[idx] - lo[idx];
                if (!(Math.Abs(v) > pre) || !IsExtremum(g, layer, idx, w, v)) continue;
                if (!Refine(g, w, h, o, contrast, edge, layer, x, y, out Key key)) continue;
                float max = OrientationHistogram(g[key.Layer], w, h, key, hist);
                float limit = 0.8f * max;
                for (int b = 0; b < OriBins; b++)
                {
                    float l = hist[(b + OriBins - 1) % OriBins], c = hist[b], r = hist[(b + 1) % OriBins];
                    if (!(c > l && c > r && c >= limit)) continue;
                    float bin = b + 0.5f * (l - r) / (l - 2 * c + r);
                    if (bin < 0) bin += OriBins; else if (bin >= OriBins) bin -= OriBins;
                    var k = key;
                    k.Angle = bin * (6.28318531f / OriBins);
                    (found ??= new List<Key>()).Add(k);
                }
            }
        }
    }

    /// <summary>Whether the value is the largest or the smallest of its 26 neighbors in position and scale.</summary>
    static bool IsExtremum(float[][] g, int layer, int idx, int w, float v)
    {
        bool max = v > 0;
        for (int dl = -1; dl <= 1; dl++)
        {
            float[] lo = g[layer + dl], hi = g[layer + dl + 1];
            for (int dy = -1; dy <= 1; dy++)
            {
                int p = idx + dy * w - 1;
                for (int dx = 0; dx < 3; dx++, p++)
                {
                    if (dl == 0 && p == idx) continue;
                    float n = hi[p] - lo[p];
                    if (max ? n > v : n < v) return false;
                }
            }
        }
        return true;
    }

    /// <summary>Fit a quadratic to the neighborhood of an extremum: the position between pixels and layers, the contrast
    /// there, and the edge test.</summary>
    static bool Refine(float[][] g, int w, int h, FeatureOptions o, float contrast, float edge, int layer, int x, int y, out Key key)
    {
        key = default;
        float xc = 0, xr = 0, xi = 0;
        int it = 0;
        for (; it < 5; it++)
        {
            int idx = y * w + x;
            float dx = (D(g, layer, idx + 1) - D(g, layer, idx - 1)) * 0.5f;
            float dy = (D(g, layer, idx + w) - D(g, layer, idx - w)) * 0.5f;
            float ds = (D(g, layer + 1, idx) - D(g, layer - 1, idx)) * 0.5f;
            float v2 = D(g, layer, idx) * 2;
            float dxx = D(g, layer, idx + 1) + D(g, layer, idx - 1) - v2;
            float dyy = D(g, layer, idx + w) + D(g, layer, idx - w) - v2;
            float dss = D(g, layer + 1, idx) + D(g, layer - 1, idx) - v2;
            float dxy = (D(g, layer, idx + w + 1) - D(g, layer, idx + w - 1) - D(g, layer, idx - w + 1) + D(g, layer, idx - w - 1)) * 0.25f;
            float dxs = (D(g, layer + 1, idx + 1) - D(g, layer + 1, idx - 1) - D(g, layer - 1, idx + 1) + D(g, layer - 1, idx - 1)) * 0.25f;
            float dys = (D(g, layer + 1, idx + w) - D(g, layer + 1, idx - w) - D(g, layer - 1, idx + w) + D(g, layer - 1, idx - w)) * 0.25f;
            // solve H·X = −gradient (Cramer's rule)
            float c00 = dyy * dss - dys * dys, c01 = dxs * dys - dxy * dss, c02 = dxy * dys - dxs * dyy;
            float det = dxx * c00 + dxy * c01 + dxs * c02;
            if (det == 0) return false;
            float id = 1f / det;
            float c11 = dxx * dss - dxs * dxs, c12 = dxy * dxs - dxx * dys, c22 = dxx * dyy - dxy * dxy;
            xc = -(c00 * dx + c01 * dy + c02 * ds) * id;
            xr = -(c01 * dx + c11 * dy + c12 * ds) * id;
            xi = -(c02 * dx + c12 * dy + c22 * ds) * id;
            if (Math.Abs(xc) < 0.5f && Math.Abs(xr) < 0.5f && Math.Abs(xi) < 0.5f)
            {
                float value = D(g, layer, idx) + 0.5f * (dx * xc + dy * xr + ds * xi);
                if (!(Math.Abs(value) >= contrast)) return false;
                float tr = dxx + dyy, det2 = dxx * dyy - dxy * dxy;
                if (det2 <= 0 || tr * tr >= edge * det2) return false;
                float scl = (float)(o.Sigma * WineCrt.Pow(2.0, (layer + xi) / (double)o.Layers));
                key = new Key { X = x + xc, Y = y + xr, Scl = scl, Response = Math.Abs(value), Layer = layer };
                return true;
            }
            if (!(Math.Abs(xc) < 1e6f && Math.Abs(xr) < 1e6f && Math.Abs(xi) < 1e6f)) return false;
            x += (int)MathF.Round(xc); y += (int)MathF.Round(xr); layer += (int)MathF.Round(xi);
            if (layer < 1 || layer > o.Layers || x < Border || x >= w - Border || y < Border || y >= h - Border) return false;
        }
        return false;
    }

    /// <summary>The histogram of gradient directions around a feature, weighted by gradient size and by a Gaussian of
    /// 1.5 times the feature scale. Smoothed. Returns its largest value.</summary>
    static float OrientationHistogram(float[] img, int w, int h, in Key k, Span<float> hist)
    {
        Span<float> raw = stackalloc float[OriBins];
        raw.Clear();
        int cx = (int)MathF.Round(k.X), cy = (int)MathF.Round(k.Y);
        float sigma = 1.5f * k.Scl, inv = 1f / (2f * sigma * sigma);
        int radius = (int)MathF.Round(3f * sigma);
        for (int i = -radius; i <= radius; i++)
        {
            int y = cy + i;
            if (y <= 0 || y >= h - 1) continue;
            for (int j = -radius; j <= radius; j++)
            {
                int x = cx + j;
                if (x <= 0 || x >= w - 1) continue;
                int p = y * w + x;
                float dx = img[p + 1] - img[p - 1], dy = img[p + w] - img[p - w];
                float mag = MathF.Sqrt(dx * dx + dy * dy), ang = GroupImage.Atan2Approx(dy, dx);
                int bin = (int)MathF.Round(ang * (OriBins / 6.28318531f));
                if (bin >= OriBins) bin -= OriBins; else if (bin < 0) bin += OriBins;
                raw[bin] += GroupImage.ExpNeg((i * i + j * j) * inv) * mag;
            }
        }
        float max = 0;
        for (int b = 0; b < OriBins; b++)
        {
            float v = (raw[(b + OriBins - 2) % OriBins] + raw[(b + 2) % OriBins]) * (1f / 16f)
                    + (raw[(b + OriBins - 1) % OriBins] + raw[(b + 1) % OriBins]) * (4f / 16f) + raw[b] * (6f / 16f);
            hist[b] = v;
            if (v > max) max = v;
        }
        return max;
    }

    /// <summary>The descriptor of one feature: gradient-direction histograms of 4×4 cells in the feature's own frame.</summary>
    static void Describe(float[] img, int w, int h, in Key k, Span<float> dst)
    {
        const int Side = Cells + 2, Depth = Bins + 2;
        Span<float> hist = stackalloc float[Side * Side * Depth];
        hist.Clear();
        int cx = (int)MathF.Round(k.X), cy = (int)MathF.Round(k.Y);
        float cell = 3f * k.Scl;
        float cos = (float)WineCrt.Cos(k.Angle) / cell, sin = (float)WineCrt.Sin(k.Angle) / cell;
        int radius = (int)MathF.Round(cell * 1.41421354f * (Cells + 1) * 0.5f);
        radius = Math.Min(radius, (int)Math.Sqrt((double)w * w + (double)h * h));
        const float binsPerRad = Bins / 6.28318531f;
        for (int i = -radius; i <= radius; i++)
        {
            int y = cy + i;
            if (y <= 0 || y >= h - 1) continue;
            for (int j = -radius; j <= radius; j++)
            {
                // position in the feature's frame, in cells
                float cr = j * cos + i * sin, rr = i * cos - j * sin;
                float rbin = rr + Cells / 2 - 0.5f, cbin = cr + Cells / 2 - 0.5f;
                if (!(rbin > -1 && rbin < Cells && cbin > -1 && cbin < Cells)) continue;
                int x = cx + j;
                if (x <= 0 || x >= w - 1) continue;
                int p = y * w + x;
                float dx = img[p + 1] - img[p - 1], dy = img[p + w] - img[p - w];
                float mag = MathF.Sqrt(dx * dx + dy * dy) * GroupImage.ExpNeg((cr * cr + rr * rr) * (1f / (Cells * Cells * 0.5f)));
                float ang = GroupImage.Atan2Approx(dy, dx) - k.Angle;
                float obin = ang * binsPerRad;
                int r0 = (int)MathF.Floor(rbin), c0 = (int)MathF.Floor(cbin), o0 = (int)MathF.Floor(obin);
                float fr = rbin - r0, fc = cbin - c0, fo = obin - o0;
                o0 %= Bins; if (o0 < 0) o0 += Bins;
                float v1 = mag * fr, v0 = mag - v1;
                float v11 = v1 * fc, v10 = v1 - v11, v01 = v0 * fc, v00 = v0 - v01;
                int q = ((r0 + 1) * Side + c0 + 1) * Depth + o0;
                hist[q] += v00 * (1 - fo); hist[q + 1] += v00 * fo;
                hist[q + Depth] += v01 * (1 - fo); hist[q + Depth + 1] += v01 * fo;
                hist[q + Side * Depth] += v10 * (1 - fo); hist[q + Side * Depth + 1] += v10 * fo;
                hist[q + (Side + 1) * Depth] += v11 * (1 - fo); hist[q + (Side + 1) * Depth + 1] += v11 * fo;
            }
        }
        // the direction is circular: the last bin continues in the first
        float sum = 0;
        for (int r = 0; r < Cells; r++)
            for (int c = 0; c < Cells; c++)
            {
                int q = ((r + 1) * Side + c + 1) * Depth;
                hist[q] += hist[q + Bins]; hist[q + 1] += hist[q + Bins + 1];
                for (int b = 0; b < Bins; b++)
                {
                    float v = hist[q + b];
                    dst[(r * Cells + c) * Bins + b] = v;
                    sum += v * v;
                }
            }
        // normalize, limit each value to 0.2 and normalize again: one strong gradient cannot dominate
        float limit = MathF.Sqrt(sum) * 0.2f;
        sum = 0;
        for (int i = 0; i < dst.Length; i++) { float v = Math.Min(dst[i], limit); dst[i] = v; sum += v * v; }
        float scale = 512f / Math.Max(MathF.Sqrt(sum), 1.1920929e-7f);
        for (int i = 0; i < dst.Length; i++) dst[i] = Math.Min(255f, MathF.Floor(dst[i] * scale + 0.5f));
    }
}

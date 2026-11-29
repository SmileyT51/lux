using System.Runtime.CompilerServices;
using System.Runtime.Intrinsics;
using Lux.Engine.Pipeline.Parallax;

namespace Lux.Engine.Pipeline.Group;

/// <summary>Gray-image operations of the capture-group registration: luma, local contrast equalization, Gaussian blur and
/// resampling. Each parallel loop writes its own rows, so the result does not depend on the number of threads.</summary>
public static class GroupImage
{
    /// <summary>The luma of an RGBA picture as bytes (integer Rec. 601 weights).</summary>
    public static byte[] Luma(Rgba img)
    {
        int n = img.W * img.H;
        var g = new byte[n];
        var p = img.P;
        for (int i = 0, q = 0; i < n; i++, q += 4) g[i] = (byte)((77 * p[q] + 150 * p[q + 1] + 29 * p[q + 2] + 128) >> 8);
        return g;
    }

    /// <summary>
    /// Equalize the local contrast: the picture is cut into <paramref name="tiles"/> × <paramref name="tiles"/> tiles, each tile
    /// gets a tone curve from its own histogram with the histogram clipped at <paramref name="clip"/> times its mean, and each
    /// pixel blends the curves of the four nearest tiles. Dark and flat regions then give as many features as bright ones.
    /// The result goes to <paramref name="dst"/>, which holds w×h values or more.
    /// </summary>
    public static void EqualizeLocal(byte[] src, byte[] dst, int w, int h, int tiles = 8, double clip = 2.0)
    {
        var lut = new byte[tiles * tiles * 256];
        Span<int> hist = stackalloc int[256];
        for (int ty = 0; ty < tiles; ty++)
            for (int tx = 0; tx < tiles; tx++)
            {
                int x0 = tx * w / tiles, x1 = (tx + 1) * w / tiles, y0 = ty * h / tiles, y1 = (ty + 1) * h / tiles;
                hist.Clear();
                for (int y = y0; y < y1; y++)
                {
                    int row = y * w;
                    for (int x = x0; x < x1; x++) hist[src[row + x]]++;
                }
                int area = Math.Max(1, (x1 - x0) * (y1 - y0));
                int limit = Math.Max(1, (int)(clip * area / 256));
                int excess = 0;
                for (int i = 0; i < 256; i++) if (hist[i] > limit) { excess += hist[i] - limit; hist[i] = limit; }
                int share = excess / 256, rest = excess - share * 256;
                for (int i = 0; i < 256; i++) hist[i] += share;
                if (rest > 0)
                {
                    int step = Math.Max(256 / rest, 1);
                    for (int i = 0; i < 256 && rest > 0; i += step, rest--) hist[i]++;
                }
                int sum = 0, o = (ty * tiles + tx) * 256;
                for (int i = 0; i < 256; i++)
                {
                    sum += hist[i];
                    lut[o + i] = (byte)Math.Min(255, (sum * 255 + area / 2) / area);
                }
            }
        // tile centers in pixels: (t + 0.5) · size / tiles − 0.5; weights in 1/256 steps
        var xi = new int[w]; var xw = new int[w];
        for (int x = 0; x < w; x++) Cell(x, w, tiles, out xi[x], out xw[x]);
        for (int y = 0; y < h; y++)
        {
            Cell(y, h, tiles, out int ty, out int wy);
            int ty1 = Math.Min(ty + 1, tiles - 1), row = y * w;
            for (int x = 0; x < w; x++)
            {
                int tx = xi[x], wx = xw[x], tx1 = Math.Min(tx + 1, tiles - 1), v = src[row + x];
                int a = lut[(ty * tiles + tx) * 256 + v], b = lut[(ty * tiles + tx1) * 256 + v];
                int c = lut[(ty1 * tiles + tx) * 256 + v], d = lut[(ty1 * tiles + tx1) * 256 + v];
                int top = a * (256 - wx) + b * wx, bottom = c * (256 - wx) + d * wx;
                dst[row + x] = (byte)((top * (256 - wy) + bottom * wy + 32768) >> 16);
            }
        }
    }

    /// <summary>The tile to the left of (or above) a pixel and the weight of the next tile, in 1/256.</summary>
    static void Cell(int p, int size, int tiles, out int tile, out int weight)
    {
        // position in tile units relative to the first tile center, in 1/256
        long f = ((2L * p + 1) * tiles * 256) / (2L * size) - 128;
        if (f < 0) f = 0;
        long max = (tiles - 1) * 256L;
        if (f > max) f = max;
        tile = (int)(f >> 8); weight = (int)(f & 255);
    }

    /// <summary>A normalized Gaussian kernel of half-width <c>ceil(3.5·sigma)</c>.</summary>
    public static float[] GaussKernel(double sigma)
    {
        int r = Math.Max(1, (int)Math.Ceiling(3.5 * sigma));
        var k = new double[2 * r + 1];
        double sum = 0;
        for (int i = -r; i <= r; i++) { k[i + r] = WineCrt.Exp(-0.5 * i * i / (sigma * sigma)); sum += k[i + r]; }
        var f = new float[2 * r + 1];
        for (int i = 0; i < f.Length; i++) f[i] = (float)(k[i] / sum);
        return f;
    }

    /// <summary>Gaussian blur of a w×h plane (edge pixels repeat). <paramref name="tmp"/> holds the plane between the two
    /// passes. <paramref name="src"/> and <paramref name="dst"/> may be the same array.</summary>
    public static void Blur(float[] src, float[] dst, float[] tmp, int w, int h, double sigma, ParallelOptions po)
    {
        var k = GaussKernel(sigma);
        int r = k.Length / 2;
        // rows: a padded copy of each row, then one sum per pixel with the taps in a fixed order
        Parallel.For(0, h, po, () => new float[w + 2 * r], (y, _, pad) =>
        {
            int row = y * w;
            Array.Copy(src, row, pad, r, w);
            float first = src[row], last = src[row + w - 1];
            for (int i = 0; i < r; i++) { pad[i] = first; pad[r + w + i] = last; }
            Convolve(pad, k, tmp.AsSpan(row, w));
            return pad;
        }, _ => { });
        // columns: each output row is a weighted sum of input rows
        Parallel.For(0, h, po, y =>
        {
            var o = dst.AsSpan(y * w, w);
            for (int t = 0; t < k.Length; t++)
            {
                int yy = Math.Clamp(y + t - r, 0, h - 1);
                Accumulate(tmp.AsSpan(yy * w, w), k[t], o, t == 0);
            }
        });
    }

    /// <summary>out[x] = Σ k[t]·pad[x + t], the taps added in ascending order for every pixel.</summary>
    static void Convolve(float[] pad, float[] k, Span<float> o)
    {
        int w = o.Length, x = 0;
        ref float p0 = ref pad[0];
        ref float o0 = ref o[0];
        for (; x + 4 <= w; x += 4)
        {
            var acc = Vector128.LoadUnsafe(ref p0, (nuint)x) * Vector128.Create(k[0]);
            for (int t = 1; t < k.Length; t++) acc += Vector128.LoadUnsafe(ref p0, (nuint)(x + t)) * Vector128.Create(k[t]);
            acc.StoreUnsafe(ref o0, (nuint)x);
        }
        for (; x < w; x++)
        {
            float acc = pad[x] * k[0];
            for (int t = 1; t < k.Length; t++) acc += pad[x + t] * k[t];
            o[x] = acc;
        }
    }

    /// <summary>o[x] (+)= s[x]·k.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static void Accumulate(ReadOnlySpan<float> s, float k, Span<float> o, bool first)
    {
        int w = o.Length, x = 0;
        ref float s0 = ref System.Runtime.InteropServices.MemoryMarshal.GetReference(s);
        ref float o0 = ref o[0];
        var kv = Vector128.Create(k);
        if (first)
        {
            for (; x + 4 <= w; x += 4) (Vector128.LoadUnsafe(ref s0, (nuint)x) * kv).StoreUnsafe(ref o0, (nuint)x);
            for (; x < w; x++) o[x] = s[x] * k;
        }
        else
        {
            for (; x + 4 <= w; x += 4) (Vector128.LoadUnsafe(ref o0, (nuint)x) + Vector128.LoadUnsafe(ref s0, (nuint)x) * kv).StoreUnsafe(ref o0, (nuint)x);
            for (; x < w; x++) o[x] += s[x] * k;
        }
    }

    /// <summary>Double the size of a plane with bilinear weights. Output pixel 2i is at input position i − 0.25.</summary>
    public static void Upsample2(byte[] src, int w, int h, float[] dst, ParallelOptions po)
    {
        int W = 2 * w;
        Parallel.For(0, 2 * h, po, Y =>
        {
            int y = Y >> 1, yo = (Y & 1) == 0 ? Math.Max(y - 1, 0) : Math.Min(y + 1, h - 1);
            int ra = y * w, rb = yo * w, o = Y * W;
            for (int x = 0; x < w; x++)
            {
                int xl = Math.Max(x - 1, 0), xr = Math.Min(x + 1, w - 1);
                float a = 0.75f * src[ra + x] + 0.25f * src[rb + x];
                float l = 0.75f * src[ra + xl] + 0.25f * src[rb + xl];
                float rr = 0.75f * src[ra + xr] + 0.25f * src[rb + xr];
                dst[o + 2 * x] = 0.75f * a + 0.25f * l;
                dst[o + 2 * x + 1] = 0.75f * a + 0.25f * rr;
            }
        });
    }

    /// <summary>Keep every second pixel of every second row.</summary>
    public static void Decimate2(float[] src, int w, int h, float[] dst)
    {
        int W = w / 2, H = h / 2;
        for (int y = 0; y < H; y++)
        {
            int r = 2 * y * w, o = y * W;
            for (int x = 0; x < W; x++) dst[o + x] = src[r + 2 * x];
        }
    }

    /// <summary>The angle of the vector (x, y) in radians, from −π to π. A polynomial with an error below 0.0001 rad.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float Atan2Approx(float y, float x)
    {
        float ax = Math.Abs(x), ay = Math.Abs(y);
        float hi = Math.Max(ax, ay), lo = Math.Min(ax, ay);
        if (hi == 0f) return 0f;
        float a = lo / hi, s = a * a;
        float r = ((-0.0464964749f * s + 0.15931422f) * s - 0.327622764f) * s * a + a;
        if (ay > ax) r = 1.57079637f - r;
        if (x < 0f) r = 3.14159274f - r;
        return y < 0f ? -r : r;
    }

    const int ExpSteps = 128;
    const float ExpMax = 24f;
    static readonly float[] ExpTable = BuildExpTable();

    static float[] BuildExpTable()
    {
        var t = new float[(int)ExpMax * ExpSteps + 2];
        for (int i = 0; i < t.Length; i++) t[i] = (float)WineCrt.Exp(-(double)i / ExpSteps);
        return t;
    }

    /// <summary>exp(−x) for x ≥ 0, from a table with linear interpolation. 0 above 24.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static float ExpNeg(float x)
    {
        if (!(x < ExpMax)) return 0f;
        float f = x * ExpSteps;
        int i = (int)f;
        float t = f - i;
        return ExpTable[i] + (ExpTable[i + 1] - ExpTable[i]) * t;
    }
}

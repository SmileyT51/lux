using System.Numerics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Lux.Engine.Pipeline.Group;

/// <summary>One match: a feature of the first picture and a feature of the second picture.</summary>
public readonly record struct FeatureMatch(int A, int B, float Distance2);

/// <summary>
/// Matches the features of two pictures by their descriptors. Descriptor values are whole numbers below 256, so every
/// partial sum of a product of two descriptors is a whole number below 2^24 and exact in single precision. The distances
/// are therefore the same for every vector width and every order of summation.
/// </summary>
public static class FeatureMatcher
{
    const int L = FeatureSet.DescriptorLength;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static float Dot(ref float a, ref float b)
    {
        int i = 0;
        float sum = 0;
        if (Vector.IsHardwareAccelerated)
        {
            var acc = Vector<float>.Zero;
            int step = Vector<float>.Count;
            for (; i + step <= L; i += step)
                acc += Unsafe.As<float, Vector<float>>(ref Unsafe.Add(ref a, i)) * Unsafe.As<float, Vector<float>>(ref Unsafe.Add(ref b, i));
            sum = Vector.Sum(acc);
        }
        for (; i < L; i++) sum += Unsafe.Add(ref a, i) * Unsafe.Add(ref b, i);
        return sum;
    }

    /// <summary>The squared length of each descriptor.</summary>
    public static float[] Norms(FeatureSet f)
    {
        var n = new float[f.Count];
        for (int i = 0; i < f.Count; i++) n[i] = Dot(ref f.Descriptors[i * L], ref f.Descriptors[i * L]);
        return n;
    }

    /// <summary>
    /// Match every feature of <paramref name="a"/> to its nearest feature of <paramref name="b"/>. A match is kept when the
    /// nearest descriptor is closer than <paramref name="ratio"/> times the second nearest, and, with
    /// <paramref name="mutual"/>, when the feature of <paramref name="a"/> is also the nearest one for that feature of
    /// <paramref name="b"/>. Equal distances go to the lower index. The matches are in the order of <paramref name="a"/>.
    /// </summary>
    public static List<FeatureMatch> Match(FeatureSet a, FeatureSet b, double ratio, bool mutual, int threads)
    {
        var result = new List<FeatureMatch>();
        if (a.Count == 0 || b.Count < 2) return result;
        var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) };
        float[] na = Norms(a), nb = Norms(b);
        var best = new int[a.Count];
        var d1 = new float[a.Count];
        double r2 = ratio * ratio;
        Parallel.For(0, a.Count, po, i =>
        {
            ref float da = ref a.Descriptors[i * L];
            ref float db = ref MemoryMarshal.GetArrayDataReference(b.Descriptors);
            float m1 = float.MaxValue, m2 = float.MaxValue, own = na[i];
            int j1 = -1;
            for (int j = 0; j < b.Count; j++)
            {
                float d = own + nb[j] - 2f * Dot(ref da, ref Unsafe.Add(ref db, j * L));
                if (d < m1) { m2 = m1; m1 = d; j1 = j; }
                else if (d < m2) m2 = d;
            }
            best[i] = m1 < r2 * m2 ? j1 : -1;
            d1[i] = m1;
        });
        if (mutual)
        {
            // the nearest feature of a for each feature of b that a match points to
            var wanted = new bool[b.Count];
            for (int i = 0; i < a.Count; i++) if (best[i] >= 0) wanted[best[i]] = true;
            var back = new int[b.Count];
            Parallel.For(0, b.Count, po, j =>
            {
                back[j] = -1;
                if (!wanted[j]) return;
                ref float db = ref b.Descriptors[j * L];
                ref float da = ref MemoryMarshal.GetArrayDataReference(a.Descriptors);
                float m1 = float.MaxValue, own = nb[j];
                int i1 = -1;
                for (int i = 0; i < a.Count; i++)
                {
                    float d = own + na[i] - 2f * Dot(ref db, ref Unsafe.Add(ref da, i * L));
                    if (d < m1) { m1 = d; i1 = i; }
                }
                back[j] = i1;
            });
            for (int i = 0; i < a.Count; i++) if (best[i] >= 0 && back[best[i]] != i) best[i] = -1;
        }
        for (int i = 0; i < a.Count; i++) if (best[i] >= 0) result.Add(new FeatureMatch(i, best[i], d1[i]));
        return result;
    }

    /// <summary>A search request of the guided matching: a feature of the first picture, where it must appear in the second
    /// picture, and the line it must lie on (<c>La·x + Lb·y + Lc = 0</c> with <c>La² + Lb² = 1</c>).</summary>
    public readonly record struct Guide(int A, double X, double Y, double La, double Lb, double Lc);

    /// <summary>
    /// Match with a known pose. Each request looks only at the features of <paramref name="b"/> within
    /// <paramref name="radius"/> pixels of the predicted position and within <paramref name="lineDistance"/> pixels of the
    /// predicted line. The nearest descriptor among them is kept when it is closer than <paramref name="ratio"/> times the
    /// second nearest and its squared distance is at most <paramref name="maxDistance2"/>. A feature of <paramref name="b"/>
    /// keeps only its nearest partner.
    /// </summary>
    public static List<FeatureMatch> MatchGuided(FeatureSet a, FeatureSet b, IReadOnlyList<Guide> guides, int width, int height,
                                                 double radius, double lineDistance, double ratio, float maxDistance2, int threads)
    {
        var result = new List<FeatureMatch>();
        if (guides.Count == 0 || b.Count == 0) return result;
        var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads) };
        // the features of b in square cells of one radius
        int cell = Math.Max(4, (int)Math.Ceiling(radius));
        int gw = width / cell + 1, gh = height / cell + 1;
        var start = new int[gw * gh + 1];
        var cellOf = new int[b.Count];
        for (int j = 0; j < b.Count; j++)
        {
            int cx = Math.Clamp((int)(b.X[j] / cell), 0, gw - 1), cy = Math.Clamp((int)(b.Y[j] / cell), 0, gh - 1);
            cellOf[j] = cy * gw + cx;
            start[cellOf[j] + 1]++;
        }
        for (int c = 0; c < gw * gh; c++) start[c + 1] += start[c];
        var items = new int[b.Count];
        var fill = new int[gw * gh];
        for (int j = 0; j < b.Count; j++) items[start[cellOf[j]] + fill[cellOf[j]]++] = j;

        float[] na = Norms(a), nb = Norms(b);
        var best = new int[guides.Count];
        var d1 = new float[guides.Count];
        double r2 = ratio * ratio, rad2 = radius * radius;
        Parallel.For(0, guides.Count, po, q =>
        {
            var g = guides[q];
            best[q] = -1;
            int cx0 = Math.Max(0, (int)((g.X - radius) / cell)), cx1 = Math.Min(gw - 1, (int)((g.X + radius) / cell));
            int cy0 = Math.Max(0, (int)((g.Y - radius) / cell)), cy1 = Math.Min(gh - 1, (int)((g.Y + radius) / cell));
            if (g.X + radius < 0 || g.Y + radius < 0) return;
            ref float da = ref a.Descriptors[g.A * L];
            float m1 = float.MaxValue, m2 = float.MaxValue, own = na[g.A];
            int j1 = -1;
            for (int cy = cy0; cy <= cy1; cy++)
                for (int cx = cx0; cx <= cx1; cx++)
                {
                    int c = cy * gw + cx;
                    for (int s = start[c]; s < start[c + 1]; s++)
                    {
                        int j = items[s];
                        double dx = b.X[j] - g.X, dy = b.Y[j] - g.Y;
                        if (dx * dx + dy * dy > rad2) continue;
                        if (Math.Abs(g.La * b.X[j] + g.Lb * b.Y[j] + g.Lc) > lineDistance) continue;
                        float d = own + nb[j] - 2f * Dot(ref da, ref b.Descriptors[j * L]);
                        if (d < m1 || d == m1 && j < j1) { m2 = m1; m1 = d; j1 = j; }
                        else if (d < m2) m2 = d;
                    }
                }
            if (j1 >= 0 && m1 <= maxDistance2 && (m2 == float.MaxValue || m1 < r2 * m2)) { best[q] = j1; d1[q] = m1; }
        });
        // one partner for each feature of b: the nearest, then the earlier request
        var owner = new int[b.Count];
        Array.Fill(owner, -1);
        for (int q = 0; q < guides.Count; q++)
        {
            int j = best[q];
            if (j < 0) continue;
            if (owner[j] < 0 || d1[q] < d1[owner[j]]) owner[j] = q;
        }
        for (int q = 0; q < guides.Count; q++)
            if (best[q] >= 0 && owner[best[q]] == q) result.Add(new FeatureMatch(guides[q].A, best[q], d1[q]));
        return result;
    }
}

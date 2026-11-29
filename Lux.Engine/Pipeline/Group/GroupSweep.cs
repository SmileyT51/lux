using Lux.Engine.Pipeline.Parallax;

namespace Lux.Engine.Pipeline.Group;

/// <summary>One registered capture of a sweep: its picture, the camera of the picture and its pose in the group frame.</summary>
/// <param name="Depth">The depth map on the picture grid, in millimeters, or null.</param>
public sealed record SweepView(string Name, Rgba Picture, Pinhole Camera, RigidPose Pose, float[]? Depth = null);

/// <summary>Settings of the aligned sweep.</summary>
public sealed record SweepOptions
{
    /// <summary>Long edge of the frames before the crop, in pixels.</summary>
    public int LongEdge { get; init; } = 1040;
    /// <summary>The distance that holds its place between frames, in millimeters. Infinity removes only the rotation.</summary>
    public double ConvergeMm { get; init; } = double.PositiveInfinity;
    /// <summary>Match the brightness of each frame to the middle frame.</summary>
    public bool MatchBrightness { get; init; } = true;
    /// <summary>Shift the rows of each frame by what the poses leave over at the held distance (see <see cref="GroupSweep"/>).
    /// Needs the depth map of the middle capture.</summary>
    public bool Settle { get; init; } = true;
}

/// <summary>The frames of a sweep and how they were made.</summary>
public sealed class SweepResult
{
    public required List<Rgba> Frames { get; init; }
    /// <summary>The captures in frame order.</summary>
    public required List<string> Order { get; init; }
    /// <summary>The position of each frame along the camera path, in millimeters from the first frame.</summary>
    public required List<double> PathMm { get; init; }
    /// <summary>The capture whose view direction all frames share.</summary>
    public required string Anchor { get; init; }
    /// <summary>The row shift of each frame in frame pixels: at the middle row, and the change from the top row to the bottom row.</summary>
    public required List<(double Shift, double Shear)> Settle { get; init; }
    /// <summary>The part of the full frame that every capture covers and that the frames show (x, y, width, height).</summary>
    public required (int X, int Y, int W, int H) Crop { get; init; }
    public required (int W, int H) FullSize { get; init; }
}

/// <summary>
/// An aligned sweep through a registered group: the captures in the order of their positions along the camera path, each
/// redrawn for one common view direction and one common camera. The redraw is a plane-to-plane mapping. It removes the
/// rotation between the captures and the difference of their cameras, and it holds the chosen distance in place, so the
/// scene stays still and only the parallax of nearer and farther objects is left. No pixel is moved by its own depth.
/// <para>A capture that was taken while the camera turned is sheared: the sensor reads its rows one after another. A pose
/// cannot describe that, so a last step measures, for each frame, how far the content at the held distance still lies from
/// the middle frame, band by band, and shifts the rows of the frame by a line through those values. The median of the
/// lines of all frames is taken off, so that the typical frame keeps its shape.</para>
/// </summary>
public static class GroupSweep
{
    /// <summary>Make the frames of the sweep. The result does not depend on <paramref name="threads"/>.</summary>
    public static SweepResult Render(IReadOnlyList<SweepView> views, SweepOptions o, int threads, CancellationToken cancel = default)
    {
        if (views.Count < 2) throw new ArgumentException("a sweep needs two or more registered captures");
        var po = new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, threads), CancellationToken = cancel };
        var order = PathOrder(views, out double[] along);
        var anchor = views[order[order.Count / 2]];
        // the common camera: the anchor's camera at the frame size
        int pw = anchor.Picture.W, ph = anchor.Picture.H;
        double s = Math.Min(1.0, (double)o.LongEdge / Math.Max(pw, ph));
        int fw = Math.Max(2, (int)Math.Round(pw * s)), fh = Math.Max(2, (int)Math.Round(ph * s));
        double sx = (double)fw / pw, sy = (double)fh / ph;
        var cam = new Pinhole(anchor.Camera.F * sx, (anchor.Camera.Cx + 0.5) * sx - 0.5, (anchor.Camera.Cy + 0.5) * sy - 0.5);
        double[] anchorCenter = anchor.Pose.Center(), toAnchor = GroupMath.Transpose(anchor.Pose.R);

        int n = order.Count;
        var sources = new Rgba[n]; var maps = new double[n][];
        for (int k = 0; k < n; k++)
        {
            var v = views[order[k]];
            // halve the picture while the frame is at most half its size
            var pic = v.Picture; double red = 1;
            while (s / red <= 0.5 && Math.Min(pic.W, pic.H) >= 4) { pic = Halve(pic); red *= 0.5; }
            sources[k] = pic;
            // frame pixel -> point on the held plane -> pixel of this capture's reduced picture
            double[] r = GroupMath.Mul3(v.Pose.R, toAnchor);
            double[] t = GroupMath.Mul(v.Pose.R, anchorCenter);
            for (int i = 0; i < 3; i++) t[i] += v.Pose.T[i];
            double inv = double.IsInfinity(o.ConvergeMm) ? 0 : 1.0 / o.ConvergeMm;
            var m = new double[9];
            for (int i = 0; i < 3; i++) { m[3 * i] = r[3 * i]; m[3 * i + 1] = r[3 * i + 1]; m[3 * i + 2] = r[3 * i + 2] + t[i] * inv; }
            double f = v.Camera.F * red, cx = (v.Camera.Cx + 0.5) * red - 0.5, cy = (v.Camera.Cy + 0.5) * red - 0.5;
            var h = new double[9];
            for (int j = 0; j < 3; j++)
            {
                // K·M, then ·Kc⁻¹ below
                h[j] = f * m[j] + cx * m[6 + j]; h[3 + j] = f * m[3 + j] + cy * m[6 + j]; h[6 + j] = m[6 + j];
            }
            var g = new double[9];
            for (int i = 0; i < 3; i++)
            {
                g[3 * i] = h[3 * i] / cam.F; g[3 * i + 1] = h[3 * i + 1] / cam.F;
                g[3 * i + 2] = h[3 * i + 2] - (h[3 * i] * cam.Cx + h[3 * i + 1] * cam.Cy) / cam.F;
            }
            maps[k] = g;
        }

        // the part of the frame that every capture covers: the largest rectangle inside the common area
        var common = new bool[fw * fh];
        Array.Fill(common, true);
        for (int k = 0; k < n; k++)
        {
            var g = maps[k]; int sw = sources[k].W, sh = sources[k].H;
            Parallel.For(0, fh, po, y =>
            {
                for (int x = 0; x < fw; x++)
                {
                    double w = g[6] * x + g[7] * y + g[8];
                    double u = (g[0] * x + g[1] * y + g[2]) / w, v = (g[3] * x + g[4] * y + g[5]) / w;
                    if (!(w > 0 && u >= 0 && v >= 0 && u <= sw - 1 && v <= sh - 1)) common[y * fw + x] = false;
                }
            });
        }
        var crop = LargestRectangle(common, fw, fh);
        if (crop.W < 16 || crop.H < 16) throw new InvalidOperationException("the registered captures have no common area to show");
        crop = (crop.X, crop.Y, crop.W & ~1, crop.H & ~1);

        var frames = new Rgba[n];
        for (int k = 0; k < n; k++) frames[k] = Draw(sources[k], maps[k], crop, 0, 0, po);
        if (o.MatchBrightness) MatchBrightness(frames, n / 2);

        // settle: what is left at the held distance after the poses, as a shift of each row
        var settle = new (double Shift, double Shear)[n];
        if (o.Settle && anchor.Depth is { } depth)
        {
            var reference = Luma(frames[n / 2]);
            for (int k = 0; k < n; k++)
            {
                if (k == n / 2) continue;
                double baseline = Math.Abs(along[order[k]] - along[order[n / 2]]);
                var held = HeldMask(depth, anchor.Picture.W, anchor.Picture.H, crop, sx, sy, o.ConvergeMm, cam.F * Math.Max(baseline, 1));
                settle[k] = RowShift(reference, Luma(frames[k]), held, crop.W, crop.H, po);
            }
            // the middle frame can be the sheared one: the typical frame, not the middle frame, stays as it is
            var shifts = settle.Select(t => t.Shift).OrderBy(v => v).ToArray();
            var shears = settle.Select(t => t.Shear).OrderBy(v => v).ToArray();
            bool any = false;
            for (int k = 0; k < n; k++)
            {
                settle[k] = (settle[k].Shift - shifts[n / 2], settle[k].Shear - shears[n / 2]);
                any |= settle[k] != default;
            }
            if (any)
            {
                // draw every frame again from its picture, so that the brightness is matched once
                for (int k = 0; k < n; k++) frames[k] = Draw(sources[k], maps[k], crop, settle[k].Shift, settle[k].Shear, po);
                if (o.MatchBrightness) MatchBrightness(frames, n / 2);
            }
        }

        var path = new List<double>();
        for (int k = 0; k < n; k++) path.Add(along[order[k]] - along[order[0]]);
        return new SweepResult
        {
            Frames = frames.ToList(), Order = order.Select(i => views[i].Name).ToList(), PathMm = path, Anchor = anchor.Name,
            Crop = crop, FullSize = (fw, fh), Settle = settle.ToList(),
        };
    }

    /// <summary>Draw one frame: each pixel of the crop is looked up in the picture through the plane mapping. The lookup
    /// position of a row is moved sideways by <paramref name="shift"/> + <paramref name="shear"/> · (row − middle row) / rows.</summary>
    static Rgba Draw(Rgba src, double[] g, (int X, int Y, int W, int H) crop, double shift, double shear, ParallelOptions po)
    {
        var dst = new Rgba(crop.W, crop.H);
        Parallel.For(0, crop.H, po, y =>
        {
            int sw = src.W, sh = src.H;
            byte[] sp = src.P, dp = dst.P;
            double fy = y + crop.Y, move = shift + shear * (y - 0.5 * (crop.H - 1)) / crop.H;
            for (int x = 0; x < crop.W; x++)
            {
                double fx = x + crop.X + move;
                double w = g[6] * fx + g[7] * fy + g[8];
                double u = (g[0] * fx + g[1] * fy + g[2]) / w, v = (g[3] * fx + g[4] * fy + g[5]) / w;
                int x0 = Math.Clamp((int)Math.Floor(u), 0, sw - 2), y0 = Math.Clamp((int)Math.Floor(v), 0, sh - 2);
                double tx = Math.Clamp(u - x0, 0, 1), ty = Math.Clamp(v - y0, 0, 1);
                int p = (y0 * sw + x0) * 4, q = (y * crop.W + x) * 4;
                for (int c = 0; c < 3; c++)
                {
                    double top = sp[p + c] + (sp[p + 4 + c] - sp[p + c]) * tx;
                    double bottom = sp[p + sw * 4 + c] + (sp[p + sw * 4 + 4 + c] - sp[p + sw * 4 + c]) * tx;
                    dp[q + c] = (byte)(top + (bottom - top) * ty + 0.5);
                }
                dp[q + 3] = 255;
            }
        });
        return dst;
    }

    static int[] Luma(Rgba f)
    {
        var g = new int[f.W * f.H];
        for (int i = 0, q = 0; i < g.Length; i++, q += 4) g[i] = 77 * f.P[q] + 150 * f.P[q + 1] + 29 * f.P[q + 2];
        return g;
    }

    /// <summary>The pixels of the crop whose depth is so near the held distance that their parallax over the baseline stays
    /// below 1.5 pixels. <paramref name="focalBaseline"/> is the frame's focal length times the baseline.</summary>
    static bool[] HeldMask(float[] depth, int pw, int ph, (int X, int Y, int W, int H) crop, double sx, double sy, double holdMm, double focalBaseline)
    {
        double hold = double.IsInfinity(holdMm) ? 0 : 1.0 / holdMm;
        var mask = new bool[crop.W * crop.H];
        for (int y = 0; y < crop.H; y++)
        {
            int py = Math.Clamp((int)((y + crop.Y + 0.5) / sy), 0, ph - 1);
            for (int x = 0; x < crop.W; x++)
            {
                int px = Math.Clamp((int)((x + crop.X + 0.5) / sx), 0, pw - 1);
                float z = depth[py * pw + px];
                mask[y * crop.W + x] = z > 1 && Math.Abs(1.0 / z - hold) * focalBaseline <= 1.5;
            }
        }
        return mask;
    }

    const int SettleBands = 8, SettleRange = 12;

    /// <summary>
    /// How far a frame lies from the reference frame at the held pixels, as a line over the rows: the shift at the middle
    /// row and the change from the top to the bottom. The frame is cut into bands of rows. Each band gets the sideways
    /// shift, up to 12 pixels, at which the frame differs least from the reference. A band counts when it has enough held
    /// pixels and a clear best shift. (0, 0) when fewer than three bands count.
    /// </summary>
    static (double Shift, double Shear) RowShift(int[] reference, int[] frame, bool[] held, int w, int h, ParallelOptions po)
    {
        var shift = new double[SettleBands]; var valid = new bool[SettleBands];
        Parallel.For(0, SettleBands, po, band =>
        {
            int y0 = band * h / SettleBands, y1 = (band + 1) * h / SettleBands;
            Span<long> cost = stackalloc long[2 * SettleRange + 1];
            long count = 0;
            for (int y = y0; y < y1; y++)
                for (int x = SettleRange; x < w - SettleRange; x++)
                {
                    int p = y * w + x;
                    if (!held[p]) continue;
                    count++;
                    int r = reference[p];
                    for (int d = -SettleRange; d <= SettleRange; d++) cost[d + SettleRange] += Math.Abs(frame[p + d] - r);
                }
            if (count < 500) return;
            int best = 0; long sum = 0;
            for (int d = 0; d < cost.Length; d++) { sum += cost[d]; if (cost[d] < cost[best]) best = d; }
            // a clear minimum inside the range: well below the mean cost, and not at the border
            if (best == 0 || best == cost.Length - 1 || cost[best] * (long)cost.Length * 10 > sum * 8) return;
            double a = cost[best - 1], b = cost[best], c = cost[best + 1], den = a - 2 * b + c;
            shift[band] = best - SettleRange + (den > 0 ? 0.5 * (a - c) / den : 0);
            valid[band] = true;
        });
        // a line through the band values
        int n = 0; double sy = 0, st = 0, syy = 0, syt = 0;
        for (int band = 0; band < SettleBands; band++)
        {
            if (!valid[band]) continue;
            double y = (band + 0.5) / SettleBands - 0.5;
            n++; sy += y; st += shift[band]; syy += y * y; syt += y * shift[band];
        }
        if (n < 3) return default;
        double det = n * syy - sy * sy;
        if (!(det > 1e-9)) return (st / n, 0);
        double slope = (n * syt - sy * st) / det, mid = (st - slope * sy) / n;
        return (Math.Clamp(mid, -SettleRange, SettleRange), Math.Clamp(slope, -2.0 * SettleRange, 2.0 * SettleRange));
    }

    /// <summary>
    /// The captures in the order of their positions along the camera path: the positions are projected onto the direction
    /// in which they spread the most. The capture that was given first comes before the one that was given last. Captures
    /// that did not move keep the order in which they were given.
    /// </summary>
    public static List<int> PathOrder(IReadOnlyList<SweepView> views, out double[] along)
    {
        int n = views.Count;
        var c = new double[n][];
        var mean = new double[3];
        for (int i = 0; i < n; i++) { c[i] = views[i].Pose.Center(); for (int k = 0; k < 3; k++) mean[k] += c[i][k] / n; }
        var cov = new double[9];
        for (int i = 0; i < n; i++)
            for (int a = 0; a < 3; a++)
                for (int b = 0; b < 3; b++) cov[3 * a + b] += (c[i][a] - mean[a]) * (c[i][b] - mean[b]);
        // the main direction of the spread, by repeated multiplication
        double[] d = { 0.6, 0.5, 0.4 };
        for (int it = 0; it < 100; it++)
        {
            var e = GroupMath.Mul(cov, d);
            double len = GroupMath.Norm(e);
            if (!(len > 1e-12)) break;
            d = new[] { e[0] / len, e[1] / len, e[2] / len };
        }
        along = new double[n];
        for (int i = 0; i < n; i++) along[i] = (c[i][0] - mean[0]) * d[0] + (c[i][1] - mean[1]) * d[1] + (c[i][2] - mean[2]) * d[2];
        if (along[0] > along[n - 1]) for (int i = 0; i < n; i++) along[i] = -along[i];
        var order = new List<int>();
        for (int i = 0; i < n; i++) order.Add(i);
        var key = along;
        order.Sort((x, y) => { int cmp = key[x].CompareTo(key[y]); return cmp != 0 ? cmp : x.CompareTo(y); });
        return order;
    }

    /// <summary>Half the size: each pixel is the rounded mean of 2×2 pixels.</summary>
    static Rgba Halve(Rgba s)
    {
        int w = s.W / 2, h = s.H / 2;
        var d = new Rgba(w, h);
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++)
            {
                int p = (2 * y * s.W + 2 * x) * 4, q = (y * w + x) * 4;
                for (int c = 0; c < 4; c++) d.P[q + c] = (byte)((s.P[p + c] + s.P[p + 4 + c] + s.P[p + s.W * 4 + c] + s.P[p + s.W * 4 + 4 + c] + 2) >> 2);
            }
        return d;
    }

    /// <summary>The largest rectangle of true values (the first one found in row order when several are as large).</summary>
    public static (int X, int Y, int W, int H) LargestRectangle(bool[] mask, int w, int h)
    {
        var height = new int[w]; var stack = new int[w + 1];
        (int X, int Y, int W, int H) best = (0, 0, 0, 0);
        long bestArea = 0;
        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++) height[x] = mask[y * w + x] ? height[x] + 1 : 0;
            int top = 0;
            for (int x = 0; x <= w; x++)
            {
                int cur = x < w ? height[x] : 0;
                while (top > 0 && height[stack[top - 1]] >= cur)
                {
                    int hh = height[stack[--top]], left = top > 0 ? stack[top - 1] + 1 : 0;
                    long area = (long)hh * (x - left);
                    if (area > bestArea) { bestArea = area; best = (left, y - hh + 1, x - left, hh); }
                }
                stack[top++] = x;
            }
        }
        return best;
    }

    /// <summary>Scale each color channel of every frame to the mean of the reference frame. The factor stays between 0.8 and
    /// 1.25: a larger difference is a change of the scene, not of the exposure.</summary>
    static void MatchBrightness(Rgba[] frames, int reference)
    {
        Span<double> want = stackalloc double[3], have = stackalloc double[3];
        Means(frames[reference], want);
        Span<int> gain = stackalloc int[3];
        for (int k = 0; k < frames.Length; k++)
        {
            if (k == reference) continue;
            Means(frames[k], have);
            bool same = true;
            for (int c = 0; c < 3; c++)
            {
                gain[c] = (int)Math.Round(Math.Clamp(want[c] / Math.Max(have[c], 1e-6), 0.8, 1.25) * 4096);
                same &= gain[c] == 4096;
            }
            if (same) continue;
            var p = frames[k].P;
            for (int i = 0; i < p.Length; i += 4)
                for (int c = 0; c < 3; c++) p[i + c] = (byte)Math.Min(255, (p[i + c] * gain[c] + 2048) >> 12);
        }
    }

    static void Means(Rgba f, Span<double> mean)
    {
        long r = 0, g = 0, b = 0;
        var p = f.P;
        for (int i = 0; i < p.Length; i += 4) { r += p[i]; g += p[i + 1]; b += p[i + 2]; }
        double n = Math.Max(1, p.Length / 4);
        mean[0] = r / n; mean[1] = g / n; mean[2] = b / n;
    }
}

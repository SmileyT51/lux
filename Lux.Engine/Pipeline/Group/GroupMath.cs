using System.Runtime.CompilerServices;

namespace Lux.Engine.Pipeline.Group;

/// <summary>
/// A rigid transform between two camera frames: <c>Xb = R·Xa + T</c>. R is a row-major 3×3 rotation. T is in millimeters.
/// Axes: x to the right, y down, z forward.
/// </summary>
public sealed class RigidPose
{
    public readonly double[] R;
    public readonly double[] T;

    public RigidPose(double[] r, double[] t) { R = r; T = t; }

    public static RigidPose Identity => new(new double[] { 1, 0, 0, 0, 1, 0, 0, 0, 1 }, new double[3]);

    /// <summary>The position of frame b's origin in frame a: <c>−Rᵀ·T</c>.</summary>
    public double[] Center() => new[]
    {
        -(R[0] * T[0] + R[3] * T[1] + R[6] * T[2]),
        -(R[1] * T[0] + R[4] * T[1] + R[7] * T[2]),
        -(R[2] * T[0] + R[5] * T[1] + R[8] * T[2]),
    };

    /// <summary>The transform from frame b back to frame a.</summary>
    public RigidPose Inverse() => new(GroupMath.Transpose(R), Center());

    /// <summary>This transform (a to b) followed by <paramref name="next"/> (b to c).</summary>
    public RigidPose Then(RigidPose next)
    {
        var t = GroupMath.Mul(next.R, T);
        return new RigidPose(GroupMath.Mul3(next.R, R), new[] { t[0] + next.T[0], t[1] + next.T[1], t[2] + next.T[2] });
    }

    /// <summary>The rotation angle in degrees.</summary>
    public double RotationDegrees() => GroupMath.RotationDegrees(R);
}

/// <summary>A pinhole camera without distortion: focal length and principal point in pixels.</summary>
public readonly record struct Pinhole(double F, double Cx, double Cy);

/// <summary>A repeatable random number generator. The same seed gives the same sequence on every platform.</summary>
public struct SeededRandom
{
    ulong _s;
    public SeededRandom(ulong seed) { _s = seed * 0x9E3779B97F4A7C15UL + 0x2545F4914F6CDD1DUL; }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public ulong Next()
    {
        ulong z = _s += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }

    /// <summary>A number from 0 to <paramref name="n"/> − 1.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public int Next(int n) => (int)((Next() >> 11) % (ulong)n);
}

/// <summary>Small matrix and solver functions of the capture-group registration. All of them use only IEEE arithmetic, the
/// square root and the engine's own trigonometric functions, so the results are the same on every processor.</summary>
public static class GroupMath
{
    public const double DegPerRad = 57.29577951308232;

    public static double[] Transpose(double[] m) => new[] { m[0], m[3], m[6], m[1], m[4], m[7], m[2], m[5], m[8] };

    public static double[] Mul3(double[] a, double[] b)
    {
        var c = new double[9];
        for (int i = 0; i < 3; i++)
            for (int j = 0; j < 3; j++)
                c[3 * i + j] = a[3 * i] * b[j] + a[3 * i + 1] * b[3 + j] + a[3 * i + 2] * b[6 + j];
        return c;
    }

    public static double[] Mul(double[] m, double[] v) => new[]
    {
        m[0] * v[0] + m[1] * v[1] + m[2] * v[2],
        m[3] * v[0] + m[4] * v[1] + m[5] * v[2],
        m[6] * v[0] + m[7] * v[1] + m[8] * v[2],
    };

    public static double Norm(double[] v) => Math.Sqrt(v[0] * v[0] + v[1] * v[1] + v[2] * v[2]);

    public static double[] Cross(double[] a, double[] b) => new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };

    /// <summary>The rotation matrix of a rotation vector (axis times angle in radians).</summary>
    public static double[] Rotation(double wx, double wy, double wz)
    {
        double t2 = wx * wx + wy * wy + wz * wz;
        double a, b;   // R = I + a·[w]× + b·[w]×²
        if (t2 < 1e-16) { a = 1.0; b = 0.5; }
        else
        {
            double t = Math.Sqrt(t2);
            a = WineCrt.Sin(t) / t; b = (1.0 - WineCrt.Cos(t)) / t2;
        }
        return new[]
        {
            1 - b * (wy * wy + wz * wz), b * wx * wy - a * wz, b * wx * wz + a * wy,
            b * wx * wy + a * wz, 1 - b * (wx * wx + wz * wz), b * wy * wz - a * wx,
            b * wx * wz - a * wy, b * wy * wz + a * wx, 1 - b * (wx * wx + wy * wy),
        };
    }

    /// <summary>The rotation angle of a rotation matrix, in degrees.</summary>
    public static double RotationDegrees(double[] r)
    {
        double c = 0.5 * (r[0] + r[4] + r[8] - 1.0);
        // near zero the sine is the stable measure
        double sx = r[7] - r[5], sy = r[2] - r[6], sz = r[3] - r[1];
        double s = 0.5 * Math.Sqrt(sx * sx + sy * sy + sz * sz);
        return WineCrt.Atan2(s, c) * DegPerRad;
    }

    /// <summary>The angle between two vectors, in degrees. 0 when one of them has no length.</summary>
    public static double AngleDegrees(double[] a, double[] b)
    {
        var c = Cross(a, b);
        double dot = a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
        double s = Norm(c);
        if (s == 0 && dot == 0) return 0;
        return WineCrt.Atan2(s, dot) * DegPerRad;
    }

    /// <summary>Solve the symmetric positive-definite system A·x = b in place (Cholesky). A is n×n row-major and is destroyed.
    /// Returns false when A is not positive definite.</summary>
    public static bool SolveSymmetric(double[] a, double[] b, int n)
    {
        for (int j = 0; j < n; j++)
        {
            double d = a[j * n + j];
            for (int k = 0; k < j; k++) d -= a[j * n + k] * a[j * n + k];
            if (!(d > 0)) return false;
            d = Math.Sqrt(d);
            a[j * n + j] = d;
            for (int i = j + 1; i < n; i++)
            {
                double s = a[i * n + j];
                for (int k = 0; k < j; k++) s -= a[i * n + k] * a[j * n + k];
                a[i * n + j] = s / d;
            }
        }
        for (int i = 0; i < n; i++)
        {
            double s = b[i];
            for (int k = 0; k < i; k++) s -= a[i * n + k] * b[k];
            b[i] = s / a[i * n + i];
        }
        for (int i = n - 1; i >= 0; i--)
        {
            double s = b[i];
            for (int k = i + 1; k < n; k++) s -= a[k * n + i] * b[k];
            b[i] = s / a[i * n + i];
        }
        return true;
    }

    /// <summary>The inverse of a symmetric 3×3 matrix given by its six distinct elements. Returns false when it is singular.</summary>
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static bool InvertSymmetric3(double a00, double a01, double a02, double a11, double a12, double a22, Span<double> inv)
    {
        double c00 = a11 * a22 - a12 * a12, c01 = a02 * a12 - a01 * a22, c02 = a01 * a12 - a02 * a11;
        double det = a00 * c00 + a01 * c01 + a02 * c02;
        if (!(Math.Abs(det) > 1e-300)) return false;
        double id = 1.0 / det;
        inv[0] = c00 * id; inv[1] = c01 * id; inv[2] = c02 * id;
        inv[3] = (a00 * a22 - a02 * a02) * id; inv[4] = (a01 * a02 - a00 * a12) * id; inv[5] = (a00 * a11 - a01 * a01) * id;
        return true;
    }

    /// <summary>The real roots of a polynomial, in ascending order. <paramref name="c"/> holds the coefficients from the
    /// constant term up. The degree is at most 4. A root that only touches zero is not found.</summary>
    public static int RealRoots(ReadOnlySpan<double> c, Span<double> roots)
    {
        int deg = c.Length - 1;
        double big = 0;
        for (int i = 0; i <= deg; i++) big = Math.Max(big, Math.Abs(c[i]));
        while (deg > 0 && Math.Abs(c[deg]) <= 1e-14 * big) deg--;
        if (deg <= 0) return 0;
        if (deg == 1) { roots[0] = -c[0] / c[1]; return 1; }
        if (deg == 2)
        {
            double disc = c[1] * c[1] - 4 * c[2] * c[0];
            if (disc < 0) return 0;
            double q = -0.5 * (c[1] + (c[1] < 0 ? -1.0 : 1.0) * Math.Sqrt(disc));
            double r0 = q / c[2], r1 = q != 0 ? c[0] / q : r0;
            roots[0] = Math.Min(r0, r1); roots[1] = Math.Max(r0, r1);
            return 2;
        }
        // the roots lie between the turning points and the Cauchy bound
        Span<double> d = stackalloc double[deg];
        for (int i = 1; i <= deg; i++) d[i - 1] = i * c[i];
        Span<double> turn = stackalloc double[deg - 1];
        int nt = RealRoots(d, turn);
        double bound = 0;
        for (int i = 0; i < deg; i++) bound = Math.Max(bound, Math.Abs(c[i] / c[deg]));
        bound += 1.0;
        int n = 0;
        double lo = -bound, flo = Horner(c, deg, lo);
        for (int k = 0; k <= nt; k++)
        {
            double hi = k < nt ? turn[k] : bound;
            if (hi <= lo) continue;
            double fhi = Horner(c, deg, hi);
            if (flo == 0) roots[n++] = lo;
            else if (flo < 0 != fhi < 0 && fhi != 0)
            {
                double a = lo, b = hi, fa = flo;
                for (int it = 0; it < 64; it++)
                {
                    double m = 0.5 * (a + b), fm = Horner(c, deg, m);
                    if (fm == 0) { a = b = m; break; }
                    if (fm < 0 == fa < 0) { a = m; fa = fm; } else b = m;
                }
                roots[n++] = 0.5 * (a + b);
            }
            lo = hi; flo = fhi;
        }
        if (flo == 0 && n < deg) roots[n++] = lo;
        return n;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static double Horner(ReadOnlySpan<double> c, int deg, double x)
    {
        double v = c[deg];
        for (int i = deg - 1; i >= 0; i--) v = v * x + c[i];
        return v;
    }

    /// <summary>The median of the first <paramref name="n"/> values. The values are sorted in place. The upper of the two middle
    /// values when <paramref name="n"/> is even.</summary>
    public static double Median(double[] v, int n)
    {
        if (n == 0) return 0;
        Array.Sort(v, 0, n);
        return v[n / 2];
    }
}

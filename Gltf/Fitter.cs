using System;
using System.Collections.Generic;
using System.Linq;

namespace ModelReplacer.Gltf;

/// <summary>
/// Fits a model onto an item by itself (settings.txt "fit = auto"), for models not made on the reference export:
/// downloaded gun packs come at any size, facing any way along their length, with their origin anywhere.
/// Everything here is in glTF's coordinates (the item's own space, X mirrored).
///
/// A gun (the item has its "Muzzle" and "Back" points): the model's longest axis becomes the barrel, pointing from
/// Back to Muzzle; the muzzle end is the one away from the grip (the model's lowest quarter is taken to be the grip
/// and magazine, so the model must stand upright, as models usually do: +Y up). It's scaled to the item's length,
/// its front end put at the item's front, its top at the item's top, centred sideways. "fit = reversed" turns it
/// round if the grip guess picks the wrong end.
/// Anything else: the model's box is scaled and centred onto the item's box, as it's turned.
/// </summary>
internal static class Fitter
{
    internal sealed class Target
    {
        public readonly List<double[]> Points = new(); // the item's own meshes (their box corners), glTF space
        public double[] Muzzle, Back;                   // glTF space, or null
        public string Body;                             // the part the hand holds (moved by the reload animation), or null
        public double[] BodyFromItem;                   // that part's space from the item's, glTF space (column-major)
    }

    /// <summary>The fitting transform (column-major 4x4: rotation, uniform scale, translation), or null.</summary>
    public static double[] Compute(Target t, IReadOnlyList<float> positions, bool reversed, out string how)
    {
        how = null;
        int n = positions.Count / 3;
        if (t == null || t.Points.Count == 0 || n == 0) return null;
        var model = new List<double[]>(n);
        for (int i = 0; i < n; i++) model.Add(new double[] { positions[3 * i], positions[3 * i + 1], positions[3 * i + 2] });

        if (t.Muzzle != null && t.Back != null && Len(Sub(t.Muzzle, t.Back)) > 1e-4)
        {
            var d = Norm(Sub(t.Muzzle, t.Back));
            var up = Math.Abs(d[1]) < 0.95 ? new[] { 0.0, 1, 0 } : new[] { 0.0, 0, 1 };
            var u = Norm(Sub(up, Scale(d, Dot(up, d))));
            var s = Cross(u, d);
            var rd = Ext(t.Points, d); var ru = Ext(t.Points, u); var rs = Ext(t.Points, s);

            var ext = new double[3];
            for (int a = 0; a < 3; a++) ext[a] = model.Max(p => p[a]) - model.Min(p => p[a]);
            int ax = ext[0] >= ext[2] ? 0 : 2; // along X or Z: models stand upright
            if (ext[ax] < 1e-9) return null;
            double yMin = model.Min(p => p[1]), yMax = model.Max(p => p[1]);
            var grip = model.Where(p => p[1] <= yMin + 0.25 * (yMax - yMin)).ToList();
            double mid = (model.Min(p => p[ax]) + model.Max(p => p[ax])) / 2;
            double gripAt = grip.Count > 0 ? grip.Average(p => p[ax]) : mid;
            var dP = new double[3];
            dP[ax] = gripAt <= mid ? 1 : -1;
            if (reversed) dP[ax] = -dP[ax];
            var uP = new[] { 0.0, 1, 0 };
            var sP = Cross(uP, dP);
            var pd = Ext(model, dP); var pu = Ext(model, uP); var ps = Ext(model, sP);
            double k = (rd.max - rd.min) / (pd.max - pd.min);
            var R = new double[3, 3];
            for (int i = 0; i < 3; i++)
                for (int j = 0; j < 3; j++) R[i, j] = s[i] * sP[j] + u[i] * uP[j] + d[i] * dP[j];
            var T = Add(Add(Scale(d, rd.max - k * pd.max), Scale(u, ru.max - k * pu.max)), Scale(s, (rs.min + rs.max) / 2 - k * (ps.min + ps.max) / 2));
            how = $"barrel along the model's {(dP[ax] > 0 ? "+" : "-")}{(ax == 0 ? "X" : "Z")}, scaled x{k:0.####} to the item's length {rd.max - rd.min:0.###} m";
            return Matrix(R, k, T);
        }
        else
        {
            var rmin = new double[3]; var rmax = new double[3]; var mmin = new double[3]; var mmax = new double[3];
            for (int a = 0; a < 3; a++)
            {
                rmin[a] = t.Points.Min(p => p[a]); rmax[a] = t.Points.Max(p => p[a]);
                mmin[a] = model.Min(p => p[a]); mmax[a] = model.Max(p => p[a]);
            }
            double rsize = Enumerable.Range(0, 3).Max(a => rmax[a] - rmin[a]);
            double msize = Enumerable.Range(0, 3).Max(a => mmax[a] - mmin[a]);
            if (msize < 1e-9) return null;
            double k = rsize / msize;
            var T = new double[3];
            for (int a = 0; a < 3; a++) T[a] = (rmin[a] + rmax[a]) / 2 - k * (mmin[a] + mmax[a]) / 2;
            var R = new double[3, 3] { { 1, 0, 0 }, { 0, 1, 0 }, { 0, 0, 1 } };
            how = $"box fitted (no muzzle on this item), scaled x{k:0.####}";
            return Matrix(R, k, T);
        }
    }

    private static double[] Matrix(double[,] R, double k, double[] T) => new[]
    {
        R[0, 0] * k, R[1, 0] * k, R[2, 0] * k, 0,
        R[0, 1] * k, R[1, 1] * k, R[2, 1] * k, 0,
        R[0, 2] * k, R[1, 2] * k, R[2, 2] * k, 0,
        T[0], T[1], T[2], 1
    };

    private static (double min, double max) Ext(IEnumerable<double[]> pts, double[] axis)
    {
        double min = double.MaxValue, max = double.MinValue;
        foreach (var p in pts) { double v = Dot(p, axis); if (v < min) min = v; if (v > max) max = v; }
        return (min, max);
    }

    private static double[] Sub(double[] a, double[] b) => new[] { a[0] - b[0], a[1] - b[1], a[2] - b[2] };
    private static double[] Add(double[] a, double[] b) => new[] { a[0] + b[0], a[1] + b[1], a[2] + b[2] };
    private static double[] Scale(double[] a, double f) => new[] { a[0] * f, a[1] * f, a[2] * f };
    private static double Dot(double[] a, double[] b) => a[0] * b[0] + a[1] * b[1] + a[2] * b[2];
    private static double Len(double[] a) => Math.Sqrt(Dot(a, a));
    private static double[] Cross(double[] a, double[] b) => new[] { a[1] * b[2] - a[2] * b[1], a[2] * b[0] - a[0] * b[2], a[0] * b[1] - a[1] * b[0] };
    private static double[] Norm(double[] a) => Scale(a, 1 / Len(a));
}

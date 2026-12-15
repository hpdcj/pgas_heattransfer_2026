using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using UnifiedHeatSimulation.Core;

namespace UnifiedHeatSimulation.Simulations.Distributed;

public class HeatFragment3D
{
    public readonly int W, H, D;
    public readonly int OffsetX, OffsetY, OffsetZ;
    public double[,,] Current;
    public double[,,] Next;

    // Indeksy sąsiadów w każdym kierunku (-1 = brak)
    public int NeighborXm = -1, NeighborXp = -1;
    public int NeighborYm = -1, NeighborYp = -1;
    public int NeighborZm = -1, NeighborZp = -1;

    public HeatFragment3D(int w, int h, int d, int ox, int oy, int oz)
    {
        W = w; 
        H = h;
        D = d;
        OffsetX = ox;
        OffsetY = oy;
        OffsetZ = oz;
        Current = new double[w, h, d];
        Next = new double[w, h, d];
    }

    public void Initialize(double amb, List<Source3D> srcs)
    {
        if (Current.Length > 0)
            MemoryMarshal.CreateSpan(ref Current[0, 0, 0], Current.Length).Fill(amb);
        ApplySources(amb, srcs);
    }

    public void ApplySources(double amb, List<Source3D> srcs)
    {
        foreach (var src in srcs)
        {
            double r2 = (double)src.Radius * src.Radius;
            int xMin = Math.Max(0, src.X - src.Radius - OffsetX), xMax = Math.Min(W - 1, src.X + src.Radius - OffsetX);
            int yMin = Math.Max(0, src.Y - src.Radius - OffsetY), yMax = Math.Min(H - 1, src.Y + src.Radius - OffsetY);
            int zMin = Math.Max(0, src.Z - src.Radius - OffsetZ), zMax = Math.Min(D - 1, src.Z + src.Radius - OffsetZ);
            for (int x = xMin; x <= xMax; x++)
            for (int y = yMin; y <= yMax; y++)
            for (int z = zMin; z <= zMax; z++)
            {
                int gx = OffsetX + x, gy = OffsetY + y, gz = OffsetZ + z;
                double d2 = (gx-src.X)*(gx-src.X) + (gy-src.Y)*(gy-src.Y) + (gz-src.Z)*(gz-src.Z);
                if (d2 <= r2) Current[x, y, z] = src.Temp;
            }
        }
    }

    /// Oblicza krok FDM używając halo ze wszystkich 6 kierunków
    public void ComputeStep(SimulationConfig cfg, double[,]? hXm, double[,]? hXp, double[,]? hYm, double[,]? hYp, double[,]? hZm, double[,]? hZp, bool logThreads = false, string label = "")
    {
        double dt = cfg.Dt, a = cfg.Alpha;
        double dx2 = cfg.Dx*cfg.Dx, dy2 = cfg.Dy*cfg.Dy, dz2 = cfg.Dz*cfg.Dz;
        var cur = Current; var nxt = Next;

        // Podział pracy na dokładnie T rozłącznych bloków wątków po osi X
        ThreadSettings.RunParallel(0, W, (xStart, xEnd) =>
        {
            for (int x = xStart; x < xEnd; x++)
            for (int y = 0; y < H; y++)
            for (int z = 0; z < D; z++)
            {
                double c = cur[x,y,z];

                double lx = x > 0 ? cur[x-1,y,z] : (hXm != null ? hXm[y,z] : c);
                double rx = x < W-1 ? cur[x+1,y,z] : (hXp != null ? hXp[y,z] : c);
                double ly = y > 0 ? cur[x,y-1,z] : (hYm != null ? hYm[x,z] : c);
                double ry = y < H-1 ? cur[x,y+1,z] : (hYp != null ? hYp[x,z] : c);
                double lz = z > 0 ? cur[x,y,z-1] : (hZm != null ? hZm[x,y] : c);
                double rz = z < D-1 ? cur[x,y,z+1] : (hZp != null ? hZp[x,y] : c);

                nxt[x,y,z] = c + dt*a*((lx-2*c+rx)/dx2 + (ly-2*c+ry)/dy2 + (lz-2*c+rz)/dz2);
            }
        }, logThreads, label);

        (Current, Next) = (Next, Current);
        ApplySources(cfg.AmbientTemp, cfg.Sources3D);
    }

    // płaszczyzna [H, D]
    public double[,] GetFaceXm() { var f = new double[H,D]; for (int y=0; y<H; y++) for (int z=0; z<D; z++) f[y,z] = Current[0, y, z]; return f; }
    public double[,] GetFaceXp() { var f = new double[H,D]; for (int y=0; y<H; y++) for (int z=0; z<D; z++) f[y,z] = Current[W-1, y, z]; return f; }
    // płaszczyzna [W, D]
    public double[,] GetFaceYm() { var f = new double[W,D]; for (int x=0; x<W; x++) for (int z=0; z<D; z++) f[x,z] = Current[x, 0, z]; return f; }
    public double[,] GetFaceYp() { var f = new double[W,D]; for (int x=0; x<W; x++) for (int z=0; z<D; z++) f[x,z] = Current[x, H-1, z]; return f; }
    // płaszczyzna [W, H]
    public double[,] GetFaceZm() { var f = new double[W,H]; for (int x=0; x<W; x++) for (int y=0; y<H; y++) f[x,y] = Current[x, y, 0]; return f; }
    public double[,] GetFaceZp() { var f = new double[W,H]; for (int x=0; x<W; x++) for (int y=0; y<H; y++) f[x,y] = Current[x, y, D-1]; return f; }

    public void ComputeStats(out double min, out double avg, out double max)
    {
        min = double.MaxValue; max = double.MinValue; double sum = 0;
        int n = W * H * D;
        for (int x = 0; x < W; x++) 
        {
            for (int y = 0; y < H; y++)
            {
                for (int z = 0; z < D; z++)
                { 
                    double v = Current[x,y,z];
                    if (v < min) min = v; 
                    if (v > max) max = v;
                    sum += v; 
                }
            }
        }
        avg = sum / n;
    }

    public string Serialize()
    {
        var sb = new StringBuilder();
        for (int x = 0; x < W; x++) 
        {
            for (int y = 0; y < H; y++)
            {
                for (int z = 0; z < D; z++)
                { 
                    sb.Append(Current[x,y,z].ToString(CultureInfo.InvariantCulture)); 
                    sb.Append(','); 
                }
            }
        }
        if (sb.Length > 0) sb.Length--;
        return sb.ToString();
    }
}

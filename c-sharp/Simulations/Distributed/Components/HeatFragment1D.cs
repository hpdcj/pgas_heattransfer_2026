using System;
using System.Collections.Generic;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using UnifiedHeatSimulation.Core;

namespace UnifiedHeatSimulation.Simulations.Distributed;

public class HeatFragment1D
{
    public readonly int W, LocalH, D;     // wymiary lokalnego fragmentu
    public readonly int GlobalOffsetY;    // do mapowania źródeł
    public double[,,] Current;            // tablica temperatur bieżącego kroku
    public double[,,] Next;               // tablica temperatur następnego kroku

    public HeatFragment1D(int w, int h, int d, int offsetY)
    {
        W = w; 
        LocalH = h; 
        D = d; 
        GlobalOffsetY = offsetY;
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
            int xMin = Math.Max(0, src.X - src.Radius), xMax = Math.Min(W - 1, src.X + src.Radius);
            int yMin = Math.Max(0, src.Y - src.Radius - GlobalOffsetY), yMax = Math.Min(LocalH - 1, src.Y + src.Radius - GlobalOffsetY);
            int zMin = Math.Max(0, src.Z - src.Radius), zMax = Math.Min(D - 1, src.Z + src.Radius);
            for (int x = xMin; x <= xMax; x++)
            for (int y = yMin; y <= yMax; y++)
            for (int z = zMin; z <= zMax; z++)
            {
                int gy = GlobalOffsetY + y;
                double d2 = (x-src.X)*(x-src.X) + (gy-src.Y)*(gy-src.Y) + (z-src.Z)*(z-src.Z);
                if (d2 <= r2) Current[x, y, z] = src.Temp;
            }
        }
    }

    // Zintegrowany krok FDM dla całego fragmentu z użyciem halo od sąsiadów
    public void ComputeStep(SimulationConfig cfg, double[,]? haloTop, double[,]? haloBottom, bool logThreads = false, string label = "")
    {
        double dt = cfg.Dt, a = cfg.Alpha;
        double dx2 = cfg.Dx*cfg.Dx, dy2 = cfg.Dy*cfg.Dy, dz2 = cfg.Dz*cfg.Dz;
        var cur = Current; var nxt = Next;

        ThreadSettings.RunParallel(0, W, (xStart, xEnd) =>
        {
            for (int x = xStart; x < xEnd; x++)
            for (int y = 0; y < LocalH; y++)
            for (int z = 0; z < D; z++)
            {
                double c = cur[x, y, z];
                double lx = x > 0 ? cur[x - 1, y, z] : c;
                double rx = x < W - 1 ? cur[x + 1, y, z] : c;
                double ty = y > 0 ? cur[x, y - 1, z] : (haloTop != null ? haloTop[x, z] : c);
                double by = y < LocalH - 1 ? cur[x, y + 1, z] : (haloBottom != null ? haloBottom[x, z] : c);
                double fz = z > 0 ? cur[x, y, z - 1] : c;
                double bz = z < D - 1 ? cur[x, y, z + 1] : c;

                nxt[x, y, z] = c + dt * a * ((lx - 2 * c + rx) / dx2 + (ty - 2 * c + by) / dy2 + (fz - 2 * c + bz) / dz2);
            }
        }, logThreads, label);

        (Current, Next) = (Next, Current);
        ApplySources(cfg.AmbientTemp, cfg.Sources3D);
    }

    // Krok FDM dla wierszy wewnętrznych, krawędzie X i Z obsługiwane warunkiem Neumanna
    public void ComputeInterior(SimulationConfig cfg, bool logThreads = false, string label = "")
    {
        double dt = cfg.Dt, a = cfg.Alpha;
        double dx2 = cfg.Dx*cfg.Dx, dy2 = cfg.Dy*cfg.Dy, dz2 = cfg.Dz*cfg.Dz;
        var cur = Current; var nxt = Next;

        // Podział pracy na dokładnie T rozłącznych bloków wątków po osi X
        ThreadSettings.RunParallel(0, W, (xStart, xEnd) =>
        {
            for (int x = xStart; x < xEnd; x++)
            for (int y = 1; y < LocalH - 1; y++)
            for (int z = 0; z < D; z++)
            {
                double c = cur[x, y, z];
                double lx = x > 0 ? cur[x-1,y,z] : c;
                double rx = x < W-1 ? cur[x+1,y,z] : c;
                double ty = cur[x,y-1,z];
                double by = cur[x,y+1,z];
                double fz = z > 0 ? cur[x,y,z-1] : c;
                double bz = z < D-1 ? cur[x,y,z+1] : c;
                nxt[x,y,z] = c + dt*a*((lx-2*c+rx)/dx2 + (ty-2*c+by)/dy2 + (fz-2*c+bz)/dz2);
            }
        }, logThreads, label);
    }

    // Krok FDM dla wierszy brzegowych z użyciem halo od sąsiadów
    public void ComputeBorders(SimulationConfig cfg, double[,]? haloTop, double[,]? haloBottom)
    {
        double dt = cfg.Dt, a = cfg.Alpha;
        double dx2 = cfg.Dx*cfg.Dx, dy2 = cfg.Dy*cfg.Dy, dz2 = cfg.Dz*cfg.Dz;
        var cur = Current; var nxt = Next;

        ThreadSettings.RunParallel(0, W, (xStart, xEnd) =>
        {
            for (int x = xStart; x < xEnd; x++)
            {
                for (int pass = 0; pass < 2; pass++)
                {
                    int y = pass == 0 ? 0 : LocalH - 1;
                    for (int z = 0; z < D; z++)
                    {
                        double c = cur[x,y,z];
                        double lx = x > 0 ? cur[x-1,y,z] : c;
                        double rx = x < W-1 ? cur[x+1,y,z] : c;
                        double fz = z > 0 ? cur[x,y,z-1] : c;
                        double bz = z < D-1 ? cur[x,y,z+1] : c;

                        double ty, by;
                        if (y == 0)
                        {
                            ty = haloTop != null ? haloTop[x, z] : c;
                            by = LocalH > 1 ? cur[x,1,z] : c;
                        }
                        else
                        {
                            ty = LocalH > 1 ? cur[x,LocalH-2,z] : c;
                            by = haloBottom != null ? haloBottom[x, z] : c;
                        }
                        nxt[x,y,z] = c + dt*a*((lx-2*c+rx)/dx2 + (ty-2*c+by)/dy2 + (fz-2*c+bz)/dz2);
                    }
                    if (LocalH == 1) break;
                }
            }
        });

        (Current, Next) = (Next, Current); // Zamiana buforów
        ApplySources(cfg.AmbientTemp, cfg.Sources3D);
    }

    // Wyodrębnianie płaszczyzny XZ o danym lokalnym indeksie Y (halo dla sąsiada)
    public double[,] GetSliceY(int y)
    {
        var face = new double[W, D];
        for (int x = 0; x < W; x++)
            for (int z = 0; z < D; z++)
                face[x, z] = Current[x, y, z];
        return face;
    }

    public void ComputeStats(out double min, out double avg, out double max)
    {
        min = double.MaxValue; max = double.MinValue; double sum = 0;
        int n = W * LocalH * D;
        for (int x = 0; x < W; x++)
        for (int y = 0; y < LocalH; y++)
        for (int z = 0; z < D; z++)
        {
            double v = Current[x, y, z];
            if (v < min) min = v; if (v > max) max = v; sum += v;
        }
        avg = sum / n;
    }

    public string Serialize()
    {
        var sb = new StringBuilder();
        for (int x = 0; x < W; x++)
        for (int y = 0; y < LocalH; y++)
        for (int z = 0; z < D; z++)
        {
            sb.Append(Current[x,y,z].ToString(CultureInfo.InvariantCulture));
            sb.Append(',');
        }
        if (sb.Length > 0) sb.Length--;
        return sb.ToString();
    }
}

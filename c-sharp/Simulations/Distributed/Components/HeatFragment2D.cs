using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using UnifiedHeatSimulation.Core;

namespace UnifiedHeatSimulation.Simulations.Distributed.Components;

// Przechowuje lokalny pas [W × LocalH] z offsetem globalnym GlobalOffsetY.
public class HeatFragment2D
{
    public readonly int W, LocalH; // wymiary lokalnego fragmentu
    public readonly int GlobalOffsetY; // offset względem globalnej siatki
    public double[,] Current; // tablica temperatur bieżącego kroku
    public double[,] Next; // bufor roboczy następnego kroku

    public HeatFragment2D(int w, int h, int offsetY)
    {
        W = w; 
        LocalH = h;
        GlobalOffsetY = offsetY;
        Current = new double[w, h];
        Next = new double[w, h];
    }

    public void Initialize(double amb, List<Source2D> srcs)
    {
        for (int x = 0; x < W; x++)
        for (int y = 0; y < LocalH; y++)
            Current[x, y] = amb;
        ApplySources(amb, srcs);
    }

    public void ApplySources(double amb, List<Source2D> srcs)
    {
        foreach (var src in srcs)
        {
            if (src.Y >= GlobalOffsetY && src.Y < GlobalOffsetY + LocalH && src.X >= 0 && src.X < W)
            {
                Current[src.X, src.Y - GlobalOffsetY] = src.Temp;
            }
        }
    }

    // Krok FDM dla wierszy wewnętrznych 
    public void ComputeInterior(SimulationConfig cfg, bool logThreads = false, string label = "")
    {
        double dt = cfg.Dt, a = cfg.Alpha;
        double dx2 = cfg.Dx*cfg.Dx, dy2 = cfg.Dy*cfg.Dy;
        var cur = Current; var nxt = Next;

        // Podział pracy na dokładnie T rozłącznych bloków wątków po osi X
        ThreadSettings.RunParallel(0, W, (xStart, xEnd) =>
        {
            for (int x = xStart; x < xEnd; x++)
            for (int y = 1; y < LocalH - 1; y++)
            {
                double c = cur[x, y];
                double lx = x > 0 ? cur[x-1,y] : c;
                double rx = x < W-1 ? cur[x+1,y] : c;
                double ty = cur[x,y-1];
                double by = cur[x,y+1];
                nxt[x,y] = c + dt*a*((lx-2*c+rx)/dx2 + (ty-2*c+by)/dy2);
            }
        }, logThreads, label);
    }

    // Krok FDM dla wierszy brzegowych (y=0 i y=LocalH-1) z halo od sąsiadów
    public void ComputeBorders(SimulationConfig cfg, double[]? haloTop, double[]? haloBottom)
    {
        double dt = cfg.Dt, a = cfg.Alpha;
        double dx2 = cfg.Dx*cfg.Dx, dy2 = cfg.Dy*cfg.Dy;

        foreach (int y in new[] { 0, LocalH - 1 })
        {
            for (int x = 0; x < W; x++)
            {
                double c = Current[x,y];
                double lx = x > 0 ? Current[x-1,y] : c;
                double rx = x < W-1 ? Current[x+1,y] : c;
                double ty, by;
                if (y == 0)
                {
                    ty = haloTop != null ? haloTop[x] : c;
                    by = LocalH > 1 ? Current[x,1] : (haloBottom != null ? haloBottom[x] : c);
                }
                else
                {
                    ty = LocalH > 1 ? Current[x,LocalH-2] : c;
                    by = haloBottom != null ? haloBottom[x] : c;
                }
                Next[x,y] = c + dt*a*((lx-2*c+rx)/dx2 + (ty-2*c+by)/dy2);
            }
            if (LocalH == 1) break; // dla wysokości 1 góra i dół są tym samym wierszem
        }
        (Current, Next) = (Next, Current);
        ApplySources(cfg.AmbientTemp, cfg.Sources2D);
    }

    // Wyodrębnia wiersz Y jako wektor [W] (halo dla sąsiada)
    public double[] GetSliceY(int y)
    {
        var row = new double[W];
        for (int x = 0; x < W; x++) row[x] = Current[x, y];
        return row;
    }

    public void ComputeStats(out double min, out double avg, out double max)
    {
        min = double.MaxValue; max = double.MinValue; double sum = 0;
        int n = W * LocalH;
        for (int x = 0; x < W; x++)
        for (int y = 0; y < LocalH; y++)
        {
            double v = Current[x, y];
            if (v < min) min = v; if (v > max) max = v; sum += v;
        }
        avg = sum / n;
    }

    public string Serialize()
    {
        var sb = new StringBuilder();
        for (int x = 0; x < W; x++)
        for (int y = 0; y < LocalH; y++)
        {
            sb.Append(Current[x,y].ToString(CultureInfo.InvariantCulture));
            sb.Append(',');
        }
        if (sb.Length > 0) sb.Length--;
        return sb.ToString();
    }
}

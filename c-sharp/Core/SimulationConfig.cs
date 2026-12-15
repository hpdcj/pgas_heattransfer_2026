using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace UnifiedHeatSimulation.Core;

public enum PartitionAxis { X = 0, Y = 1, Z = 2 } //tryb partycjonowania siatki dla obliczeń 3D
public enum CommMode { Linear, Cube } // tryb komunikacji w 3D
public record Source2D (int X, int Y, double Temp); //źródło ciepła w przestrzeni 2D
public record Source3D (int X, int Y, int Z, int Radius, double Temp); //źródło ciepła w przestrzeni 3D

public class SimulationConfig
{
    //Rozmiar siatki
    public int Width { get; set; } = 50;
    public int Height { get; set; } = 30;
    public int Depth { get; set; } = 20;  // używane tylko w 3D

    //Parametry fizyczne
    public double Alpha { get; set; } = 0.1;
    public double Dx { get; set; } = 1.0;
    public double Dy { get; set; } = 1.0;
    public double Dz { get; set; } = 1.0;  // używane tylko w 3D
    public double Dt { get; set; } = 0.0; 
    public double AmbientTemp { get; set; } = 20.0;
    public int Steps { get; set; } = 100;

    //Źródła ciepła
    public List<Source2D> Sources2D { get; set; } = new();
    public List<Source3D> Sources3D { get; set; } = new();

    public int Threads { get; set; } = 0;     
    public PartitionAxis PartitionAxis { get; set; } = PartitionAxis.Y;
    public CommMode CommMode { get; set; } = CommMode.Linear;
    public List<(string Host, int Port)> Nodes { get; set; } = new(); //węzły rozproszone (z nodes.txt)

    public double ComputeStableDt2D()
    {
        double dx2 = Dx * Dx, dy2 = Dy * Dy;
        return (dx2 * dy2) / (2.0 * Alpha * (dx2 + dy2));
    }
    
    public double ComputeStableDt3D()
    {
        return 1.0 / (2.0 * Alpha * (1.0 / (Dx * Dx) + 1.0 / (Dy * Dy) + 1.0 / (Dz * Dz)));
    }
    
    public void StabilizeDt(bool is3D)
    {
        double dtMax = is3D ? ComputeStableDt3D() : ComputeStableDt2D();
        if (Dt <= 0.0)
        {
            Dt = dtMax * 0.9;
            Console.WriteLine($"[INFO] dt ustawione automatycznie: {Dt:F6}  (dt_max = {dtMax:F6})");
        }
        else if (Dt > dtMax)
        {
            Console.WriteLine($"[WARN] Podane dt={Dt} przekracza stabilne dt_max={dtMax:F6}. Korekta do dt_max.");
            Dt = dtMax;
        }
    }
    public void SaveInitialFrame2D(string path)
    {
        if (!ThreadSettings.SaveTxtFiles) return;
        using var w = new System.IO.StreamWriter(path);
        w.WriteLine($"# Klatka poczatkowa 2D | {Width}x{Height}");
        for (int y = 0; y < Height; y++)
        {
            for (int x = 0; x < Width; x++)
            {
                double temp = AmbientTemp;
                foreach (var s in Sources2D) {
                    if (s.X == x && s.Y == y) temp = s.Temp;
                }
                w.Write(temp.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
                if (x < Width - 1) w.Write(" ");
            }
            w.WriteLine();
        }
        Console.WriteLine($"[INFO] Zapisano klatke startowa do: {System.IO.Path.GetFullPath(path)}");
    }

    public void SaveInitialFrame3D(string path)
    {
        if (!ThreadSettings.SaveTxtFiles) return;
        using var w = new System.IO.StreamWriter(path);
        w.WriteLine($"# 3D_FULL | {Width}x{Height}x{Depth}");
        for (int z = 0; z < Depth; z++)
        {
            w.WriteLine($"# Z={z}");
            for (int y = 0; y < Height; y++)
            {
                for (int x = 0; x < Width; x++)
                {
                    double temp = AmbientTemp;
                    foreach (var s in Sources3D)
                    {
                        double d2 = (x - s.X) * (x - s.X) + (y - s.Y) * (y - s.Y) + (z - s.Z) * (z - s.Z);
                        if (d2 <= (double)s.Radius * s.Radius)
                            temp = s.Temp;
                    }
                    w.Write(temp.ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
                    if (x < Width - 1) w.Write(" ");
                }
                w.WriteLine();
            }
        }
        Console.WriteLine($"[INFO] Zapisano klatke startowa 3D do: {System.IO.Path.GetFullPath(path)}");
    }


    // wczytywanie węzłów z pliku nodes.txt
    public static List<(string Host, int Port)> LoadNodes(string path = "nodes.txt")
    {
        var result = new List<(string, int)>();
        if (!System.IO.File.Exists(path))
        {
            Console.WriteLine($"[INFO] Brak pliku - tryb lokalny.");
            return result;
        }

        foreach (var line in System.IO.File.ReadAllLines(path))
        {
            var trimmed = line.Trim();
            if (string.IsNullOrWhiteSpace(trimmed) || trimmed.StartsWith("#") || trimmed.StartsWith("//")) 
                continue;
            
            var parts = trimmed.Split(':');
            if (parts.Length == 2 && int.TryParse(parts[1], out int port))
                result.Add((parts[0].Trim(), port));
            else
                Console.WriteLine($"[WARN] Niepoprawna linia w nodes.txt: '{trimmed}'");
        }

        Console.WriteLine($"[INFO] Wczytano {result.Count} węzłów z '{path}':");
        foreach (var (h, p) in result)
            Console.WriteLine($"  -> {h}:{p}");

        return result;
    }

    public static (double min, double max, double avg, double median) ComputeStats(double[,] grid)
    {
        int len = grid.Length;
        if (len == 0) return (0, 0, 0, 0);
        var span = System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref grid[0, 0], len);
        return ComputeSpanStats(span);
    }
    public static (double min, double max, double avg, double median) ComputeStats(double[,,] grid)
    {
        int len = grid.Length;
        if (len == 0) return (0, 0, 0, 0);
        var span = System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref grid[0, 0, 0], len);
        return ComputeSpanStats(span);
    }
    private static (double, double, double, double) ComputeSpanStats(Span<double> span)
    {
        double min = double.MaxValue, max = double.MinValue, sum = 0;
        for (int i = 0; i < span.Length; i++)
        {
            double v = span[i];
            if (v < min) min = v;
            if (v > max) max = v;
            sum += v;
        }
        span.Sort();
        double median = span.Length % 2 == 0
            ? (span[span.Length / 2 - 1] + span[span.Length / 2]) / 2.0
            : span[span.Length / 2];
        return (min, max, sum / span.Length, median);
    }
}


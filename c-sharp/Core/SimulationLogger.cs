using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;

namespace UnifiedHeatSimulation.Core;

public class SimulationLogger
{
    public record StepRecord(int StepIndex, string StartedAt, string FinishedAt, double DurationMs, double Min, double Avg, double Max);

    public string Mode { get; }
    public string StartedAt { get; private set; } = "";
    public string FinishedAt { get; private set; } = "";
    public double TotalMs { get; private set; }

    private readonly List<StepRecord> _steps = new();
    private Stopwatch _totalSw = new();
    private Stopwatch _stepSw = new();

    //Stan inicjalizacji
    public double InitMin { get; private set; }
    public double InitAvg { get; private set; }
    public double InitMax { get; private set; }

    public SimulationLogger(string mode)
    {
        Mode = mode;
    }

    public void Begin(double initMin, double initAvg, double initMax)
    {
        InitMin = initMin;
        InitAvg = initAvg;
        InitMax = initMax;
        StartedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff") + " UTC";
        _totalSw = Stopwatch.StartNew();
        Console.WriteLine($"[TIME] Start: {StartedAt}  |  Stan init: min={initMin:F2}  avg={initAvg:F2}  max={initMax:F2}°C");
    }

    public void End(double finalMin, double finalAvg, double finalMax)
    {
        _totalSw.Stop();
        TotalMs   = _totalSw.Elapsed.TotalMilliseconds;
        FinishedAt = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff") + " UTC";
        Console.WriteLine($"[TIME] Koniec: {FinishedAt}  |  Wynik: min={finalMin:F2}  avg={finalAvg:F2}  max={finalMax:F2}°C");
        Console.WriteLine($"[TIME] Łączny czas obliczeń: {TotalMs:0.00} ms  ({TotalMs / 1000.0:0.000} s)");
    }

    public void StepBegin()
    {
        _stepSw = Stopwatch.StartNew();
    }

    public void StepEnd(int stepIndex, double min, double avg, double max)
    {
        _stepSw.Stop();
        double ms = _stepSw.Elapsed.TotalMilliseconds;

        var rec = new StepRecord(stepIndex, DateTime.UtcNow.AddMilliseconds(-ms).ToString("yyyy-MM-dd HH:mm:ss.fff"), DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss.fff"), ms, min, avg, max);
        _steps.Add(rec);
    }

    public void SaveCsv(string path)
    {
        if (!ThreadSettings.SaveTxtFiles) return;
        var sb = new StringBuilder();
        sb.AppendLine("#LOG CZASU");
        sb.AppendLine($"# Mode: {Mode}");
        sb.AppendLine($"# Session start: {StartedAt}");
        sb.AppendLine($"# Session end: {FinishedAt}");
        sb.AppendLine($"# Total ms: {TotalMs:0.000}");
        sb.AppendLine($"# Init min/avg/max: {InitMin:F3}/{InitAvg:F3}/{InitMax:F3}");
        sb.AppendLine("#");
        sb.AppendLine("StepIndex,StartedAt,FinishedAt,DurationMs,Min,Avg,Max");

        foreach (var s in _steps)
        {
            sb.Append(s.StepIndex).Append(',');
            sb.Append(s.StartedAt).Append(',');
            sb.Append(s.FinishedAt).Append(',');
            sb.Append(s.DurationMs.ToString("F3", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(s.Min.ToString("F4", CultureInfo.InvariantCulture)).Append(',');
            sb.Append(s.Avg.ToString("F4", CultureInfo.InvariantCulture)).Append(',');
            sb.AppendLine(s.Max.ToString("F4", CultureInfo.InvariantCulture));
        }

        File.WriteAllText(path, sb.ToString(), Encoding.UTF8);
        Console.WriteLine($"[TIME] Log CSV zapisany do: {Path.GetFullPath(path)}");
    }

    public void PrintSummary(int everyN = 0)
    {
        if (_steps.Count == 0) return;

        double totalMs  = 0, minMs = double.MaxValue, maxMs = double.MinValue;
        var durations = new double[_steps.Count];
        for (int i = 0; i < _steps.Count; i++)
        {
            var s = _steps[i];
            totalMs += s.DurationMs;
            if (s.DurationMs < minMs) minMs = s.DurationMs;
            if (s.DurationMs > maxMs) maxMs = s.DurationMs;
            durations[i] = s.DurationMs;
        }
        Array.Sort(durations);
        double medMs = durations.Length % 2 == 0
            ? (durations[durations.Length / 2 - 1] + durations[durations.Length / 2]) / 2.0
            : durations[durations.Length / 2];
        double avgMs = totalMs / _steps.Count;
        Console.WriteLine($"[TIME] Kroków: {_steps.Count}  |  Krok med={medMs:0.00} ms  avg={avgMs:0.00} ms  min={minMs:0.00} ms  max={maxMs:0.00} ms");

        if (everyN > 0)
        {
            Console.WriteLine("[TIME] " + "Krok".PadRight(8) + "Start (UTC)".PadRight(27) + "Czas [ms]".PadLeft(10) + "Min".PadLeft(8) + "Avg".PadLeft(8) + "Max".PadLeft(8));
            foreach (var s in _steps)
            {
                if ((s.StepIndex + 1) % everyN == 0 || s.StepIndex == _steps.Count - 1)
                    Console.WriteLine($"[TIME] {s.StepIndex + 1,-8} {s.StartedAt,-27} {s.DurationMs,10:0.00} {s.Min,8:0.00} {s.Avg,8:0.00} {s.Max,8:0.00}");
            }
        }
    }

    public static (double min, double avg, double max) Stats2D(double[,] T, int width, int height)
    {
        double min = double.MaxValue, max = double.MinValue, sum = 0;
        for (int j = 0; j < height; j++)
            for (int i = 0; i < width; i++)
            {
                double v = T[j, i];
                if (v < min) min = v;
                if (v > max) max = v;
                sum += v;
            }
        return (min, sum / (width * height), max);
    }

    public static (double min, double avg, double max) Stats3D(double[,,] T, int w, int h, int d)
    {
        double min = double.MaxValue, max = double.MinValue, sum = 0;
        int n = w * h * d;
        for (int x = 0; x < w; x++)
        for (int y = 0; y < h; y++)
        for (int z = 0; z < d; z++)
        {
            double v = T[x, y, z];
            if (v < min) min = v;
            if (v > max) max = v;
            sum += v;
        }
        return (min, sum / n, max);
    }

    public static void AppendCsvRecord(string path, string header, string row)
    {
        if (!File.Exists(path) || new FileInfo(path).Length == 0)
        {
            using var sw = new StreamWriter(path, append: false, Encoding.UTF8);
            sw.WriteLine(header);
            sw.WriteLine(row);
        }
        else
        {
            string firstLine = "";
            using (var sr = new StreamReader(path, Encoding.UTF8))
            {
                firstLine = sr.ReadLine() ?? "";
            }
            if (!firstLine.StartsWith("Data;Benchmark", StringComparison.OrdinalIgnoreCase))
            {
                string existingContent = File.ReadAllText(path, Encoding.UTF8);
                using var sw = new StreamWriter(path, append: false, Encoding.UTF8);
                sw.WriteLine(header);
                sw.Write(existingContent);
                if (!existingContent.EndsWith("\n")) sw.WriteLine();
                sw.WriteLine(row);
            }
            else
            {
                using var sw = new StreamWriter(path, append: true, Encoding.UTF8);
                sw.WriteLine(row);
            }
        }

        // Wyliczanie mediany czasu działania programu dla tej samej konfiguracji (Benchmark;Wezly;Watki;Kroki;Siatka)
        if (path.EndsWith("benchmark_results.csv", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var cols = row.Split(';');
                if (cols.Length >= 12)
                {
                    string bench = cols[1], nodes = cols[2], threads = cols[3], steps = cols[4], grid = cols[5];
                    var times = new List<double>();
                    foreach (var line in File.ReadAllLines(path))
                    {
                        var p = line.Split(';');
                        if (p.Length >= 12 && p[1] == bench && p[2] == nodes && p[3] == threads && p[4] == steps && p[5] == grid)
                        {
                            if (double.TryParse(p[11], NumberStyles.Any, CultureInfo.InvariantCulture, out double tVal))
                                times.Add(tVal);
                        }
                    }
                    if (times.Count > 0)
                    {
                        times.Sort();
                        double medTime = times.Count % 2 == 0
                            ? (times[times.Count / 2 - 1] + times[times.Count / 2]) / 2.0
                            : times[times.Count / 2];
                        Console.WriteLine($"[BENCHMARK] Czas oblicz.: {cols[11]} s | Mediana czasu działania programu ({bench}, węzły={nodes}, wątki={threads}, siatka={grid}, próby={times.Count}): {medTime.ToString("F3", CultureInfo.InvariantCulture)} s");
                    }
                }
            }
            catch { }
        }
    }
}

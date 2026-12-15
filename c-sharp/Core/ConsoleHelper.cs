using System;
using System.Globalization;

namespace UnifiedHeatSimulation.Core;

public static class ConsoleHelper
{
    public static int ReadInt(string prompt, int defaultVal)
    {
        Console.Write($"{prompt} [{defaultVal}]: ");
        string? line = ReadLineSkipComments();
        return int.TryParse(line?.Trim(), out int v) ? v : defaultVal;
    }

    public static double ReadDouble(string prompt, double defaultVal)
    {
        Console.Write($"{prompt} [{defaultVal:G}]: ");
        string? line = ReadLineSkipComments()?.Replace(',', '.');
        return double.TryParse(line?.Trim(), NumberStyles.Any, CultureInfo.InvariantCulture, out double v) ? v : defaultVal;
    }

    public static bool ReadBool(string prompt, bool defaultVal)
    {
        Console.Write($"{prompt} [{(defaultVal ? "t" : "n")}]: ");
        string? s = ReadLineSkipComments()?.Trim().ToLower();
        return s is "t" or "y" or "tak" ? true : s is "n" or "nie" ? false : defaultVal;
    }

    public static string ReadString(string prompt, string defaultVal)
    {
        Console.Write($"{prompt} [{defaultVal}]: ");
        string? s = ReadLineSkipComments();
        return string.IsNullOrWhiteSpace(s) ? defaultVal : s.Trim();
    }

    public static void PrintSeparator(string title = "")
    {
        Console.WriteLine();
        Console.WriteLine("=" + new string('=', 58));
        if (!string.IsNullOrEmpty(title))
            Console.WriteLine($"  {title}");
        Console.WriteLine("=" + new string('=', 58));
    }

    private static string? ReadLineSkipComments()
    {
        while (true)
        {
            string? line = Console.ReadLine();
            if (line == null) return null; // EOF
            if (!line.TrimStart().StartsWith('#')) return line; // normalna linia danych
        }
    }
}
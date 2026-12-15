using System;
using System.Collections.Generic;
using System.IO;
using UnifiedHeatSimulation.Core;
using UnifiedHeatSimulation.Simulations;
using UnifiedHeatSimulation.Simulations.Distributed;

Console.OutputEncoding = System.Text.Encoding.UTF8;

// Parametr -t N / --threads N (liczba wątków obliczeniowych, 0 = wszystkie rdzenie)
var argList = new List<string>(args);
int tIdx = argList.FindIndex(a => a is "-t" or "--threads");
if (tIdx >= 0 && tIdx + 1 < argList.Count && int.TryParse(argList[tIdx + 1], out int threadsArg))
{
    ThreadSettings.Set(threadsArg);
    argList.RemoveRange(tIdx, 2);
}

// Parametr -s 0/1 lub --no-save / --save (włączenie/wyłączenie zapisu plików .txt do grafik)
int noSaveIdx = argList.FindIndex(a => a is "--no-save" or "--no-txt");
if (noSaveIdx >= 0)
{
    ThreadSettings.SaveTxtFiles = false;
    argList.RemoveAt(noSaveIdx);
}
int saveFlagIdx = argList.FindIndex(a => a is "--save" or "--save-txt");
if (saveFlagIdx >= 0)
{
    ThreadSettings.SaveTxtFiles = true;
    argList.RemoveAt(saveFlagIdx);
}
int sIdx = argList.FindIndex(a => a == "-s");
if (sIdx >= 0 && sIdx + 1 < argList.Count)
{
    string val = argList[sIdx + 1].Trim().ToLower();
    ThreadSettings.SaveTxtFiles = val is "1" or "true" or "t" or "tak" or "yes";
    argList.RemoveRange(sIdx, 2);
}

args = argList.ToArray();
Console.WriteLine($"[INFO] Wątki obliczeniowe: {ThreadSettings.Count} | Zapis plików .txt do grafik: {(ThreadSettings.SaveTxtFiles ? "WŁĄCZONY" : "WYŁĄCZONY")}");

if (args.Length == 0)
{
    PrintUsage();
    return 1;
}

string mode = args[0].ToLower();

// Tryby lokalne (jednowęzłowe)
if (mode is "1" or "2d-single") { Heat2D_Single.Run(); return 0; }
if (mode is "3" or "3d-single") { Heat3D_Single.Run(); return 0; }

// Wczytanie nodes.txt dla trybów rozproszonych
var nodes = SimulationConfig.LoadNodes("nodes.txt");
if (nodes.Count == 0)
{
    Console.WriteLine("[ERROR] Brak węzłów w nodes.txt lub plik nie istnieje.");
    Console.WriteLine("        Format: jedna linia = host:port, np. 192.168.1.117:8091");
    return 1;
}

int myPort;
if (args.Length > 1 && int.TryParse(args[1], out int p)) 
{
    myPort = p;
    Console.WriteLine($"\nOdczytano port z argumentu: {myPort}");
}
else 
{
    Console.WriteLine("\nPodaj port, na którym nasłuchuje ten węzeł:");
    Console.WriteLine("(Dostępne porty z nodes.txt: " + string.Join(", ", nodes.ConvertAll(n => n.Port)) + ")");
    myPort = ConsoleHelper.ReadInt("Mój port", nodes[0].Port);
}
int myIndex = nodes.FindIndex(n => n.Port == myPort); // indeks na liście = rola

if (myIndex < 0)
{
    Console.WriteLine($"[ERROR] Port {myPort} nie istnieje w nodes.txt.");
    return 1;
}

// Tryby rozproszone
IDistributedSimulation? sim = mode switch
{
    "2" or "2d-comm"   => new Heat2D_Comm(nodes, myIndex),    // podział siatki 2D po osi Y
    "4" or "3d-comm1d" => new Heat3D_Comm1D(nodes, myIndex),  // podział siatki 3D po osi Y (plastry)
    "5" or "3d-comm3d" => new Heat3D_Comm3D(nodes, myIndex),  // podział siatki 3D po wszystkich osiach (kostki)
    _                  => null
};

if (sim == null)
{
    Console.WriteLine($"[ERROR] Nieznany tryb: '{mode}'");
    PrintUsage();
    return 1;
}

ConsoleHelper.PrintSeparator(sim.Title);
Console.WriteLine($"[INFO] Indeks węzła: {myIndex} | Rola: {(myIndex == 0 ? "MASTER" : "WORKER")}");

sim.Run();
return 0;

static void PrintUsage()
{
    Console.WriteLine("Użycie: UnifiedHeatSimulation <tryb> [< plik_wejsciowy.in]");
    Console.WriteLine();
    Console.WriteLine("Tryby lokalne (jednowęzłowe):");
    Console.WriteLine("- 1 / 2d-single – Dyfuzja 2D, jeden węzeł");
    Console.WriteLine("- 3 / 3d-single – Dyfuzja 3D, jeden węzeł");
    Console.WriteLine();
    Console.WriteLine("Tryby rozproszone (wymagają nodes.txt):");
    Console.WriteLine("- 2 / 2d-comm – Dyfuzja 2D, klaster TCP (podział poziomy Y)");
    Console.WriteLine("- 4 / 3d-comm1d – Dyfuzja 3D, klaster TCP (podział liniowy Y)");
    Console.WriteLine("- 5 / 3d-comm3d – Dyfuzja 3D, klaster TCP (podział krzyżowy/trójwymiarowy XYZ)");
    Console.WriteLine();
    Console.WriteLine("Przykłady:");
    Console.WriteLine("- ./UnifiedHeatSimulation 1 < dane_2d_single.in");
    Console.WriteLine("- ./UnifiedHeatSimulation 1 -s 1 < dane_2d_single.in   # Z zapisem plików .txt do grafik");
    Console.WriteLine("- ./UnifiedHeatSimulation 4 8091 < dane_3d_single.in   # Master (z portem)");
    Console.WriteLine("- ./UnifiedHeatSimulation 4 8092                       # Worker 1 (port jako parametr)");
    Console.WriteLine("- ./UnifiedHeatSimulation 4 8091 -t 4 -s 1 < dane_3d_single.in   # Master, 4 wątki + zapis .txt");
    Console.WriteLine("- (-t 0 lub brak -t = wszystkie rdzenie; domyślnie brak zapisu .txt, włącz przez -s 1 lub --save)");
}

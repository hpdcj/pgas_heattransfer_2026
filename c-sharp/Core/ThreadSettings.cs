using System;
using System.Threading;
using System.Threading.Tasks;

namespace UnifiedHeatSimulation.Core;

// Globalna liczba wątków obliczeniowych na danym węźle (ustawiana parametrem -t N)
public static class ThreadSettings
{
    private static int _count = Environment.ProcessorCount;
    private static ParallelOptions _options = new() { MaxDegreeOfParallelism = _count };

    public static int Count => _count;
    public static ParallelOptions Options => _options;

    // Flaga zapisu plików tekstowych siatki (.txt) do wizualizacji (domyślnie wyłączona; włączana przez -s 1 lub --save)
    public static bool SaveTxtFiles { get; set; } = false;

    private static readonly object _poolLock = new();
    private static int _poolSize;
    private static Thread[]? _workers;
    private static ManualResetEventSlim[]? _startEvents;
    private static CountdownEvent? _doneEvent;
    private static Action<int>? _currentAction;

    // 0 lub mniej = wszystkie dostępne rdzenie
    public static void Set(int threads)
    {
        _count = threads > 0 ? threads : Environment.ProcessorCount;
        _options = new ParallelOptions { MaxDegreeOfParallelism = _count };
    }

    private static void EnsurePool(int workerCount)
    {
        if (_workers != null && _poolSize >= workerCount) return;

        int oldSize = _workers?.Length ?? 0;
        var newWorkers = new Thread[workerCount];
        var newEvents = new ManualResetEventSlim[workerCount];

        if (_workers != null && _startEvents != null)
        {
            Array.Copy(_workers, newWorkers, oldSize);
            Array.Copy(_startEvents, newEvents, oldSize);
        }

        for (int i = oldSize; i < workerCount; i++)
        {
            int workerIdx = i; // odpowiada wątkowi obliczeniowemu t = workerIdx + 1
            var ev = new ManualResetEventSlim(false);
            newEvents[workerIdx] = ev;
            var th = new Thread(() =>
            {
                while (true)
                {
                    ev.Wait();
                    ev.Reset();
                    try
                    {
                        _currentAction?.Invoke(workerIdx + 1);
                    }
                    finally
                    {
                        _doneEvent?.Signal();
                    }
                }
            })
            {
                IsBackground = true,
                Name = $"HeatCalc-{workerIdx + 1}"
            };
            newWorkers[workerIdx] = th;
            th.Start();
        }

        _workers = newWorkers;
        _startEvents = newEvents;
        _poolSize = workerCount;
    }

    /// <summary>
    /// Dzieli przedział [startInclusive, endExclusive) na dokładnie T = min(Count, rozmiar) rozłącznych bloków
    /// i wykonuje każdy blok dokładnie 1 raz na przypisanym mu wątku (T0 = wątek wywołujący, T1..T(N-1) = dedykowane wątki HeatCalc).
    /// </summary>
    public static void RunParallel(int startInclusive, int endExclusive, Action<int, int> chunkBody, bool logThreads = false, string label = "")
    {
        int total = endExclusive - startInclusive;
        if (total <= 0) return;

        int activeThreads = Math.Min(_count, total);
        if (activeThreads <= 1)
        {
            if (logThreads)
            {
                string prefix = string.IsNullOrEmpty(label) ? "[WĄTKI]" : $"[WĄTKI | {label}]";
                Console.WriteLine($"{prefix} Aktywne wątki obliczeniowe: 1/{_count} | T0 (ThreadId={Environment.CurrentManagedThreadId}): zakres [{startInclusive}..{endExclusive - 1}] ({total} przekrojów)");
            }
            chunkBody(startInclusive, endExclusive);
            return;
        }

        lock (_poolLock)
        {
            EnsurePool(activeThreads - 1);
            int[]? threadIds = logThreads ? new int[activeThreads] : null;

            _doneEvent = new CountdownEvent(activeThreads - 1);
            _currentAction = t =>
            {
                int cStart = startInclusive + (t * total) / activeThreads;
                int cEnd = startInclusive + ((t + 1) * total) / activeThreads;
                if (threadIds != null) threadIds[t] = Environment.CurrentManagedThreadId;
                chunkBody(cStart, cEnd);
            };

            for (int w = 0; w < activeThreads - 1; w++)
                _startEvents![w].Set();

            // Wątek #0 liczy swój własny blok
            int cStart0 = startInclusive;
            int cEnd0 = startInclusive + total / activeThreads;
            if (threadIds != null) threadIds[0] = Environment.CurrentManagedThreadId;
            chunkBody(cStart0, cEnd0);

            _doneEvent.Wait();

            if (logThreads && threadIds != null)
            {
                string prefix = string.IsNullOrEmpty(label) ? "[WĄTKI]" : $"[WĄTKI | {label}]";
                var parts = new string[activeThreads];
                for (int t = 0; t < activeThreads; t++)
                {
                    int cStart = startInclusive + (t * total) / activeThreads;
                    int cEnd = startInclusive + ((t + 1) * total) / activeThreads;
                    parts[t] = $"T{t}(ID={threadIds[t]}):[{cStart}..{cEnd - 1}]";
                }
                Console.WriteLine($"{prefix} Aktywne wątki obliczeniowe: {activeThreads}/{_count} | {string.Join(", ", parts)}");
            }
        }
    }
}


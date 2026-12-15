using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using UnifiedHeatSimulation.Simulations.Distributed.Components;

namespace UnifiedHeatSimulation.Simulations.Distributed
{
    public abstract class UnifiedMasterBase : IDistributedSimulation
    {
        protected readonly List<(string Host, int Port)> _nodes;
        protected readonly int _myIndex;

        private readonly AutoResetEvent _masterStepDone = new(false);
        private readonly AutoResetEvent _masterContinue = new(false);
        private readonly AutoResetEvent _masterResultReady = new(false);
        private readonly AutoResetEvent _masterFinish = new(false);

        protected UnifiedMasterBase(List<(string Host, int Port)> nodes, int myIndex)
        {
            _nodes = nodes;
            _myIndex = myIndex;
        }

        protected void MasterStepBarrier()
        {
            _masterStepDone.Set();
            _masterContinue.WaitOne();
        }

        protected void MasterFinishBarrier()
        {
            _masterResultReady.Set();
            _masterFinish.WaitOne();
        }

        protected abstract void SetupConfiguration();
        protected abstract byte[] GetEncodedConfig();
        protected abstract void SaveInitialFrame();
        protected abstract void DistributeFragments(NetworkManager network, int nodeCount);
        protected abstract void RunMasterWorkerLogic(NetworkManager network, int myIndex, int nodeCount);
        protected abstract void InitGlobalGridFromMaster(int nodeCount);
        protected abstract void MergeWorkerResult(int workerIndex, byte[] payload, int nodeCount);
        protected abstract void SaveFinalLog(int nodeCount);
        protected abstract void ComputeFinalStats();
        protected abstract int GetSteps();
        protected abstract string GetBenchmarkName();
        protected abstract string GetBenchmarkLogParams(int nodeCount, long tCompute);

        public string Title => GetBenchmarkName();

        public void Run()
        {
            if (_myIndex == 0) RunMaster();
            else RunWorker();
        }

        public abstract void RunWorker();

        public void RunMaster()
        {
            int nodeCount = _nodes.Count;
            
            SetupConfiguration();
            
            var swTotal = Stopwatch.StartNew();
            byte[] cfgBytes = GetEncodedConfig();
            
            using var network = new NetworkManager(_nodes, _myIndex);
            network.StartListening();
            
            var tConfig = swTotal.ElapsedMilliseconds;

            Console.WriteLine($"\n[MASTER] Czekam na {nodeCount - 1} workerów...");
            for (int i = 1; i < nodeCount; i++)
                network.WaitForMessage(m => m.Src == i && m.Kind == MessageKind.HelloAck);

            Console.WriteLine("[MASTER] Wszyscy połączeni. Wysyłam CONFIG...");
            for (int i = 1; i < nodeCount; i++)
                network.SendTo(i, MessageKind.Config, cfgBytes);

            DistributeFragments(network, nodeCount);

            var tNetInit = swTotal.ElapsedMilliseconds - tConfig;

            var tStartCompute = swTotal.ElapsedMilliseconds;

            for (int i = 1; i < nodeCount; i++)
                network.SendTo(i, MessageKind.Start, NetworkManager.EncodeEmpty());

            var masterTask = Task.Run(() => RunMasterWorkerLogic(network, _myIndex, nodeCount));

            int steps = GetSteps();
            Console.WriteLine($"[MASTER] Symulacja: {steps} kroków...");
            for (int step = 0; step < steps; step++)
            {
                _masterStepDone.WaitOne();
                for (int i = 1; i < nodeCount; i++)
                    network.WaitForMessage(m => m.Src == i && m.Kind == MessageKind.StepDone);

                if ((step + 1) % 10 == 0 || step == steps - 1)
                    Console.WriteLine($"  Krok {step + 1}/{steps}");

                _masterContinue.Set();
                for (int i = 1; i < nodeCount; i++)
                    network.SendTo(i, MessageKind.Continue, NetworkManager.EncodeEmpty());
            }

            var tCompute = swTotal.ElapsedMilliseconds - tStartCompute;
            long tGather = 0;
            long tSave = 0;

            _masterResultReady.WaitOne();

            var tStartGather = swTotal.ElapsedMilliseconds;
            InitGlobalGridFromMaster(nodeCount);

            for (int i = 1; i < nodeCount; i++)
            {
                network.SendTo(i, MessageKind.Result, NetworkManager.EncodeEmpty());
                var msg = network.WaitForMessage(m => m.Src == i && m.Kind == MessageKind.Result);
                MergeWorkerResult(i, msg.Payload, nodeCount);
            }
            tGather = swTotal.ElapsedMilliseconds - tStartGather;

            if (Core.ThreadSettings.SaveTxtFiles)
            {
                var tStartSave = swTotal.ElapsedMilliseconds;
                SaveFinalLog(nodeCount);
                tSave = swTotal.ElapsedMilliseconds - tStartSave;
            }
            ComputeFinalStats();

            for (int i = 1; i < nodeCount; i++)
                network.SendTo(i, MessageKind.Finish, NetworkManager.EncodeEmpty());
            _masterFinish.Set();

            masterTask.Wait();
            swTotal.Stop();

            Console.WriteLine($"\n[MASTER] Czas całkowity: {swTotal.ElapsedMilliseconds} ms\n" +
                              $"  - Konfiguracja: {tConfig} ms\n" +
                              $"  - Inicjowanie sieci: {tNetInit} ms\n" +
                              $"  - Obliczenia i halo: {tCompute} ms\n" +
                              $"  - Pobieranie siatek (I/O): {tGather} ms\n" +
                              $"  - Zapis pliku: {tSave} ms");

            const string resultsHeader = "Data;Benchmark;Wezly;Watki;Kroki;Siatka;Alpha;dt;dx;T_amb;Zrodla;Czas_s;Min;Max;Avg;Med";
            string logLine = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss};{GetBenchmarkName()};{GetBenchmarkLogParams(nodeCount, tCompute)}";
            Core.SimulationLogger.AppendCsvRecord("benchmark_results.csv", resultsHeader, logLine);

            const string partialsHeader = "Data;Benchmark;Wezly;Kroki;Konfiguracja_ms;Siec_ms;Obliczenia_ms;Zbieranie_ms;Zapis_ms";
            string partialsLine = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss};{GetBenchmarkName()};{nodeCount};{steps};{tConfig};{tNetInit};{tCompute};{tGather};{tSave}";
            Core.SimulationLogger.AppendCsvRecord("benchmark_partials.csv", partialsHeader, partialsLine);
        }
    }
}

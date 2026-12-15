using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnifiedHeatSimulation.Core;
using UnifiedHeatSimulation.Simulations.Distributed.Components;

namespace UnifiedHeatSimulation.Simulations.Distributed
{
    public class Heat3D_Comm1D : UnifiedMasterBase
    {
        private SimulationConfig cfg = null!;
        private int _masterStartY;
        private int _masterLocalH;
        private HeatFragment1D? _masterFrag = null;
        private double[,,]? _globalGrid;
        private (double min, double max, double avg, double median) _finalStats;

        public Heat3D_Comm1D(List<(string Host, int Port)> nodes, int myIndex) : base(nodes, myIndex) { }

        protected override void SetupConfiguration()
        {
            ConsoleHelper.PrintSeparator("MASTER - konfiguracja symulacji 3D (podział liniowy Y)");
            int width = ConsoleHelper.ReadInt("Szerokość (X)", 30);
            int height = ConsoleHelper.ReadInt("Wysokość  (Y)", 30);
            int depth = ConsoleHelper.ReadInt("Głębokość (Z)", 30);
            double dx = ConsoleHelper.ReadDouble("dx", 1.0);
            double dy = ConsoleHelper.ReadDouble("dy", 1.0);
            double dz = ConsoleHelper.ReadDouble("dz", 1.0);
            double alpha = ConsoleHelper.ReadDouble("alpha", 0.1);
            cfg = new SimulationConfig { Width = width, Height = height, Depth = depth, Alpha = alpha, Dx = dx, Dy = dy, Dz = dz };
            Console.WriteLine($"[INFO] Stabilne dt_max = {cfg.ComputeStableDt3D():F6}");
            cfg.Dt = ConsoleHelper.ReadDouble("dt (0 = auto)", 0.0);
            cfg.StabilizeDt(true);
            cfg.Steps = ConsoleHelper.ReadInt("Liczba kroków", 100);
            cfg.AmbientTemp = ConsoleHelper.ReadDouble("Temperatura otoczenia [°C]", 20.0);
            int nSrc = ConsoleHelper.ReadInt("Liczba źródeł ciepła (kule)", 1);
            for (int s = 0; s < nSrc; s++)
            {
                Console.WriteLine($"-- Źródło #{s + 1} --");
                cfg.Sources3D.Add(new Source3D(
                    Math.Clamp(ConsoleHelper.ReadInt("- X", width/2), 0, width-1),
                    Math.Clamp(ConsoleHelper.ReadInt("- Y", height/2), 0, height-1),
                    Math.Clamp(ConsoleHelper.ReadInt("- Z", depth/2), 0, depth-1),
                    ConsoleHelper.ReadInt("- Promień", 3),
                    ConsoleHelper.ReadDouble("- Temperatura [°C]", 100.0)));
            }
        }

        protected override byte[] GetEncodedConfig() => NetBinaryHelper.EncodeConfig3D(cfg);

        protected override void SaveInitialFrame() => cfg.SaveInitialFrame3D("result_3d_comm1d_start.txt");

        protected override void DistributeFragments(NetworkManager network, int nodeCount)
        {
            for (int i = 0; i < nodeCount; i++)
            {
                int startY = (i * cfg.Height) / nodeCount;
                int endY = ((i + 1) * cfg.Height) / nodeCount;
                int localH = endY - startY;
                if (i == 0) { _masterStartY = startY; _masterLocalH = localH; }
                else network.SendTo(i, MessageKind.FragmentInfo, NetBinaryHelper.EncodeFragmentInfo1D(startY, localH));
            }
        }

        protected override void RunMasterWorkerLogic(NetworkManager network, int myIndex, int nodeCount)
        {
            var frag = RunWorkerLogic(network, myIndex, nodeCount, cfg, null);
            frag.Next = null!;
            _masterFrag = frag;
            MasterFinishBarrier();
            Console.WriteLine($"[WĘZEŁ {myIndex}] Obliczenia zakończone.");
        }

        protected override void InitGlobalGridFromMaster(int nodeCount)
        {
            _globalGrid = new double[cfg.Width, cfg.Height, cfg.Depth];
            if (_masterFrag != null)
            {
                var cur = _masterFrag.Current;
                int fWidth = cur.GetLength(0);
                int fLocalH = cur.GetLength(1);
                int fDepth = cur.GetLength(2);
                for (int x = 0; x < fWidth; x++)
                for (int y = 0; y < fLocalH; y++)
                for (int z = 0; z < fDepth; z++)
                    _globalGrid[x, _masterStartY + y, z] = cur[x, y, z];
                _masterFrag.Current = null!;
                _masterFrag = null;
            }
        }

        protected override void MergeWorkerResult(int workerIndex, byte[] payload, int nodeCount)
        {
            int startY = (workerIndex * cfg.Height) / nodeCount;
            NetworkManager.CopyDecoded3DInto(payload, _globalGrid!, 0, startY, 0);
        }

        protected override void SaveFinalLog(int nodeCount)
        {
            var globalGrid = _globalGrid!;
            const string path = "result_3d_comm1d.txt";
            using var writer = new StreamWriter(path);
            writer.WriteLine($"# 3D_FULL | {cfg.Width}x{cfg.Height}x{cfg.Depth}");
            for (int z = 0; z < cfg.Depth; z++)
            {
                writer.WriteLine($"# Z={z}");
                for (int y = 0; y < cfg.Height; y++)
                {
                    for (int x = 0; x < cfg.Width; x++)
                    {
                        writer.Write(globalGrid[x, y, z].ToString("F3", System.Globalization.CultureInfo.InvariantCulture));
                        if (x < cfg.Width - 1) writer.Write(" ");
                    }
                    writer.WriteLine();
                }
            }
            Console.WriteLine($"[INFO] Połączony wynik z {nodeCount} węzłów zapisany do: {Path.GetFullPath(path)}");
        }

        protected override void ComputeFinalStats()
        {
            _finalStats = SimulationConfig.ComputeStats(_globalGrid!);
            _globalGrid = null;
        }

        protected override int GetSteps() => cfg.Steps;
        protected override string GetBenchmarkName() => "3D_Liniowe_1D";
        protected override string GetBenchmarkLogParams(int nodeCount, long tCompute) =>
            $"{nodeCount};{ThreadSettings.Count};{cfg.Steps};{cfg.Width}x{cfg.Height}x{cfg.Depth};{cfg.Alpha.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)};{cfg.Dt.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)};{cfg.Dx.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)};{cfg.AmbientTemp.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)};{cfg.Sources3D.Count};{(tCompute / 1000.0).ToString("F3", System.Globalization.CultureInfo.InvariantCulture)};{_finalStats.min.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)};{_finalStats.max.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)};{_finalStats.avg.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)};{_finalStats.median.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)}";

        public override void RunWorker()
        {
            int nodeCount = _nodes.Count;
            Console.WriteLine($"\n[WORKER {_myIndex}] Start. Łączę się z Masterem...");

            using var network = new NetworkManager(_nodes, _myIndex);
            network.StartListening();
            network.Connect(0);

            // Tylko węzeł o mniejszym indeksie inicjuje Connect do węzła o większym indeksie (brak wyścigu gniazd)
            if (_myIndex < nodeCount - 1) network.Connect(_myIndex + 1);
            if (_myIndex > 1) network.WaitForMessage(m => m.Src == _myIndex - 1 && m.Kind == MessageKind.HelloAck);
            network.SendTo(0, MessageKind.HelloAck, NetworkManager.EncodeEmpty());

            var msgCfg  = network.WaitForMessage(m => m.Dest == _myIndex && m.Kind == MessageKind.Config);
            var cfg = NetBinaryHelper.DecodeConfig3D(msgCfg.Payload);
            var msgFrag = network.WaitForMessage(m => m.Dest == _myIndex && m.Kind == MessageKind.FragmentInfo);
            var (startY, localH) = NetBinaryHelper.DecodeFragmentInfo1D(msgFrag.Payload);

            var fragment = new HeatFragment1D(cfg.Width, localH, cfg.Depth, startY);
            fragment.Initialize(cfg.AmbientTemp, cfg.Sources3D);
            Console.WriteLine($"[WORKER {_myIndex}] Fragment: Y={startY}..{startY+localH-1} ({localH} wierszy)");

            network.WaitForMessage(m => m.Dest == _myIndex && m.Kind == MessageKind.Start);

            RunWorkerLogic(network, _myIndex, nodeCount, cfg, fragment);
        }

        private HeatFragment1D RunWorkerLogic(NetworkManager network, int myIndex, int nodeCount, SimulationConfig cfg, HeatFragment1D? fragment)
        {
            if (fragment == null)
            {
                fragment = new HeatFragment1D(cfg.Width, _masterLocalH, cfg.Depth, _masterStartY);
                fragment.Initialize(cfg.AmbientTemp, cfg.Sources3D);
                Console.WriteLine($"[MASTER/oblic.] Fragment: Y={_masterStartY}..{_masterStartY+_masterLocalH-1} ({_masterLocalH} wierszy)");
            }

            int prevNode = myIndex > 0 ? myIndex - 1 : -1;
            int nextNode = myIndex < nodeCount - 1 ? myIndex + 1 : -1;

            for (int step = 0; step < cfg.Steps; step++)
            {
                var sw = Stopwatch.StartNew();
                int s = step;

                double[,]? haloTop = null;
                double[,]? haloBottom = null;

                // Równoczesne wysyłanie oraz odbieranie Halo
                Parallel.Invoke(
                    () =>
                    {
                        if (prevNode >= 0)
                            network.SendTo(prevNode, MessageKind.HaloBottom, SliceSerializer.Encode2D(fragment.GetSliceY(0)));
                        if (nextNode >= 0)
                            network.SendTo(nextNode, MessageKind.HaloTop, SliceSerializer.Encode2D(fragment.GetSliceY(fragment.LocalH - 1)));
                    },
                    () =>
                    {
                        if (prevNode >= 0)
                        {
                            var msg = network.WaitForMessage(m => m.Dest == myIndex && m.Kind == MessageKind.HaloTop);
                            haloTop = SliceSerializer.Decode2D(msg.Payload);
                        }
                        if (nextNode >= 0)
                        {
                            var msg = network.WaitForMessage(m => m.Dest == myIndex && m.Kind == MessageKind.HaloBottom);
                            haloBottom = SliceSerializer.Decode2D(msg.Payload);
                        }
                    }
                );

                fragment.ComputeStep(cfg, haloTop, haloBottom, logThreads: s == 0, label: $"Węzeł {myIndex}");
                sw.Stop();

                if ((step + 1) % 10 == 0 || step == cfg.Steps - 1)
                {
                    Console.WriteLine($"[WĘZEŁ {myIndex}] Krok {step+1}: {sw.ElapsedMilliseconds} ms");
                }

                if (myIndex > 0)
                {
                    network.SendTo(0, MessageKind.StepDone, NetworkManager.EncodeEmpty());
                    network.WaitForMessage(m => m.Dest == myIndex && m.Kind == MessageKind.Continue);
                }
                else
                {
                    MasterStepBarrier();
                }
            }

            if (myIndex > 0)
            {
                fragment.Next = null!;
                network.WaitForMessage(m => m.Dest == myIndex && m.Kind == MessageKind.Result);
                network.SendTo(0, MessageKind.Result, SliceSerializer.Encode3D(fragment.Current));
                fragment.Current = null!;
                network.WaitForMessage(m => m.Dest == myIndex && m.Kind == MessageKind.Finish);
                Console.WriteLine($"[WĘZEŁ {myIndex}] Obliczenia zakończone.");
            }
            
            return fragment;
        }
    }
}

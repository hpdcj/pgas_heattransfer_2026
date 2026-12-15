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
    public class Heat3D_Comm3D : UnifiedMasterBase
    {
        private SimulationConfig cfg = null!;
        private WorkerFragmentInfo _masterFragInfo;
        private readonly Dictionary<int, (int Ox, int Oy, int Oz)> _workerOffsets = new();
        private HeatFragment3D? _masterFrag = null;
        private double[,,]? _globalGrid;
        private (double min, double max, double avg, double median) _finalStats;

        public Heat3D_Comm3D(List<(string Host, int Port)> nodes, int myIndex) : base(nodes, myIndex) { }

        protected override void SetupConfiguration()
        {
            ConsoleHelper.PrintSeparator("MASTER - konfiguracja symulacji 3D (krzyżowy/trójwymiarowy)");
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
            int nSrc = ConsoleHelper.ReadInt("Liczba źródeł ciepła", 1);
            for (int s = 0; s < nSrc; s++)
            {
                Console.WriteLine($"-- Źródło #{s + 1} --");
                cfg.Sources3D.Add(new Source3D(
                    Math.Clamp(ConsoleHelper.ReadInt("- X", width/2), 0, width-1),
                    Math.Clamp(ConsoleHelper.ReadInt("- Y", height/2), 0, height-1),
                    Math.Clamp(ConsoleHelper.ReadInt("- Z", depth/2), 0, depth-1),
                    Math.Max(1, ConsoleHelper.ReadInt("- Promień", 3)),
                    ConsoleHelper.ReadDouble("- Temperatura [°C]", 100.0)));
            }
        }

        protected override byte[] GetEncodedConfig() => NetBinaryHelper.EncodeConfig3D(cfg);

        protected override void SaveInitialFrame() => cfg.SaveInitialFrame3D("result_3d_comm3d_start.txt");

        protected override void DistributeFragments(NetworkManager network, int nodeCount)
        {
            var (nx, ny, nz) = ComputeGridDims(nodeCount);
            int actualBlocks = nx * ny * nz;
            Console.WriteLine($"[MASTER] Podział siatki: {nx}x{ny}x{nz} = {actualBlocks} bloków (węzłów: {nodeCount})");

            _workerOffsets.Clear();
            int wi = 0;
            for (int iz = 0; iz < nz; iz++)
            for (int iy = 0; iy < ny; iy++)
            for (int ix = 0; ix < nx; ix++)
            {
                if (wi >= nodeCount) break;
                int x0 = (ix * cfg.Width) / nx, x1 = ((ix+1) * cfg.Width) / nx;
                int y0 = (iy * cfg.Height) / ny, y1 = ((iy+1) * cfg.Height) / ny;
                int z0 = (iz * cfg.Depth) / nz, z1 = ((iz+1) * cfg.Depth) / nz;

                int nXm = ix > 0 ? BlockIdx(ix-1,iy,iz,nx,ny,nz) : -1;
                int nXp = ix < nx-1 ? BlockIdx(ix+1,iy,iz,nx,ny,nz) : -1;
                int nYm = iy > 0 ? BlockIdx(ix,iy-1,iz,nx,ny,nz) : -1;
                int nYp = iy < ny-1 ? BlockIdx(ix,iy+1,iz,nx,ny,nz) : -1;
                int nZm = iz > 0 ? BlockIdx(ix,iy,iz-1,nx,ny,nz) : -1;
                int nZp = iz < nz-1 ? BlockIdx(ix,iy,iz+1,nx,ny,nz) : -1;

                _workerOffsets[wi] = (x0, y0, z0);
                var fInfo = new WorkerFragmentInfo(x0, y0, z0, x1-x0, y1-y0, z1-z0, nXm, nXp, nYm, nYp, nZm, nZp);
                if (wi == 0) _masterFragInfo = fInfo;
                else network.SendTo(wi, MessageKind.FragmentInfo, EncodeFragmentInfo3D(fInfo));
                wi++;
            }
        }

        protected override void RunMasterWorkerLogic(NetworkManager network, int myIndex, int nodeCount)
        {
            var frag = RunWorkerLogic(network, myIndex, nodeCount, cfg, _masterFragInfo);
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
                int x0 = _masterFragInfo.Ox, y0 = _masterFragInfo.Oy, z0 = _masterFragInfo.Oz;
                for (int x = 0; x < fWidth; x++)
                for (int y = 0; y < fLocalH; y++)
                for (int z = 0; z < fDepth; z++)
                    _globalGrid[x0 + x, y0 + y, z0 + z] = cur[x, y, z];
                _masterFrag.Current = null!;
                _masterFrag = null;
            }
        }

        protected override void MergeWorkerResult(int workerIndex, byte[] payload, int nodeCount)
        {
            if (_workerOffsets.TryGetValue(workerIndex, out var off))
                NetworkManager.CopyDecoded3DInto(payload, _globalGrid!, off.Ox, off.Oy, off.Oz);
        }

        

        protected override void ComputeFinalStats()
        {
            _finalStats = SimulationConfig.ComputeStats(_globalGrid!);
            _globalGrid = null;
        }

        protected override int GetSteps() => cfg.Steps;
        protected override string GetBenchmarkName() => "3D_Blokowe_3D";
        protected override string GetBenchmarkLogParams(int nodeCount, long tCompute) =>
            $"{nodeCount};{ThreadSettings.Count};{cfg.Steps};{cfg.Width}x{cfg.Height}x{cfg.Depth};{cfg.Alpha.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)};{cfg.Dt.ToString("F4", System.Globalization.CultureInfo.InvariantCulture)};{cfg.Dx.ToString("F2", System.Globalization.CultureInfo.InvariantCulture)};{cfg.AmbientTemp.ToString("F1", System.Globalization.CultureInfo.InvariantCulture)};{cfg.Sources3D.Count};{(tCompute / 1000.0).ToString("F3", System.Globalization.CultureInfo.InvariantCulture)};{_finalStats.min.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)};{_finalStats.max.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)};{_finalStats.avg.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)};{_finalStats.median.ToString("F3", System.Globalization.CultureInfo.InvariantCulture)}";

        private static double[,]? Recv(NetworkManager net, int myIndex, int neighbor, MessageKind kind) { if (neighbor < 0) return null; var msg = net.WaitForMessage(m => m.Src == neighbor && m.Dest == myIndex && m.Kind == kind); return SliceSerializer.Decode2D(msg.Payload); }
        public override void RunWorker()
        {
            int nodeCount = _nodes.Count;
            Console.WriteLine($"\n[WORKER {_myIndex}] Start...");
            using var network = new NetworkManager(_nodes, _myIndex);
            network.StartListening();
            network.Connect(0);

            network.SendTo(0, MessageKind.HelloAck, NetworkManager.EncodeEmpty());

            var msgCfg = network.WaitForMessage(m => m.Dest == _myIndex && m.Kind == MessageKind.Config);
            var cfg = NetBinaryHelper.DecodeConfig3D(msgCfg.Payload);

            var msgFrag = network.WaitForMessage(m => m.Dest == _myIndex && m.Kind == MessageKind.FragmentInfo);
            var fragInfo = DecodeFragmentInfo3D(msgFrag.Payload);

            Console.WriteLine($"[WORKER {_myIndex}] Fragment: ({fragInfo.Ox},{fragInfo.Oy},{fragInfo.Oz}) rozmiar {fragInfo.Fw}x{fragInfo.Fh}x{fragInfo.Fd}");

            // Tylko węzeł o mniejszym indeksie nawiązuje Connect do sąsiada o większym indeksie (brak wyścigu gniazd)
            if (fragInfo.NXm > _myIndex) network.Connect(fragInfo.NXm);
            if (fragInfo.NXp > _myIndex) network.Connect(fragInfo.NXp);
            if (fragInfo.NYm > _myIndex) network.Connect(fragInfo.NYm);
            if (fragInfo.NYp > _myIndex) network.Connect(fragInfo.NYp);
            if (fragInfo.NZm > _myIndex) network.Connect(fragInfo.NZm);
            if (fragInfo.NZp > _myIndex) network.Connect(fragInfo.NZp);

            if (fragInfo.NXm > 0 && fragInfo.NXm < _myIndex) network.WaitForMessage(m => m.Src == fragInfo.NXm && m.Kind == MessageKind.HelloAck);
            if (fragInfo.NXp > 0 && fragInfo.NXp < _myIndex) network.WaitForMessage(m => m.Src == fragInfo.NXp && m.Kind == MessageKind.HelloAck);
            if (fragInfo.NYm > 0 && fragInfo.NYm < _myIndex) network.WaitForMessage(m => m.Src == fragInfo.NYm && m.Kind == MessageKind.HelloAck);
            if (fragInfo.NYp > 0 && fragInfo.NYp < _myIndex) network.WaitForMessage(m => m.Src == fragInfo.NYp && m.Kind == MessageKind.HelloAck);
            if (fragInfo.NZm > 0 && fragInfo.NZm < _myIndex) network.WaitForMessage(m => m.Src == fragInfo.NZm && m.Kind == MessageKind.HelloAck);
            if (fragInfo.NZp > 0 && fragInfo.NZp < _myIndex) network.WaitForMessage(m => m.Src == fragInfo.NZp && m.Kind == MessageKind.HelloAck);

            network.WaitForMessage(m => m.Dest == _myIndex && m.Kind == MessageKind.Start);
            RunWorkerLogic(network, _myIndex, nodeCount, cfg, fragInfo);
        }

        protected override void SaveFinalLog(int nodeCount)
        {
            var globalGrid = _globalGrid!;
            const string path = "result_3d_comm3d.txt";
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
        private HeatFragment3D RunWorkerLogic(NetworkManager network, int myIndex, int nodeCount, SimulationConfig cfg, WorkerFragmentInfo fInfo)
        {
            var fragment = new HeatFragment3D(fInfo.Fw, fInfo.Fh, fInfo.Fd, fInfo.Ox, fInfo.Oy, fInfo.Oz);
            fragment.Initialize(cfg.AmbientTemp, cfg.Sources3D);

            for (int step = 0; step < cfg.Steps; step++)
            {
                var sw = Stopwatch.StartNew();

                double[,]? hLeft = null, hRight = null, hBottom = null, hTop = null, hFront = null, hBack = null;

                // Równoczesne wysyłanie i odbieranie warstw Halo (brak zakleszczenia TCP przy dużych ściankach 3D)
                Parallel.Invoke(
                    () =>
                    {
                        if (fInfo.NXm >= 0) network.SendTo(fInfo.NXm, MessageKind.HaloLeft,   SliceSerializer.Encode2D(fragment.GetFaceXm()));
                        if (fInfo.NXp >= 0) network.SendTo(fInfo.NXp, MessageKind.HaloRight,  SliceSerializer.Encode2D(fragment.GetFaceXp()));
                        if (fInfo.NYm >= 0) network.SendTo(fInfo.NYm, MessageKind.HaloBottom, SliceSerializer.Encode2D(fragment.GetFaceYm()));
                        if (fInfo.NYp >= 0) network.SendTo(fInfo.NYp, MessageKind.HaloTop,    SliceSerializer.Encode2D(fragment.GetFaceYp()));
                        if (fInfo.NZm >= 0) network.SendTo(fInfo.NZm, MessageKind.HaloFront,  SliceSerializer.Encode2D(fragment.GetFaceZm()));
                        if (fInfo.NZp >= 0) network.SendTo(fInfo.NZp, MessageKind.HaloBack,   SliceSerializer.Encode2D(fragment.GetFaceZp()));
                    },
                    () =>
                    {
                        if (fInfo.NXm >= 0) hLeft   = Recv(network, myIndex, fInfo.NXm, MessageKind.HaloRight);
                        if (fInfo.NXp >= 0) hRight  = Recv(network, myIndex, fInfo.NXp, MessageKind.HaloLeft);
                        if (fInfo.NYm >= 0) hBottom = Recv(network, myIndex, fInfo.NYm, MessageKind.HaloTop);
                        if (fInfo.NYp >= 0) hTop    = Recv(network, myIndex, fInfo.NYp, MessageKind.HaloBottom);
                        if (fInfo.NZm >= 0) hFront  = Recv(network, myIndex, fInfo.NZm, MessageKind.HaloBack);
                        if (fInfo.NZp >= 0) hBack   = Recv(network, myIndex, fInfo.NZp, MessageKind.HaloFront);
                    }
                );

                fragment.ComputeStep(cfg, hLeft, hRight, hBottom, hTop, hFront, hBack, logThreads: step == 0, label: $"Węzeł {myIndex}");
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

        private static (int nx, int ny, int nz) ComputeGridDims(int n)
        {
            int best = 1, bestNy = 1, bestNz = 1, bestDiff = int.MaxValue;
            for (int ix = 1; ix <= n; ix++)
            for (int iy = 1; iy <= n/ix; iy++)
            {
                int iz = n / (ix * iy);
                if (iz < 1) continue;
                int diff = Math.Abs(n - ix*iy*iz);
                if (diff < bestDiff || (diff == bestDiff && Math.Abs(ix-iy)+Math.Abs(iy-iz) < Math.Abs(best-bestNy)+Math.Abs(bestNy-bestNz)))
                { bestDiff = diff; best = ix; bestNy = iy; bestNz = iz; }
            }
            return (best, bestNy, bestNz);
        }

        private static int BlockIdx(int ix, int iy, int iz, int nx, int ny, int nz) => iz * ny * nx + iy * nx + ix;

        private static byte[] EncodeFragmentInfo3D(WorkerFragmentInfo info)
        {
            using var ms = new MemoryStream();
            using var bw = new BinaryWriter(ms);
            bw.Write(info.Ox); bw.Write(info.Oy); bw.Write(info.Oz);
            bw.Write(info.Fw); bw.Write(info.Fh); bw.Write(info.Fd);
            bw.Write(info.NXm); bw.Write(info.NXp); bw.Write(info.NYm);
            bw.Write(info.NYp); bw.Write(info.NZm); bw.Write(info.NZp);
            return ms.ToArray();
        }

        private static WorkerFragmentInfo DecodeFragmentInfo3D(byte[] data)
        {
            using var ms = new MemoryStream(data);
            using var br = new BinaryReader(ms);
            return new WorkerFragmentInfo(br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32(), br.ReadInt32());
        }
    }

    internal record struct WorkerFragmentInfo(int Ox, int Oy, int Oz, int Fw, int Fh, int Fd, int NXm, int NXp, int NYm, int NYp, int NZm, int NZp);
}

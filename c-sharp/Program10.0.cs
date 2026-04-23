using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.Versioning;

//
// ===============================================================
//  WIELOWĘZŁOWA SYMULACJA DYFUZJI CIEPŁA 2D — WERSJA BIN + ENUM
// ===============================================================
//

class Program
{
    public static void Main(string[] args)
    {
        if (args.Length == 0 || !int.TryParse(args[0], out int myPort))
        {
            Console.WriteLine("Użycie: program <port>");
            return;
        }

        Console.OutputEncoding = Encoding.UTF8;
        Console.WriteLine("=== Wielowęzłowa symulacja rozchodzenia się ciepła 2D ===");

        var node = new DistributedNode(myPort);
        node.Run();
    }
}

//
// ===============================================================
//  ENUM + BINARNY PROTOKÓŁ
// ===============================================================
//

enum MessageKind
{
    HelloAck = 1,
    Config = 2,
    FragmentInfo = 3,
    Start = 4,
    StepDone = 5,
    Continue = 6,
    Result = 7,
    Frames = 8,
    Finish = 9,
    HaloTop = 10,
    HaloBottom = 11
}

class NetMessage
{
    public int Src;
    public int Dest;
    public MessageKind Kind;
    public string Payload = "";

    public static void Write(BinaryWriter bw, NetMessage msg)
    {
        bw.Write((int)msg.Kind);
        bw.Write(msg.Src);
        bw.Write(msg.Dest);
        bw.Write(msg.Payload ?? "");
        bw.Flush();
    }

    public static bool TryRead(BinaryReader br, out NetMessage msg)
    {
        msg = new NetMessage();
        try
        {
            int kindInt = br.ReadInt32();
            msg.Kind = (MessageKind)kindInt;
            msg.Src = br.ReadInt32();
            msg.Dest = br.ReadInt32();
            msg.Payload = br.ReadString();
            return true;
        }
        catch
        {
            msg = null!;
            return false;
        }
    }
}

//
// ===============================================================
//  SEKCJA 2 — SimulationConfig
// ===============================================================
//

class SimulationConfig
{
    public int Width;
    public int Height;
    public int Steps;

    public double Alpha;
    public double Dx;
    public double Dy;
    public double Dt;

    public int SourceX;
    public int SourceY;
    public double SourceTemp;
    public double AmbientTemp;

    public string Serialize()
    {
        return string.Join(";",
            Width, Height, Steps,
            Alpha.ToString(CultureInfo.InvariantCulture),
            Dx.ToString(CultureInfo.InvariantCulture),
            Dy.ToString(CultureInfo.InvariantCulture),
            Dt.ToString(CultureInfo.InvariantCulture),
            SourceX, SourceY,
            SourceTemp.ToString(CultureInfo.InvariantCulture),
            AmbientTemp.ToString(CultureInfo.InvariantCulture));
    }

    public static SimulationConfig Deserialize(string payload)
    {
        var p = payload.Split(';');

        var cfg = new SimulationConfig
        {
            Width = int.Parse(p[0]),
            Height = int.Parse(p[1]),
            Steps = int.Parse(p[2]),
            Alpha = double.Parse(p[3], CultureInfo.InvariantCulture),
            Dx = double.Parse(p[4], CultureInfo.InvariantCulture),
            Dy = double.Parse(p[5], CultureInfo.InvariantCulture),
            Dt = double.Parse(p[6], CultureInfo.InvariantCulture),
            SourceX = int.Parse(p[7]),
            SourceY = int.Parse(p[8]),
            SourceTemp = double.Parse(p[9], CultureInfo.InvariantCulture),
            AmbientTemp = double.Parse(p[10], CultureInfo.InvariantCulture)
        };

        cfg.StabilizeDt();
        return cfg;
    }

    public void StabilizeDt()
    {
        double dtMax = 1.0 / (2.0 * Alpha * (1.0 / (Dx * Dx) + 1.0 / (Dy * Dy)));

        if (Dt > dtMax)
        {
            Console.WriteLine(
                $"[WARN] Δt={Dt} przekracza stabilne Δt_max={dtMax:F6}. Ustawiam Δt=Δt_max.");
            Dt = dtMax;
        }
    }
}

//
// ===============================================================
//  SEKCJA 3 — HeatGridFragment
// ===============================================================
//

class HeatGridFragment
{
    public int GlobalWidth;
    public int GlobalHeight;
    public int StartY;
    public int LocalHeight;

    private double[,] temps;
    private static readonly ParallelOptions ComputeParallelOptions = new()
    {
        MaxDegreeOfParallelism = Environment.ProcessorCount
    };

    public HeatGridFragment(int globalW, int globalH, int startY, int localH)
    {
        GlobalWidth = globalW;
        GlobalHeight = globalH;
        StartY = startY;
        LocalHeight = localH;

        temps = new double[LocalHeight, GlobalWidth];
    }

    public void Initialize(double ambient, int srcX, int srcY, double srcTemp)
    {
        for (int y = 0; y < LocalHeight; y++)
            for (int x = 0; x < GlobalWidth; x++)
            {
                int globalY = StartY + y;
                temps[y, x] = ambient;

                if (IsHeatSourceCell(srcX, srcY, x, globalY))
                    temps[y, x] = srcTemp;
            }
    }

    private bool IsHeatSourceCell(int srcX, int srcY, int x, int globalY)
    {
        int minSize = Math.Min(GlobalWidth, GlobalHeight);

        int baseHalfWidth = Math.Max(8, Math.Min(GlobalWidth / 3, minSize / 3));
        int baseHalfThickness = Math.Max(1, minSize / 45);

        int finHeight = Math.Max(8, minSize / 4);
        int finHalfThickness = 1;

        int finCount = (minSize >= 80) ? 7 : 5;
        int finSpacing = Math.Max(3, (2 * baseHalfWidth) / Math.Max(1, finCount - 1));

        bool inBase =
            Math.Abs(globalY - srcY) <= baseHalfThickness &&
            Math.Abs(x - srcX) <= baseHalfWidth;
        if (inBase)
            return true;

        int baseTopY = srcY - baseHalfThickness;
        int finTopY = baseTopY - finHeight;

        if (globalY < finTopY || globalY > baseTopY)
            return false;

        int firstFinX = srcX - ((finCount - 1) * finSpacing) / 2;

        for (int i = 0; i < finCount; i++)
        {
            int finX = firstFinX + i * finSpacing;
            if (Math.Abs(x - finX) <= finHalfThickness)
                return true;
        }

        return false;
    }

    public double[] GetRow(int localY)
    {
        var row = new double[GlobalWidth];
        for (int x = 0; x < GlobalWidth; x++)
            row[x] = temps[localY, x];
        return row;
    }

    public double[,] GetFullCopy()
    {
        var copy = new double[LocalHeight, GlobalWidth];
        Array.Copy(temps, copy, temps.Length);
        return copy;
    }

    public void ComputeInterior(SimulationConfig cfg)
    {
        double[,] next = new double[LocalHeight, GlobalWidth];

        double idx2 = 1.0 / (cfg.Dx * cfg.Dx);
        double idy2 = 1.0 / (cfg.Dy * cfg.Dy);

        Parallel.For(1, LocalHeight - 1, ComputeParallelOptions, y =>
        {
            for (int x = 0; x < GlobalWidth; x++)
            {
                int globalY = StartY + y;

                if (IsHeatSourceCell(cfg.SourceX, cfg.SourceY, x, globalY))
                {
                    next[y, x] = cfg.SourceTemp;
                    return;
                }

                double tCenter = temps[y, x];
                double tLeft = (x > 0) ? temps[y, x - 1] : cfg.AmbientTemp;
                double tRight = (x < GlobalWidth - 1) ? temps[y, x + 1] : cfg.AmbientTemp;
                double tUp = temps[y - 1, x];
                double tDown = temps[y + 1, x];

                double lap = (tRight - 2.0 * tCenter + tLeft) * idx2 +
                             (tDown - 2.0 * tCenter + tUp) * idy2;

                next[y, x] = tCenter + cfg.Dt * cfg.Alpha * lap;
            }
        });

        for (int x = 0; x < GlobalWidth; x++)
        {
            next[0, x] = temps[0, x];
            next[LocalHeight - 1, x] = temps[LocalHeight - 1, x];
        }

        temps = next;
    }

    public void ComputeBorders(SimulationConfig cfg, double[]? haloTop, double[]? haloBottom)
    {
        double[,] next = temps;

        double idx2 = 1.0 / (cfg.Dx * cfg.Dx);
        double idy2 = 1.0 / (cfg.Dy * cfg.Dy);

        // TOP BORDER
        {
            int y = 0;
            double[] up = haloTop ?? CreateAmbientRow(cfg);

            Parallel.For(0, GlobalWidth, ComputeParallelOptions, x =>
            {
                int globalY = StartY + y;

                if (IsHeatSourceCell(cfg.SourceX, cfg.SourceY, x, globalY))
                {
                    next[y, x] = cfg.SourceTemp;
                    return;
                }

                double tCenter = temps[y, x];
                double tLeft = (x > 0) ? temps[y, x - 1] : cfg.AmbientTemp;
                double tRight = (x < GlobalWidth - 1) ? temps[y, x + 1] : cfg.AmbientTemp;
                double tUp = up[x];
                double tDown = temps[y + 1, x];

                double lap = (tRight - 2.0 * tCenter + tLeft) * idx2 +
                             (tDown - 2.0 * tCenter + tUp) * idy2;

                next[y, x] = tCenter + cfg.Dt * cfg.Alpha * lap;
            });
        }

        // BOTTOM BORDER
        {
            int y = LocalHeight - 1;
            double[] down = haloBottom ?? CreateAmbientRow(cfg);

            Parallel.For(0, GlobalWidth, ComputeParallelOptions, x =>
            {
                int globalY = StartY + y;

                if (IsHeatSourceCell(cfg.SourceX, cfg.SourceY, x, globalY))
                {
                    next[y, x] = cfg.SourceTemp;
                    return;
                }

                double tCenter = temps[y, x];
                double tLeft = (x > 0) ? temps[y, x - 1] : cfg.AmbientTemp;
                double tRight = (x < GlobalWidth - 1) ? temps[y, x + 1] : cfg.AmbientTemp;
                double tUp = temps[y - 1, x];
                double tDown = down[x];

                double lap = (tRight - 2.0 * tCenter + tLeft) * idx2 +
                             (tDown - 2.0 * tCenter + tUp) * idy2;

                next[y, x] = tCenter + cfg.Dt * cfg.Alpha * lap;
            });
        }

        temps = next;
    }

    private double[] CreateAmbientRow(SimulationConfig cfg)
    {
        var row = new double[GlobalWidth];
        for (int i = 0; i < GlobalWidth; i++)
            row[i] = cfg.AmbientTemp;
        return row;
    }

    public string SerializeFragment()
    {
        var sb = new StringBuilder();

        sb.Append(StartY).Append(";")
          .Append(LocalHeight).Append(";");

        for (int y = 0; y < LocalHeight; y++)
        {
            for (int x = 0; x < GlobalWidth; x++)
            {
                sb.Append(temps[y, x].ToString(CultureInfo.InvariantCulture));
                sb.Append(",");
            }
            sb.Append("|");
        }

        return sb.ToString();
    }
}

//
// ===============================================================
//  SEKCJA 4 — DistributedNode (binarny protokół + halo po każdym kroku)
// ===============================================================
//

class DistributedNode
{
    private int myPort;
    private int myIndex = -1;

    private List<(string host, int port)> allNodes = new();
    private List<TcpClient> connections = new();
    private readonly object connLock = new();

    // mapowanie: id węzła -> TcpClient (połączenie WYCHODZĄCE do tego węzła)
    private readonly Dictionary<int, TcpClient> peers = new();

    // kolejka odebranych wiadomości
    private readonly List<NetMessage> messageQueue = new();
    private readonly object queueLock = new();

    private SimulationConfig? cfg;
    private HeatGridFragment? fragment;

    private int nodeCount => allNodes.Count;

    public DistributedNode(int port)
    {
        myPort = port;
        LoadNodes();
    }

    private void LoadNodes()
    {
        string path = "nodes.txt";
        if (!File.Exists(path))
        {
            Console.WriteLine("Brak pliku nodes.txt");
            Environment.Exit(1);
        }

        int index = 0;
        Console.WriteLine("Zawartość nodes.txt:");

        foreach (var line in File.ReadLines(path))
        {
            var s = line.Split(':');
            if (s.Length < 2)
            {
                index++;
                continue;
            }

            string host = s[0];
            int port = int.Parse(s[1]);

            allNodes.Add((host, port));

            Console.Write($"[{index}] Host: {host}:{port}");

            if (host.Equals(Environment.MachineName, StringComparison.OrdinalIgnoreCase)
                && port == myPort)
            {
                Console.Write(" (to ja)");
                myIndex = index;
            }

            Console.WriteLine();
            index++;
        }

        if (myIndex == -1)
        {
            Console.WriteLine(
                $"Ten komputer ({Environment.MachineName}:{myPort}) nie występuje w nodes.txt – kończę.");
            Environment.Exit(1);
        }

        Console.WriteLine($"Mój indeks w nodes.txt = {myIndex}");
    }

    public void Run()
    {
        var listener = new TcpListener(IPAddress.Any, myPort);
        listener.Start();
        Console.WriteLine($"Listening on {Environment.MachineName}:{myPort}");

        var acceptThread = new Thread(() => AcceptLoop(listener))
        {
            IsBackground = true
        };
        acceptThread.Start();

        ConnectToOthers();
        WaitForFullMesh();

        Console.WriteLine($"Węzeł {myIndex}: pełna siatka ({nodeCount} węzłów).");

        if (myIndex == 0)
            MasterLoop();
        else
            WorkerLoop();

        listener.Stop();
    }

    private void AcceptLoop(TcpListener listener)
    {
        while (true)
        {
            try
            {
                var tcp = listener.AcceptTcpClient();
                lock (connLock)
                    connections.Add(tcp);

                var t = new Thread(() => ReceiveLoop(tcp))
                {
                    IsBackground = true
                };
                t.Start();
            }
            catch
            {
                break;
            }
        }
    }

    private void ConnectToOthers()
    {
        for (int i = 0; i < allNodes.Count; i++)
        {
            if (i == myIndex)
                continue;

            var (host, port) = allNodes[i];

            while (true)
            {
                try
                {
                    var c = new TcpClient();
                    c.Connect(host, port);

                    lock (connLock)
                        connections.Add(c);

                    lock (peers)
                        peers[i] = c;

                    var t = new Thread(() => ReceiveLoop(c))
                    {
                        IsBackground = true
                    };
                    t.Start();

                    break;
                }
                catch
                {
                    Thread.Sleep(500);
                }
            }
        }
    }

    private void WaitForFullMesh()
    {
        int expected = nodeCount - 1;

        while (true)
        {
            int total;
            lock (connLock)
                total = connections.Count;

            if (total >= expected)
                break;

            Thread.Sleep(200);
        }
    }

    private void ReceiveLoop(TcpClient client)
    {
        try
        {
            using var br = new BinaryReader(client.GetStream(), Encoding.UTF8, leaveOpen: true);

            while (true)
            {
                if (!NetMessage.TryRead(br, out var msg) || msg == null)
                    break;

                lock (queueLock)
                    messageQueue.Add(msg);
            }
        }
        catch
        {
            // rozłączenie
        }
    }

    private NetMessage WaitForMessage(Func<NetMessage, bool> predicate)
    {
        while (true)
        {
            lock (queueLock)
            {
                for (int i = 0; i < messageQueue.Count; i++)
                {
                    var msg = messageQueue[i];
                    if (predicate(msg))
                    {
                        messageQueue.RemoveAt(i);
                        return msg;
                    }
                }
            }

            Thread.Sleep(1);
        }
    }

    private void SendTo(int dest, MessageKind kind, string payload)
    {
        if (!peers.TryGetValue(dest, out var tcp))
            return;

        try
        {
            var ns = tcp.GetStream();
            using var bw = new BinaryWriter(ns, Encoding.UTF8, leaveOpen: true);
            NetMessage.Write(bw, new NetMessage
            {
                Src = myIndex,
                Dest = dest,
                Kind = kind,
                Payload = payload
            });
        }
        catch
        {
        }
    }

    private void Broadcast(MessageKind kind, string payload)
    {
        lock (peers)
        {
            foreach (var kv in peers)
            {
                int dest = kv.Key;
                if (dest == myIndex) continue;
                SendTo(dest, kind, payload);
            }
        }
    }

    //
    // ===========================================================
    //  MasterLoop — binarny protokół + zbieranie FRAMES
    // ===========================================================
    //

    private void MasterLoop()
    {
        Console.WriteLine("Jestem węzłem 0 (master). Wczytuję konfigurację.");

        var cfgLocal = ReadConfigFromConsole();
        cfgLocal.StabilizeDt();
        cfg = cfgLocal;

        int width = cfgLocal.Width;
        int height = cfgLocal.Height;
        int steps = cfgLocal.Steps;
        int n = nodeCount;
        int workers = n - 1;

        // 1) HELLO_ACK
        int helloCount = 0;
        while (helloCount < workers)
        {
            var msg = WaitForMessage(m => m.Kind == MessageKind.HelloAck);
            Console.WriteLine($"[MASTER] HELLO_ACK od {msg.Src}");
            helloCount++;
        }

        // 2) CONFIG
        string cfgPayload = cfgLocal.Serialize();
        for (int i = 1; i < n; i++)
            SendTo(i, MessageKind.Config, cfgPayload);

        // 3) Podział siatki
        int baseH = height / workers;
        int extra = height % workers;

        int startY = 0;
        for (int i = 1; i < n; i++)
        {
            int localH = baseH + ((i - 1) < extra ? 1 : 0);

            SendTo(i, MessageKind.FragmentInfo, $"{startY};{localH}");
            Console.WriteLine($"[MASTER] FRAGMENT_INFO do {i}: startY={startY}, localH={localH}");

            startY += localH;
        }

        // 4) START
        Broadcast(MessageKind.Start, "");
        Console.WriteLine("[MASTER] START wysłany.");

        var simulationTimer = Stopwatch.StartNew();

        // 5) Pętla kroków
        for (int step = 0; step < steps; step++)
        {
            Console.WriteLine($"[MASTER] Krok {step + 1}/{steps}");

            int done = 0;
            while (done < workers)
            {
                WaitForMessage(m => m.Kind == MessageKind.StepDone);
                done++;
            }

            Broadcast(MessageKind.Continue, "");
        }

        // 6) Zbieranie wyników (ostatni stan)
        Console.WriteLine("[MASTER] Zbieram wyniki od workerów...");

        double[,] fullGrid = new double[height, width];

        int received = 0;
        while (received < workers)
        {
            var msg = WaitForMessage(m => m.Kind == MessageKind.Result);

            var parts = msg.Payload.Split(';');
            int sy = int.Parse(parts[0]);
            int lh = int.Parse(parts[1]);
            string data = parts[2];

            Console.WriteLine($"[MASTER] RESULT od {msg.Src}: startY={sy}, localH={lh}");

            var rows = data.Split('|', StringSplitOptions.RemoveEmptyEntries);
            for (int y = 0; y < lh; y++)
            {
                var vals = rows[y].Split(',', StringSplitOptions.RemoveEmptyEntries);
                for (int x = 0; x < width; x++)
                    fullGrid[sy + y, x] = double.Parse(vals[x], CultureInfo.InvariantCulture);
            }

            received++;
        }

        SaveResultToFile(fullGrid, "result.txt");
        Console.WriteLine("[MASTER] Zapisano wynik do result.txt");

        /*
        if (TrySavePng(fullGrid, "result.png"))
            Console.WriteLine("[MASTER] Zapisano heatmapę do result.png");
        else
        {
            SavePpm(fullGrid, "result.ppm");
            Console.WriteLine("[MASTER] PNG niedostępny w tym środowisku. Zapisano heatmapę do result.ppm");
        }

        Console.WriteLine("[MASTER] Zbieram klatki animacji od workerów...");

        var workerFrames = new List<(int startY, int localH, List<double[,]> frames)>();

        int framesReceived = 0;
        while (framesReceived < workers)
        {
            var msg = WaitForMessage(m => m.Kind == MessageKind.Frames);

            var parts = msg.Payload.Split(';', 3);
            int sy = int.Parse(parts[0]);
            int lh = int.Parse(parts[1]);
            string framesBlob = parts[2];

            Console.WriteLine($"[MASTER] FRAMES od {msg.Src}: startY={sy}, localH={lh}");

            var perWorkerFrames = new List<double[,]>();

            var frameChunks = framesBlob.Split('#', StringSplitOptions.RemoveEmptyEntries);
            foreach (var chunk in frameChunks)
            {
                var frameGrid = new double[lh, width];

                var rows = chunk.Split('|', StringSplitOptions.RemoveEmptyEntries);
                for (int y = 0; y < lh; y++)
                {
                    var vals = rows[y].Split(',', StringSplitOptions.RemoveEmptyEntries);
                    for (int x = 0; x < width; x++)
                        frameGrid[y, x] = double.Parse(vals[x], CultureInfo.InvariantCulture);
                }

                perWorkerFrames.Add(frameGrid);
            }

            workerFrames.Add((sy, lh, perWorkerFrames));
            framesReceived++;
        }

        var globalFrames = new List<double[,]>();

        if (workerFrames.Count > 0)
        {
            int frameCount = workerFrames[0].frames.Count;

            for (int fi = 0; fi < frameCount; fi++)
            {
                var frame = new double[height, width];

                foreach (var wf in workerFrames)
                {
                    int sy = wf.startY;
                    int lh = wf.localH;
                    var frag = wf.frames[fi];

                    for (int y = 0; y < lh; y++)
                    {
                        for (int x = 0; x < width; x++)
                            frame[sy + y, x] = frag[y, x];
                    }
                }

                globalFrames.Add(frame);
            }
        }

        if (globalFrames.Count > 0)
        {
            if (TrySaveGif(globalFrames, "simulation.gif", scale: 12))
                Console.WriteLine("[MASTER] Zapisano animację do simulation.gif");
            else
            {
                SaveFramesAsPpmSequence(globalFrames, "simulation_frames");
                Console.WriteLine("[MASTER] GIF niedostępny w tym środowisku. Zapisano klatki do katalogu simulation_frames");
            }
        }
        else
        {
            Console.WriteLine("[MASTER] Brak klatek animacji – GIF nie został zapisany.");
        }
        */

        // 7) FINISH
        Broadcast(MessageKind.Finish, "");
        simulationTimer.Stop();
        Console.WriteLine($"[MASTER] Czas wykonania symulacji: {simulationTimer.Elapsed.TotalSeconds:F3} s");
        Console.WriteLine("[MASTER] Koniec.");
    }

    //
    // ===========================================================
    //  WorkerLoop — halo po każdym kroku + FRAMES
    // ===========================================================
    //

    private void WorkerLoop()
    {
        Console.WriteLine($"[WORKER {myIndex}] Uruchomiony. Czekam na CONFIG...");

        // 0) HELLO_ACK
        SendTo(0, MessageKind.HelloAck, "");

        // 1) CONFIG
        var msgCfg = WaitForMessage(m =>
            (m.Dest == myIndex || m.Dest == -1) && m.Kind == MessageKind.Config);

        cfg = SimulationConfig.Deserialize(msgCfg.Payload);

        // 2) FRAGMENT_INFO
        var msgFrag = WaitForMessage(m =>
            (m.Dest == myIndex || m.Dest == -1) && m.Kind == MessageKind.FragmentInfo);

        var p = msgFrag.Payload.Split(';');
        int startY = int.Parse(p[0]);
        int localH = int.Parse(p[1]);

        fragment = new HeatGridFragment(cfg.Width, cfg.Height, startY, localH);
        fragment.Initialize(cfg.AmbientTemp, cfg.SourceX, cfg.SourceY, cfg.SourceTemp);

        // var localFrames = new List<double[,]>();

        // 3) START
        WaitForMessage(m =>
            (m.Dest == myIndex || m.Dest == -1) && m.Kind == MessageKind.Start);

        int n = nodeCount;

        // 4) Pętla kroków — po każdym kroku wymiana brzegów
        for (int step = 0; step < cfg.Steps; step++)
        {
            fragment.ComputeInterior(cfg);

            double[]? haloTop = null;
            double[]? haloBottom = null;

            // wysyłanie HALO
            if (myIndex > 1)
                SendTo(myIndex - 1, MessageKind.HaloBottom, SerializeRow(fragment.GetRow(0)));

            if (myIndex < n - 1)
                SendTo(myIndex + 1, MessageKind.HaloTop, SerializeRow(fragment.GetRow(fragment.LocalHeight - 1)));

            // odbiór HALO
            if (myIndex > 1)
            {
                var msg = WaitForMessage(m =>
                    (m.Dest == myIndex || m.Dest == -1) && m.Kind == MessageKind.HaloTop);
                haloTop = ParseRow(msg.Payload);
            }

            if (myIndex < n - 1)
            {
                var msg = WaitForMessage(m =>
                    (m.Dest == myIndex || m.Dest == -1) && m.Kind == MessageKind.HaloBottom);
                haloBottom = ParseRow(msg.Payload);
            }

            fragment.ComputeBorders(cfg, haloTop, haloBottom);

            // localFrames.Add(fragment.GetFullCopy());

            // zakończenie kroku
            SendTo(0, MessageKind.StepDone, "");

            // czekaj na CONTINUE
            WaitForMessage(m =>
                (m.Dest == myIndex || m.Dest == -1) && m.Kind == MessageKind.Continue);
        }

        // 5) RESULT
        SendTo(0, MessageKind.Result, fragment.SerializeFragment());

        /*
        var sb = new StringBuilder();
        sb.Append(startY).Append(";").Append(localH).Append(";");

        foreach (var frame in localFrames)
        {
            for (int y = 0; y < localH; y++)
            {
                for (int x = 0; x < cfg.Width; x++)
                    sb.Append(frame[y, x].ToString(CultureInfo.InvariantCulture)).Append(",");
                sb.Append("|");
            }
            sb.Append("#");
        }

        SendTo(0, MessageKind.Frames, sb.ToString());
        */

        // 6) FINISH
        WaitForMessage(m =>
            (m.Dest == myIndex || m.Dest == -1) && m.Kind == MessageKind.Finish);

        Environment.Exit(0);
    }

    //
    // ===========================================================
    //  Utils
    // ===========================================================
    //

    private static string SerializeRow(double[] row)
    {
        var sb = new StringBuilder();

        for (int i = 0; i < row.Length; i++)
        {
            if (i > 0) sb.Append(",");
            sb.Append(row[i].ToString(CultureInfo.InvariantCulture));
        }

        return sb.ToString();
    }

    private static double[] ParseRow(string payload)
    {
        var parts = payload.Split(',', StringSplitOptions.RemoveEmptyEntries);
        var row = new double[parts.Length];

        for (int i = 0; i < parts.Length; i++)
            row[i] = double.Parse(parts[i], CultureInfo.InvariantCulture);

        return row;
    }

    private static void SaveResultToFile(double[,] grid, string path)
    {
        int h = grid.GetLength(0);
        int w = grid.GetLength(1);

        using var sw = new StreamWriter(path);

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                sw.Write(grid[y, x].ToString("0.000", CultureInfo.InvariantCulture));
                if (x < w - 1)
                    sw.Write(" ");
            }
            sw.WriteLine();
        }
    }

    private static bool TrySavePng(double[,] grid, string path)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            SavePngWindows(grid, path);
            return true;
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void SavePngWindows(double[,] grid, string path)
    {
        int h = grid.GetLength(0);
        int w = grid.GetLength(1);

        using var bmp = new Bitmap(w, h);

        double min = double.MaxValue, max = double.MinValue;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            double v = grid[y, x];
            if (v < min) min = v;
            if (v > max) max = v;
        }

        double range = max - min;
        if (range < 1e-12) range = 1.0;

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double t = (grid[y, x] - min) / range;
                int r = (int)(255 * t);
                int g = 0;
                int b = (int)(255 * (1 - t));

                bmp.SetPixel(x, y, Color.FromArgb(r, g, b));
            }
        }

        bmp.Save(path, ImageFormat.Png);
    }

    [SupportedOSPlatform("windows")]
    private static Bitmap GridToBitmapWindows(double[,] grid, int scale)
    {
        int h = grid.GetLength(0);
        int w = grid.GetLength(1);

        var bmp = new Bitmap(w * scale, h * scale);

        double min = double.MaxValue, max = double.MinValue;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            double v = grid[y, x];
            if (v < min) min = v;
            if (v > max) max = v;
        }

        double range = max - min;
        if (range < 1e-12) range = 1.0;

        using (Graphics g = Graphics.FromImage(bmp))
        {
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;

            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    double t = (grid[y, x] - min) / range;
                    int r = (int)(255 * t);
                    int b = (int)(255 * (1 - t));
                    Color c = Color.FromArgb(r, 0, b);

                    g.FillRectangle(new SolidBrush(c), x * scale, y * scale, scale, scale);
                }
            }
        }

        return bmp;
    }
    
    private static bool TrySaveGif(List<double[,]> frames, string path, int scale = 10, int delayMs = 80)
    {
        if (!OperatingSystem.IsWindows())
            return false;

        try
        {
            SaveGifWindows(frames, path, scale, delayMs);
            return true;
        }
        catch
        {
            return false;
        }
    }

    [SupportedOSPlatform("windows")]
    private static void SaveGifWindows(List<double[,]> frames, string path, int scale = 10, int delayMs = 80)
    {
        if (frames.Count == 0) return;

        var codec = GetGifCodecWindows();
        using var first = GridToBitmapWindows(frames[0], scale);

        using var ep = new EncoderParameters(1);
        var enc = System.Drawing.Imaging.Encoder.SaveFlag;

        ep.Param[0] = new EncoderParameter(enc, (long)EncoderValue.MultiFrame);
        first.Save(path, codec, ep);

        ep.Param[0] = new EncoderParameter(enc, (long)EncoderValue.FrameDimensionTime);

        for (int i = 1; i < frames.Count; i++)
        {
            using var bmp = GridToBitmapWindows(frames[i], scale);
            first.SaveAdd(bmp, ep);
        }

        ep.Param[0] = new EncoderParameter(enc, (long)EncoderValue.Flush);
        first.SaveAdd(ep);
    }

    [SupportedOSPlatform("windows")]
    private static ImageCodecInfo GetGifCodecWindows()
    {
        foreach (var c in ImageCodecInfo.GetImageEncoders())
            if (c.FormatID == ImageFormat.Gif.Guid)
                return c;

        throw new Exception("GIF codec not found");
    }

    private static void SavePpm(double[,] grid, string path)
    {
        int h = grid.GetLength(0);
        int w = grid.GetLength(1);

        double min = double.MaxValue, max = double.MinValue;
        for (int y = 0; y < h; y++)
        for (int x = 0; x < w; x++)
        {
            double v = grid[y, x];
            if (v < min) min = v;
            if (v > max) max = v;
        }

        double range = max - min;
        if (range < 1e-12) range = 1.0;

        using var sw = new StreamWriter(path);
        sw.WriteLine("P3");
        sw.WriteLine($"{w} {h}");
        sw.WriteLine("255");

        for (int y = 0; y < h; y++)
        {
            for (int x = 0; x < w; x++)
            {
                double t = (grid[y, x] - min) / range;
                int r = (int)(255 * t);
                int g = 0;
                int b = (int)(255 * (1 - t));
                sw.Write($"{r} {g} {b}");
                if (x < w - 1) sw.Write(" ");
            }
            sw.WriteLine();
        }
    }

    private static void SaveFramesAsPpmSequence(List<double[,]> frames, string folderPath)
    {
        if (frames.Count == 0) return;

        if (!Directory.Exists(folderPath))
            Directory.CreateDirectory(folderPath);

        for (int i = 0; i < frames.Count; i++)
        {
            string filePath = Path.Combine(folderPath, $"frame_{i:D4}.ppm");
            SavePpm(frames[i], filePath);
        }
    }

    private SimulationConfig ReadConfigFromConsole()
    {
        int width = ReadInt("Szerokość (kolumny)", 1000);
        int height = ReadInt("Wysokość (wiersze)", 1000);

        int srcX = ReadInt("Pozycja źródła X (0..width-1)", width / 2);
        int srcY = ReadInt("Pozycja źródła Y (0..height-1)", height / 2);

        double sourceTemp = ReadDouble("Temperatura źródła (°C)", 50.0);
        double ambientTemp = ReadDouble("Temperatura otoczenia (°C)", 10.0);

        double alpha = ReadDouble("Współczynnik dyfuzji α", 0.24);
        double dx = ReadDouble("Δx", 1.0);
        double dy = ReadDouble("Δy", 1.0);
        double dt = ReadDouble("Δt", 0.1);

        int steps = ReadInt("Liczba kroków czasowych", 500);

        srcX = Math.Clamp(srcX, 0, width - 1);
        srcY = Math.Clamp(srcY, 0, height - 1);

        var cfg = new SimulationConfig
        {
            Width = width,
            Height = height,
            Steps = steps,
            Alpha = alpha,
            Dx = dx,
            Dy = dy,
            Dt = dt,
            SourceX = srcX,
            SourceY = srcY,
            SourceTemp = sourceTemp,
            AmbientTemp = ambientTemp
        };

        cfg.StabilizeDt();
        return cfg;
    }

    private int ReadInt(string prompt, int def)
    {
        Console.Write($"{prompt} [{def}]: ");
        var line = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(line))
            return def;

        return int.TryParse(line, out var v) ? v : def;
    }

    private double ReadDouble(string prompt, double def)
    {
        Console.Write($"{prompt} [{def}]: ");
        var line = Console.ReadLine();
        if (string.IsNullOrWhiteSpace(line))
            return def;

        return double.TryParse(line, NumberStyles.Float, CultureInfo.InvariantCulture, out var v)
            ? v
            : def;
    }
}

// ===============================================================
//  KONIEC PLIKU Program.cs
// ===============================================================

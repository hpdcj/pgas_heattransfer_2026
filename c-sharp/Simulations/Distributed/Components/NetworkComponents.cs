using System;
using System.Collections.Generic;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Threading;

namespace UnifiedHeatSimulation.Simulations.Distributed;

public enum MessageKind : byte
{
    HelloAck     = 1,  
    Config       = 2,  
    FragmentInfo = 3,   
    Start        = 4,   
    StepDone     = 5,   
    Continue     = 6,   
    Result       = 7,   
    Finish       = 8,  
    HaloTop      = 9,   // górna krawędź halo (w osi Y)
    HaloBottom   = 10,  // dolna krawędź halo (w osi Y)
    HaloLeft     = 11,  // krawędź halo w osi X (w lewo)
    HaloRight    = 12,  // krawędź halo w osi X (w prawo)
    HaloFront    = 13,  // krawędź halo w osi Z (przód)
    HaloBack     = 14,  // krawędź halo w osi Z (tył)
}

public record NetMessage(int Src, int Dest, MessageKind Kind, byte[] Payload);

//zarządza trwałymi połączeniami TCP między węzłami klastra.
public class NetworkManager : IDisposable
{
    private const int SocketBufferSize = 16 * 1024 * 1024; // 16 MB bufor TCP dla dużych siatek 3D

    private readonly List<(string Host, int Port)> _nodes;
    private readonly int _myIndex;
    private TcpListener? _listener;

    //trwałe połączenia wychodzące (do każdego węzła)
    private readonly Dictionary<int, BinaryWriter> _writers = new();
    private readonly object _writersLock = new();

    //skrzynka odbiorcza z powiadamianiem
    private readonly List<NetMessage> _inbox = new();
    private readonly object _inboxLock = new();

    public NetworkManager(List<(string Host, int Port)> nodes, int myIndex)
    {
        _nodes = nodes;
        _myIndex = myIndex;
    }

    private static void ConfigureSocket(TcpClient client)
    {
        client.SendBufferSize = SocketBufferSize;
        client.ReceiveBufferSize = SocketBufferSize;
        client.NoDelay = true;
    }

    public void StartListening()
    {
        int myPort = _nodes[_myIndex].Port;
        _listener = new TcpListener(IPAddress.Any, myPort);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start();
        Console.WriteLine($"[NET] Nasłuchuję na porcie {myPort}...");

        var t = new Thread(() =>
        {
            while (true)
            {
                try
                {
                    var client = _listener.AcceptTcpClient();
                    ConfigureSocket(client);
                    var ct = new Thread(() => ReadLoopWithRegistration(client));
                    ct.IsBackground = true;
                    ct.Start();
                }
                catch { break; }
            }
        });
        t.IsBackground = true;
        t.Start();
    }

    // Nawiązuje trwałe połączenie wychodzące do węzła o danym indeksie.
    // Po połączeniu od razu wysyła swój indeks, żeby druga strona zarejestrowała BinaryWriter.
    public void Connect(int destIndex)
    {
        var (host, port) = _nodes[destIndex];
        for (int attempt = 0; attempt < 200; attempt++)
        {
            try
            {
                var client = new TcpClient();
                ConfigureSocket(client);
                client.Connect(host, port);
                var bw = new BinaryWriter(client.GetStream(), System.Text.Encoding.UTF8, leaveOpen: true);
                lock (_writersLock)
                {
                    _writers[destIndex] = bw;
                    Monitor.PulseAll(_writersLock);
                }
                Console.WriteLine($"[NET] Połączono z węzłem {destIndex} ({host}:{port})");

                //pierwsza wiadomość to rejestracja – w nim informujemy odbiorcę, kto się połączył
                //format: myIndex (int32), destIndex (int32), kind=HelloAck (byte), len=0 (int32)
                lock (bw)
                {
                    bw.Write(_myIndex);
                    bw.Write(destIndex);
                    bw.Write((byte)MessageKind.HelloAck);
                    bw.Write(0);
                    bw.Flush();
                }

                // Uruchamia pętlę odczytu odpowiedzi przychodzących przez to samo gniazdo
                var rt = new Thread(() => ReadLoop(client));
                rt.IsBackground = true;
                rt.Start();
                return;
            }
            catch
            {
                Thread.Sleep(500);
            }
        }
        Console.WriteLine($"[NET WARN] Nie udało się połączyć z węzłem {destIndex} ({host}:{port})");
    }


    // Wysyła komunikat do wskazanego węzła przez istniejące trwałe połączenie
    public void SendTo(int destIndex, MessageKind kind, byte[] payload)
    {
        BinaryWriter bw;
        lock (_writersLock)
        {
            int waited = 0;
            while (!_writers.TryGetValue(destIndex, out bw!))
            {
                if (waited >= 30000)
                    throw new InvalidOperationException($"Brak połączenia z węzłem {destIndex}.");
                Monitor.Wait(_writersLock, 50);
                waited += 50;
            }
        }
        lock (bw)
        {
            bw.Write(_myIndex);           // int32 – nadawca
            bw.Write(destIndex);          // int32 – odbiorca
            bw.Write((byte)kind);         // byte – typ komunikatu
            bw.Write(payload.Length);     // int32 – długość danych
            bw.Write(payload);            // byte[] – dane
            bw.Flush();
        }
    }

    //Blokuje wątek do momentu pojawienia się w skrzynce wiadomości spełniającej predykat
    public NetMessage WaitForMessage(Func<NetMessage, bool> predicate)
    {
        lock (_inboxLock)
        {
            while (true)
            {
                var msg = _inbox.Find(m => predicate(m));
                if (msg != null) { _inbox.Remove(msg); return msg; }
                Monitor.Wait(_inboxLock, 50);
            }
        }
    }

    public static byte[] EncodeEmpty() => Array.Empty<byte>(); //koduje pusty payload (dla komunikatów kontrolnych bez danych)
    public static byte[] EncodeString(string s) => System.Text.Encoding.UTF8.GetBytes(s); //koduje ciąg znaków jako UTF-8
    public static string DecodeString(byte[] b) => System.Text.Encoding.UTF8.GetString(b); //dekoduje ciąg znaków z UTF-8

    //koduje tablicę double[] binarnie (8 bajtów na element)
    public static byte[] EncodeDoubles1D(double[] arr)
    {
        var buf = new byte[4 + arr.Length * 8];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), arr.Length);
        Buffer.BlockCopy(arr, 0, buf, 4, arr.Length * 8);
        return buf;
    }

    // dekoduje tablicę double[] z binarnego ładunku
    public static double[] DecodeDoubles1D(byte[] buf)
    {
        int len = BitConverter.ToInt32(buf, 0);
        var arr = new double[len];
        Buffer.BlockCopy(buf, 4, arr, 0, len * 8);
        return arr;
    }

    //Koduje tablicę double[,] binarnie
    public static byte[] EncodeDoubles2D(double[,] arr)
    {
        int w = arr.GetLength(0), d = arr.GetLength(1);
        var buf = new byte[8 + w * d * 8];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), w);
        BitConverter.TryWriteBytes(buf.AsSpan(4, 4), d);
        Buffer.BlockCopy(arr, 0, buf, 8, w * d * 8);
        return buf;
    }

    // dekoduje tablice double[,] z binarnego ładunku
    public static double[,] DecodeDoubles2D(byte[] buf)
    {
        int w = BitConverter.ToInt32(buf, 0);
        int d = BitConverter.ToInt32(buf, 4);
        var arr = new double[w, d];
        Buffer.BlockCopy(buf, 8, arr, 0, w * d * 8);
        return arr;
    }

    public static byte[] EncodeDoubles3D(double[,,] arr)
    {
        int w = arr.GetLength(0), h = arr.GetLength(1), d = arr.GetLength(2);
        var buf = new byte[12 + w * h * d * 8];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), w);
        BitConverter.TryWriteBytes(buf.AsSpan(4, 4), h);
        BitConverter.TryWriteBytes(buf.AsSpan(8, 4), d);
        Buffer.BlockCopy(arr, 0, buf, 12, w * h * d * 8);
        return buf;
    }

    public static double[,,] DecodeDoubles3D(byte[] buf)
    {
        int w = BitConverter.ToInt32(buf, 0);
        int h = BitConverter.ToInt32(buf, 4);
        int d = BitConverter.ToInt32(buf, 8);
        var arr = new double[w, h, d];
        Buffer.BlockCopy(buf, 12, arr, 0, w * h * d * 8);
        return arr;
    }

    // Bezpośrednie kopiowanie zdekodowanego fragmentu 2D [w, localH] do globalGrid [Height, Width] bez alokacji pośredniej tablicy fGrid
    public static void CopyDecoded2DInto(byte[] buf, double[,] globalGrid, int startY)
    {
        int fWidth = BitConverter.ToInt32(buf, 0);
        int fLocalH = BitConverter.ToInt32(buf, 4);
        int off = 8;
        for (int x = 0; x < fWidth; x++)
        for (int y = 0; y < fLocalH; y++)
        {
            globalGrid[startY + y, x] = BitConverter.ToDouble(buf, off);
            off += 8;
        }
    }

    // Bezpośrednie kopiowanie zdekodowanego fragmentu 3D [fWidth, fLocalH, fDepth] do globalGrid [Width, Height, Depth] bez alokacji fGrid
    public static void CopyDecoded3DInto(byte[] buf, double[,,] globalGrid, int x0, int y0, int z0)
    {
        int fWidth = BitConverter.ToInt32(buf, 0);
        int fLocalH = BitConverter.ToInt32(buf, 4);
        int fDepth = BitConverter.ToInt32(buf, 8);
        int off = 12;
        for (int x = 0; x < fWidth; x++)
        for (int y = 0; y < fLocalH; y++)
        for (int z = 0; z < fDepth; z++)
        {
            globalGrid[x0 + x, y0 + y, z0 + z] = BitConverter.ToDouble(buf, off);
            off += 8;
        }
    }

    //zamyka wszystkie połączenia wychodzące
    public void Dispose()
    {
        _listener?.Stop();
        lock (_writersLock)
            foreach (var bw in _writers.Values)
                try { bw.Close(); } catch { }
    }

    // pętla odczytu dla połączeń przychodzących – przy pierwszej wiadomości HelloAck rejestruje BinaryWriter
    private void ReadLoopWithRegistration(TcpClient client)
    {
        try
        {
            var stream = client.GetStream();
            using var br = new BinaryReader(stream);
            bool registered = false;
            while (true)
            {
                int src  = br.ReadInt32();
                int dest = br.ReadInt32();
                var kind = (MessageKind)br.ReadByte();
                int len  = br.ReadInt32();
                
                byte[] data = new byte[len];
                if (len > 0)
                    stream.ReadExactly(data, 0, len);

                // Przy pierwszej wiadomości rejestrujemy kanał odpowiedzi do nadawcy
                if (!registered)
                {
                    if (src != _myIndex)
                    {
                        var bw = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
                        lock (_writersLock)
                        {
                            _writers[src] = bw;
                            Monitor.PulseAll(_writersLock);
                        }
                        Console.WriteLine($"[NET] Zarejestrowano kanał powrotny do węzła {src}");
                    }
                    registered = true;
                }

                var msg = new NetMessage(src, dest, kind, data);
                lock (_inboxLock) { _inbox.Add(msg); Monitor.PulseAll(_inboxLock); }
            }
        }
        catch { /* połączenie zamknięte */ }
    }

    // pętla odczytu – nasłuchuje na pojedynczym trwałym połączeniu
    private void ReadLoop(TcpClient client)
    {
        try
        {
            var stream = client.GetStream();
            using var br = new BinaryReader(stream);
            while (true)
            {
                int src = br.ReadInt32();
                int dest = br.ReadInt32();
                var kind = (MessageKind)br.ReadByte();
                int len = br.ReadInt32();
                
                byte[] data = new byte[len];
                if (len > 0)
                    stream.ReadExactly(data, 0, len);
                
                var msg = new NetMessage(src, dest, kind, data);
                lock (_inboxLock) { _inbox.Add(msg); Monitor.PulseAll(_inboxLock); }
            }
        }
        catch { /* połączenie zamknięte */ }
    }
}

//warstwa pośrednia wywołująca metody NetworkManager
public static class SliceSerializer
{
    public static byte[] Encode1D(double[] s) => NetworkManager.EncodeDoubles1D(s);
    public static double[] Decode1D(byte[] b) => NetworkManager.DecodeDoubles1D(b);
    public static byte[] Encode2D(double[,] s) => NetworkManager.EncodeDoubles2D(s);
    public static double[,] Decode2D(byte[] b) => NetworkManager.DecodeDoubles2D(b);
    public static byte[] Encode3D(double[,,] s) => NetworkManager.EncodeDoubles3D(s);
    public static double[,,] Decode3D(byte[] b) => NetworkManager.DecodeDoubles3D(b);
}

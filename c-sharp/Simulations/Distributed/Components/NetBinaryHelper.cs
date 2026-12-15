using System.Collections.Generic;
using System.IO;
using UnifiedHeatSimulation.Core;

namespace UnifiedHeatSimulation.Simulations.Distributed.Components;

// Klasa pomocnicza do czysto binarnej serializacji metadanych wymiarów (zamiast używania stringów).
// Wykorzystuje BinaryWriter, aby minimalizować rozmiar wiadomości przesyłanych przez sieć.
public static class NetBinaryHelper
{
    // Koduje parametry wycinka dla podziału 1D (plastry) do postaci binarnej
    public static byte[] EncodeFragmentInfo1D(int startY, int localH)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(startY);
        bw.Write(localH);
        return ms.ToArray();
    }

    // Odkodowuje parametry wycinka dla podziału 1D z postaci binarnej
    public static (int startY, int localH) DecodeFragmentInfo1D(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var br = new BinaryReader(ms);
        return (br.ReadInt32(), br.ReadInt32());
    }

    // Koduje współrzędne, wymiary i sąsiadów dla podziału krzyżowego 3D do postaci binarnej
    public static byte[] EncodeFragmentInfo3D(int x0, int y0, int z0, int fw, int fh, int fd, int nXm, int nXp, int nYm, int nYp, int nZm, int nZp)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(x0); bw.Write(y0); bw.Write(z0);
        bw.Write(fw); bw.Write(fh); bw.Write(fd);
        bw.Write(nXm); bw.Write(nXp);
        bw.Write(nYm); bw.Write(nYp);
        bw.Write(nZm); bw.Write(nZp);
        return ms.ToArray();
    }

    // Odkodowuje współrzędne, wymiary i sąsiadów dla podziału krzyżowego 3D z postaci binarnej
    public static (int ox, int oy, int oz, int fw, int fh, int fd, int nXm, int nXp, int nYm, int nYp, int nZm, int nZp) DecodeFragmentInfo3D(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var br = new BinaryReader(ms);
        return (br.ReadInt32(), br.ReadInt32(), br.ReadInt32(),
                br.ReadInt32(), br.ReadInt32(), br.ReadInt32(),
                br.ReadInt32(), br.ReadInt32(),
                br.ReadInt32(), br.ReadInt32(),
                br.ReadInt32(), br.ReadInt32());
    }

    // Koduje pełną konfigurację symulacji 2D do postaci binarnej
    public static byte[] EncodeConfig2D(SimulationConfig cfg)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(cfg.Width);
        bw.Write(cfg.Height);
        bw.Write(cfg.Steps);
        bw.Write(cfg.Alpha);
        bw.Write(cfg.Dx);
        bw.Write(cfg.Dy);
        bw.Write(cfg.Dt);
        bw.Write(cfg.AmbientTemp);
        bw.Write(cfg.Sources2D.Count);
        foreach (var s in cfg.Sources2D)
        {
            bw.Write(s.X);
            bw.Write(s.Y);
            bw.Write(s.Temp);
        }
        return ms.ToArray();
    }

    // Odkodowuje konfigurację symulacji 2D z postaci binarnej
    public static SimulationConfig DecodeConfig2D(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var br = new BinaryReader(ms);
        var cfg = new SimulationConfig
        {
            Width  = br.ReadInt32(),
            Height = br.ReadInt32(),
            Steps  = br.ReadInt32(),
            Alpha  = br.ReadDouble(),
            Dx     = br.ReadDouble(),
            Dy     = br.ReadDouble(),
            Dt     = br.ReadDouble(),
            AmbientTemp = br.ReadDouble()
        };
        int nSrc = br.ReadInt32();
        for (int i = 0; i < nSrc; i++)
            cfg.Sources2D.Add(new Source2D(br.ReadInt32(), br.ReadInt32(), br.ReadDouble()));
        return cfg;
    }

    // Koduje pełną konfigurację symulacji 3D do postaci binarnej
    public static byte[] EncodeConfig3D(SimulationConfig cfg)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(cfg.Width);
        bw.Write(cfg.Height);
        bw.Write(cfg.Depth);
        bw.Write(cfg.Steps);
        bw.Write(cfg.Alpha);
        bw.Write(cfg.Dx);
        bw.Write(cfg.Dy);
        bw.Write(cfg.Dz);
        bw.Write(cfg.Dt);
        bw.Write(cfg.AmbientTemp);
        bw.Write((int)cfg.PartitionAxis);
        bw.Write(cfg.Sources3D.Count);
        foreach (var s in cfg.Sources3D)
        {
            bw.Write(s.X);
            bw.Write(s.Y);
            bw.Write(s.Z);
            bw.Write(s.Radius);
            bw.Write(s.Temp);
        }
        return ms.ToArray();
    }

    // Odkodowuje konfigurację symulacji 3D z postaci binarnej
    public static SimulationConfig DecodeConfig3D(byte[] payload)
    {
        using var ms = new MemoryStream(payload);
        using var br = new BinaryReader(ms);
        var cfg = new SimulationConfig
        {
            Width  = br.ReadInt32(),
            Height = br.ReadInt32(),
            Depth  = br.ReadInt32(),
            Steps  = br.ReadInt32(),
            Alpha  = br.ReadDouble(),
            Dx     = br.ReadDouble(),
            Dy     = br.ReadDouble(),
            Dz     = br.ReadDouble(),
            Dt     = br.ReadDouble(),
            AmbientTemp   = br.ReadDouble(),
            PartitionAxis = (PartitionAxis)br.ReadInt32()
        };
        int nSrc = br.ReadInt32();
        for (int i = 0; i < nSrc; i++)
            cfg.Sources3D.Add(new Source3D(
                br.ReadInt32(), br.ReadInt32(), br.ReadInt32(),
                br.ReadInt32(), br.ReadDouble()));
        return cfg;
    }
}

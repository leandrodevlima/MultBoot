using System;

namespace GravadorSD.Core
{
    public enum FsKind { Fat12, Fat16, Fat32, ExFat }

    /// <summary>
    /// Parâmetros de formatação calculados conforme SD Specifications Part 2 (File System
    /// Specification Ver. 3.00), Apêndice C: C.1 (SDSC, FAT12/16), C.2 (SDHC, FAT32) e
    /// C.5 (SDXC, exFAT). Todos os valores em setores de 512 bytes.
    /// </summary>
    public sealed class SdLayout
    {
        public const int SectorSize = 512;

        public FsKind Kind { get; private set; }
        public long TotalSectors { get; private set; }          // TS: setores totais do cartão
        public uint SectorsPerCluster { get; private set; }     // SC
        public uint BoundaryUnit { get; private set; }          // BU
        public uint PartitionStart { get; private set; }        // NOM (setores antes da partição)
        public uint PartitionSectors { get; private set; }      // TS - NOM
        public uint ReservedSectors { get; private set; }       // RSC (FAT)
        public uint FatSectors { get; private set; }            // SF (FAT) / FatLength (exFAT)
        public uint NumberOfFats { get; private set; }
        public uint RootDirSectors { get; private set; }        // FAT12/16: 32 (512 entradas)
        public uint ClusterCount { get; private set; }
        public uint FatOffset { get; private set; }             // exFAT, relativo à partição
        public uint ClusterHeapOffset { get; private set; }     // exFAT, relativo à partição
        public ushort Heads { get; private set; }
        public ushort SectorsPerTrack { get; private set; }
        public byte PartitionType { get; private set; }

        /// <summary>Setor absoluto onde começa a área de dados (cluster 2).</summary>
        public long DataStartLba
        {
            get
            {
                if (Kind == FsKind.ExFat) return (long)PartitionStart + ClusterHeapOffset;
                return (long)PartitionStart + ReservedSectors + (long)NumberOfFats * FatSectors + RootDirSectors;
            }
        }

        public string Description
        {
            get
            {
                string fs = Kind == FsKind.Fat12 ? "FAT12" : Kind == FsKind.Fat16 ? "FAT16" : Kind == FsKind.Fat32 ? "FAT32" : "exFAT";
                string cls = Kind == FsKind.ExFat ? "SDXC" : Kind == FsKind.Fat32 ? "SDHC" : "SD";
                return string.Format("{0} / {1}, cluster {2} KB", cls, fs, SectorsPerCluster * SectorSize / 1024);
            }
        }

        // Limites (em setores de 512 bytes)
        private const long Mb = 2048;                     // setores por MB
        public const long MinSectors = 2 * Mb;            // 2 MB
        public const long SdscMaxSectors = 2048 * Mb;     // 2048 MB
        public const long SdhcMinSectors = 4277248;       // 2088,5 MB (Tabela 1-1)
        public const long SdxcMinSectors = 32896 * Mb;    // 32896 MB (Tabela 1-1)
        public const long MaxSectors = 0xFFFFFFFFL;       // limite do campo de 32 bits da MBR

        public static SdLayout Compute(long totalSectors)
        {
            if (totalSectors < MinSectors)
                throw new NotSupportedException("Capacidade muito pequena para formatação SD.");
            if (totalSectors > MaxSectors)
                throw new NotSupportedException("Capacidade acima de 2 TB não suportada.");

            if (totalSectors <= SdscMaxSectors) return ComputeFat1216(totalSectors);
            if (totalSectors < SdxcMinSectors)
            {
                // Faixa 2048–2088,5 MB não é definida pela especificação: só FAT32 com cluster
                // de 32 KB resultaria em menos de 65525 clusters. Usa-se então cluster de 16 KB.
                return ComputeFat32(totalSectors, totalSectors < SdhcMinSectors ? 32u : 64u);
            }
            return ComputeExFat(totalSectors);
        }

        // ---------- C.1: FAT12/FAT16 (Standard Capacity) ----------
        private static SdLayout ComputeFat1216(long ts)
        {
            uint sc, bu;
            if (ts <= 8 * Mb) { sc = 16; bu = 16; }          // Tabela A-3
            else if (ts <= 64 * Mb) { sc = 32; bu = 32; }
            else if (ts <= 256 * Mb) { sc = 32; bu = 64; }
            else if (ts <= 1024 * Mb) { sc = 32; bu = 128; }
            else { sc = 64; bu = 128; }

            const long rsc = 1, rde = 512, ss = SectorSize;
            long rootSectors = (32 * rde + ss - 1) / ss;      // 32
            int bits = (ts / sc) < 4085 ? 12 : 16;

            for (int attempt = 0; attempt < 4; attempt++)
            {
                long sf = CeilDiv(ts * bits, (long)sc * ss * 8);   // passo 1
                long nom = 0, max = 0, ssa = 0;
                bool done = false;
                for (int guard = 0; guard < 1000 && !done; guard++)
                {
                    ssa = rootSectors + rsc + 2 * sf;               // passo 2
                    long n = CeilDiv(ssa, bu);
                    nom = n * bu - ssa;                              // passo 3
                    if (nom != bu) nom += bu;                        // passo 4
                    for (int g2 = 0; g2 < 1000; g2++)
                    {
                        max = (ts - nom - ssa) / sc + 1;            // passo 5
                        long sf2 = CeilDiv((2 + (max - 1)) * bits, ss * 8); // passo 6
                        if (sf2 > sf) { nom += bu; continue; }     // passo 7
                        if (sf2 != sf) { sf = sf2; break; }        // passo 8
                        done = true; break;                          // passo 9
                    }
                }
                if (!done) throw new InvalidOperationException("Cálculo FAT12/16 não convergiu.");

                long clusters = max - 1;
                int needBits = clusters < 4085 ? 12 : 16;
                if (needBits != bits) { bits = needBits; continue; }
                if (clusters > 65524) throw new NotSupportedException("Clusters demais para FAT16.");

                var l = new SdLayout();
                l.Kind = bits == 12 ? FsKind.Fat12 : FsKind.Fat16;
                l.TotalSectors = ts;
                l.SectorsPerCluster = sc;
                l.BoundaryUnit = bu;
                l.PartitionStart = (uint)nom;
                l.PartitionSectors = (uint)(ts - nom);
                l.ReservedSectors = (uint)rsc;
                l.FatSectors = (uint)sf;
                l.NumberOfFats = 2;
                l.RootDirSectors = (uint)rootSectors;
                l.ClusterCount = (uint)clusters;
                SetChsSdsc(l, ts);
                // Tipo de partição (System ID) conforme a especificação
                if (l.PartitionSectors < 32680) l.PartitionType = 0x01;
                else if (l.PartitionSectors < 65536) l.PartitionType = 0x04;
                else l.PartitionType = 0x06;
                return l;
            }
            throw new InvalidOperationException("Cálculo FAT12/16 não convergiu.");
        }

        private static void SetChsSdsc(SdLayout l, long ts)
        {
            // Tabela A-1 (cabeças / setores por trilha)
            long mb = ts / Mb;
            if (ts <= 2 * Mb) { l.Heads = 2; l.SectorsPerTrack = 16; }
            else if (ts <= 16 * Mb) { l.Heads = 2; l.SectorsPerTrack = 32; }
            else if (ts <= 32 * Mb) { l.Heads = 4; l.SectorsPerTrack = 32; }
            else if (ts <= 128 * Mb) { l.Heads = 8; l.SectorsPerTrack = 32; }
            else if (ts <= 256 * Mb) { l.Heads = 16; l.SectorsPerTrack = 32; }
            else if (ts <= 504 * Mb) { l.Heads = 16; l.SectorsPerTrack = 63; }
            else if (ts <= 1008 * Mb) { l.Heads = 32; l.SectorsPerTrack = 63; }
            else if (ts <= 2016 * Mb) { l.Heads = 64; l.SectorsPerTrack = 63; }
            else { l.Heads = 128; l.SectorsPerTrack = 63; }
        }

        // ---------- C.2: FAT32 (High Capacity) ----------
        private static SdLayout ComputeFat32(long ts, uint sc)
        {
            const long ss = SectorSize;
            const long bu = 8192;
            long nom = bu;
            long sf = CeilDiv(ts * 32, sc * ss * 8);
            long rsc = 0, ssa = 0, max = 0;
            bool done = false;
            for (int guard = 0; guard < 10000 && !done; guard++)
            {
                long n = CeilDiv(2 * sf, bu);
                rsc = n * bu - 2 * sf;                       // RSC = BU*n - 2*SF
                if (rsc < 9) rsc += bu;
                ssa = rsc + 2 * sf;
                for (int g2 = 0; g2 < 1000; g2++)
                {
                    max = (ts - nom - ssa) / sc + 1;         // passo 10
                    long sf2 = CeilDiv((2 + (max - 1)) * 32, ss * 8); // passo 11
                    if (sf2 > sf) { ssa += bu; rsc += bu; continue; }  // passo 12
                    if (sf2 != sf) { sf = sf - 1; break; }  // passo 13
                    done = true; break;                       // passo 14
                }
            }
            if (!done) throw new InvalidOperationException("Cálculo FAT32 não convergiu.");
            long clusters = max - 1;
            if (clusters < 65525) throw new NotSupportedException("Capacidade insuficiente para FAT32.");
            if (rsc > 0xFFFF) throw new InvalidOperationException("Setores reservados excedem 65535.");

            var l = new SdLayout();
            l.Kind = FsKind.Fat32;
            l.TotalSectors = ts;
            l.SectorsPerCluster = sc;
            l.BoundaryUnit = (uint)bu;
            l.PartitionStart = (uint)nom;
            l.PartitionSectors = (uint)(ts - nom);
            l.ReservedSectors = (uint)rsc;
            l.FatSectors = (uint)sf;
            l.NumberOfFats = 2;
            l.RootDirSectors = 0;
            l.ClusterCount = (uint)clusters;
            l.Heads = 255;
            l.SectorsPerTrack = 63;
            // 0Bh se a partição termina antes de 8032,5 MB; caso contrário 0Ch
            l.PartitionType = ts * ss < 8032L * 1024 * 1024 + 512 * 1024 ? (byte)0x0B : (byte)0x0C;
            return l;
        }

        // ---------- C.5: exFAT (Extended Capacity) ----------
        private static SdLayout ComputeExFat(long ts)
        {
            uint sc, bu;
            if (ts <= 128L * 1024 * Mb) { sc = 256; bu = 32768; }   // Tabela A-15
            else if (ts <= 512L * 1024 * Mb) { sc = 512; bu = 65536; }
            else { sc = 1024; bu = 131072; }

            var l = new SdLayout();
            l.Kind = FsKind.ExFat;
            l.TotalSectors = ts;
            l.SectorsPerCluster = sc;
            l.BoundaryUnit = bu;
            l.PartitionStart = bu;
            l.PartitionSectors = (uint)(ts - bu);
            l.FatOffset = bu / 2;
            l.FatSectors = bu / 2;
            l.NumberOfFats = 1;
            l.ClusterHeapOffset = bu;
            l.ClusterCount = (uint)((ts - (long)bu * 2) / sc);
            l.Heads = 255;
            l.SectorsPerTrack = 63;
            l.PartitionType = 0x07;
            long fatNeeded = CeilDiv(((long)l.ClusterCount + 2) * 4, SectorSize);
            if (fatNeeded > l.FatSectors) throw new InvalidOperationException("FAT exFAT insuficiente.");
            return l;
        }

        internal static long CeilDiv(long a, long b) { return (a + b - 1) / b; }
    }
}

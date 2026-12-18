using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace GravadorSD.Core
{
    /// <summary>Bloco de setores a gravar a partir de um LBA absoluto.</summary>
    public sealed class PlanBlock
    {
        public long Lba;
        public byte[] Data;   // múltiplo de 512 bytes
        public string Name;
    }

    /// <summary>
    /// Plano de formatação rápida: a região [0, RegionEndLba) é zerada e os blocos estruturais
    /// (MBR, setores de boot, FATs, diretório raiz...) são sobrepostos.
    /// </summary>
    public sealed class FormatPlan
    {
        public SdLayout Layout;
        public long RegionEndLba;
        public readonly List<PlanBlock> Blocks = new List<PlanBlock>();

        /// <summary>Monta o conteúdo dos setores [lba, lba+count) no buffer.</summary>
        public void Compose(long lba, int count, byte[] buffer)
        {
            Array.Clear(buffer, 0, count * SdLayout.SectorSize);
            long end = lba + count;
            foreach (var b in Blocks)
            {
                long bEnd = b.Lba + b.Data.Length / SdLayout.SectorSize;
                long s = Math.Max(lba, b.Lba), e = Math.Min(end, bEnd);
                if (s >= e) continue;
                Buffer.BlockCopy(b.Data, (int)((s - b.Lba) * SdLayout.SectorSize), buffer,
                    (int)((s - lba) * SdLayout.SectorSize), (int)((e - s) * SdLayout.SectorSize));
            }
        }

        public string NameOf(long lba)
        {
            foreach (var b in Blocks)
                if (lba >= b.Lba && lba < b.Lba + b.Data.Length / SdLayout.SectorSize) return b.Name;
            return "área zerada";
        }
    }

    public static class SdFormatter
    {
        private const int SS = SdLayout.SectorSize;

        /// <summary>Normaliza o rótulo para FAT (maiúsculas, até 11 caracteres válidos).</summary>
        public static string ValidateLabel(string label, FsKind kind, out string error)
        {
            error = null;
            label = (label ?? "").Trim();
            if (label.Length > 11) { error = "Rótulo com mais de 11 caracteres."; return null; }
            if (kind == FsKind.ExFat)
            {
                foreach (char c in label)
                    if (c < 0x20 || "\"*/:<>?\\|".IndexOf(c) >= 0) { error = "Caractere inválido no rótulo: " + c; return null; }
                return label;
            }
            label = label.ToUpperInvariant();
            foreach (char c in label)
            {
                if (c > 0x7E || c < 0x20 || "\"*+,./:;<=>?[\\]|".IndexOf(c) >= 0)
                { error = "Caractere inválido no rótulo: " + c; return null; }
            }
            return label;
        }

        public static FormatPlan BuildPlan(long totalSectors, string label, uint volumeSerial, uint diskSignature)
        {
            var layout = SdLayout.Compute(totalSectors);
            string err;
            string lbl = ValidateLabel(label, layout.Kind, out err);
            if (err != null) throw new ArgumentException(err);
            var plan = new FormatPlan { Layout = layout };
            plan.Blocks.Add(new PlanBlock { Lba = 0, Data = BuildMbr(layout, diskSignature), Name = "MBR" });
            switch (layout.Kind)
            {
                case FsKind.Fat12:
                case FsKind.Fat16: BuildFat1216(plan, lbl, volumeSerial); break;
                case FsKind.Fat32: BuildFat32(plan, lbl, volumeSerial); break;
                default: BuildExFat(plan, lbl, volumeSerial); break;
            }
            return plan;
        }

        // ---------------- MBR ----------------
        private static byte[] BuildMbr(SdLayout l, uint diskSignature)
        {
            var s = new byte[SS];
            Le32(s, 440, diskSignature);   // assinatura do disco (aleatória, como no SD Card Formatter)
            int p = 446;
            s[p] = 0x00; // não inicializável
            WriteChs(s, p + 1, l.PartitionStart, l);
            s[p + 4] = l.PartitionType;
            if (l.Kind == FsKind.ExFat)
            {
                // Tabela 5-2: Ending Head FEh, Ending Sector/Cylinder FFFFh
                s[p + 5] = 0xFE; s[p + 6] = 0xFF; s[p + 7] = 0xFF;
            }
            else WriteChs(s, p + 5, (long)l.PartitionStart + l.PartitionSectors - 1, l);
            Le32(s, p + 8, l.PartitionStart);
            Le32(s, p + 12, l.PartitionSectors);
            s[510] = 0x55; s[511] = 0xAA;
            return s;
        }

        private static void WriteChs(byte[] s, int off, long lba, SdLayout l)
        {
            long spt = l.SectorsPerTrack, heads = l.Heads;
            long c = lba / (spt * heads);
            long h = (lba / spt) % heads;
            long sec = (lba % spt) + 1;
            if (c > 1023) { c = 1023; h = heads - 1; sec = spt; }
            s[off] = (byte)h;
            s[off + 1] = (byte)((sec & 0x3F) | ((c >> 2) & 0xC0));
            s[off + 2] = (byte)(c & 0xFF);
        }

        // ---------------- FAT comuns ----------------
        private static void BpbCommon(byte[] b, SdLayout l)
        {
            // Igual ao SD Card Formatter (conferido byte a byte num cartão formatado por ele):
            // salto EB 00 90 e nome OEM "MSWIN4.1".
            b[0] = 0xEB; b[1] = 0x00; b[2] = 0x90;
            Encoding.ASCII.GetBytes("MSWIN4.1", 0, 8, b, 3);
            Le16(b, 11, SS);
            b[13] = (byte)l.SectorsPerCluster;
            Le16(b, 14, (ushort)l.ReservedSectors);
            b[16] = (byte)l.NumberOfFats;
            b[21] = 0xF8;
            Le16(b, 24, l.SectorsPerTrack);
            Le16(b, 26, l.Heads);
            Le32(b, 28, l.PartitionStart);   // setores ocultos
            b[510] = 0x55; b[511] = 0xAA;
        }

        private static byte[] Label11(string lbl)
        {
            string t = string.IsNullOrEmpty(lbl) ? "NO NAME" : lbl;
            return Encoding.ASCII.GetBytes(t.PadRight(11));
        }

        private static byte[] LabelDirEntry(string lbl)
        {
            var e = new byte[32];
            Buffer.BlockCopy(Encoding.ASCII.GetBytes(lbl.PadRight(11)), 0, e, 0, 11);
            e[11] = 0x08; // ATTR_VOLUME_ID (sem data/hora, como no SD Card Formatter)
            return e;
        }

        private static void BuildFat1216(FormatPlan plan, string lbl, uint serial)
        {
            var l = plan.Layout;
            var b = new byte[SS];
            BpbCommon(b, l);
            Le16(b, 17, 512);                                  // entradas do diretório raiz
            if (l.PartitionSectors < 65536) Le16(b, 19, (ushort)l.PartitionSectors);
            else Le32(b, 32, l.PartitionSectors);
            Le16(b, 22, (ushort)l.FatSectors);
            b[36] = 0x80; b[38] = 0x29;
            Le32(b, 39, serial);
            Buffer.BlockCopy(Label11(lbl), 0, b, 43, 11);
            Encoding.ASCII.GetBytes(l.Kind == FsKind.Fat12 ? "FAT12   " : "FAT16   ", 0, 8, b, 54);
            BootStub(b, 62);
            long bs = l.PartitionStart;
            plan.Blocks.Add(new PlanBlock { Lba = bs, Data = b, Name = "Setor de boot" });

            for (int f = 0; f < 2; f++)
            {
                var fat = new byte[SS];
                if (l.Kind == FsKind.Fat12) { fat[0] = 0xF8; fat[1] = 0xFF; fat[2] = 0xFF; }
                else { fat[0] = 0xF8; fat[1] = 0xFF; fat[2] = 0xFF; fat[3] = 0xFF; }
                plan.Blocks.Add(new PlanBlock { Lba = bs + l.ReservedSectors + (long)f * l.FatSectors, Data = fat, Name = "FAT" + (f + 1) });
            }
            long root = bs + l.ReservedSectors + 2L * l.FatSectors;
            if (!string.IsNullOrEmpty(lbl))
            {
                var r = new byte[SS];
                Buffer.BlockCopy(LabelDirEntry(lbl), 0, r, 0, 32);
                plan.Blocks.Add(new PlanBlock { Lba = root, Data = r, Name = "Diretório raiz" });
            }
            plan.RegionEndLba = l.DataStartLba;
        }

        private static void BuildFat32(FormatPlan plan, string lbl, uint serial)
        {
            var l = plan.Layout;
            var b = new byte[SS];
            BpbCommon(b, l);
            Le32(b, 32, l.PartitionSectors);
            Le32(b, 36, l.FatSectors);
            Le32(b, 44, 2);        // cluster do diretório raiz
            Le16(b, 48, 1);        // FSInfo
            Le16(b, 50, 6);        // backup do boot
            b[64] = 0x80; b[66] = 0x29;
            Le32(b, 67, serial);
            Buffer.BlockCopy(Label11(lbl), 0, b, 71, 11);
            Encoding.ASCII.GetBytes("FAT32   ", 0, 8, b, 82);
            BootStub(b, 90);

            var fsinfo = new byte[SS];
            Le32(fsinfo, 0, 0x41615252);
            Le32(fsinfo, 484, 0x61417272);
            Le32(fsinfo, 488, l.ClusterCount - 1);   // livres (cluster 2 = raiz)
            Le32(fsinfo, 492, 3);                    // próximo livre
            Le32(fsinfo, 508, 0xAA550000);

            var s2 = new byte[SS];
            s2[510] = 0x55; s2[511] = 0xAA;

            var region = new byte[SS * 3];
            Buffer.BlockCopy(b, 0, region, 0, SS);
            Buffer.BlockCopy(fsinfo, 0, region, SS, SS);
            Buffer.BlockCopy(s2, 0, region, 2 * SS, SS);
            long bs = l.PartitionStart;
            plan.Blocks.Add(new PlanBlock { Lba = bs, Data = region, Name = "Boot/FSInfo" });
            var copy = (byte[])region.Clone();
            Le32(copy, SS + 488, 0xFFFFFFFF);   // FSInfo de backup: clusters livres "desconhecido", como no SD Card Formatter
            plan.Blocks.Add(new PlanBlock { Lba = bs + 6, Data = copy, Name = "Boot/FSInfo (cópia)" });

            for (int f = 0; f < 2; f++)
            {
                var fat = new byte[SS];
                Le32(fat, 0, 0x0FFFFFF8);
                Le32(fat, 4, 0xFFFFFFFF);
                Le32(fat, 8, 0x0FFFFFFF);   // fim de cadeia do diretório raiz
                plan.Blocks.Add(new PlanBlock { Lba = bs + l.ReservedSectors + (long)f * l.FatSectors, Data = fat, Name = "FAT" + (f + 1) });
            }
            long data = l.DataStartLba;
            var root = new byte[l.SectorsPerCluster * SS];
            if (!string.IsNullOrEmpty(lbl)) Buffer.BlockCopy(LabelDirEntry(lbl), 0, root, 0, 32);
            plan.Blocks.Add(new PlanBlock { Lba = data, Data = root, Name = "Diretório raiz" });
            plan.RegionEndLba = data + l.SectorsPerCluster;
        }

        private static void BootStub(byte[] b, int codeOffset)
        {
            // Área de código preenchida com F4h (HLT), como faz o SD Card Formatter.
            for (int i = codeOffset; i < 510; i++) b[i] = 0xF4;
        }

        // ---------------- exFAT ----------------
        private static void BuildExFat(FormatPlan plan, string lbl, uint serial)
        {
            var l = plan.Layout;
            long part = l.PartitionStart;
            uint spc = l.SectorsPerCluster;
            int spcShift = 0; while ((1u << spcShift) < spc) spcShift++;
            long clusterBytes = (long)spc * SS;

            uint bitmapBytes = (l.ClusterCount + 7) / 8;
            uint bitmapClusters = (uint)((bitmapBytes + clusterBytes - 1) / clusterBytes);
            byte[] upcase = UpcaseTable.Data;
            uint upcaseClusters = (uint)((upcase.Length + clusterBytes - 1) / clusterBytes);
            uint bitmapFirst = 2;
            uint upcaseFirst = bitmapFirst + bitmapClusters;
            uint rootFirst = upcaseFirst + upcaseClusters;
            uint usedClusters = bitmapClusters + upcaseClusters + 1;

            // Região de boot principal (12 setores)
            var boot = new byte[12 * SS];
            boot[0] = 0xEB; boot[1] = 0x76; boot[2] = 0x90;
            Encoding.ASCII.GetBytes("EXFAT   ", 0, 8, boot, 3);
            Le64(boot, 64, (ulong)part);
            Le64(boot, 72, l.PartitionSectors);
            Le32(boot, 80, l.FatOffset);
            Le32(boot, 84, l.FatSectors);
            Le32(boot, 88, l.ClusterHeapOffset);
            Le32(boot, 92, l.ClusterCount);
            Le32(boot, 96, rootFirst);
            Le32(boot, 100, serial);
            Le16(boot, 104, 0x0100);
            Le16(boot, 106, 0);                 // VolumeFlags
            boot[108] = 9;                      // 512 bytes/setor
            boot[109] = (byte)spcShift;
            boot[110] = 1;                      // NumberOfFats
            boot[111] = 0x80;
            boot[112] = (byte)Math.Min(100L, (long)usedClusters * 100 / l.ClusterCount);
            BootStub(boot, 120);
            boot[510] = 0x55; boot[511] = 0xAA;
            for (int i = 1; i <= 8; i++) Le32(boot, i * SS + SS - 4, 0xAA550000); // setores de boot estendidos
            // Setor 9 (parâmetros OEM): "Flash Parameters" como no SD Card Formatter — GUID
            // 0A0C7E46-3399-4021-90C8-FA6D389C4BA2 e EraseBlockSize = metade da unidade de alocação (BU) em bytes.
            Buffer.BlockCopy(FlashParamsGuid, 0, boot, 9 * SS, 16);
            Le32(boot, 9 * SS + 16, l.BoundaryUnit * (uint)SS / 2);
            // setor 10 (reservado) fica zerado
            uint sum = 0;
            for (int i = 0; i < 11 * SS; i++)
            {
                if (i == 106 || i == 107 || i == 112) continue;
                sum = ((sum & 1) != 0 ? 0x80000000u : 0u) + (sum >> 1) + boot[i];
            }
            for (int i = 0; i < SS / 4; i++) Le32(boot, 11 * SS + i * 4, sum);
            plan.Blocks.Add(new PlanBlock { Lba = part, Data = boot, Name = "Região de boot exFAT" });
            plan.Blocks.Add(new PlanBlock { Lba = part + 12, Data = (byte[])boot.Clone(), Name = "Região de boot exFAT (cópia)" });

            // FAT: entradas 0 e 1 + cadeias contíguas
            uint lastCluster = rootFirst;
            int fatBytes = (int)((lastCluster + 1) * 4);
            var fat = new byte[((fatBytes + SS - 1) / SS) * SS];
            Le32(fat, 0, 0xFFFFFFF8);
            Le32(fat, 4, 0xFFFFFFFF);
            Chain(fat, bitmapFirst, bitmapClusters);
            Chain(fat, upcaseFirst, upcaseClusters);
            Chain(fat, rootFirst, 1);
            plan.Blocks.Add(new PlanBlock { Lba = part + l.FatOffset, Data = fat, Name = "FAT" });

            long heap = part + l.ClusterHeapOffset;
            // Bitmap de alocação
            var bitmap = new byte[bitmapClusters * clusterBytes];
            for (uint c = 0; c < usedClusters; c++) bitmap[c / 8] |= (byte)(1 << (int)(c % 8));
            plan.Blocks.Add(new PlanBlock { Lba = heap, Data = bitmap, Name = "Bitmap de alocação" });
            // Tabela up-case
            var up = new byte[upcaseClusters * clusterBytes];
            Buffer.BlockCopy(upcase, 0, up, 0, upcase.Length);
            plan.Blocks.Add(new PlanBlock { Lba = heap + (long)(upcaseFirst - 2) * spc, Data = up, Name = "Tabela up-case" });
            // Diretório raiz
            var root = new byte[clusterBytes];
            int o = 0;
            if (!string.IsNullOrEmpty(lbl))
            {
                root[o] = 0x83; root[o + 1] = (byte)lbl.Length;
                Buffer.BlockCopy(Encoding.Unicode.GetBytes(lbl), 0, root, o + 2, lbl.Length * 2);
                o += 32;
            }
            root[o] = 0x81; Le32(root, o + 20, bitmapFirst); Le64(root, o + 24, bitmapBytes); o += 32;
            root[o] = 0x82; Le32(root, o + 4, UpcaseTable.Checksum); Le32(root, o + 20, upcaseFirst); Le64(root, o + 24, (ulong)upcase.Length);
            plan.Blocks.Add(new PlanBlock { Lba = heap + (long)(rootFirst - 2) * spc, Data = root, Name = "Diretório raiz" });

            plan.RegionEndLba = heap + (long)(rootFirst - 1) * spc;
        }

        private static readonly byte[] FlashParamsGuid = new Guid("0A0C7E46-3399-4021-90C8-FA6D389C4BA2").ToByteArray();

        private static void Chain(byte[] fat, uint first, uint count)
        {
            for (uint i = 0; i < count; i++)
                Le32(fat, (int)((first + i) * 4), i == count - 1 ? 0xFFFFFFFF : first + i + 1);
        }

        // ---------------- gravação ----------------
        /// <summary>Executa a formatação rápida no dispositivo. Retorna o plano usado.</summary>
        public static FormatPlan Format(IBlockDevice dev, string label, Action<double> progress, CancellationToken ct)
        {
            if (dev.SectorSize != SS) throw new NotSupportedException("O cartão usa setor de " + dev.SectorSize + " bytes; a especificação SD exige 512.");
            long ts = dev.Length / SS;
            var rnd = new Random();
            uint serial = (uint)rnd.Next() ^ ((uint)rnd.Next() << 16);
            uint signature = (uint)rnd.Next() ^ ((uint)rnd.Next() << 16);
            var plan = BuildPlan(ts, label, serial, signature);

            const int chunkSectors = 2048; // 1 MiB
            var buf = new byte[chunkSectors * SS];
            long total = plan.RegionEndLba;
            for (long lba = 0; lba < total; lba += chunkSectors)
            {
                ct.ThrowIfCancellationRequested();
                int n = (int)Math.Min(chunkSectors, total - lba);
                plan.Compose(lba, n, buf);
                dev.Write(lba * SS, buf, n * SS);
                if (progress != null) progress((double)(lba + n) / total);
            }
            dev.Flush();
            return plan;
        }

        /// <summary>Relê a região estrutural e confirma que é igual ao plano.</summary>
        public static string VerifyFormat(IBlockDevice dev, FormatPlan plan, CancellationToken ct)
        {
            const int chunkSectors = 2048;
            var a = new byte[chunkSectors * SS];
            var b = new byte[chunkSectors * SS];
            for (long lba = 0; lba < plan.RegionEndLba; lba += chunkSectors)
            {
                ct.ThrowIfCancellationRequested();
                int n = (int)Math.Min(chunkSectors, plan.RegionEndLba - lba);
                plan.Compose(lba, n, a);
                dev.Read(lba * SS, b, n * SS);
                for (int i = 0; i < n * SS; i++)
                    if (a[i] != b[i]) return "divergência no setor " + (lba + i / SS);
            }
            return null;
        }

        // ---------------- utilitários ----------------
        internal static void Le16(byte[] b, int o, int v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); }
        internal static void Le32(byte[] b, int o, uint v) { b[o] = (byte)v; b[o + 1] = (byte)(v >> 8); b[o + 2] = (byte)(v >> 16); b[o + 3] = (byte)(v >> 24); }
        internal static void Le64(byte[] b, int o, ulong v) { Le32(b, o, (uint)v); Le32(b, o + 4, (uint)(v >> 32)); }
    }
}

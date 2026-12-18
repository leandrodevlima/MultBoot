using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace GravadorSD.Core
{
    /// <summary>
    /// Compara a formatação presente num cartão (por exemplo, feita pelo SD Card Formatter)
    /// com a que este programa geraria para a mesma capacidade.
    /// </summary>
    public static class FormatCompare
    {
        private const int SS = SdLayout.SectorSize;

        public sealed class Result
        {
            public bool Identical;
            public int Differences;
            public string Report;
            public byte[] CardRegion;   // conteúdo lido do cartão (para salvar como referência)
        }

        public static Result Run(IBlockDevice dev, string label, CancellationToken ct)
        {
            long ts = dev.Length / SS;
            var layout = SdLayout.Compute(ts);

            // Lê MBR e setor de boot do cartão para obter serial e rótulo efetivos.
            var mbr = new byte[SS];
            dev.Read(0, mbr, SS);
            uint cardStart = U32(mbr, 446 + 8);
            uint serial = 0;
            var cardBoot = new byte[SS];
            if (cardStart > 0 && (long)cardStart < ts)
            {
                dev.Read((long)cardStart * SS, cardBoot, SS);
                if (layout.Kind == FsKind.Fat32) serial = U32(cardBoot, 67);
                else if (layout.Kind == FsKind.ExFat) serial = U32(cardBoot, 100);
                else serial = U32(cardBoot, 39);
            }

            var plan = SdFormatter.BuildPlan(ts, label, serial, U32(mbr, 440));
            long region = plan.RegionEndLba;
            if (region * SS > 256L * 1024 * 1024) throw new InvalidOperationException("Região de comparação grande demais.");
            var card = new byte[region * SS];
            const int chunk = 2048;
            var tmp = new byte[chunk * SS];
            for (long lba = 0; lba < region; lba += chunk)
            {
                ct.ThrowIfCancellationRequested();
                int n = (int)Math.Min(chunk, region - lba);
                dev.Read(lba * SS, tmp, n * SS);
                Buffer.BlockCopy(tmp, 0, card, (int)(lba * SS), n * SS);
            }
            var ours = new byte[region * SS];
            for (long lba = 0; lba < region; lba += chunk)
            {
                int n = (int)Math.Min(chunk, region - lba);
                plan.Compose(lba, n, tmp);
                Buffer.BlockCopy(tmp, 0, ours, (int)(lba * SS), n * SS);
            }

            // Bytes ignorados: datas/horas da entrada de rótulo no diretório raiz (FAT).
            var ignore = new HashSet<long>();
            if (layout.Kind != FsKind.ExFat && !string.IsNullOrEmpty(label))
            {
                long rootByte = (layout.Kind == FsKind.Fat32 ? layout.DataStartLba : layout.DataStartLba - layout.RootDirSectors) * SS;
                for (int i = 12; i < 26; i++) ignore.Add(rootByte + i);
            }

            var sb = new StringBuilder();
            sb.AppendLine("Capacidade: " + Fmt.Bytes(dev.Length) + " (" + ts + " setores)");
            sb.AppendLine("Formatação esperada: " + layout.Description);
            if (cardStart != layout.PartitionStart)
                sb.AppendLine("Atenção: a partição do cartão começa no setor " + cardStart + "; campos do boot lidos nessa posição.");
            sb.AppendLine();
            sb.AppendLine("Campo                     Cartão        Este programa");
            Field(sb, "Início da partição", U32(card, 446 + 8), U32(ours, 446 + 8));
            Field(sb, "Setores da partição", U32(card, 446 + 12), U32(ours, 446 + 12));
            Field(sb, "Tipo de partição (hex)", card[446 + 4], ours[446 + 4], true);
            long bo = (long)layout.PartitionStart * SS;
            if (layout.Kind == FsKind.ExFat)
            {
                Field(sb, "FatOffset", U32(cardBoot, 80), U32(ours, bo + 80));
                Field(sb, "FatLength", U32(cardBoot, 84), U32(ours, bo + 84));
                Field(sb, "ClusterHeapOffset", U32(cardBoot, 88), U32(ours, bo + 88));
                Field(sb, "ClusterCount", U32(cardBoot, 92), U32(ours, bo + 92));
                Field(sb, "Cluster raiz", U32(cardBoot, 96), U32(ours, bo + 96));
                Field(sb, "Setores/cluster (log2)", cardBoot[109], ours[bo + 109]);
            }
            else
            {
                Field(sb, "Setores/cluster", cardBoot[13], ours[bo + 13]);
                Field(sb, "Setores reservados", U16(cardBoot, 14), U16(ours, bo + 14));
                Field(sb, "Nº de FATs", cardBoot[16], ours[bo + 16]);
                Field(sb, "Setores ocultos", U32(cardBoot, 28), U32(ours, bo + 28));
                FieldS(sb, "Cabeças / setores trilha", U16(cardBoot, 26) + "/" + U16(cardBoot, 24), U16(ours, bo + 26) + "/" + U16(ours, bo + 24));
                if (layout.Kind == FsKind.Fat32)
                {
                    Field(sb, "Setores totais", U32(cardBoot, 32), U32(ours, bo + 32));
                    Field(sb, "Setores por FAT", U32(cardBoot, 36), U32(ours, bo + 36));
                }
                else
                {
                    Field(sb, "Setores totais", U16(cardBoot, 19) != 0 ? (long)U16(cardBoot, 19) : U32(cardBoot, 32),
                        U16(ours, bo + 19) != 0 ? (long)U16(ours, bo + 19) : U32(ours, bo + 32));
                    Field(sb, "Setores por FAT", U16(cardBoot, 22), U16(ours, bo + 22));
                }
                sb.AppendLine("OEM (cartão / programa):  \"" + Ascii(cardBoot, 3, 8) + "\" / \"" + Ascii(ours, bo + 3, 8) + "\"");
            }
            sb.AppendLine();

            int diffs = 0;
            var lines = new List<string>();
            for (long i = 0; i < card.Length; i++)
            {
                if (card[i] == ours[i] || ignore.Contains(i)) continue;
                diffs++;
                if (lines.Count < 60)
                {
                    long lba = i / SS;
                    lines.Add(string.Format("setor {0,8} byte {1,3} [{2}]: cartão {3:X2}  programa {4:X2}",
                        lba, i % SS, plan.NameOf(lba), card[i], ours[i]));
                }
            }
            if (diffs == 0)
            {
                sb.AppendLine("RESULTADO: IDÊNTICO byte a byte na região estrutural (" + Fmt.Bytes(card.Length) + "),");
                sb.AppendLine("ignorando apenas número de série e data/hora do rótulo.");
            }
            else
            {
                sb.AppendLine("RESULTADO: " + diffs + " byte(s) diferentes na região estrutural (" + Fmt.Bytes(card.Length) + ").");
                sb.AppendLine("Primeiras diferenças:");
                foreach (var l in lines) sb.AppendLine("  " + l);
                if (diffs > lines.Count) sb.AppendLine("  ...");
            }
            return new Result { Identical = diffs == 0, Differences = diffs, Report = sb.ToString(), CardRegion = card };
        }

        private static void Field(StringBuilder sb, string name, long card, long ours, bool hex = false)
        {
            string c = hex ? card.ToString("X2") : card.ToString();
            string o = hex ? ours.ToString("X2") : ours.ToString();
            sb.AppendLine(string.Format("{0,-25} {1,-13} {2}{3}", name, c, o, card == ours ? "" : "   <-- diferente"));
        }

        private static void FieldS(StringBuilder sb, string name, string card, string ours)
        {
            sb.AppendLine(string.Format("{0,-25} {1,-13} {2}{3}", name, card, ours, card == ours ? "" : "   <-- diferente"));
        }

        private static string Ascii(byte[] b, long o, int n)
        {
            var sb = new StringBuilder();
            for (int i = 0; i < n; i++) { byte c = b[o + i]; sb.Append(c >= 0x20 && c < 0x7F ? (char)c : '.'); }
            return sb.ToString();
        }

        private static uint U32(byte[] b, long o) { return (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24); }
        private static int U16(byte[] b, long o) { return b[o] | b[o + 1] << 8; }
    }
}

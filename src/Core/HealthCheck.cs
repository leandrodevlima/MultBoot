using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace GravadorSD.Core
{
    /// <summary>
    /// Verificação de saúde de cartões e pendrives. Três testes, inspirados nas ferramentas de referência:
    /// - Rápido de capacidade (como o ValiDrive): 576 posições espalhadas pela capacidade informada; preserva os dados
    ///   (cópia de segurança em arquivo no computador antes de gravar qualquer coisa; tudo é restaurado e conferido).
    /// - Varredura de leitura (como o "teste de estabilidade de leitura" do Check Flash): lê tudo, mede a velocidade
    ///   por trecho e acha trechos ilegíveis ou lentos. Não grava nada.
    /// - Completo (como o H2testw/f3): grava e confere o dispositivo inteiro com dados únicos por setor; mostra a
    ///   capacidade real exata, setores com defeito e as velocidades. APAGA o dispositivo.
    /// </summary>
    public static partial class HealthCheck
    {
        public enum CellState { NaoTestado, Ok, Lento, ErroLeitura, ErroGravacao, SemArmazenamento, Duplicado, AntigoIlegivel }

        public const int Cells = 576;
        public const int QuickBlock = 64 * 1024;
        public const int FullChunk = 4 * 1024 * 1024;
        private static readonly byte[] Magic = Encoding.ASCII.GetBytes("MBHLTH01");
        private static readonly CultureInfo Pt = CultureInfo.GetCultureInfo("pt-BR");

        public sealed class Result
        {
            public string Test = "";
            public int Level;                    // 0 saudável · 1 atenção · 2 defeituoso/falsificado
            public string Verdict = "";
            public long Reported;
            public long RealCapacity = -1;       // capacidade real estimada (-1 = igual à informada / não se aplica)
            public CellState[] Map = new CellState[Cells];
            public readonly List<string> Details = new List<string>();
            public bool Cancelled;
            public TimeSpan Elapsed;

            public int Count(CellState s) { return Map.Count(x => x == s); }

            public string Text(string device)
            {
                var sb = new StringBuilder();
                sb.AppendLine("MultBoot · " + Test);
                sb.AppendLine("Data: " + DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss"));
                sb.AppendLine("Dispositivo: " + device);
                sb.AppendLine("Capacidade informada: " + Gb(Reported));
                if (RealCapacity >= 0) sb.AppendLine("Capacidade real estimada: " + Gb(RealCapacity));
                sb.AppendLine("Resultado: " + Verdict);
                foreach (var d in Details) sb.AppendLine("  · " + d);
                sb.AppendLine("Duração: " + Fmt(Elapsed) + (Cancelled ? " (interrompido)" : ""));
                return sb.ToString();
            }
        }

        public static string Gb(long b) { return (b / 1e9).ToString("0.00", Pt) + " GB (" + b.ToString("#,0", Pt) + " bytes)"; }
        private static string GbShort(long b)
        {
            if (b >= 1e8) return (b / 1e9).ToString(b < 10e9 ? "0.00" : "0.0", Pt) + " GB";
            if (b >= 1e5) return (b / 1e6).ToString("0.0", Pt) + " MB";
            return (b / 1e3).ToString("0", Pt) + " KB";
        }
        private static string Mbs(double bytesPerSec) { return (bytesPerSec / 1048576.0).ToString("0.0", Pt) + " MB/s"; }
        public static string Fmt(TimeSpan t) { return t.TotalHours >= 1 ? string.Format("{0}h{1:00}min", (int)t.TotalHours, t.Minutes) : t.TotalMinutes >= 1 ? string.Format("{0}min{1:00}s", (int)t.TotalMinutes, t.Seconds) : string.Format("{0}s", Math.Max(1, (int)Math.Round(t.TotalSeconds))); }

        /// <summary>
        /// Posições do teste rápido (576 blocos de 64 KB, em ordem de endereço):
        /// - metade numa grade de passo em potência de 2 a partir do início: falsificados costumam "dar a volta" num
        ///   tamanho real potência de 2 (4 GB, 8 GB…), e aí duas posições da grade caem exatamente no mesmo lugar físico;
        /// - metade espalhada por igual do início ao fim, para achar o ponto em que a memória deixa de existir.
        /// </summary>
        public static long[] QuickOffsets(long length, int sector)
        {
            var set = new SortedSet<long>();
            long span = Math.Max(0, length - QuickBlock);
            int half = Cells / 2;
            long step = QuickBlock;
            while (step * 2 * (half - 1) <= span) step *= 2;
            for (int i = 0; i < half; i++) { long at = step * i; if (at <= span) set.Add(at); }
            int k = 0;
            while (set.Count < Cells && k < Cells * 4)
            {
                long at = (long)(span * (k / (double)(Cells - half - 1)));
                at -= at % QuickBlock;
                if (at + QuickBlock > length) at = (length - QuickBlock) / sector * sector;
                at = Math.Max(0, at);
                while (set.Contains(at) && at + QuickBlock * 2 <= length) at += QuickBlock;
                set.Add(at);
                k++;
            }
            for (long at = 0; set.Count < Cells && at + QuickBlock <= length; at += QuickBlock) set.Add(at);
            var o = new long[Cells];
            int n = 0;
            foreach (var v in set) { if (n == Cells) break; o[n++] = v; }
            for (; n < Cells; n++) o[n] = o[n - 1];
            return o;
        }

        // ------------------------------------------------------------------ teste rápido (preserva os dados)
        /// <summary>
        /// 1) lê e guarda (em memória e no arquivo de segurança) o conteúdo das 576 posições; 2) grava dados de teste únicos
        /// em ordem aleatória; 3) relê tudo em outra ordem aleatória; 4) restaura o conteúdo original e confere.
        /// Gravar todas antes de reler impede que a memória intermediária do dispositivo esconda a falta de armazenamento,
        /// e o dado de teste diz de qual posição veio: se aparecer em outra, o endereço "dá a volta" (falsificado).
        /// A restauração acontece mesmo se o teste for interrompido.
        /// </summary>
        public static Result Quick(IBlockDevice dev, string backupPath, Action<string, double> progress, CancellationToken ct)
        {
            var res = new Result { Test = "Teste rápido de capacidade (preserva os dados)", Reported = dev.Length };
            var sw = Stopwatch.StartNew();
            var off = QuickOffsets(dev.Length, dev.SectorSize);
            var orig = new byte[Cells][];
            var readMs = new double[Cells];
            var writeMs = new double[Cells];
            var aliasOf = Enumerable.Repeat(-1, Cells).ToArray();
            var oldBad = new int[Cells];          // setores que já estavam ilegíveis antes do teste
            var rnd = new Random();
            long nonce = ((long)rnd.Next() << 32) | (uint)rnd.Next();

            // 1) cópia de segurança
            for (int i = 0; i < Cells; i++)
            {
                if (ct.IsCancellationRequested)
                {
                    // Parado antes de gravar qualquer coisa: o dispositivo não foi alterado.
                    res.Elapsed = sw.Elapsed;
                    res.Cancelled = true;
                    res.Level = 1;
                    for (int k = 0; k < Cells; k++) if (res.Map[k] != CellState.ErroLeitura) res.Map[k] = CellState.NaoTestado;
                    res.Verdict = "Interrompido antes de gravar: nada foi alterado no dispositivo";
                    return res;
                }
                progress?.Invoke("Guardando cópia de segurança das posições de teste…", i / (double)Cells * 0.2);
                var b = new byte[QuickBlock];
                IOException first;
                if (TryRead(dev, off[i], b, out first)) { orig[i] = b; continue; }
                var kind = ErrorClass.Classify(first.Message).Kind;
                if (kind == ErrorKind.ReaderLost || kind == ErrorKind.NoResponse) { res.Map[i] = CellState.ErroLeitura; Note(res, first); continue; }
                // O conteúdo atual tem setores ilegíveis (ex.: gravação interrompida por queda de energia/USB). Guarda tudo o
                // que ainda pode ser lido, setor por setor; o que não pode já estava perdido e volta como zeros. A posição
                // continua no teste: regravar mostra se a memória em si guarda dados.
                int bad = 0, ss = Math.Max(512, dev.SectorSize);
                var one = new byte[ss];
                for (int o = 0; o < QuickBlock; o += ss)
                {
                    try { dev.Read(off[i] + o, one, ss); Buffer.BlockCopy(one, 0, b, o, ss); }
                    catch (IOException) { Array.Clear(b, o, ss); bad++; }
                }
                if (bad == 0) { orig[i] = b; continue; }   // erro passageiro: setor a setor leu tudo
                orig[i] = b;
                oldBad[i] = bad;
                NoteOld(res, off[i], first);
            }
            Directory.CreateDirectory(Path.GetDirectoryName(backupPath));
            using (var fs = new FileStream(backupPath, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.WriteThrough))
            using (var bw = new BinaryWriter(fs))
            {
                bw.Write(Magic); bw.Write(dev.Length); bw.Write(Cells); bw.Write(QuickBlock);
                for (int i = 0; i < Cells; i++) { bw.Write(off[i]); bw.Write(orig[i] != null); if (orig[i] != null) bw.Write(orig[i]); }
                bw.Flush(); fs.Flush(true);
            }

            bool cancelled = false;
            var order = Shuffle(Cells, rnd);
            try
            {
                // 2) grava os dados de teste
                int n = 0;
                foreach (int i in order)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Invoke("Gravando dados de teste…", 0.2 + n++ / (double)Cells * 0.3);
                    if (res.Map[i] != CellState.NaoTestado) continue;
                    var t = Stopwatch.StartNew();
                    try { dev.Write(off[i], Pattern(i, off[i], nonce), QuickBlock); writeMs[i] = t.Elapsed.TotalMilliseconds; }
                    catch (IOException ex) { res.Map[i] = CellState.ErroGravacao; Note(res, ex); }
                }
                try { dev.Flush(); } catch (IOException) { }
                // 3) relê em outra ordem
                order = Shuffle(Cells, rnd);
                n = 0;
                var back = new byte[QuickBlock];
                foreach (int i in order)
                {
                    ct.ThrowIfCancellationRequested();
                    progress?.Invoke("Conferindo…", 0.5 + n++ / (double)Cells * 0.3);
                    if (res.Map[i] != CellState.NaoTestado) continue;
                    var t = Stopwatch.StartNew();
                    IOException rex;
                    if (!TryRead(dev, off[i], back, out rex)) { res.Map[i] = CellState.ErroLeitura; Note(res, rex); continue; }
                    readMs[i] = t.Elapsed.TotalMilliseconds;
                    int from = Origin(back, nonce);
                    if (from == i && Eq(back, 0, Pattern(i, off[i], nonce), 0, QuickBlock)) res.Map[i] = CellState.Ok;
                    else if (from >= 0 && from != i) { res.Map[i] = CellState.Duplicado; aliasOf[i] = from; }
                    else res.Map[i] = CellState.SemArmazenamento;
                }
            }
            catch (OperationCanceledException) { cancelled = true; }

            // 4) restaura sempre (mesmo interrompido)
            int notRestored = 0, restoredCount = 0;
            var chk = new byte[QuickBlock];
            for (int i = 0; i < Cells; i++)
            {
                progress?.Invoke("Restaurando o conteúdo original…", 0.8 + i / (double)Cells * 0.2);
                if (orig[i] == null) continue;
                try
                {
                    dev.Write(off[i], orig[i], QuickBlock);
                    dev.Read(off[i], chk, QuickBlock);
                    if (Eq(chk, 0, orig[i], 0, QuickBlock)) restoredCount++; else notRestored++;
                }
                catch (IOException) { notRestored++; }
            }
            try { dev.Flush(); } catch (IOException) { }
            if (notRestored == 0) { try { File.Delete(backupPath); } catch { } }

            res.Cancelled = cancelled;
            res.Elapsed = sw.Elapsed;

            // tempos: posições muito mais lentas que o normal
            var okR = Enumerable.Range(0, Cells).Where(i => res.Map[i] == CellState.Ok).Select(i => readMs[i] + writeMs[i]).OrderBy(x => x).ToList();
            double med = okR.Count > 0 ? okR[okR.Count / 2] : 0;
            int slow = 0;
            for (int i = 0; i < Cells; i++)
                if (res.Map[i] == CellState.Ok && med > 0 && readMs[i] + writeMs[i] > Math.Max(20 * med, 250)) { res.Map[i] = CellState.Lento; slow++; }

            // Dado antigo ilegível, mas a posição regravou e leu certo: não é defeito comprovado da memória.
            int oldCells = 0, oldSectors = 0;
            for (int i = 0; i < Cells; i++)
            {
                if (oldBad[i] == 0) continue;
                oldSectors += oldBad[i];
                if (res.Map[i] == CellState.Ok || res.Map[i] == CellState.Lento) { res.Map[i] = CellState.AntigoIlegivel; oldCells++; }
            }
            int ok = res.Count(CellState.Ok) + slow + oldCells, rErr = res.Count(CellState.ErroLeitura), wErr = res.Count(CellState.ErroGravacao),
                none = res.Count(CellState.SemArmazenamento), dup = res.Count(CellState.Duplicado);
            int tested = Cells - res.Count(CellState.NaoTestado);
            res.Details.Add(string.Format("{0} de {1} posições testadas: {2} guardaram os dados corretamente", tested, Cells, ok));
            if (none > 0) res.Details.Add(none + " posição(ões) não guardaram o que foi gravado (sem armazenamento de verdade)");
            if (dup > 0) res.Details.Add(dup + " posição(ões) devolveram o dado de outra posição (endereços repetidos: a memória \"dá a volta\")");
            if (rErr > 0) res.Details.Add(rErr + " posição(ões) com erro de leitura");
            if (wErr > 0) res.Details.Add(wErr + " posição(ões) com erro de gravação");
            if (slow > 0) res.Details.Add(slow + " posição(ões) muito mais lentas que o normal");
            if (oldSectors > 0)
                res.Details.Add(string.Format("{0} posição(ões) tinham setores ilegíveis antes do teste ({1} setor(es)); esses setores já estavam perdidos e ficaram com zeros. Depois de regravadas, {2} de {0} guardaram os dados corretamente.",
                    oldBad.Count(x => x > 0), oldSectors, oldCells));
            if (med > 0) res.Details.Add("tempo típico por posição (gravar + ler 64 KB): " + med.ToString("0.0", Pt) + " ms");
            res.Details.Add(notRestored == 0
                ? "conteúdo original restaurado e conferido em " + restoredCount + " posição(ões)" + (oldSectors > 0 ? " (com zeros onde já estava ilegível)" : "")
                : "ATENÇÃO: " + notRestored + " posição(ões) não puderam ser restauradas; a cópia de segurança ficou em " + backupPath);

            if (dup > 0)
            {
                // Endereços repetidos: duas posições caíram no mesmo lugar físico. A menor distância entre elas é o
                // tamanho em que a memória "dá a volta", ou seja, a memória real.
                long minDelta = long.MaxValue;
                for (int i = 0; i < Cells; i++) if (aliasOf[i] >= 0) { long d = Math.Abs(off[i] - off[aliasOf[i]]); if (d > 0 && d < minDelta) minDelta = d; }
                res.RealCapacity = minDelta == long.MaxValue ? -1 : minDelta;
                res.Level = 2;
                res.Verdict = "FALSIFICADO: endereços repetidos; a memória real é de cerca de " + GbShort(Math.Max(0, res.RealCapacity)) + " dos " + GbShort(dev.Length) + " informados";
            }
            else if (none > 0)
            {
                res.RealCapacity = EstimateReal(off, res.Map, dev.Length);
                res.Level = 2;
                if (res.RealCapacity >= 0 && res.RealCapacity < dev.Length * 0.95)
                    res.Verdict = "FALSIFICADO: guarda dados só até cerca de " + GbShort(res.RealCapacity) + " dos " + GbShort(dev.Length) + " informados";
                else { res.RealCapacity = -1; res.Verdict = "COM DEFEITO: a memória não guarda dados em parte das posições"; }
            }
            else if (rErr + wErr > 0) { res.Level = 2; res.Verdict = "COM DEFEITO: erros de leitura/gravação na memória"; }
            else if (oldCells > 0)
            {
                res.Level = 1;
                res.Verdict = "ATENÇÃO: havia dados ilegíveis em " + oldCells + " posição(ões) antes do teste, mas a memória regravou e leu certo. " +
                              "Causa provável: gravação interrompida (queda do USB ou da energia) ou memória fraca. Grave de novo e verifique, ou faça o Teste completo.";
            }
            else if (slow > Cells / 20) { res.Level = 1; res.Verdict = "ATENÇÃO: capacidade confirmada, mas com acesso muito lento em várias posições"; }
            else if (cancelled && res.Count(CellState.Ok) == 0) { res.Level = 1; res.Verdict = "Interrompido antes da conferência: nenhuma posição foi avaliada"; }
            else if (cancelled) { res.Level = 1; res.Verdict = "Interrompido: sem problemas nas posições testadas até a parada"; }
            else { res.Level = 0; res.Verdict = "SAUDÁVEL: as 576 posições espalhadas pela capacidade informada guardaram os dados corretamente"; }
            return res;
        }

        /// <summary>Reparte o trecho [pos, pos+n) entre os quadros do mapa que ele cobre.</summary>
        private static void Spread(long pos, int n, long len, Action<int, long> add)
        {
            long end = pos + n;
            int c = (int)Math.Min(Cells - 1, pos * Cells / len);
            while (c < Cells)
            {
                long a = len * c / Cells, b = len * (c + 1) / Cells;
                long part = Math.Min(b, end) - Math.Max(a, pos);
                if (part > 0) add(c, part);
                if (b >= end) break;
                c++;
            }
        }

        /// <summary>Capacidade real: início do trecho final em que quase tudo falha (ex.: só os primeiros 4 GB funcionam).</summary>
        private static long EstimateReal(long[] off, CellState[] map, long length)
        {
            Func<CellState, bool> bad = s => s == CellState.SemArmazenamento || s == CellState.Duplicado;
            for (int k = 0; k < Cells; k++)
            {
                if (!bad(map[k])) continue;
                int tail = 0, badTail = 0;
                for (int j = k; j < Cells; j++) { if (map[j] == CellState.NaoTestado) continue; tail++; if (bad(map[j])) badTail++; }
                if (tail > 0 && badTail >= tail * 0.9) return k == 0 ? 0 : off[k - 1] + QuickBlock;
            }
            return -1;
        }

        private static byte[] Pattern(int cell, long offset, long nonce)
        {
            var b = new byte[QuickBlock];
            var r = new Random(unchecked((int)(nonce ^ (nonce >> 32)) ^ (cell * 7919)));
            r.NextBytes(b);
            Buffer.BlockCopy(Magic, 0, b, 0, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(nonce), 0, b, 8, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(cell), 0, b, 16, 4);
            Buffer.BlockCopy(BitConverter.GetBytes(offset), 0, b, 20, 8);
            return b;
        }

        /// <summary>Índice da posição que gerou este bloco de teste, ou -1 se não é dado deste teste.</summary>
        private static int Origin(byte[] b, long nonce)
        {
            for (int i = 0; i < 8; i++) if (b[i] != Magic[i]) return -1;
            if (BitConverter.ToInt64(b, 8) != nonce) return -1;
            int c = BitConverter.ToInt32(b, 16);
            return c >= 0 && c < Cells ? c : -1;
        }

        private static int[] Shuffle(int n, Random r)
        {
            var a = Enumerable.Range(0, n).ToArray();
            for (int i = n - 1; i > 0; i--) { int j = r.Next(i + 1); int t = a[i]; a[i] = a[j]; a[j] = t; }
            return a;
        }

        /// <summary>Lê 64 KB; num erro que não é de dispositivo sumido/travado, tenta de novo uma vez (falha passageira).</summary>
        private static bool TryRead(IBlockDevice dev, long at, byte[] buf, out IOException error)
        {
            error = null;
            for (int t = 0; t < 2; t++)
            {
                try { dev.Read(at, buf, QuickBlock); error = null; return true; }
                catch (IOException ex)
                {
                    error = ex;
                    var k = ErrorClass.Classify(ex.Message).Kind;
                    if (k == ErrorKind.ReaderLost || k == ErrorKind.NoResponse) return false;
                    Thread.Sleep(150);
                }
            }
            return false;
        }

        private static void NoteOld(Result r, long at, Exception ex)
        {
            string m = "dado antigo ilegível em " + GbShort(at) + ": " + ex.Message;
            if (r.Details.Count(d => d.StartsWith("dado antigo ilegível", StringComparison.Ordinal)) < 3) r.Details.Add(m);
        }

        private static void Note(Result r, Exception ex)
        {
            string m = "erro do dispositivo: " + ex.Message;
            if (!r.Details.Contains(m) && r.Details.Count(d => d.StartsWith("erro do dispositivo", StringComparison.Ordinal)) < 3) r.Details.Add(m);
        }

        // ------------------------------------------------------------------ varredura de leitura (não grava)
        public static Result Surface(ResilientDevice dev, Action<string, double> progress, CancellationToken ct)
        {
            var res = new Result { Test = "Varredura de leitura (não grava nada)", Reported = dev.Length };
            var sw = Stopwatch.StartNew();
            long len = dev.Length / dev.SectorSize * dev.SectorSize;
            var buf = new byte[FullChunk];
            var cellBytes = new long[Cells];
            var cellSecs = new double[Cells];
            var touched = new bool[Cells];
            long pos = 0;
            bool cancelled = false;
            try
            {
                while (pos < len)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = (int)Math.Min(FullChunk, len - pos);
                    int before = dev.Regions.Count;
                    var lastBefore = before > 0 ? dev.Regions[before - 1].Length : 0;
                    var t = Stopwatch.StartNew();
                    dev.Read(pos, buf, n);
                    double secs = t.Elapsed.TotalSeconds;
                    // Só entra na estatística de velocidade o trecho lido de verdade e sem erro (pulos e erros distorcem).
                    bool clean = dev.Regions.Count == before && (before == 0 || dev.Regions[before - 1].Length == lastBefore);
                    Spread(pos, n, len, (c, part) => { touched[c] = true; if (clean) { cellBytes[c] += part; cellSecs[c] += secs * part / n; } });
                    pos += n;
                    double f = pos / (double)len;
                    progress?.Invoke(string.Format("Lendo: {0} de {1} · {2}", GbShort(pos), GbShort(len), Mbs(pos / Math.Max(0.001, sw.Elapsed.TotalSeconds))), f);
                    if (dev.GaveUpAt >= 0) break;
                }
            }
            catch (OperationCanceledException) { cancelled = true; }
            res.Elapsed = sw.Elapsed;
            res.Cancelled = cancelled;

            var speeds = new List<double>();
            for (int c = 0; c < Cells; c++) if (cellBytes[c] > 0 && cellSecs[c] > 0) speeds.Add(cellBytes[c] / cellSecs[c]);
            speeds.Sort();
            double med = speeds.Count > 0 ? speeds[speeds.Count / 2] : 0;
            for (int c = 0; c < Cells; c++)
            {
                long a = len * c / Cells, b = len * (c + 1) / Cells;
                if (!touched[c]) { res.Map[c] = CellState.NaoTestado; continue; }
                bool unreadable = dev.Regions.Any(r => r.Kind == ResilientDevice.RegionKind.Ilegivel && r.Offset < b && a < r.Offset + r.Length);
                bool skipped = dev.Regions.Any(r => r.Kind != ResilientDevice.RegionKind.Ilegivel && r.Offset <= a && b <= r.Offset + r.Length);
                if (unreadable) res.Map[c] = CellState.ErroLeitura;
                else if (skipped) res.Map[c] = CellState.NaoTestado;
                else if (cellBytes[c] == 0 || cellSecs[c] <= 0) res.Map[c] = CellState.Ok;
                else if (med > 0 && cellBytes[c] / cellSecs[c] < med * 0.3) res.Map[c] = CellState.Lento;
                else res.Map[c] = CellState.Ok;
            }
            // Média só dos trechos lidos sem erro, como a mínima e a máxima (o tempo gasto com erros não é velocidade).
            double avg = cellSecs.Sum() > 0 ? cellBytes.Sum() / cellSecs.Sum() : 0;
            res.Details.Add("lidos " + GbShort(Math.Min(pos, len)) + " de " + GbShort(len));
            if (speeds.Count > 0) res.Details.Add("velocidade de leitura: média " + Mbs(avg) + " · mínima " + Mbs(speeds[0]) + " · máxima " + Mbs(speeds[speeds.Count - 1]));
            int slow = res.Count(CellState.Lento);
            if (slow > 0) res.Details.Add(slow + " de " + Cells + " trechos lêem a menos de 30% da velocidade normal");
            string prob = dev.Summary();
            if (prob.Length > 0) res.Details.Add(prob);

            if (dev.GaveUpAt >= 0)
            {
                res.Level = 2;
                res.RealCapacity = dev.GaveUpAt;
                res.Verdict = "COM DEFEITO OU FALSIFICADO: parou de responder em " + GbShort(dev.GaveUpAt) + " de " + GbShort(len);
            }
            else if (dev.Bytes(ResilientDevice.RegionKind.Ilegivel) > 0) { res.Level = 2; res.Verdict = "COM DEFEITO: há trechos que não podem ser lidos"; }
            else if (slow > Cells / 10) { res.Level = 1; res.Verdict = "ATENÇÃO: tudo foi lido, mas há muitos trechos lentos (memória desgastada)"; }
            else if (cancelled) { res.Level = 1; res.Verdict = "Interrompido: sem problemas até a parada"; }
            else { res.Level = 0; res.Verdict = "SAUDÁVEL: todo o dispositivo foi lido sem erros"; }
            if (dev.Reconnects > 0 && res.Level < 1) { res.Level = 1; res.Verdict = "ATENÇÃO: tudo foi lido, mas o dispositivo desconectou " + dev.Reconnects + " vez(es)"; }
            return res;
        }

        // ------------------------------------------------------------------ teste completo (APAGA)
        /// <summary>
        /// Grava o dispositivo inteiro com dados únicos por setor (número do setor + código da sessão + dados pseudoaleatórios)
        /// e depois relê tudo conferindo setor a setor. Aponta a capacidade real (até onde os dados conferem), setores com
        /// defeito, endereços repetidos e as velocidades de gravação e leitura.
        /// </summary>
        public static Result Full(IBlockDevice dev, Action<string, double> progress, CancellationToken ct)
        {
            var res = new Result { Test = "Teste completo de gravação e leitura (apaga o dispositivo)", Reported = dev.Length };
            var sw = Stopwatch.StartNew();
            int ss = dev.SectorSize;
            long len = dev.Length / ss * ss;
            var rnd = new Random();
            long nonce = ((long)rnd.Next() << 32) | (uint)rnd.Next();
            var buf = new byte[FullChunk];
            var basis = new byte[FullChunk];
            new Random(unchecked((int)nonce)).NextBytes(basis);
            long written = 0;
            string writeStop = null;
            var writeErrCells = new HashSet<int>();
            bool cancelled = false;
            var tw = Stopwatch.StartNew();
            long badWriteBytes = 0;
            try
            {
                for (long pos = 0; pos < len; pos += FullChunk)
                {
                    ct.ThrowIfCancellationRequested();
                    int n = (int)Math.Min(FullChunk, len - pos);
                    Fill(buf, n, pos, ss, nonce, basis);
                    try { dev.Write(pos, buf, n); }
                    catch (IOException ex)
                    {
                        var e = ErrorClass.Classify(ex.Message);
                        Spread(pos, n, len, (cc, part) => writeErrCells.Add(cc));
                        badWriteBytes += n;
                        if (e.Kind == ErrorKind.ReaderLost || e.Kind == ErrorKind.NoResponse) { writeStop = "a gravação parou em " + GbShort(pos) + ": " + e.Title + " (" + ex.Message + ")"; written = pos; break; }
                    }
                    written = pos + n;
                    progress?.Invoke(string.Format("Gravando: {0} de {1} · {2}", GbShort(written), GbShort(len), Mbs(written / Math.Max(0.001, tw.Elapsed.TotalSeconds))), written / (double)len * 0.5);
                }
                try { dev.Flush(); } catch (IOException) { }
            }
            catch (OperationCanceledException) { cancelled = true; }
            double wSecs = tw.Elapsed.TotalSeconds;

            long okBytes = 0, badSectors = 0, aliasSectors = 0, readErrBytes = 0, firstBad = -1;
            var cellBad = new int[Cells];
            var cellTotal = new int[Cells];
            var tr = Stopwatch.StartNew();
            long readEnd = written;
            if (!cancelled)
            {
                var exp = new byte[FullChunk];
                try
                {
                    for (long pos = 0; pos < readEnd; pos += FullChunk)
                    {
                        ct.ThrowIfCancellationRequested();
                        int n = (int)Math.Min(FullChunk, readEnd - pos);
                        var unread = new bool[(n + ResilientDevice.PieceSize - 1) / ResilientDevice.PieceSize];
                        bool stop = false;
                        try { dev.Read(pos, buf, n); }
                        catch (IOException ex)
                        {
                            var e = ErrorClass.Classify(ex.Message);
                            if (e.Kind == ErrorKind.ReaderLost || e.Kind == ErrorKind.NoResponse) { res.Details.Add("a leitura parou em " + GbShort(pos) + ": " + e.Title); readEnd = pos; break; }
                            // localiza o defeito em peças de 64 KB
                            var piece = new byte[ResilientDevice.PieceSize];
                            for (int p = 0; p < n; p += ResilientDevice.PieceSize)
                            {
                                int m = Math.Min(ResilientDevice.PieceSize, n - p);
                                try { dev.Read(pos + p, piece, m); Buffer.BlockCopy(piece, 0, buf, p, m); }
                                catch (IOException pex)
                                {
                                    unread[p / ResilientDevice.PieceSize] = true;
                                    readErrBytes += m;
                                    Spread(pos + p, m, len, (cc, part) => { cellBad[cc] += (int)(part / ss); cellTotal[cc] += (int)(part / ss); });
                                    if (firstBad < 0 || pos + p < firstBad) firstBad = pos + p;
                                    var pe = ErrorClass.Classify(pex.Message);
                                    if (pe.Kind == ErrorKind.ReaderLost || pe.Kind == ErrorKind.NoResponse) { stop = true; break; }
                                }
                            }
                            if (stop) { res.Details.Add("a leitura parou em " + GbShort(pos) + ": o dispositivo travou"); readEnd = pos; break; }
                        }
                        Fill(exp, n, pos, ss, nonce, basis);
                        for (int o = 0; o < n; o += ss)
                        {
                            if (unread[o / ResilientDevice.PieceSize]) continue;
                            int c = (int)Math.Min(Cells - 1, (pos + o) * Cells / len);
                            cellTotal[c]++;
                            if (Eq(buf, o, exp, o, ss)) { okBytes += ss; continue; }
                            badSectors++; cellBad[c]++;
                            if (firstBad < 0) firstBad = pos + o;
                            if (BitConverter.ToInt64(buf, o + 8) == nonce && BitConverter.ToInt64(buf, o) != (pos + o) / ss) aliasSectors++;
                        }
                        double done = (pos + n) / (double)Math.Max(1, readEnd);
                        progress?.Invoke(string.Format("Conferindo: {0} de {1} · {2}", GbShort(pos + n), GbShort(readEnd), Mbs((pos + n) / Math.Max(0.001, tr.Elapsed.TotalSeconds))), 0.5 + done * 0.5);
                    }
                }
                catch (OperationCanceledException) { cancelled = true; }
            }
            double rSecs = tr.Elapsed.TotalSeconds;
            res.Elapsed = sw.Elapsed;
            res.Cancelled = cancelled;

            for (int c = 0; c < Cells; c++)
            {
                long a = len * c / Cells;
                if (writeErrCells.Contains(c)) res.Map[c] = CellState.ErroGravacao;
                else if (cellTotal[c] == 0) res.Map[c] = a < written ? CellState.NaoTestado : (writeStop != null ? CellState.SemArmazenamento : CellState.NaoTestado);
                else if (cellBad[c] == 0) res.Map[c] = CellState.Ok;
                else res.Map[c] = CellState.SemArmazenamento;
            }
            res.Details.Add("gravados " + GbShort(written) + " de " + GbShort(len) + (wSecs > 0 && written > 0 ? " · velocidade de gravação " + Mbs(written / wSecs) : ""));
            if (!cancelled) res.Details.Add("conferidos " + GbShort(readEnd) + (rSecs > 0 && readEnd > 0 ? " · velocidade de leitura " + Mbs(readEnd / rSecs) : ""));
            if (!cancelled || okBytes > 0) res.Details.Add("dados corretos: " + GbShort(okBytes));
            else res.Details.Add("interrompido antes da conferência: nada foi conferido");
            if (badSectors > 0) res.Details.Add(badSectors.ToString("#,0", Pt) + " setor(es) com dados errados (" + GbShort(badSectors * ss) + "), o primeiro em " + GbShort(firstBad));
            if (aliasSectors > 0) res.Details.Add(aliasSectors.ToString("#,0", Pt) + " setor(es) devolveram o dado de outro setor (endereços repetidos)");
            if (readErrBytes > 0) res.Details.Add(GbShort(readErrBytes) + " com erro de leitura");
            if (badWriteBytes > 0) res.Details.Add(GbShort(badWriteBytes) + " com erro de gravação");
            if (writeStop != null) res.Details.Add(writeStop);

            if (cancelled) { res.Level = 1; res.Verdict = "Interrompido: o dispositivo ficou apagado parcialmente; formate antes de usar"; return res; }
            long badTotal = badSectors * ss + readErrBytes + badWriteBytes + (writeStop != null ? len - written : 0);
            if (badTotal == 0) { res.Level = 0; res.Verdict = "SAUDÁVEL: " + GbShort(okBytes) + " gravados e conferidos sem nenhum erro"; return res; }
            // Falsificado: só uma fração guarda dados (o resto some ou repete endereços). Capacidade real ≈ o que confere.
            res.Level = 2;
            if (okBytes < len * 0.95 && (aliasSectors > 0 || badTotal > len * 0.05))
            {
                res.RealCapacity = okBytes;
                res.Verdict = "FALSIFICADO: só " + GbShort(okBytes) + " dos " + GbShort(len) + " informados guardam dados de verdade"
                              + (aliasSectors > 0 ? " (endereços repetidos)" : "");
            }
            else res.Verdict = "COM DEFEITO: " + GbShort(badTotal) + " com erro na memória";
            return res;
        }

        /// <summary>
        /// Dados únicos por setor: número do setor e código da sessão no início; o resto vem de um bloco pseudoaleatório
        /// da sessão (rápido de gerar). Dado perdido, zerado ou vindo de outro setor não confere.
        /// </summary>
        private static void Fill(byte[] b, int n, long pos, int ss, long nonce, byte[] basis)
        {
            Buffer.BlockCopy(basis, 0, b, 0, n);
            var nb = BitConverter.GetBytes(nonce);
            for (int o = 0; o < n; o += ss)
            {
                Buffer.BlockCopy(BitConverter.GetBytes((pos + o) / ss), 0, b, o, 8);
                Buffer.BlockCopy(nb, 0, b, o + 8, 8);
            }
        }

        private static bool Eq(byte[] a, int ao, byte[] b, int bo, int n)
        {
            for (int i = 0; i < n; i++) if (a[ao + i] != b[bo + i]) return false;
            return true;
        }
    }
}

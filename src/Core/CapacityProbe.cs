using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;

namespace GravadorSD.Core
{
    /// <summary>
    /// Teste de capacidade real, no modelo do f3probe (pacote F3): em vez de gravar o dispositivo inteiro, grava blocos
    /// que se identificam sozinhos (posição + código da sessão) espalhados pela capacidade informada, esvazia o cache do
    /// dispositivo gravando uma área grande no começo (que existe de verdade em qualquer falsificado), pede para retirar e
    /// recolocar o dispositivo (sem energia nenhum cache sobrevive) e relê. A fronteira entre o último bloco certo e o
    /// primeiro errado é refinada numa segunda rodada com blocos só nesse intervalo: a capacidade real sai com precisão
    /// de um bloco (64 KB).
    ///
    /// Preserva os dados, como o modo padrão do f3probe: tudo o que vai ser sobrescrito é copiado antes para um arquivo
    /// no computador (gravado e descarregado no disco antes da primeira gravação no dispositivo) e devolvido no fim —
    /// também se o teste for interrompido. Na área que não existe (falsificado), o conteúdo "original" já era lixo e a
    /// devolução não tem como conferir.
    /// </summary>
    public static partial class HealthCheck
    {
        public const int ProbeBlock = 64 * 1024;
        public const int FineProbes = 512;
        private static readonly byte[] CapMagic = Encoding.ASCII.GetBytes("MBCAPA01");

        private enum Probe { Unknown, Own, Alias, Garbage, ReadError, WriteError }

        // Resultado da conferência da área de esvaziar o cache (início do trecho de 4 MB → certo?), da rodada mais recente.
        [ThreadStatic] private static Dictionary<long, bool> _flushChecked;
        private static Dictionary<long, bool> FlushChecked { get { return _flushChecked ?? (_flushChecked = new Dictionary<long, bool>()); } }

        /// <summary>Área usada para esvaziar o cache: começa em 32 MB (ou 1/8 da capacidade) e tem até 128 MB.</summary>
        public static void FlushRegion(long length, out long start, out long size)
        {
            start = Math.Min(32L << 20, length / 8);
            start -= start % ProbeBlock;
            size = Math.Min(128L << 20, Math.Max(ProbeBlock, length / 8));
            size -= size % ProbeBlock;
            if (start + size > length) size = Math.Max(0, (length - start) / ProbeBlock * ProbeBlock);
        }

        /// <summary>Posições da primeira rodada: as do teste rápido (grade em potência de 2 + espalhadas) mais uma no meio
        /// de cada quadro do mapa, fora da área de esvaziar o cache, sempre com o último bloco.</summary>
        public static long[] CoarseOffsets(long length, int sector)
        {
            long fs, fz;
            FlushRegion(length, out fs, out fz);
            var set = new SortedSet<long>(QuickOffsets(length, sector));
            long span = Math.Max(0, length - ProbeBlock);
            // Um bloco no meio de cada um dos 576 quadros do mapa: nenhum quadro fica sem teste.
            for (int i = 0; i < Cells; i++)
            {
                long at = (long)((i + 0.5) * length / Cells);
                at -= at % ProbeBlock;
                set.Add(Math.Min(at, span - span % sector));
            }
            long last = (length - ProbeBlock) / sector * sector;
            if (last >= 0) set.Add(last);
            return NoOverlap(set.Where(o => o >= 0 && o + ProbeBlock <= length && (o + ProbeBlock <= fs || o >= fs + fz)));
        }

        /// <summary>Blocos de teste não podem se sobrepor: um apagaria parte do outro e pareceria defeito.</summary>
        private static long[] NoOverlap(IEnumerable<long> sorted)
        {
            var r = new List<long>();
            foreach (var o in sorted) if (r.Count == 0 || o >= r[r.Count - 1] + ProbeBlock) r.Add(o);
            return r.ToArray();
        }

        /// <summary>
        /// Teste de capacidade real. <paramref name="open"/> abre (de novo) o dispositivo para gravação e confere que é
        /// o mesmo (número de série e tamanho), mesmo que o Windows tenha trocado o número do disco.
        /// <paramref name="replug"/> é chamado com o dispositivo fechado; devolve true quando ele foi retirado e
        /// recolocado, false se a etapa foi pulada (então o teste confia só no esvaziamento do cache).
        /// </summary>
        public static Result Capacity(Func<IBlockDevice> open, Func<int, CancellationToken, bool> replug, string backupPath,
                                      Action<string, double> progress, CancellationToken ct)
        {
            var sw = Stopwatch.StartNew();
            var res = new Result { Test = "Teste de capacidade real (preserva os dados)" };
            FlushChecked.Clear();
            IBlockDevice dev = open();
            long len = dev.Length;
            int ss = Math.Max(512, dev.SectorSize);
            res.Reported = len;
            if (len < 4L * ProbeBlock) throw new IOException("Dispositivo pequeno demais para o teste.");

            long fs, fz;
            FlushRegion(len, out fs, out fz);
            var probes = new SortedDictionary<long, Probe>();          // resultado final de cada bloco
            var restoreIndex = new List<Tuple<long, long, int>>();     // (posição no dispositivo, posição no arquivo, tamanho)
            int oldSectors = 0, replugs = 0, cacheMasked = 0;
            bool cancelled = false, scattered = false, wrapped = false;
            long realCap = -1, boundaryGap = 0;
            Exception fatal = null;
            var rnd = new Random();

            Directory.CreateDirectory(Path.GetDirectoryName(backupPath));
            var bk = new FileStream(backupPath, FileMode.Create, FileAccess.ReadWrite, FileShare.None, 1 << 20, FileOptions.WriteThrough);
            try
            {
                try
                {
                    // ---------------------------------------------------------------- rodada 1: blocos espalhados
                    long[] coarse = CoarseOffsets(len, ss);
                    BackupBlocks(dev, coarse, bk, restoreIndex, ref oldSectors, res, p => progress?.Invoke("Guardando cópia de segurança das posições de teste…", p * 0.08), ct);
                    BackupFlush(dev, fs, fz, bk, restoreIndex, ref oldSectors, p => progress?.Invoke("Guardando cópia de segurança da área de esvaziar o cache…", 0.08 + p * 0.07), ct);
                    bk.Flush(true);

                    long nonce1 = ((long)rnd.Next() << 32) | (uint)rnd.Next();
                    var alias1 = new Dictionary<long, long>();
                    var r1 = Round(ref dev, open, replug, 1, coarse, nonce1, fs, fz, len, ss, res, ref replugs, ref cacheMasked, alias1,
                                   (m, p) => progress?.Invoke(m, 0.15 + p * 0.40), ct);
                    foreach (var kv in r1) probes[kv.Key] = kv.Value;

                    long lastGood, firstBad;
                    if (alias1.Count > 0)
                    {
                        // Endereço que "dá a volta": o bloco gravado em q aparece em p (q = p + k·real). A menor distância
                        // entre os pares é o tamanho real. Abaixo dele a memória existe (o bloco só foi sobrescrito pelo
                        // apelido de cima); dali para cima nada existe de verdade.
                        long d = alias1.Min(kv => Math.Abs(kv.Value - kv.Key));
                        realCap = d - d % ss;
                        wrapped = true;
                        foreach (var k in probes.Keys.ToList())
                        {
                            if (k + ProbeBlock > realCap) probes[k] = Probe.Alias;
                            else if (probes[k] == Probe.Alias) probes[k] = Probe.Own;
                        }
                        Boundary(probes, out lastGood, out firstBad, out scattered);
                    }
                    else Boundary(probes, out lastGood, out firstBad, out scattered);
                    if (wrapped) { }
                    else if (firstBad < 0) realCap = len;
                    else if (!scattered && lastGood >= 0 && firstBad - lastGood > ProbeBlock)
                    {
                        // ---------------------------------------------------------------- rodada 2: refina a fronteira
                        // Blocos colados (passo de no mínimo 64 KB) entre o último certo e o primeiro errado.
                        long a = lastGood + ProbeBlock, b = firstBad - ProbeBlock;
                        long step = Math.Max(ProbeBlock, (b - a) / (FineProbes - 1));
                        step = (step + ss - 1) / ss * ss;
                        var fine = new List<long>();
                        for (long at = a; at <= b && fine.Count < FineProbes; at += step) fine.Add(at);
                        var fineArr = NoOverlap(fine);
                        if (fineArr.Length > 0)
                        {
                            BackupBlocks(dev, fineArr, bk, restoreIndex, ref oldSectors, res, p => progress?.Invoke("Guardando cópia de segurança (segunda rodada)…", 0.55 + p * 0.03), ct);
                            bk.Flush(true);
                            long nonce2 = ((long)rnd.Next() << 32) | (uint)rnd.Next();
                            var r2 = Round(ref dev, open, replug, 2, fineArr, nonce2, fs, fz, len, ss, res, ref replugs, ref cacheMasked, new Dictionary<long, long>(),
                                           (m, p) => progress?.Invoke(m, 0.58 + p * 0.27), ct);
                            foreach (var kv in r2) probes[kv.Key] = kv.Value;
                        }
                        bool sc2;
                        Boundary(probes, out lastGood, out firstBad, out sc2);
                        scattered |= sc2;
                        if (!scattered && lastGood >= 0) { realCap = lastGood + ProbeBlock; boundaryGap = firstBad - realCap; }
                    }
                    else if (!scattered && lastGood >= 0) { realCap = lastGood + ProbeBlock; boundaryGap = firstBad - realCap; }
                    else if (!scattered && lastGood < 0) realCap = 0;

                }
                catch (OperationCanceledException) { cancelled = true; }
                catch (Exception ex)
                {
                    fatal = ex;
                    var fk = ErrorClass.Classify(ex.Message).Kind;
                    if (dev != null && (fk == ErrorKind.ReaderLost || fk == ErrorKind.NoResponse)) { try { (dev as IDisposable)?.Dispose(); } catch { } dev = null; }
                }

                // ---------------------------------------------------------------- devolve o conteúdo original
                int restored = 0, notRestored = 0, skippedFake = 0;
                bool canRestore = true;
                if (dev == null)
                {
                    try { dev = open(); }
                    catch (Exception ex) { canRestore = false; res.Details.Add("não foi possível reabrir o dispositivo para devolver o conteúdo: " + ex.Message); }
                }
                if (canRestore && restoreIndex.Count > 0)
                {
                    // Ordem: primeiro os blocos da área que não guarda dados (num falsificado que "dá a volta", gravar
                    // neles cai em cima da área real), depois os blocos bons e por último a área de esvaziar o cache.
                    Func<long, bool> fake = o => realCap >= 0 && o >= realCap;
                    var order = restoreIndex.Where(t => t.Item3 == ProbeBlock && fake(t.Item1)).OrderByDescending(t => t.Item1)
                        .Concat(restoreIndex.Where(t => t.Item3 == ProbeBlock && !fake(t.Item1)))
                        .Concat(restoreIndex.Where(t => t.Item3 != ProbeBlock)).ToList();
                    var buf = new byte[4 << 20];
                    var back = new byte[4 << 20];
                    for (int i = 0; i < order.Count; i++)
                    {
                        var t = order[i];
                        progress?.Invoke("Devolvendo o conteúdo original…", 0.85 + 0.15 * i / order.Count);
                        bk.Position = t.Item2;
                        ReadExact(bk, buf, t.Item3);
                        try
                        {
                            dev.Write(t.Item1, buf, t.Item3);
                            dev.Flush();
                            if (fake(t.Item1)) { skippedFake++; continue; }     // área inexistente: não tem como conferir
                            dev.Read(t.Item1, back, t.Item3);
                            if (Eq(buf, 0, back, 0, t.Item3)) restored++; else notRestored++;
                        }
                        catch (IOException ex)
                        {
                            if (fake(t.Item1)) { skippedFake++; continue; }
                            notRestored++;
                            var k = ErrorClass.Classify(ex.Message).Kind;
                            if (k == ErrorKind.ReaderLost || k == ErrorKind.NoResponse) { notRestored += order.Count - i - 1; break; }
                        }
                    }
                }
                bk.Dispose();
                bk = null;
                bool allRestored = canRestore && notRestored == 0;
                if (allRestored) { try { File.Delete(backupPath); } catch { } }

                // ---------------------------------------------------------------- resultado
                res.RealCapacity = realCap >= 0 && realCap < len ? realCap : -1;
                res.Cancelled = cancelled;
                FillMap(res, probes, len, realCap, scattered);
                int flushBad = FlushChecked.Count(kv => !kv.Value);
                foreach (var kv in FlushChecked)
                    for (long p = kv.Key; p < kv.Key + (4 << 20) && p < fs + fz; p += Math.Max(1, len / Cells))
                    {
                        int c = (int)Math.Min(Cells - 1, p * Cells / len);
                        if (res.Map[c] == CellState.NaoTestado || res.Map[c] == CellState.Ok) res.Map[c] = kv.Value ? CellState.Ok : CellState.SemArmazenamento;
                    }
                if (flushBad > 0) { scattered = true; res.Details.Add(flushBad + " trecho(s) de 4 MB do começo do dispositivo não guardaram os dados gravados"); }
                int own = probes.Count(p => p.Value == Probe.Own), bad = probes.Count - own;
                int alias = probes.Count(p => p.Value == Probe.Alias), rerr = probes.Count(p => p.Value == Probe.ReadError), werr = probes.Count(p => p.Value == Probe.WriteError);

                res.Details.Add(string.Format("{0} blocos de 64 KB testados: {1} guardaram os dados certos", probes.Count, own));
                if (alias > 0) res.Details.Add(alias + " bloco(s) devolveram o dado de outra posição (endereço repetido)");
                if (rerr > 0) res.Details.Add(rerr + " bloco(s) com erro de leitura");
                if (werr > 0) res.Details.Add(werr + " bloco(s) com erro de gravação");
                if (bad - alias - rerr - werr > 0) res.Details.Add((bad - alias - rerr - werr) + " bloco(s) devolveram dados perdidos (zeros ou lixo)");
                res.Details.Add(replugs > 0 ? "o dispositivo foi retirado e recolocado antes da conferência (" + replugs + " vez(es)): nenhum cache interno pode ter respondido no lugar da memória"
                                            : "a etapa de retirar e recolocar foi pulada: a conferência confiou no esvaziamento do cache (" + GbShort(fz) + " gravados no começo)");
                if (cacheMasked > 0) res.Details.Add(cacheMasked + " bloco(s) pareciam certos antes de retirar o dispositivo e estavam errados depois: ele tem cache que esconde a falta de memória");
                if (oldSectors > 0) res.Details.Add(oldSectors + " setor(es) já estavam ilegíveis antes do teste e voltaram como zeros");
                if (restoreIndex.Count > 0)
                    res.Details.Add(allRestored ? "conteúdo original devolvido e conferido (" + restored + " trecho(s)" + (skippedFake > 0 ? "; " + skippedFake + " na área que não existe, sem como conferir" : "") + ")"
                                                : "ATENÇÃO: " + notRestored + " trecho(s) não puderam ser devolvidos; a cópia de segurança ficou em " + backupPath);

                if (fatal != null)
                {
                    var e = ErrorClass.Classify(fatal.Message);
                    res.Level = 2;
                    res.Verdict = "Teste interrompido por erro: " + e.Title + " – " + fatal.Message;
                }
                else if (cancelled)
                {
                    res.Level = 1;
                    res.Verdict = "Interrompido: o conteúdo original foi devolvido" + (allRestored ? "" : " em parte (veja os detalhes)");
                }
                else if (realCap == 0)
                {
                    res.Level = 2;
                    res.Verdict = "COM DEFEITO: nem o começo do dispositivo guarda os dados";
                }
                else if (scattered)
                {
                    res.Level = 2;
                    res.Verdict = "COM DEFEITO: há blocos que não guardam os dados espalhados pela memória – não dá para definir uma capacidade útil";
                }
                else if (realCap >= 0 && realCap < len)
                {
                    res.Level = 2;
                    string kind = wrapped ? " (o endereço \"dá a volta\": gravar depois do limite apaga o começo)" : " (o que passa do limite é perdido)";
                    res.Verdict = "FALSIFICADO: capacidade real " + GravadorSD.Core.Fmt.Bytes(realCap) + " de " + GravadorSD.Core.Fmt.Bytes(len) + " informados" + kind;
                    res.Details.Insert(0, "capacidade real: " + Gb(realCap) + " (precisão de " + (boundaryGap <= ProbeBlock ? "64 KB" : GbShort(boundaryGap + ProbeBlock)) + ")");
                }
                else
                {
                    res.Level = 0;
                    res.Verdict = "SAUDÁVEL: capacidade real = capacidade informada (" + GravadorSD.Core.Fmt.Bytes(len) + ")";
                    res.Details.Insert(0, "capacidade real: " + Gb(len) + " – todos os blocos, do começo ao último, guardaram os dados");
                }
            }
            finally
            {
                if (bk != null) bk.Dispose();
                if (dev != null) { try { dev.Flush(); } catch { } }
                (dev as IDisposable)?.Dispose();
                res.Elapsed = sw.Elapsed;
            }
            return res;
        }

        /// <summary>Uma rodada: grava os blocos (ordem aleatória), esvazia o cache, relê, pede retirar/recolocar e relê.</summary>
        private static Dictionary<long, Probe> Round(ref IBlockDevice dev, Func<IBlockDevice> open, Func<int, CancellationToken, bool> replug, int round,
                                                     long[] offs, long nonce, long fs, long fz, long len, int ss, Result res,
                                                     ref int replugs, ref int cacheMasked, Dictionary<long, long> aliasTo,
                                                     Action<string, double> progress, CancellationToken ct)
        {
            var state = new Dictionary<long, Probe>();
            var blk = new byte[ProbeBlock];
            var order = Shuffle(offs.Length, new Random());
            for (int i = 0; i < order.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                long at = offs[order[i]];
                progress?.Invoke("Gravando os blocos de teste…", 0.35 * i / order.Length);
                MakeProbe(blk, at, nonce);
                try { dev.Write(at, blk, ProbeBlock); }
                catch (IOException ex)
                {
                    var k = ErrorClass.Classify(ex.Message).Kind;
                    if (k == ErrorKind.ReaderLost || k == ErrorKind.NoResponse) throw;
                    state[at] = Probe.WriteError;
                }
            }
            // Esvazia o cache: grava a área do começo com outro conteúdo.
            var big = new byte[4 << 20];
            new Random((int)nonce).NextBytes(big);
            for (long p = 0; p < fz; p += big.Length)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke("Esvaziando o cache do dispositivo…", 0.35 + 0.35 * p / Math.Max(1, fz));
                int n = (int)Math.Min(big.Length, fz - p);
                dev.Write(fs + p, big, n);
            }
            dev.Flush();

            // Leitura antes de retirar: só para saber se um cache escondia algo.
            var aliasBefore = new Dictionary<long, long>();
            var before = Check(dev, offs, nonce, state, aliasBefore, ct, p => progress?.Invoke("Conferindo…", 0.70 + 0.1 * p));

            bool did = false;
            if (replug != null)
            {
                progress?.Invoke("Retire e recoloque o dispositivo…", 0.80);
                dev.Flush();
                (dev as IDisposable)?.Dispose();
                dev = null;
                did = replug(round, ct);
                dev = open();
                if (did) replugs++;
            }
            var aliasAfter = new Dictionary<long, long>();
            var after = did ? Check(dev, offs, nonce, state, aliasAfter, ct, p => progress?.Invoke("Conferindo depois de recolocar…", 0.80 + 0.15 * p)) : before;
            // A área de esvaziar o cache também é conferida: ela é memória real e precisa guardar o que foi gravado.
            var got = new byte[big.Length];
            for (long p = 0; p < fz; p += big.Length)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke("Conferindo a área de esvaziar o cache…", 0.95 + 0.05 * p / Math.Max(1, fz));
                int n = (int)Math.Min(big.Length, fz - p);
                bool ok;
                try { dev.Read(fs + p, got, n); ok = Eq(big, 0, got, 0, n); }
                catch (IOException ex)
                {
                    var k = ErrorClass.Classify(ex.Message).Kind;
                    if (k == ErrorKind.ReaderLost || k == ErrorKind.NoResponse) throw;
                    ok = false;
                }
                FlushChecked[fs + p] = ok;
            }
            foreach (var kv in did ? aliasAfter : aliasBefore) aliasTo[kv.Key] = kv.Value;
            foreach (var kv in after)
                if (kv.Value != Probe.Own && before.ContainsKey(kv.Key) && before[kv.Key] == Probe.Own) cacheMasked++;
            return after;
        }

        private static Dictionary<long, Probe> Check(IBlockDevice dev, long[] offs, long nonce, Dictionary<long, Probe> writeState, Dictionary<long, long> aliasTo,
                                                     CancellationToken ct, Action<double> progress)
        {
            var r = new Dictionary<long, Probe>();
            var exp = new byte[ProbeBlock];
            var got = new byte[ProbeBlock];
            var order = Shuffle(offs.Length, new Random());
            for (int i = 0; i < order.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                long at = offs[order[i]];
                progress?.Invoke(i / (double)order.Length);
                Probe w;
                if (writeState.TryGetValue(at, out w) && w == Probe.WriteError) { r[at] = w; continue; }
                IOException err;
                if (!TryReadBlock(dev, at, got, out err))
                {
                    var k = ErrorClass.Classify(err.Message).Kind;
                    if (k == ErrorKind.ReaderLost || k == ErrorKind.NoResponse) throw err;
                    r[at] = Probe.ReadError;
                    continue;
                }
                MakeProbe(exp, at, nonce);
                if (Eq(exp, 0, got, 0, ProbeBlock)) r[at] = Probe.Own;
                else if (Eq(got, 0, CapMagic, 0, 8) && BitConverter.ToInt64(got, 8) == nonce && BitConverter.ToInt64(got, 16) != at)
                {
                    r[at] = Probe.Alias;
                    aliasTo[at] = BitConverter.ToInt64(got, 16);
                }
                else r[at] = Probe.Garbage;
            }
            return r;
        }

        /// <summary>Bloco de teste: marca, código da sessão e posição no começo; o resto é pseudoaleatório a partir disso.</summary>
        private static void MakeProbe(byte[] b, long at, long nonce)
        {
            ulong x = ((ulong)nonce ^ ((ulong)at * 0x9E3779B97F4A7C15UL)) | 1UL;
            for (int i = 0; i < b.Length; i += 8)
            {
                x ^= x << 13; x ^= x >> 7; x ^= x << 17;
                ulong v = x;
                for (int j = 0; j < 8; j++) { b[i + j] = (byte)v; v >>= 8; }
            }
            Buffer.BlockCopy(CapMagic, 0, b, 0, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(nonce), 0, b, 8, 8);
            Buffer.BlockCopy(BitConverter.GetBytes(at), 0, b, 16, 8);
        }

        private static bool TryReadBlock(IBlockDevice dev, long at, byte[] buf, out IOException error)
        {
            error = null;
            for (int t = 0; t < 2; t++)
            {
                try { dev.Read(at, buf, ProbeBlock); return true; }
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

        /// <summary>Lê e guarda no arquivo o conteúdo atual dos blocos (setor por setor quando há trecho ilegível).</summary>
        private static void BackupBlocks(IBlockDevice dev, long[] offs, FileStream bk, List<Tuple<long, long, int>> index, ref int oldSectors,
                                         Result res, Action<double> progress, CancellationToken ct)
        {
            var b = new byte[ProbeBlock];
            int ss = Math.Max(512, dev.SectorSize);
            var one = new byte[ss];
            for (int i = 0; i < offs.Length; i++)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(i / (double)offs.Length);
                IOException err;
                if (!TryReadBlock(dev, offs[i], b, out err))
                {
                    var k = ErrorClass.Classify(err.Message).Kind;
                    if (k == ErrorKind.ReaderLost || k == ErrorKind.NoResponse) throw err;
                    for (int o = 0; o < ProbeBlock; o += ss)
                    {
                        try { dev.Read(offs[i] + o, one, ss); Buffer.BlockCopy(one, 0, b, o, ss); }
                        catch (IOException) { Array.Clear(b, o, ss); oldSectors++; }
                    }
                }
                index.Add(Tuple.Create(offs[i], bk.Position, ProbeBlock));
                bk.Write(b, 0, ProbeBlock);
            }
        }

        private static void BackupFlush(IBlockDevice dev, long fs, long fz, FileStream bk, List<Tuple<long, long, int>> index, ref int oldSectors,
                                        Action<double> progress, CancellationToken ct)
        {
            var b = new byte[4 << 20];
            int ss = Math.Max(512, dev.SectorSize);
            var one = new byte[ss];
            for (long p = 0; p < fz; p += b.Length)
            {
                ct.ThrowIfCancellationRequested();
                progress?.Invoke(p / (double)Math.Max(1, fz));
                int n = (int)Math.Min(b.Length, fz - p);
                try { dev.Read(fs + p, b, n); }
                catch (IOException ex)
                {
                    var k = ErrorClass.Classify(ex.Message).Kind;
                    if (k == ErrorKind.ReaderLost || k == ErrorKind.NoResponse) throw;
                    for (int o = 0; o < n; o += ss)
                    {
                        try { dev.Read(fs + p + o, one, ss); Buffer.BlockCopy(one, 0, b, o, ss); }
                        catch (IOException) { Array.Clear(b, o, ss); oldSectors++; }
                    }
                }
                index.Add(Tuple.Create(fs + p, bk.Position, n));
                bk.Write(b, 0, n);
            }
        }

        private static void ReadExact(Stream s, byte[] b, int n)
        {
            int got = 0;
            while (got < n)
            {
                int r = s.Read(b, got, n - got);
                if (r <= 0) throw new IOException("Cópia de segurança incompleta.");
                got += r;
            }
        }

        /// <summary>Último bloco certo antes do primeiro errado; "espalhado" = há bloco certo depois de um errado.</summary>
        private static void Boundary(SortedDictionary<long, Probe> probes, out long lastGood, out long firstBad, out bool scattered)
        {
            lastGood = -1; firstBad = -1; scattered = false;
            foreach (var kv in probes)
            {
                if (kv.Value == Probe.Own)
                {
                    if (firstBad >= 0) { scattered = true; return; }
                    lastGood = kv.Key;
                }
                else if (firstBad < 0) firstBad = kv.Key;
            }
        }

        private static void FillMap(Result res, SortedDictionary<long, Probe> probes, long len, long realCap, bool scattered)
        {
            var map = res.Map;
            for (int i = 0; i < Cells; i++) map[i] = CellState.NaoTestado;
            Func<long, int> cell = o => (int)Math.Min(Cells - 1, o * Cells / len);
            foreach (var kv in probes)
            {
                int c = cell(kv.Key);
                CellState s;
                switch (kv.Value)
                {
                    case Probe.Own: s = CellState.Ok; break;
                    case Probe.Alias: s = CellState.Duplicado; break;
                    case Probe.ReadError: s = CellState.ErroLeitura; break;
                    case Probe.WriteError: s = CellState.ErroGravacao; break;
                    default: s = CellState.SemArmazenamento; break;
                }
                if (map[c] == CellState.NaoTestado || map[c] == CellState.Ok) map[c] = s;
            }
            if (!scattered && realCap >= 0 && realCap < len)
            {
                bool wrap = probes.Any(p => p.Value == Probe.Alias);
                for (int i = 0; i < Cells; i++)
                    if ((long)i * len / Cells >= realCap && map[i] == CellState.NaoTestado) map[i] = wrap ? CellState.Duplicado : CellState.SemArmazenamento;
            }
        }
    }
}

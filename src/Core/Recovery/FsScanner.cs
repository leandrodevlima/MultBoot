using System;
using System.Collections.Generic;
using System.Text;
using System.Threading;

namespace GravadorSD.Core.Recovery
{
    /// <summary>
    /// Procura arquivos apagados (e, opcionalmente, existentes) nos sistemas de arquivos FAT12/16/32
    /// e exFAT do cartão, lendo as estruturas diretamente. Somente leitura.
    /// </summary>
    public static class FsScanner
    {
        public sealed class Result
        {
            public readonly List<RecoveredItem> Items = new List<RecoveredItem>();
            public readonly List<string> Volumes = new List<string>();
        }

        public static Result Scan(DeviceReader r, bool includeExisting, Action<string> status, CancellationToken ct)
        {
            var res = new Result();
            var vols = new List<VolRef>();
            foreach (long start in FindVolumes(r))
            {
                var v = Resolve(r, start);
                if (v != null && !vols.Exists(x => x.Start == v.Start)) vols.Add(v);
            }
            if (vols.Count == 0)
            {
                // Tabela de partições ou setor de boot danificado: procura setores de boot no início do cartão.
                if (status != null) status("Tabela de partições não encontrada; procurando o sistema de arquivos…");
                foreach (var v in DeepSearch(r, ct)) if (!vols.Exists(x => x.Start == v.Start)) vols.Add(v);
            }
            foreach (var vr in vols)
            {
                ct.ThrowIfCancellationRequested();
                long start = vr.Start;
                var bs = vr.Boot;
                string via = vr.FromBackup ? " — setor de boot danificado, usada a cópia de segurança" : "";
                try
                {
                    if (Bin.Match(bs, 3, "EXFAT   "))
                    {
                        var v = new ExFatVolume(r, start, bs);
                        res.Volumes.Add(string.Format("exFAT no setor {0} ({1}){2}", start / 512, Fmt.Bytes(v.VolumeBytes), via));
                        if (status != null) status("Lendo exFAT no setor " + start / 512 + "…");
                        v.Scan(res.Items, includeExisting, ct);
                    }
                    else
                    {
                        var v = FatVolume.TryOpen(r, start, bs);
                        if (v == null) continue;
                        res.Volumes.Add(string.Format("FAT{0} no setor {1} ({2}){3}", v.Bits, start / 512, Fmt.Bytes(v.VolumeBytes), via));
                        if (status != null) status("Lendo FAT" + v.Bits + " no setor " + start / 512 + "…");
                        v.Scan(res.Items, includeExisting, ct);
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { res.Volumes.Add("Volume no setor " + start / 512 + " ilegível: " + ex.Message); }
            }
            return res;
        }

        private sealed class VolRef
        {
            public long Start;
            public byte[] Boot;
            public bool FromBackup;
        }

        /// <summary>Confere o setor de boot em <paramref name="start"/>; se estiver danificado, tenta a cópia de segurança
        /// (setor 12 no exFAT, setor 6 no FAT32). Só aceita se a FAT estiver onde o boot indica.</summary>
        private static VolRef Resolve(DeviceReader r, long start)
        {
            if (start < 0) return null;
            var bs = r.ReadBytes(start, 512);
            if (bs.Length == 512 && FatAreaOk(r, start, bs)) return new VolRef { Start = start, Boot = bs };
            var b12 = r.ReadBytes(start + 12 * 512, 512);
            if (b12.Length == 512 && Bin.Match(b12, 3, "EXFAT   ") && FatAreaOk(r, start, b12)) return new VolRef { Start = start, Boot = b12, FromBackup = true };
            var b6 = r.ReadBytes(start + 6 * 512, 512);
            if (b6.Length == 512 && LooksLikeFatBoot(b6) && Bin.U16(b6, 22) == 0 && FatAreaOk(r, start, b6)) return new VolRef { Start = start, Boot = b6, FromBackup = true };
            return null;
        }

        private static bool FatAreaOk(DeviceReader r, long start, byte[] bs)
        {
            if (Bin.Match(bs, 3, "EXFAT   "))
            {
                if (bs[108] < 9 || bs[108] > 12 || bs[109] > 25) return false;
                long fat = start + ((long)Bin.U32(bs, 80) << bs[108]);
                var f = r.ReadBytes(fat, 8);
                return f.Length == 8 && Bin.U32(f, 0) == 0xFFFFFFF8 && Bin.U32(f, 4) == 0xFFFFFFFF;
            }
            if (!LooksLikeFatBoot(bs)) return false;
            long fatOff = start + (long)Bin.U16(bs, 14) * Bin.U16(bs, 11);
            var e = r.ReadBytes(fatOff, 4);
            return e.Length == 4 && e[0] == bs[21] && e[0] >= 0xF0 && e[1] == 0xFF;
        }

        private static List<VolRef> DeepSearch(DeviceReader r, CancellationToken ct)
        {
            var list = new List<VolRef>();
            long limit = Math.Min(r.Length, 256L << 20);
            var buf = new byte[1 << 20];
            for (long p = 0; p < limit; p += buf.Length)
            {
                ct.ThrowIfCancellationRequested();
                int n = r.Read(p, buf, 0, (int)Math.Min(buf.Length, limit - p));
                for (int o = 0; o + 512 <= n; o += 512)
                {
                    if (buf[o + 510] != 0x55 || buf[o + 511] != 0xAA) continue;
                    var sec = new byte[512];
                    Buffer.BlockCopy(buf, o, sec, 0, 512);
                    bool ex = Bin.Match(sec, 3, "EXFAT   ");
                    if (!ex && !LooksLikeFatBoot(sec)) continue;
                    long x = p + o;
                    if (list.Exists(v => x >= v.Start && x < v.Start + 32 * 512)) continue;
                    var v1 = Resolve(r, x) ?? Resolve(r, x - (ex ? 12 : 6) * 512);
                    if (v1 != null && !list.Exists(v => v.Start == v1.Start)) list.Add(v1);
                }
            }
            return list;
        }

        /// <summary>Início (em bytes) de cada volume: partições da MBR ou o setor 0 (sem tabela).</summary>
        public static List<long> FindVolumes(DeviceReader r)
        {
            var list = new List<long>();
            var mbr = r.ReadBytes(0, 512);
            if (mbr.Length < 512) return list;
            bool sector0IsBoot = Bin.Match(mbr, 3, "EXFAT   ") || LooksLikeFatBoot(mbr);
            if (mbr[510] == 0x55 && mbr[511] == 0xAA && !sector0IsBoot)
            {
                for (int i = 0; i < 4; i++)
                {
                    int o = 446 + i * 16;
                    byte type = mbr[o + 4];
                    uint lba = Bin.U32(mbr, o + 8), count = Bin.U32(mbr, o + 12);
                    if (type == 0 || lba == 0 || count == 0) continue;
                    if (type == 0x05 || type == 0x0F || type == 0x85)
                    {
                        // Partição estendida: percorre a cadeia de partições lógicas.
                        long ext = (long)lba * 512, cur = ext;
                        for (int guard = 0; guard < 64; guard++)
                        {
                            var ebr = r.ReadBytes(cur, 512);
                            if (ebr.Length < 512 || ebr[510] != 0x55 || ebr[511] != 0xAA) break;
                            uint l1 = Bin.U32(ebr, 446 + 8), c1 = Bin.U32(ebr, 446 + 12);
                            if (ebr[446 + 4] != 0 && c1 > 0) list.Add(cur + (long)l1 * 512);
                            uint l2 = Bin.U32(ebr, 462 + 8);
                            if (ebr[462 + 4] == 0 || l2 == 0) break;
                            cur = ext + (long)l2 * 512;
                        }
                        continue;
                    }
                    if ((long)lba * 512 < r.Length) list.Add((long)lba * 512);
                }
            }
            if (list.Count == 0) list.Add(0);
            return list;
        }

        internal static bool LooksLikeFatBoot(byte[] b)
        {
            if (b.Length < 512 || b[510] != 0x55 || b[511] != 0xAA) return false;
            int bps = Bin.U16(b, 11), spc = b[13], rsv = Bin.U16(b, 14), nf = b[16];
            if (bps != 512 && bps != 1024 && bps != 2048 && bps != 4096) return false;
            if (spc == 0 || (spc & (spc - 1)) != 0) return false;
            return rsv > 0 && nf >= 1 && nf <= 2 && (b[0] == 0xEB || b[0] == 0xE9);
        }

        // ------------------------------------------------------------------ FAT12/16/32
        private sealed class FatVolume
        {
            private readonly DeviceReader _r;
            private readonly long _base;
            public int Bits;
            private int _bps;
            private long _clusterBytes, _fatOff, _rootOff, _dataOff;
            private int _rootEntries;
            private uint _rootCluster, _clusterCount;
            private TableData _fat;  // primeira FAT (inteira até 64 MB; acima disso, lida sob demanda)
            public long VolumeBytes;

            private FatVolume(DeviceReader r, long start) { _r = r; _base = start; }

            public static FatVolume TryOpen(DeviceReader r, long start, byte[] b)
            {
                if (!LooksLikeFatBoot(b)) return null;
                var v = new FatVolume(r, start);
                v._bps = Bin.U16(b, 11);
                int spc = b[13], rsv = Bin.U16(b, 14), nf = b[16];
                v._rootEntries = Bin.U16(b, 17);
                long tot = Bin.U16(b, 19);
                if (tot == 0) tot = Bin.U32(b, 32);
                long fatSz = Bin.U16(b, 22);
                if (fatSz == 0) fatSz = Bin.U32(b, 36);
                if (tot == 0 || fatSz == 0) return null;
                long rootSecs = ((long)v._rootEntries * 32 + v._bps - 1) / v._bps;
                long dataSecs = tot - rsv - nf * fatSz - rootSecs;
                if (dataSecs <= 0) return null;
                v._clusterCount = (uint)(dataSecs / spc);
                v.Bits = v._clusterCount < 4085 ? 12 : v._clusterCount < 65525 ? 16 : 32;
                v._clusterBytes = (long)spc * v._bps;
                v._fatOff = start + (long)rsv * v._bps;
                v._rootOff = v._fatOff + nf * fatSz * v._bps;
                v._dataOff = v._rootOff + rootSecs * v._bps;
                v._rootCluster = v.Bits == 32 ? Bin.U32(b, 44) : 0;
                v.VolumeBytes = tot * v._bps;
                long fatBytes = fatSz * v._bps;
                v._fat = TableData.Read(r, v._fatOff, fatBytes);
                return v;
            }

            private uint Next(uint c)
            {
                if (_fat == null) return 0x0FFFFFFF;
                if (Bits == 32) { long o = (long)c * 4; return o + 4 <= _fat.Length ? _fat.U32(o) & 0x0FFFFFFF : 0x0FFFFFFF; }
                if (Bits == 16) { long o = (long)c * 2; return o + 2 <= _fat.Length ? _fat.U16(o) : 0xFFFFu; }
                long o12 = c + c / 2;
                if (o12 + 2 > _fat.Length) return 0xFFF;
                uint v = _fat.U16(o12);
                return (c & 1) != 0 ? v >> 4 : v & 0xFFF;
            }

            private bool IsEnd(uint v) { return Bits == 32 ? v >= 0x0FFFFFF8 : Bits == 16 ? v >= 0xFFF8 : v >= 0xFF8; }
            private bool Valid(uint c) { return c >= 2 && c < _clusterCount + 2; }
            private long ClusterOff(uint c) { return _dataOff + (long)(c - 2) * _clusterBytes; }

            private List<uint> Chain(uint first, long maxClusters)
            {
                var list = new List<uint>();
                var seen = new HashSet<uint>();
                uint c = first;
                while (Valid(c) && list.Count < maxClusters && seen.Add(c))
                {
                    list.Add(c);
                    uint n = Next(c);
                    if (IsEnd(n) || n == 0) break;
                    c = n;
                }
                return list;
            }

            private void AddExtents(RecoveredItem it, IList<uint> clusters, long size)
            {
                long left = size;
                int i = 0;
                while (i < clusters.Count && left > 0)
                {
                    int j = i;
                    while (j + 1 < clusters.Count && clusters[j + 1] == clusters[j] + 1) j++;
                    long len = Math.Min(left, (long)(j - i + 1) * _clusterBytes);
                    it.Extents.Add(new Extent(ClusterOff(clusters[i]), len));
                    left -= len;
                    i = j + 1;
                }
            }

            public void Scan(List<RecoveredItem> items, bool includeExisting, CancellationToken ct)
            {
                byte[] root = Bits == 32 ? ReadLiveDir(_rootCluster) : _r.ReadBytes(_rootOff, _rootEntries * 32);
                var visited = new HashSet<uint>();
                Walk(root, "", false, items, includeExisting, ct, 0, visited);
            }

            private byte[] ReadLiveDir(uint first)
            {
                var chain = Chain(first, 65536 * 32 / Math.Max(1, _clusterBytes) + 1);
                var data = new byte[chain.Count * _clusterBytes];
                for (int i = 0; i < chain.Count; i++) _r.Read(ClusterOff(chain[i]), data, (int)(i * _clusterBytes), (int)_clusterBytes);
                return data;
            }

            private byte[] ReadDeletedDir(uint first)
            {
                // Pasta apagada: a cadeia na FAT foi zerada; supõe clusters contíguos (até 1 MB).
                int n = (int)Math.Max(1, Math.Min(64, 1024 * 1024 / _clusterBytes));
                var data = new byte[n * _clusterBytes];
                int got = _r.Read(ClusterOff(first), data, 0, data.Length);
                if (got < data.Length) Array.Resize(ref data, got);
                return data;
            }

            private void Walk(byte[] dir, string path, bool parentDeleted, List<RecoveredItem> items, bool includeExisting, CancellationToken ct, int depth, HashSet<uint> visited)
            {
                if (depth > 32) return;
                ct.ThrowIfCancellationRequested();
                var lfnParts = new List<string>();
                byte lfnSum = 0;
                bool lfnValid = false;
                for (int off = 0; off + 32 <= dir.Length; off += 32)
                {
                    byte first = dir[off];
                    if (first == 0x00) break;
                    byte attr = dir[off + 11];
                    bool deleted = first == 0xE5;
                    if (attr == 0x0F)
                    {
                        // Entrada de nome longo (LFN): as partes vêm da última para a primeira.
                        byte seq = dir[off];
                        if (!deleted && (seq & 0x40) != 0) { lfnParts.Clear(); lfnValid = true; lfnSum = dir[off + 13]; }
                        else if (deleted && lfnParts.Count == 0) { lfnValid = true; lfnSum = dir[off + 13]; }
                        if (dir[off + 13] != lfnSum) lfnValid = false;
                        lfnParts.Insert(0, LfnChars(dir, off));
                        continue;
                    }
                    string lfn = lfnValid && lfnParts.Count > 0 ? string.Concat(lfnParts) : null;
                    lfnParts.Clear(); lfnValid = false;
                    if ((attr & 0x08) != 0) continue;   // rótulo do volume
                    if (first == 0x2E) continue;        // "." e ".."

                    var sfn = new byte[11];
                    Buffer.BlockCopy(dir, off, sfn, 0, 11);
                    if (first == 0x05) sfn[0] = 0xE5;
                    if (deleted && lfn != null) sfn[0] = RecoverFirstChar(sfn, lfnSum);
                    if (lfn != null && Checksum(sfn) != lfnSum) lfn = null;   // nome longo não pertence a esta entrada
                    string name = lfn ?? ShortName(sfn, dir[off + 12], deleted && sfn[0] == 0xE5);

                    uint cl = (uint)(Bin.U16(dir, off + 26) | (Bits == 32 ? Bin.U16(dir, off + 20) << 16 : 0));
                    uint size = Bin.U32(dir, off + 28);
                    var mtime = Bin.DosTime(Bin.U16(dir, off + 24), Bin.U16(dir, off + 22));
                    bool isDir = (attr & 0x10) != 0;
                    bool effDeleted = deleted || parentDeleted;

                    if (isDir)
                    {
                        if (!Valid(cl) || !visited.Add(cl)) continue;
                        byte[] sub = deleted ? ReadDeletedDir(cl) : ReadLiveDir(cl);
                        string p = path + (path.Length > 0 ? "\\" : "") + Bin.SafeName(name) + (deleted ? " (apagada)" : "");
                        Walk(sub, p, effDeleted, items, includeExisting, ct, depth + 1, visited);
                        continue;
                    }
                    if (!effDeleted && !includeExisting) continue;
                    if (size == 0) continue;

                    var it = new RecoveredItem
                    {
                        Origin = effDeleted ? ItemOrigin.Apagado : ItemOrigin.Existente,
                        Name = Bin.SafeName(name), Folder = path, Size = size, Modified = mtime
                    };
                    it.Type = Ext(it.Name);
                    long need = (size + _clusterBytes - 1) / _clusterBytes;
                    if (!effDeleted)
                    {
                        var chain = Chain(cl, need);
                        AddExtents(it, chain, size);
                        it.Status = chain.Count >= need ? "Existente" : "Cadeia incompleta";
                        it.Good = chain.Count >= need;
                    }
                    else
                    {
                        if (!Valid(cl) || cl + need - 1 > _clusterCount + 1) { it.Status = "Sem dados (início inválido)"; items.Add(it); continue; }
                        var clusters = new List<uint>();
                        int used = 0;
                        for (uint k = 0; k < need; k++)
                        {
                            clusters.Add(cl + k);
                            if (_fat != null && Next(cl + k) != 0) used++;
                        }
                        AddExtents(it, clusters, size);
                        if (_fat == null) { it.Status = "Provável"; it.Good = true; }
                        else if (used == 0) { it.Status = "Bom (área livre)"; it.Good = true; }
                        else { it.Status = used >= need ? "Sobrescrito" : "Parcialmente sobrescrito"; it.Note = used + " de " + need + " clusters em uso por outros arquivos"; }
                    }
                    items.Add(it);
                }
            }

            private static readonly Encoding Oem = MakeOem();
            private static Encoding MakeOem()
            {
                try { return Encoding.GetEncoding(850); } catch { return Encoding.GetEncoding("ISO-8859-1"); }
            }

            private static string LfnChars(byte[] d, int o)
            {
                var sb = new StringBuilder(13);
                int[] pos = { 1, 3, 5, 7, 9, 14, 16, 18, 20, 22, 24, 28, 30 };
                foreach (int p in pos)
                {
                    char c = (char)Bin.U16(d, o + p);
                    if (c == '\0' || c == '￿') break;
                    sb.Append(c);
                }
                return sb.ToString();
            }

            private static byte Checksum(byte[] sfn)
            {
                byte sum = 0;
                for (int i = 0; i < 11; i++) sum = (byte)((((sum & 1) << 7) | (sum >> 1)) + sfn[i]);
                return sum;
            }

            /// <summary>O primeiro caractere do nome curto é perdido na exclusão; recupera-o pelo checksum do nome longo.</summary>
            private static byte RecoverFirstChar(byte[] sfn, byte sum)
            {
                var t = (byte[])sfn.Clone();
                for (int c = 0x20; c < 0x7F; c++)
                {
                    t[0] = (byte)c;
                    if (Checksum(t) == sum && "\"*+,./:;<=>?[\\]|".IndexOf((char)c) < 0 && !(c >= 'a' && c <= 'z')) return (byte)c;
                }
                return sfn[0];
            }

            private static string ShortName(byte[] sfn, byte caseFlags, bool firstLost)
            {
                string n = Oem.GetString(sfn, 0, 8).TrimEnd();
                string e = Oem.GetString(sfn, 8, 3).TrimEnd();
                if (firstLost && n.Length > 0) n = "_" + n.Substring(1);
                if ((caseFlags & 0x08) != 0) n = n.ToLowerInvariant();
                if ((caseFlags & 0x10) != 0) e = e.ToLowerInvariant();
                return e.Length > 0 ? n + "." + e : n;
            }
        }

        // ------------------------------------------------------------------ exFAT
        private sealed class ExFatVolume
        {
            private readonly DeviceReader _r;
            private readonly long _fatOff, _heapOff, _clusterBytes;
            private readonly uint _clusterCount, _rootCluster;
            private TableData _fat, _bitmap;   // inteiros até 64 MB; acima disso, lidos sob demanda
            public readonly long VolumeBytes;

            public ExFatVolume(DeviceReader r, long start, byte[] b)
            {
                _r = r;
                int bps = 1 << b[108], spc = 1 << b[109];
                _fatOff = start + (long)Bin.U32(b, 80) * bps;
                long fatLen = (long)Bin.U32(b, 84) * bps;
                _heapOff = start + (long)Bin.U32(b, 88) * bps;
                _clusterCount = Bin.U32(b, 92);
                _rootCluster = Bin.U32(b, 96);
                _clusterBytes = (long)bps * spc;
                VolumeBytes = (long)Bin.U64(b, 72) * bps;
                long need = Math.Min(fatLen, ((long)_clusterCount + 2) * 4);
                _fat = TableData.Read(r, _fatOff, need);
            }

            private bool Valid(uint c) { return c >= 2 && c < _clusterCount + 2; }
            private long ClusterOff(uint c) { return _heapOff + (long)(c - 2) * _clusterBytes; }
            private uint Next(uint c)
            {
                if (_fat == null || (long)c * 4 + 4 > _fat.Length) return 0xFFFFFFFF;
                return _fat.U32((long)c * 4);
            }
            private bool Allocated(uint c)
            {
                if (_bitmap == null) return false;
                long i = c - 2;
                if (i < 0 || i / 8 >= _bitmap.Length) return false;
                return (_bitmap[i / 8] & (1 << (int)(i % 8))) != 0;
            }

            private List<uint> Clusters(uint first, long length, bool noFatChain, bool useFat)
            {
                long need = Math.Max(1, (length + _clusterBytes - 1) / _clusterBytes);
                var list = new List<uint>();
                if (!Valid(first)) return list;
                if (noFatChain || !useFat)
                {
                    for (long k = 0; k < need && Valid((uint)(first + k)); k++) list.Add((uint)(first + k));
                    return list;
                }
                var seen = new HashSet<uint>();
                uint c = first;
                while (Valid(c) && list.Count < need && seen.Add(c))
                {
                    list.Add(c);
                    uint n = Next(c);
                    if (n >= 0xFFFFFFF7) break;
                    c = n;
                }
                return list;
            }

            /// <summary>Converte uma lista de clusters em trechos contínuos (offset, tamanho) no dispositivo.</summary>
            private List<long[]> Segments(List<uint> cl)
            {
                var segs = new List<long[]>();
                foreach (var c in cl)
                {
                    long off = ClusterOff(c);
                    if (segs.Count > 0 && segs[segs.Count - 1][0] + segs[segs.Count - 1][1] == off) segs[segs.Count - 1][1] += _clusterBytes;
                    else segs.Add(new[] { off, _clusterBytes });
                }
                return segs;
            }

            private byte[] ReadClusters(List<uint> cl, long maxBytes)
            {
                long total = Math.Min(maxBytes, cl.Count * _clusterBytes);
                var data = new byte[total];
                long done = 0;
                for (int i = 0; i < cl.Count && done < total; i++)
                {
                    int n = (int)Math.Min(_clusterBytes, total - done);
                    _r.Read(ClusterOff(cl[i]), data, (int)done, n);
                    done += n;
                }
                return data;
            }

            public void Scan(List<RecoveredItem> items, bool includeExisting, CancellationToken ct)
            {
                var root = ReadClusters(Clusters(_rootCluster, 64L * 1024 * 1024, false, true), 64L * 1024 * 1024);
                // Bitmap de alocação: entrada 0x81 do diretório raiz.
                for (int o = 0; o + 32 <= root.Length; o += 32)
                {
                    if (root[o] == 0x00) break;
                    if (root[o] == 0x81)
                    {
                        uint fc = Bin.U32(root, o + 20);
                        long len = (long)Bin.U64(root, o + 24);
                        if (len > 0) _bitmap = TableData.ReadSegments(_r, Segments(Clusters(fc, len, false, true)), len);
                        break;
                    }
                }
                Walk(root, "", false, items, includeExisting, ct, 0, new HashSet<uint>());
            }

            private void Walk(byte[] dir, string path, bool parentDeleted, List<RecoveredItem> items, bool includeExisting, CancellationToken ct, int depth, HashSet<uint> visited)
            {
                if (depth > 32) return;
                ct.ThrowIfCancellationRequested();
                for (int o = 0; o + 32 <= dir.Length; o += 32)
                {
                    byte t = dir[o];
                    if (t == 0x00) break;
                    if (t != 0x85 && t != 0x05) continue;
                    bool deleted = t == 0x05;
                    int sec = dir[o + 1];
                    if (sec < 2 || sec > 18 || o + 32 * (sec + 1) > dir.Length) continue;
                    int so = o + 32;
                    byte st = dir[so];
                    if (st != (deleted ? 0x40 : 0xC0)) continue;
                    int attrs = Bin.U16(dir, o + 4);
                    uint ts = Bin.U32(dir, o + 12);
                    var mtime = Bin.DosTime((ushort)(ts >> 16), (ushort)(ts & 0xFFFF));
                    byte flags = dir[so + 1];
                    int nameLen = dir[so + 3];
                    ulong dataLen = Bin.U64(dir, so + 24);
                    uint first = Bin.U32(dir, so + 20);
                    bool noFat = (flags & 0x02) != 0;
                    var sb = new StringBuilder();
                    for (int k = 2; k <= sec && sb.Length < nameLen; k++)
                    {
                        int no = o + 32 * k;
                        if (dir[no] != (deleted ? 0x41 : 0xC1)) break;
                        for (int ci = 0; ci < 15 && sb.Length < nameLen; ci++) sb.Append((char)Bin.U16(dir, no + 2 + ci * 2));
                    }
                    string name = sb.Length > 0 ? sb.ToString() : "sem_nome";
                    o += 32 * sec;
                    bool effDeleted = deleted || parentDeleted;
                    bool isDir = (attrs & 0x10) != 0;

                    if (isDir)
                    {
                        if (!Valid(first) || !visited.Add(first) || dataLen == 0 || dataLen > 64UL * 1024 * 1024) continue;
                        var cl = Clusters(first, (long)dataLen, noFat, !deleted || !noFat);
                        string p = path + (path.Length > 0 ? "\\" : "") + Bin.SafeName(name) + (deleted ? " (apagada)" : "");
                        Walk(ReadClusters(cl, (long)dataLen), p, effDeleted, items, includeExisting, ct, depth + 1, visited);
                        continue;
                    }
                    if (!effDeleted && !includeExisting) continue;
                    if (dataLen == 0 || dataLen > (ulong)VolumeBytes) continue;

                    var it = new RecoveredItem
                    {
                        Origin = effDeleted ? ItemOrigin.Apagado : ItemOrigin.Existente,
                        Name = Bin.SafeName(name), Folder = path, Size = (long)dataLen, Modified = mtime
                    };
                    it.Type = Ext(it.Name);
                    long need = ((long)dataLen + _clusterBytes - 1) / _clusterBytes;
                    if (!Valid(first)) { it.Status = "Sem dados (início inválido)"; items.Add(it); continue; }
                    List<uint> clusters;
                    if (!effDeleted) clusters = Clusters(first, (long)dataLen, noFat, true);
                    else
                    {
                        // Apagado: sem cadeia na FAT ("NoFatChain") é contíguo; com cadeia, usa a FAT se ainda estiver íntegra.
                        clusters = noFat ? Clusters(first, (long)dataLen, true, false) : Clusters(first, (long)dataLen, false, true);
                        if (clusters.Count < need) clusters = Clusters(first, (long)dataLen, true, false);
                    }
                    long left = (long)dataLen;
                    for (int i = 0; i < clusters.Count && left > 0;)
                    {
                        int j = i;
                        while (j + 1 < clusters.Count && clusters[j + 1] == clusters[j] + 1) j++;
                        long len = Math.Min(left, (long)(j - i + 1) * _clusterBytes);
                        it.Extents.Add(new Extent(ClusterOff(clusters[i]), len));
                        left -= len;
                        i = j + 1;
                    }
                    if (!effDeleted) { it.Status = clusters.Count >= need ? "Existente" : "Cadeia incompleta"; it.Good = clusters.Count >= need; }
                    else
                    {
                        int used = 0;
                        foreach (var c in clusters) if (Allocated(c)) used++;
                        if (clusters.Count < need) { it.Status = "Parcial (fim do volume)"; }
                        else if (_bitmap == null) { it.Status = "Provável"; it.Good = true; }
                        else if (used == 0) { it.Status = "Bom (área livre)"; it.Good = true; }
                        else { it.Status = used >= need ? "Sobrescrito" : "Parcialmente sobrescrito"; it.Note = used + " de " + need + " clusters em uso por outros arquivos"; }
                    }
                    items.Add(it);
                }
            }
        }

        internal static string Ext(string name)
        {
            int i = name.LastIndexOf('.');
            return i > 0 && i < name.Length - 1 ? name.Substring(i + 1).ToLowerInvariant() : "";
        }
    }
}

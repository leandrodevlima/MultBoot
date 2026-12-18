using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;

namespace GravadorSD.Core.Recovery
{
    [Flags]
    public enum CarveGroups
    {
        None = 0,
        Textos = 1,        // txt, log, csv, json
        FotosVideos = 2,   // jpg, png, mp4, mov, avi
        Documentos = 4,    // pdf, docx, xlsx, pptx
        Compactados = 8,   // zip, gz, tar
        Todos = 15
    }

    /// <summary>
    /// Varredura completa ("carving"): procura assinaturas de arquivos em todo o cartão, no início de cada setor,
    /// sem depender do sistema de arquivos. Serve para cartões formatados ou corrompidos. Somente leitura.
    /// Recupera arquivos gravados em sequência (não fragmentados), que é o caso comum em cartões.
    /// </summary>
    public sealed class Carver
    {
        private const int Sector = 512;
        private const int Chunk = 4 * 1024 * 1024;
        public const int MaxItems = 200000;

        private readonly DeviceReader _r;
        private readonly CarveGroups _groups;
        private readonly CancellationToken _ct;

        public Carver(DeviceReader r, CarveGroups groups, CancellationToken ct) { _r = r; _groups = groups; _ct = ct; }

        private bool Want(CarveGroups g) { return (_groups & g) != 0; }

        public void Scan(List<RecoveredItem> items, Action<long, long> progress)
        {
            long total = _r.Length / Sector * Sector;
            var buf = new byte[Chunk];
            long pos = 0;
            long lastReport = -1;
            while (pos < total)
            {
                _ct.ThrowIfCancellationRequested();
                if (items.Count >= MaxItems) break;
                int n = _r.Read(pos, buf, 0, (int)Math.Min(Chunk, total - pos));
                if (n <= 0) break;
                long next = pos + n;
                for (int o = 0; o + Sector <= n; o += Sector)
                {
                    long at = pos + o;
                    RecoveredItem it = TryAt(buf, o, n, at);
                    if (it == null) continue;
                    items.Add(it);
                    long end = at + Math.Max(it.Size, 1);
                    end = (end + Sector - 1) / Sector * Sector;
                    if (end > pos + n) { next = end; break; }
                    o = (int)(end - pos) - Sector;
                    if (items.Count >= MaxItems) break;
                }
                pos = next;
                if (progress != null && pos / (64L << 20) != lastReport) { lastReport = pos / (64L << 20); progress(Math.Min(pos, total), total); }
            }
            _r.Clear();
            if (progress != null) progress(total, total);
        }

        /// <summary>
        /// Confere o conteúdo de um arquivo apagado (que se supõe contíguo) pela estrutura do formato.
        /// Retorna true se confere, false se não confere e null se o tipo não tem conferência.
        /// </summary>
        public bool? Check(RecoveredItem it)
        {
            if (it.Extents.Count != 1) return null;
            long at = it.Extents[0].Offset;
            var b = _r.ReadBytes(at, Sector);
            if (b.Length < Sector) return false;
            string t = it.Type;
            CarveGroups g = GroupOf(t);
            if (g == CarveGroups.None) return null;
            if (g == CarveGroups.Textos)
            {
                // Texto: nenhum caractere de controle (aceita UTF-8 e também acentos em ANSI/Latin-1).
                var buf = new byte[1 << 20];
                long p = at, left = it.Size;
                while (left > 0)
                {
                    _ct.ThrowIfCancellationRequested();
                    int n = _r.Read(p, buf, 0, (int)Math.Min(buf.Length, left));
                    if (n <= 0) return false;
                    for (int i = 0; i < n; i++)
                    {
                        byte ch = buf[i];
                        if (ch < 0x20 && ch != '\t' && ch != '\r' && ch != '\n' && ch != '\f' && ch != 0x1A) return false;
                    }
                    p += n; left -= n;
                }
                return true;
            }
            if (t == "pdf")
            {
                if (!Bin.Match(b, 0, "%PDF-")) return false;
                int tailLen = (int)Math.Min(1024, it.Size);
                var tail = _r.ReadBytes(at + it.Size - tailLen, tailLen);
                return IndexOf(tail, tail.Length, Encoding.ASCII.GetBytes("%%EOF")) >= 0;
            }
            RecoveredItem c = null;
            try { c = TryAt(b, 0, b.Length, at); } catch (OperationCanceledException) { throw; } catch { }
            if (c == null) return false;
            if (c.Status.StartsWith(DamagedStatus, StringComparison.Ordinal)) return null;   // passa por trecho ilegível: não dá para conferir
            return c.Size == it.Size && GroupOf(c.Type) == g;
        }

        public static CarveGroups GroupOf(string ext)
        {
            switch (ext)
            {
                case "txt": case "log": case "csv": case "json": return CarveGroups.Textos;
                case "jpg": case "jpeg": case "png": case "mp4": case "mov": case "3gp": case "m4a": case "avi": return CarveGroups.FotosVideos;
                case "pdf": case "docx": case "xlsx": case "pptx": return CarveGroups.Documentos;
                case "zip": case "gz": case "tgz": case "tar": case "tar.gz": return CarveGroups.Compactados;
                default: return CarveGroups.None;
            }
        }

        private RecoveredItem TryAt(byte[] b, int o, int n, long at)
        {
            byte c0 = b[o];
            string sig = null;
            try
            {
                if (Want(CarveGroups.FotosVideos))
                {
                    if (c0 == 0xFF && b[o + 1] == 0xD8 && b[o + 2] == 0xFF) { sig = "jpg"; return Flag(Jpeg(at)) ?? Damaged(sig, at); }
                    if (c0 == 0x89 && Bin.Match(b, o + 1, "PNG\r\n\x1A\n")) { sig = "png"; return Flag(Png(at)) ?? Damaged(sig, at); }
                    if (Bin.Match(b, o + 4, "ftyp")) { sig = "mp4"; return Flag(Mp4(at)) ?? Damaged(sig, at); }
                    if (Bin.Match(b, o, "RIFF") && Bin.Match(b, o + 8, "AVI ")) { sig = "avi"; return Flag(Riff(at, b, o)) ?? Damaged(sig, at); }
                }
                if (Want(CarveGroups.Documentos) && Bin.Match(b, o, "%PDF-")) { sig = "pdf"; return Flag(Pdf(at)) ?? Damaged(sig, at); }
                if ((Want(CarveGroups.Documentos) || Want(CarveGroups.Compactados)) && Bin.Match(b, o, "PK\x03\x04")) { sig = "zip"; return Flag(Zip(at)) ?? Damaged(sig, at); }
                if (Want(CarveGroups.Compactados))
                {
                    if (c0 == 0x1F && b[o + 1] == 0x8B && b[o + 2] == 0x08 && (b[o + 3] & 0xE0) == 0) { sig = "gz"; return Flag(Gzip(at, b, o)) ?? Damaged(sig, at); }
                    if (Bin.Match(b, o + 257, "ustar")) { sig = "tar"; return Flag(Tar(at)) ?? Damaged(sig, at); }
                }
                if (Want(CarveGroups.Textos) && IsTextStart(b, o)) return Flag(Text(at));
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { if (sig != null) { try { return Damaged(sig, at); } catch (OperationCanceledException) { throw; } catch (Exception) { } } }
            return null;
        }

        /// <summary>
        /// Arquivo cujo início é válido, mas cuja estrutura não pôde ser seguida porque passa por um trecho que o cartão
        /// não conseguiu ler (só quando a leitura é tolerante a defeitos). Em vez de sumir da lista, sai como provável,
        /// com o trecho ilegível em zeros — no relatório e no nome ele fica como PARCIAL.
        /// </summary>
        /// <summary>Achado cuja área passa por trecho que o cartão não conseguiu ler: a estrutura pode até fechar (zeros no
        /// meio dos dados), mas o conteúdo não está inteiro — não pode sair como "Bom".</summary>
        private RecoveredItem Flag(RecoveredItem it)
        {
            if (it == null) return null;
            var dev = _r.Device as ResilientDevice;
            long bs, be;
            if (dev == null || it.Extents.Count == 0 || !dev.FirstProblem(it.Extents[0].Offset, it.Size, out bs, out be)) return it;
            it.Status = DamagedStatus;
            it.Note = "Trecho ilegível em " + (bs / Sector) + "–" + ((be - 1) / Sector) + " (setores); sai com zeros no lugar.";
            return it;
        }

        public const string DamagedStatus = "Provável: passa por trecho ilegível do cartão (fim não conferido)";

        private RecoveredItem Damaged(string ext, long at)
        {
            var dev = _r.Device as ResilientDevice;
            if (dev == null) return null;
            const long Window = 16L << 20;
            long bs, be;
            if (!dev.FirstProblem(at, Window, out bs, out be) || bs <= at) return null;
            be = Math.Min(be, _r.Length);
            long end = be;
            // Procura o fim normal do arquivo logo depois do trecho ilegível.
            byte[] tail = ext == "jpg" ? new byte[] { 0xFF, 0xD9 }
                        : ext == "png" ? Encoding.ASCII.GetBytes("IEND")
                        : ext == "pdf" ? Encoding.ASCII.GetBytes("%%EOF")
                        : ext == "zip" ? new byte[] { 0x50, 0x4B, 0x05, 0x06 }
                        : null;
            if (tail != null)
            {
                long t = Find(be, Math.Min(_r.Length, be + Window), tail, true);
                if (t >= 0) end = t + (ext == "png" ? 8 : ext == "zip" ? 22 : tail.Length);
            }
            if (end - at > 64L << 20) return null;
            var it = Make(ext, at, end - at, true, DamagedStatus);
            if (it != null) it.Note = "Trecho ilegível em " + (bs / Sector) + "–" + ((be - 1) / Sector) + " (setores); sai com zeros no lugar.";
            return it;
        }

        private RecoveredItem Make(string ext, long at, long size, bool good, string status)
        {
            if (size <= 0) return null;
            if (at + size > _r.Length) size = _r.Length - at;
            var it = new RecoveredItem
            {
                Origin = ItemOrigin.Varredura, Type = ext, Size = size, Good = good, Status = status,
                Name = "f" + (at / Sector).ToString("D9") + "." + ext
            };
            it.Extents.Add(new Extent(at, size));
            return it;
        }

        // ------------------------------------------------------------------ busca para frente
        /// <summary>Procura <paramref name="pat"/> a partir de <paramref name="from"/> até <paramref name="limit"/>; -1 se não achar.
        /// Para cedo ao encontrar 4 MB seguidos de zeros (fim provável da área com dados).</summary>
        private long Find(long from, long limit, byte[] pat, bool stopOnZeros)
        {
            limit = Math.Min(limit, _r.Length);
            const int Win = 1024 * 1024;
            var buf = new byte[Win + pat.Length];
            long p = from;
            long zeroRun = 0;
            while (p < limit)
            {
                _ct.ThrowIfCancellationRequested();
                int n = _r.Read(p, buf, 0, (int)Math.Min(buf.Length, limit - p));
                if (n < pat.Length) return -1;
                int i = IndexOf(buf, n, pat);
                if (i >= 0) return p + i;
                if (stopOnZeros)
                {
                    if (AllZero(buf, 0, Math.Min(n, Win))) { zeroRun += Win; if (zeroRun >= 4 * Win) return -1; }
                    else zeroRun = 0;
                }
                if (n < buf.Length) return -1;
                p += Win;
            }
            return -1;
        }

        private static int IndexOf(byte[] b, int n, byte[] pat)
        {
            byte f = pat[0];
            for (int i = 0; i <= n - pat.Length; i++)
            {
                if (b[i] != f) continue;
                int k = 1;
                while (k < pat.Length && b[i + k] == pat[k]) k++;
                if (k == pat.Length) return i;
            }
            return -1;
        }

        private static bool AllZero(byte[] b, int o, int n)
        {
            for (int i = o; i < o + n; i++) if (b[i] != 0) return false;
            return true;
        }

        // ------------------------------------------------------------------ JPEG
        private RecoveredItem Jpeg(long at)
        {
            const long Max = 64L << 20;
            long p = at + 2;
            bool sawSos = false, sawFrame = false;
            var h = new byte[4];
            while (p - at < Max)
            {
                if (_r.Read(p, h, 0, 4) < 2) return null;
                if (h[0] != 0xFF) return null;
                byte m = h[1];
                if (m == 0xFF) { p++; continue; }
                if (m == 0xD9) return sawSos && sawFrame ? Make("jpg", at, p + 2 - at, true, "Bom (estrutura completa)") : null;
                if (m == 0x01 || (m >= 0xD0 && m <= 0xD7)) { p += 2; continue; }
                if (m < 0xC0) return null;
                int len = h[2] << 8 | h[3];
                if (len < 2) return null;
                if ((m >= 0xC0 && m <= 0xC3) || (m >= 0xC5 && m <= 0xC7) || (m >= 0xC9 && m <= 0xCB) || (m >= 0xCD && m <= 0xCF)) sawFrame = true;
                p += 2 + len;
                if (m != 0xDA) continue;
                sawSos = true;
                // Dados comprimidos: termina no próximo marcador que não seja enchimento (FF00) nem reinício (FFD0..D7).
                p = EntropyEnd(p, at + Max);
                if (p < 0) return null;
            }
            return null;
        }

        private long EntropyEnd(long p, long limit)
        {
            var buf = new byte[256 * 1024];
            while (p < limit)
            {
                int n = _r.Read(p, buf, 0, buf.Length);
                if (n < 2) return -1;
                for (int i = 0; i < n - 1; i++)
                {
                    if (buf[i] != 0xFF) continue;
                    byte x = buf[i + 1];
                    if (x == 0x00 || (x >= 0xD0 && x <= 0xD7) || x == 0xFF) continue;
                    return p + i;
                }
                p += n - 1;
            }
            return -1;
        }

        // ------------------------------------------------------------------ PNG
        private RecoveredItem Png(long at)
        {
            const long Max = 256L << 20;
            long p = at + 8;
            var h = new byte[8];
            bool first = true;
            while (p - at < Max)
            {
                if (_r.Read(p, h, 0, 8) < 8) return null;
                long len = Bin.BE32(h, 0);
                if (len > Max) return null;
                for (int i = 4; i < 8; i++) if (!((h[i] >= 'A' && h[i] <= 'Z') || (h[i] >= 'a' && h[i] <= 'z'))) return null;
                if (first)
                {
                    if (!Bin.Match(h, 4, "IHDR") || len != 13) return null;
                    var ch = _r.ReadBytes(p + 4, 4 + 13 + 4);
                    if (ch.Length < 21) return null;
                    uint crc = Bin.Crc32(0xFFFFFFFF, ch, 0, 17) ^ 0xFFFFFFFF;
                    if (crc != Bin.BE32(ch, 17)) return null;
                    first = false;
                }
                p += 12 + len;
                if (Bin.Match(h, 4, "IEND")) return Make("png", at, p - at, true, "Bom (estrutura completa)");
            }
            return null;
        }

        // ------------------------------------------------------------------ MP4 / MOV
        private static readonly HashSet<string> Mp4Boxes = new HashSet<string>
        {
            "ftyp", "moov", "mdat", "free", "skip", "wide", "uuid", "meta", "pdin", "moof", "mfra", "styp", "sidx", "pnot", "junk", "udta", "prfl"
        };

        private RecoveredItem Mp4(long at)
        {
            var h = new byte[16];
            if (_r.Read(at, h, 0, 16) < 16) return null;
            long ftypLen = Bin.BE32(h, 0);
            if (ftypLen < 16 || ftypLen > 4096) return null;
            string brand = Encoding.ASCII.GetString(h, 8, 4);
            foreach (char ch in brand) if (ch < 0x20 || ch > 0x7E) return null;
            string ext = brand == "qt  " ? "mov" : brand.StartsWith("3g") ? "3gp" : brand.StartsWith("M4A") ? "m4a" : "mp4";
            long p = at;
            bool moov = false, mdat = false;
            while (true)
            {
                if (_r.Read(p, h, 0, 16) < 8) break;
                string type = Encoding.ASCII.GetString(h, 4, 4);
                if (!Mp4Boxes.Contains(type)) break;
                long size = Bin.BE32(h, 0);
                if (size == 1) size = (long)Bin.BE64(h, 8);
                else if (size == 0) size = _r.Length - p;   // última caixa vai até o fim
                if (size < 8 || p + size > _r.Length) break;
                if (type == "moov") moov = true;
                if (type == "mdat") mdat = true;
                p += size;
                if (p - at > (64L << 30)) break;
            }
            if (p - at <= ftypLen) return null;
            bool good = moov && mdat;
            return Make(ext, at, p - at, good, good ? "Bom (estrutura completa)" : "Incompleto (falta " + (moov ? "mdat" : "moov") + ")");
        }

        // ------------------------------------------------------------------ AVI (RIFF)
        private RecoveredItem Riff(long at, byte[] b, int o)
        {
            long size = (long)Bin.U32(b, o + 4) + 8;
            if (size < 64) return null;
            var list = _r.ReadBytes(at + 12, 4);
            if (!Bin.Match(list, 0, "LIST")) return null;
            return Make("avi", at, size, at + size <= _r.Length, "Bom (tamanho no cabeçalho)");
        }

        // ------------------------------------------------------------------ PDF
        private RecoveredItem Pdf(long at)
        {
            const long Max = 256L << 20;
            var eof = Encoding.ASCII.GetBytes("%%EOF");
            long p = at + 5, last = -1;
            while (true)
            {
                long f = Find(p, at + Max, eof, true);
                if (f < 0) break;
                // Atualizações incrementais acrescentam novos "%%EOF"; usa o último antes de começar outro arquivo.
                if (last >= 0 && OtherHeaderBetween(last, f)) break;
                last = f;
                p = f + 5;
            }
            if (last < 0) return null;
            long end = last + 5;
            var tail = _r.ReadBytes(end, 2);
            if (tail.Length > 0 && tail[0] == '\r') end++;
            if (tail.Length > 0 && (tail[0] == '\n' || (tail.Length > 1 && tail[0] == '\r' && tail[1] == '\n'))) end++;
            return Make("pdf", at, end - at, true, "Provável (até o último %%EOF)");
        }

        private bool OtherHeaderBetween(long from, long to)
        {
            long s = (from + Sector) / Sector * Sector;
            var h = new byte[8];
            for (; s < to; s += Sector)
            {
                if (_r.Read(s, h, 0, 8) < 8) return false;
                if (Bin.Match(h, 0, "%PDF-") || (h[0] == 0xFF && h[1] == 0xD8 && h[2] == 0xFF) || Bin.Match(h, 0, "PK\x03\x04") || Bin.Match(h, 1, "PNG")) return true;
            }
            return false;
        }

        // ------------------------------------------------------------------ ZIP / DOCX / XLSX / PPTX
        private RecoveredItem Zip(long at)
        {
            const long Max = 1L << 30;
            var sig = new byte[] { 0x50, 0x4B, 0x05, 0x06 };
            long p = at + 4;
            while (true)
            {
                long e = Find(p, at + Max, sig, true);
                if (e < 0) return null;
                var eocd = _r.ReadBytes(e, 22);
                if (eocd.Length == 22)
                {
                    long cdSize = Bin.U32(eocd, 12), cdOff = Bin.U32(eocd, 16);
                    int comment = Bin.U16(eocd, 20);
                    if (cdOff + cdSize == e - at)
                    {
                        var cd = _r.ReadBytes(at + cdOff, (int)Math.Min(cdSize, 4 << 20));
                        if (cd.Length >= 46 && Bin.Match(cd, 0, "PK\x01\x02"))
                            return Make(ZipKind(cd), at, e + 22 + comment - at, true, "Bom (diretório central conferido)");
                    }
                }
                p = e + 4;
            }
        }

        private string ZipKind(byte[] cd)
        {
            bool word = false, xl = false, ppt = false, ct = false;
            for (int o = 0; o + 46 <= cd.Length && Bin.Match(cd, o, "PK\x01\x02");)
            {
                int nl = Bin.U16(cd, o + 28), el = Bin.U16(cd, o + 30), cl = Bin.U16(cd, o + 32);
                if (o + 46 + nl > cd.Length) break;
                string name = Encoding.UTF8.GetString(cd, o + 46, nl);
                if (name == "[Content_Types].xml") ct = true;
                if (name.StartsWith("word/")) word = true;
                if (name.StartsWith("xl/")) xl = true;
                if (name.StartsWith("ppt/")) ppt = true;
                o += 46 + nl + el + cl;
            }
            if (ct && word) return "docx";
            if (ct && xl) return "xlsx";
            if (ct && ppt) return "pptx";
            return "zip";
        }

        // ------------------------------------------------------------------ GZIP
        private RecoveredItem Gzip(long at, byte[] b, int o)
        {
            const long MaxOut = 4L << 30;
            int flg = b[o + 3];
            long p = at + 10;
            string fname = null;
            if ((flg & 4) != 0) { var x = _r.ReadBytes(p, 2); p += 2 + (x[0] | x[1] << 8); }
            if ((flg & 8) != 0) { fname = ReadCString(ref p); if (fname == null) return null; }
            if ((flg & 16) != 0) { if (ReadCString(ref p) == null) return null; }
            if ((flg & 2) != 0) p += 2;

            uint crc = 0xFFFFFFFF;
            long outLen = 0;
            var rs = new ReaderStream(_r, p, 2L << 30);
            var first = new byte[512];
            int firstLen = 0;
            using (var ds = new DeflateStream(rs, CompressionMode.Decompress, true))
            {
                var buf = new byte[256 * 1024];
                int n;
                while ((n = ds.Read(buf, 0, buf.Length)) > 0)
                {
                    _ct.ThrowIfCancellationRequested();
                    if (firstLen < 512) { int k = Math.Min(512 - firstLen, n); Buffer.BlockCopy(buf, 0, first, firstLen, k); firstLen += k; }
                    crc = Bin.Crc32(crc, buf, 0, n);
                    outLen += n;
                    if (outLen > MaxOut) return null;
                }
            }
            crc ^= 0xFFFFFFFF;
            // O descompressor lê adiantado; o rodapé (CRC32 + tamanho) fica logo depois do fim real dos dados comprimidos.
            var trailer = new byte[8];
            trailer[0] = (byte)crc; trailer[1] = (byte)(crc >> 8); trailer[2] = (byte)(crc >> 16); trailer[3] = (byte)(crc >> 24);
            uint isz = (uint)outLen;
            trailer[4] = (byte)isz; trailer[5] = (byte)(isz >> 8); trailer[6] = (byte)(isz >> 16); trailer[7] = (byte)(isz >> 24);
            long consumedEnd = p + rs.Consumed;
            long from = Math.Max(p, consumedEnd - 128 * 1024);
            long hit = Find(from, consumedEnd + 8, trailer, false);
            if (hit < 0) return null;
            bool isTar = firstLen >= 262 && Bin.Match(first, 257, "ustar");
            var it = Make(isTar ? "tar.gz" : "gz", at, hit + 8 - at, true, "Bom (CRC conferido)");
            if (it != null && !string.IsNullOrEmpty(fname))
            {
                it.Note = "Nome original: " + Bin.SafeName(fname) + ".gz";
                it.Name = "f" + (at / Sector).ToString("D9") + "_" + Bin.SafeName(fname) + ".gz";
            }
            return it;
        }

        private string ReadCString(ref long p)
        {
            var b = _r.ReadBytes(p, 1024);
            int z = Array.IndexOf(b, (byte)0);
            if (z < 0) return null;
            string s = Encoding.GetEncoding("ISO-8859-1").GetString(b, 0, z);
            p += z + 1;
            return s;
        }

        // ------------------------------------------------------------------ TAR
        private RecoveredItem Tar(long at)
        {
            long p = at;
            int files = 0;
            var h = new byte[512];
            while (true)
            {
                _ct.ThrowIfCancellationRequested();
                if (_r.Read(p, h, 0, 512) < 512) return null;
                if (AllZero(h, 0, 512))
                {
                    if (_r.Read(p + 512, h, 0, 512) < 512 || !AllZero(h, 0, 512) || files == 0) return null;
                    long end = p + 1024;
                    // O tar completa o arquivo até múltiplo de 10240 bytes com zeros.
                    long rec = at + (end - at + 10239) / 10240 * 10240;
                    if (rec > end && rec <= _r.Length && AllZeroRange(end, rec)) end = rec;
                    return Make("tar", at, end - at, true, "Bom (estrutura completa)");
                }
                if (!Bin.Match(h, 257, "ustar") || !TarChecksumOk(h)) return null;
                long size = Octal(h, 124, 12);
                if (size < 0) return null;
                files++;
                p += 512 + (size + 511) / 512 * 512;
                if (p > _r.Length) return null;
            }
        }

        private bool AllZeroRange(long from, long to)
        {
            var b = _r.ReadBytes(from, (int)(to - from));
            return b.Length == to - from && AllZero(b, 0, b.Length);
        }

        private static bool TarChecksumOk(byte[] h)
        {
            long want = Octal(h, 148, 8);
            long sum = 0;
            for (int i = 0; i < 512; i++) sum += i >= 148 && i < 156 ? 32 : h[i];
            return want == sum;
        }

        private static long Octal(byte[] b, int o, int n)
        {
            if ((b[o] & 0x80) != 0) { long v = b[o] & 0x7F; for (int i = 1; i < n; i++) v = v << 8 | b[o + i]; return v; }
            long r = 0;
            bool any = false;
            for (int i = o; i < o + n; i++)
            {
                byte c = b[i];
                if (c == 0 || c == ' ') { if (any) break; continue; }
                if (c < '0' || c > '7') return -1;
                r = r * 8 + (c - '0');
                any = true;
            }
            return r;
        }

        // ------------------------------------------------------------------ Texto (txt, log, csv, json)
        private const int MinText = 64;

        private static bool IsTextStart(byte[] b, int o)
        {
            byte c = b[o];
            if (!(c == '{' || c == '[' || c == '\t' || c == '#' || c == '"' || (c >= 0x20 && c < 0x7F) || c == 0xEF)) return false;
            if (c == ' ' && b[o + 1] == ' ' && b[o + 2] == ' ' && b[o + 3] == ' ') return false;
            int len = TextLen(b, o, Sector);
            if (len < MinText) return false;
            // Exige ao menos uma quebra de linha ou que o setor todo seja texto, e variedade de letras.
            bool nl = false;
            int letters = 0;
            for (int i = o; i < o + len; i++)
            {
                if (b[i] == '\n') nl = true;
                if ((b[i] | 0x20) >= 'a' && (b[i] | 0x20) <= 'z') letters++;
            }
            return (nl || len == Sector) && letters >= 16;
        }

        /// <summary>Quantos bytes a partir de o são texto (UTF-8 válido, sem caracteres de controle exceto \t \r \n \f).
        /// Um caractere multibyte cortado pelo limite não é contado.</summary>
        private static int TextLen(byte[] b, int o, int max)
        {
            int i = o, end = Math.Min(b.Length, o + max);
            while (i < end)
            {
                byte c = b[i];
                if (c < 0x80)
                {
                    if ((c < 0x20 && c != '\t' && c != '\r' && c != '\n' && c != '\f') || c == 0x7F) break;
                    i++;
                    continue;
                }
                int extra = c >= 0xC2 && c <= 0xDF ? 1 : c >= 0xE0 && c <= 0xEF ? 2 : c >= 0xF0 && c <= 0xF4 ? 3 : -1;
                if (extra < 0 || i + extra >= end) break;
                bool ok = true;
                for (int k = 1; k <= extra; k++) if ((b[i + k] & 0xC0) != 0x80) ok = false;
                if (!ok) break;
                i += extra + 1;
            }
            return i - o;
        }

        private RecoveredItem Text(long at)
        {
            const long Max = 512L << 20;
            var buf = new byte[1024 * 1024];
            long p = at;
            string head = null;
            while (p - at < Max)
            {
                _ct.ThrowIfCancellationRequested();
                int n = _r.Read(p, buf, 0, buf.Length);
                if (n <= 0) break;
                int len = TextLen(buf, 0, n);
                if (head == null) head = Encoding.UTF8.GetString(buf, 0, Math.Min(len, 4096));
                // Continua no próximo bloco se o texto foi até o fim dele (ou parou num caractere multibyte cortado).
                if (n == buf.Length && len >= n - 3 && len > 0) { p += len; continue; }
                p += len;
                break;
            }
            long size = p - at;
            if (size < MinText) return null;
            return Make(TextKind(head ?? ""), at, size, true, "Provável (texto contínuo)");
        }

        private static string TextKind(string s)
        {
            string t = s.TrimStart('﻿', ' ', '\t', '\r', '\n');
            if (t.StartsWith("{") || t.StartsWith("[")) return "json";
            var lines = t.Split('\n');
            int n = Math.Min(lines.Length - 1, 20);
            if (n >= 2)
            {
                int dated = 0, commas = -1;
                bool csv = true;
                for (int i = 0; i < n; i++)
                {
                    string l = lines[i];
                    if (LooksDated(l)) dated++;
                    int c = 0;
                    foreach (char ch in l) if (ch == ',' || ch == ';') c++;
                    if (c == 0 || (commas >= 0 && c != commas)) csv = false;
                    commas = c;
                }
                if (csv) return "csv";
                if (dated * 2 >= n) return "log";
            }
            return "txt";
        }

        private static bool LooksDated(string l)
        {
            // Ex.: "2026-12-04 10:11:12", "[04/12/2026 ...", "Dec  4 10:11:12", "10:11:12.123 ..."
            string t = l.TrimStart('[', '<', ' ');
            if (t.Length < 8) return false;
            if (char.IsDigit(t[0]) && char.IsDigit(t[1]) && (t[2] == ':' || ((t[2] == '/' || t[2] == '-' || t[2] == '.') && char.IsDigit(t[3])))) return true;
            if (t.Length >= 10 && char.IsDigit(t[0]) && char.IsDigit(t[3]) && (t[4] == '-' || t[4] == '/')) return true;
            string[] mon = { "Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec" };
            foreach (var m in mon) if (t.StartsWith(m + " ") && t.Length > 15 && t[9] == ':' ) return true;
            return false;
        }
    }
}

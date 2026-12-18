using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace GravadorSD.Core.Recovery
{
    /// <summary>Trecho contínuo do dispositivo (deslocamento e tamanho em bytes).</summary>
    public sealed class Extent
    {
        public long Offset;
        public long Length;
        public Extent(long offset, long length) { Offset = offset; Length = length; }
    }

    public enum ItemOrigin { Apagado, Existente, Varredura }

    /// <summary>Arquivo encontrado (apagado, existente ou pela varredura).</summary>
    public sealed class RecoveredItem
    {
        public ItemOrigin Origin;
        public string Name = "";
        public string Folder = "";         // pasta dentro do sistema de arquivos (apagados/existentes)
        public string Type = "";           // extensão em minúsculas, sem ponto
        public long Size;
        public DateTime? Modified;
        public string Status = "";         // Bom, Provável, Parcialmente sobrescrito...
        public bool Good;                  // situação boa (estrutura conferida ou clusters livres)
        public string Note = "";
        public readonly List<Extent> Extents = new List<Extent>();

        public string OriginText
        {
            get { return Origin == ItemOrigin.Apagado ? "Apagado" : Origin == ItemOrigin.Existente ? "Existente" : "Varredura"; }
        }

        public long FirstOffset { get { return Extents.Count > 0 ? Extents[0].Offset : -1; } }
    }

    /// <summary>Leitura aleatória (qualquer alinhamento) sobre um dispositivo de blocos, com cache.</summary>
    public sealed class DeviceReader
    {
        private const int Block = 1024 * 1024;
        private const int MaxBlocks = 32;
        private readonly IBlockDevice _dev;
        private readonly Dictionary<long, byte[]> _cache = new Dictionary<long, byte[]>();
        private readonly LinkedList<long> _lru = new LinkedList<long>();

        public DeviceReader(IBlockDevice dev) { _dev = dev; }

        public long Length { get { return _dev.Length; } }
        public int SectorSize { get { return _dev.SectorSize; } }
        public IBlockDevice Device { get { return _dev; } }

        private byte[] GetBlock(long start)
        {
            byte[] b;
            if (_cache.TryGetValue(start, out b))
            {
                _lru.Remove(start);
                _lru.AddFirst(start);
                return b;
            }
            int len = (int)Math.Min(Block, _dev.Length - start);
            b = new byte[len];
            _dev.Read(start, b, len);
            _cache[start] = b;
            _lru.AddFirst(start);
            if (_lru.Count > MaxBlocks)
            {
                long old = _lru.Last.Value;
                _lru.RemoveLast();
                _cache.Remove(old);
            }
            return b;
        }

        /// <summary>Lê até <paramref name="count"/> bytes; retorna quantos foram lidos (menos no fim do dispositivo).</summary>
        public int Read(long offset, byte[] buffer, int index, int count)
        {
            if (offset < 0 || offset >= _dev.Length || count <= 0) return 0;
            count = (int)Math.Min(count, _dev.Length - offset);
            int done = 0;
            while (done < count)
            {
                long pos = offset + done;
                long start = pos / Block * Block;
                var b = GetBlock(start);
                int inBlock = (int)(pos - start);
                int n = Math.Min(count - done, b.Length - inBlock);
                if (n <= 0) break;
                Buffer.BlockCopy(b, inBlock, buffer, index + done, n);
                done += n;
            }
            return done;
        }

        public byte[] ReadBytes(long offset, int count)
        {
            var b = new byte[count];
            int n = Read(offset, b, 0, count);
            if (n < count) Array.Resize(ref b, n);
            return b;
        }

        public void Clear() { _cache.Clear(); _lru.Clear(); }
    }

    /// <summary>
    /// Tabela do sistema de arquivos (FAT ou bitmap de alocação). Até WholeLimit é lida inteira de uma vez;
    /// acima disso é lida em páginas de 1 MB conforme a necessidade, guardando no máximo MaxPages na memória.
    /// </summary>
    public sealed class TableData
    {
        public const long WholeLimit = 64L * 1024 * 1024;
        private const int Page = 1024 * 1024;
        private const int MaxPages = 64;
        private readonly byte[] _all;
        private readonly DeviceReader _r;
        private readonly long[] _segOff, _segLen, _segStart;   // trechos no dispositivo e início lógico de cada um
        private readonly Dictionary<long, byte[]> _pages = new Dictionary<long, byte[]>();
        private readonly Queue<long> _order = new Queue<long>();
        private long _lastKey = -1;
        private byte[] _last;
        public readonly long Length;

        private TableData(byte[] all) { _all = all; Length = all.Length; }

        private TableData(DeviceReader r, List<long[]> segs, long length)
        {
            _r = r;
            Length = length;
            _segOff = new long[segs.Count]; _segLen = new long[segs.Count]; _segStart = new long[segs.Count];
            long pos = 0;
            for (int i = 0; i < segs.Count; i++) { _segOff[i] = segs[i][0]; _segLen[i] = segs[i][1]; _segStart[i] = pos; pos += segs[i][1]; }
        }

        /// <summary>Tabela contínua no dispositivo (FAT).</summary>
        public static TableData Read(DeviceReader r, long offset, long length)
        {
            if (length <= 0) return null;
            if (length <= WholeLimit) return new TableData(r.ReadBytes(offset, (int)length));
            long avail = Math.Max(0, Math.Min(length, r.Length - offset));
            if (avail <= 0) return null;
            return new TableData(r, new List<long[]> { new[] { offset, avail } }, avail);
        }

        /// <summary>Tabela espalhada em trechos (offset, tamanho) — bitmap do exFAT guardado em clusters.</summary>
        public static TableData ReadSegments(DeviceReader r, List<long[]> segs, long length)
        {
            if (length <= 0) return null;
            long have = 0;
            foreach (var s in segs) have += s[1];
            length = Math.Min(length, have);
            if (length <= WholeLimit)   // inclui o caso sem trechos válidos: tabela vazia, como antes
            {
                var all = new byte[length];
                long done = 0;
                foreach (var s in segs)
                {
                    if (done >= length) break;
                    int n = (int)Math.Min(s[1], length - done);
                    r.Read(s[0], all, (int)done, n);
                    done += n;
                }
                return new TableData(all);
            }
            return new TableData(r, segs, length);
        }

        private byte[] GetPage(long key)
        {
            if (key == _lastKey) return _last;
            byte[] p;
            if (!_pages.TryGetValue(key, out p))
            {
                long start = key * Page;
                int len = (int)Math.Min(Page, Length - start);
                p = new byte[len];
                int done = 0;
                while (done < len)
                {
                    long logical = start + done;
                    int i = Array.BinarySearch(_segStart, logical);
                    if (i < 0) i = ~i - 1;
                    long inSeg = logical - _segStart[i];
                    int n = (int)Math.Min(len - done, _segLen[i] - inSeg);
                    if (n <= 0) break;
                    _r.Read(_segOff[i] + inSeg, p, done, n);
                    done += n;
                }
                _pages[key] = p;
                _order.Enqueue(key);
                if (_order.Count > MaxPages) _pages.Remove(_order.Dequeue());
            }
            _lastKey = key; _last = p;
            return p;
        }

        public byte this[long i]
        {
            get
            {
                if (_all != null) return _all[i];
                var p = GetPage(i / Page);
                return p[(int)(i % Page)];
            }
        }

        public uint U16(long o) { return (uint)(this[o] | this[o + 1] << 8); }
        public uint U32(long o) { return (uint)(this[o] | this[o + 1] << 8 | this[o + 2] << 16 | this[o + 3] << 24); }
    }

    /// <summary>Fluxo somente leitura sobre um trecho do dispositivo (usado na descompressão).</summary>
    internal sealed class ReaderStream : Stream
    {
        private readonly DeviceReader _r;
        private readonly long _start, _end;
        private long _pos;

        public ReaderStream(DeviceReader r, long start, long maxLength)
        {
            _r = r; _start = start; _end = Math.Min(r.Length, start + maxLength); _pos = start;
        }

        public long Consumed { get { return _pos - _start; } }
        public override bool CanRead { get { return true; } }
        public override bool CanSeek { get { return false; } }
        public override bool CanWrite { get { return false; } }
        public override long Length { get { return _end - _start; } }
        public override long Position { get { return _pos - _start; } set { throw new NotSupportedException(); } }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) { throw new NotSupportedException(); }
        public override void SetLength(long value) { throw new NotSupportedException(); }
        public override void Write(byte[] buffer, int offset, int count) { throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_pos >= _end) return 0;
            int n = _r.Read(_pos, buffer, offset, (int)Math.Min(count, _end - _pos));
            _pos += n;
            return n;
        }
    }

    internal static class Bin
    {
        public static ushort U16(byte[] b, int o) { return (ushort)(b[o] | b[o + 1] << 8); }
        public static uint U32(byte[] b, int o) { return (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24); }
        public static ulong U64(byte[] b, int o) { return U32(b, o) | (ulong)U32(b, o + 4) << 32; }
        public static uint BE32(byte[] b, int o) { return (uint)(b[o] << 24 | b[o + 1] << 16 | b[o + 2] << 8 | b[o + 3]); }
        public static ulong BE64(byte[] b, int o) { return (ulong)BE32(b, o) << 32 | BE32(b, o + 4); }

        public static bool Match(byte[] b, int o, string ascii)
        {
            if (o < 0 || o + ascii.Length > b.Length) return false;
            for (int i = 0; i < ascii.Length; i++) if (b[o + i] != (byte)ascii[i]) return false;
            return true;
        }

        /// <summary>Data/hora no formato DOS (FAT e exFAT).</summary>
        public static DateTime? DosTime(ushort date, ushort time)
        {
            if (date == 0) return null;
            int y = 1980 + (date >> 9), mo = (date >> 5) & 15, d = date & 31;
            int h = time >> 11, mi = (time >> 5) & 63, s = (time & 31) * 2;
            try { return new DateTime(y, mo, d, h, mi, Math.Min(59, s)); } catch { return null; }
        }

        private static readonly uint[] CrcTable = MakeCrc();
        private static uint[] MakeCrc()
        {
            var t = new uint[256];
            for (uint i = 0; i < 256; i++)
            {
                uint c = i;
                for (int k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
                t[i] = c;
            }
            return t;
        }

        /// <summary>CRC-32 (o mesmo do ZIP, GZIP e PNG). Use 0xFFFFFFFF como início e inverta no fim.</summary>
        public static uint Crc32(uint crc, byte[] b, int o, int n)
        {
            for (int i = 0; i < n; i++) crc = CrcTable[(crc ^ b[o + i]) & 0xFF] ^ (crc >> 8);
            return crc;
        }

        /// <summary>Remove caracteres inválidos para nome de arquivo no Windows.</summary>
        public static string SafeName(string s)
        {
            if (string.IsNullOrEmpty(s)) return "_";
            var sb = new StringBuilder(s.Length);
            foreach (char c in s) sb.Append(c < 32 || "<>:\"/\\|?*".IndexOf(c) >= 0 ? '_' : c);
            string r = sb.ToString().Trim().TrimEnd('.');
            if (r.Length == 0) r = "_";
            string up = r.ToUpperInvariant();
            string stem = up.Contains(".") ? up.Substring(0, up.IndexOf('.')) : up;
            if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && char.IsDigit(stem[3])))
                r = "_" + r;
            return r.Length > 200 ? r.Substring(0, 200) : r;
        }
    }
}

using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace GravadorSD.Core
{
    public static class ImageJob
    {
        public const int ChunkBytes = 4 * 1024 * 1024;

        /// <summary>
        /// Grava a imagem bruta a partir do setor 0, em blocos, como o Win32 Disk Imager: setores
        /// 0 .. ceil(tamanho/setor)-1, com o último setor completado com zeros. Se a imagem for maior
        /// que o cartão e o excedente tiver só zeros, grava até o fim do cartão (o Win32 Disk Imager
        /// oferece o mesmo corte); se o excedente tiver dados, recusa. Retorna o SHA-256 dos bytes
        /// gravados e, em <paramref name="written"/>, quantos bytes do arquivo foram gravados.
        /// </summary>
        public static string Write(IBlockDevice dev, string imagePath, Action<long, long> progress, CancellationToken ct, out long written)
        {
            using (var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
            using (var sha = SHA256.Create())
            {
                long len = fs.Length;
                if (len == 0) throw new IOException("Arquivo de imagem vazio.");
                long toWrite = len;
                if (len > dev.Length)
                {
                    if (!RangeIsZero(fs, dev.Length, len, ct))
                        throw new IOException(string.Format("Imagem ({0}) maior que o cartão ({1}) e o excedente contém dados.", Fmt.Bytes(len), Fmt.Bytes(dev.Length)));
                    toWrite = dev.Length;
                    fs.Position = 0;
                }
                var buf = new byte[ChunkBytes];
                long pos = 0;
                while (pos < toWrite)
                {
                    ct.ThrowIfCancellationRequested();
                    int want = (int)Math.Min(ChunkBytes, toWrite - pos);
                    int got = ReadFull(fs, buf, want);
                    if (got != want) throw new IOException("Leitura incompleta do arquivo de imagem.");
                    sha.TransformBlock(buf, 0, got, null, 0);
                    int padded = RoundUp(got, dev.SectorSize);
                    if (padded > got) Array.Clear(buf, got, padded - got);
                    dev.Write(pos, buf, padded);
                    pos += got;
                    if (progress != null) progress(pos, toWrite);
                }
                dev.Flush();
                sha.TransformFinalBlock(new byte[0], 0, 0);
                written = toWrite;
                return Fmt.Hex(sha.Hash);
            }
        }

        /// <summary>
        /// Formatação completa (como o "Overwrite format" do SD Card Formatter): grava zeros no dispositivo inteiro, do
        /// primeiro ao último setor, para que nada do conteúdo anterior possa ser recuperado pelo computador. Depois vem
        /// a formatação normal. Confere por amostragem (início, fim e 64 pontos espalhados) que os zeros ficaram.
        /// </summary>
        public static void WipeZeros(IBlockDevice dev, Action<long, long> progress, CancellationToken ct)
        {
            var buf = new byte[ChunkBytes];
            long len = dev.Length - dev.Length % dev.SectorSize;
            for (long pos = 0; pos < len; pos += ChunkBytes)
            {
                ct.ThrowIfCancellationRequested();
                int n = (int)Math.Min(ChunkBytes, len - pos);
                dev.Write(pos, buf, n);
                if (progress != null) progress(pos + n, len);
            }
            dev.Flush();
            var back = new byte[64 * 1024];
            for (int i = 0; i <= 65; i++)
            {
                long at = i == 65 ? len - back.Length : (long)((len - back.Length) * (i / 64.0));
                at -= at % dev.SectorSize;
                if (at < 0) at = 0;
                int n = (int)Math.Min(back.Length, len - at);
                dev.Read(at, back, n);
                for (int k = 0; k < n; k++)
                    if (back[k] != 0) throw new IOException("Apagar tudo não confere: o setor " + ((at + k) / dev.SectorSize) + " não ficou zerado.");
            }
        }

        /// <summary>Confere se o arquivo só tem zeros no intervalo [from, to).</summary>
        public static bool RangeIsZero(FileStream fs, long from, long to, CancellationToken ct)
        {
            var buf = new byte[ChunkBytes];
            fs.Position = from;
            long pos = from;
            while (pos < to)
            {
                ct.ThrowIfCancellationRequested();
                int want = (int)Math.Min(ChunkBytes, to - pos);
                int got = ReadFull(fs, buf, want);
                if (got != want) return false;
                for (int i = 0; i < got; i++) if (buf[i] != 0) return false;
                pos += got;
            }
            return true;
        }

        /// <summary>
        /// Relê o cartão e compara byte a byte com os primeiros <paramref name="length"/> bytes do arquivo. Retorna null se idêntico, ou a
        /// descrição da primeira divergência.
        /// </summary>
        public static string Verify(IBlockDevice dev, string imagePath, long length, Action<long, long> progress, CancellationToken ct, out string deviceSha256)
        {
            deviceSha256 = null;
            using (var fs = new FileStream(imagePath, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
            using (var sha = SHA256.Create())
            {
                long len = Math.Min(length, fs.Length);
                var a = new byte[ChunkBytes];
                var b = new byte[ChunkBytes];
                long pos = 0;
                while (pos < len)
                {
                    ct.ThrowIfCancellationRequested();
                    int want = (int)Math.Min(ChunkBytes, len - pos);
                    if (ReadFull(fs, a, want) != want) throw new IOException("Leitura incompleta do arquivo de imagem.");
                    int padded = RoundUp(want, dev.SectorSize);
                    dev.Read(pos, b, padded);
                    for (int i = 0; i < want; i++)
                        if (a[i] != b[i])
                            return string.Format("divergência no byte {0} (setor {1})", pos + i, (pos + i) / dev.SectorSize);
                    sha.TransformBlock(b, 0, want, null, 0);
                    pos += want;
                    if (progress != null) progress(pos, len);
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                deviceSha256 = Fmt.Hex(sha.Hash);
                return null;
            }
        }

        private static int ReadFull(Stream s, byte[] buf, int count)
        {
            int done = 0;
            while (done < count)
            {
                int n = s.Read(buf, done, count - done);
                if (n <= 0) break;
                done += n;
            }
            return done;
        }

        private static int RoundUp(int v, int m) { return (v + m - 1) / m * m; }
    }

    public static class Fmt
    {
        public static string Bytes(long b)
        {
            if (b >= 1L << 30) return (b / (double)(1L << 30)).ToString("0.00") + " GB";
            if (b >= 1L << 20) return (b / (double)(1L << 20)).ToString("0.0") + " MB";
            if (b >= 1L << 10) return (b / 1024.0).ToString("0") + " KB";
            return b + " B";
        }

        public static string Hex(byte[] h)
        {
            var sb = new System.Text.StringBuilder(h.Length * 2);
            foreach (var x in h) sb.Append(x.ToString("x2"));
            return sb.ToString();
        }
    }
}

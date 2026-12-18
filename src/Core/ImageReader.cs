using System;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace GravadorSD.Core
{
    /// <summary>
    /// Leitura do cartão para um arquivo de imagem (.img), como o "Read" do Win32 Disk Imager:
    /// lê o cartão inteiro ou só até o fim da última partição ("Read Only Allocated Partitions").
    /// O cartão é apenas lido.
    /// </summary>
    public static class ImageReader
    {
        /// <summary>
        /// Fim (em bytes) da última partição da tabela MBR ou GPT. Retorna 0 se o cartão não tem
        /// tabela de partições (formatado sem partição) ou se ela é inválida.
        /// </summary>
        public static long PartitionsEnd(IBlockDevice dev, out string description)
        {
            description = "sem tabela de partições";
            int ss = dev.SectorSize;
            var s0 = new byte[ss];
            dev.Read(0, s0, ss);
            if (s0[510] != 0x55 || s0[511] != 0xAA) return 0;
            if (LooksLikeBootSector(s0)) { description = "sem tabela de partições (sistema de arquivos no setor 0)"; return 0; }

            bool gpt = false;
            for (int i = 0; i < 4; i++) if (s0[446 + i * 16 + 4] == 0xEE) gpt = true;
            if (gpt) return GptEnd(dev, out description);

            long maxEnd = 0;
            int count = 0;
            for (int i = 0; i < 4; i++)
            {
                int o = 446 + i * 16;
                byte type = s0[o + 4];
                long lba = U32(s0, o + 8), sectors = U32(s0, o + 12);
                if (type == 0 || sectors == 0) continue;
                maxEnd = Math.Max(maxEnd, lba + sectors);
                if (type != 0x05 && type != 0x0F && type != 0x85) count++;
                else
                {
                    // Partição estendida: as lógicas ficam dentro dela; percorre a cadeia mesmo assim.
                    long ext = lba, cur = lba;
                    var e = new byte[ss];
                    for (int guard = 0; guard < 128 && cur * ss + ss <= dev.Length; guard++)
                    {
                        dev.Read(cur * ss, e, ss);
                        if (e[510] != 0x55 || e[511] != 0xAA) break;
                        long l1 = U32(e, 446 + 8), c1 = U32(e, 446 + 12);
                        if (e[446 + 4] != 0 && c1 > 0) { maxEnd = Math.Max(maxEnd, cur + l1 + c1); count++; }
                        long l2 = U32(e, 462 + 8);
                        if (e[462 + 4] == 0 || l2 == 0) break;
                        cur = ext + l2;
                    }
                }
            }
            if (count == 0) return 0;
            long end = Math.Min(maxEnd * ss, dev.Length / ss * ss);
            description = string.Format("tabela MBR, {0} partição(ões), última termina no setor {1}", count, maxEnd - 1);
            return end;
        }

        private static long GptEnd(IBlockDevice dev, out string description)
        {
            description = "tabela GPT inválida";
            int ss = dev.SectorSize;
            var h = new byte[ss];
            dev.Read(ss, h, ss);
            if (h[0] != 'E' || h[1] != 'F' || h[2] != 'I' || h[3] != ' ' || h[4] != 'P' || h[5] != 'A' || h[6] != 'R' || h[7] != 'T') return 0;
            long entriesLba = (long)U64(h, 72);
            long n = U32(h, 80), size = U32(h, 84);
            if (n == 0 || n > 1024 || size < 128 || size > 4096) return 0;
            long bytes = n * size;
            long readLen = (bytes + ss - 1) / ss * ss;
            if (entriesLba * ss + readLen > dev.Length) return 0;
            var t = new byte[readLen];
            for (long done = 0; done < readLen;)
            {
                int c = (int)Math.Min(ImageJob.ChunkBytes, readLen - done);
                var part = new byte[c];
                dev.Read(entriesLba * ss + done, part, c);
                Buffer.BlockCopy(part, 0, t, (int)done, c);
                done += c;
            }
            long maxLast = -1;
            int count = 0;
            for (long i = 0; i < n; i++)
            {
                int o = (int)(i * size);
                bool used = false;
                for (int k = 0; k < 16; k++) if (t[o + k] != 0) { used = true; break; }
                if (!used) continue;
                count++;
                maxLast = Math.Max(maxLast, (long)U64(t, o + 40));
            }
            if (count == 0) return 0;
            // A cópia de segurança da GPT fica no fim do cartão e não entra na leitura parcial (como no Win32 Disk Imager).
            description = string.Format("tabela GPT, {0} partição(ões), última termina no setor {1}", count, maxLast);
            return Math.Min((maxLast + 1) * ss, dev.Length / ss * ss);
        }

        /// <summary>
        /// Lê os primeiros <paramref name="length"/> bytes do cartão para o arquivo. Grava primeiro em
        /// "&lt;arquivo&gt;.parcial" e só renomeia no fim, então um arquivo .img nunca fica incompleto.
        /// Retorna o SHA-256 dos bytes lidos.
        /// </summary>
        public static string Read(IBlockDevice dev, long length, string path, Action<long, long> progress, CancellationToken ct)
        {
            int ss = dev.SectorSize;
            if (length <= 0 || length % ss != 0 || length > dev.Length) throw new ArgumentException("Tamanho de leitura inválido.");
            string tmp = path + ".parcial";
            try
            {
                using (var sha = SHA256.Create())
                {
                    using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, FileOptions.SequentialScan))
                    {
                        fs.SetLength(0);
                        var buf = new byte[ImageJob.ChunkBytes];
                        long pos = 0;
                        while (pos < length)
                        {
                            ct.ThrowIfCancellationRequested();
                            int want = (int)Math.Min(buf.Length, length - pos);
                            dev.Read(pos, buf, want);
                            fs.Write(buf, 0, want);
                            sha.TransformBlock(buf, 0, want, null, 0);
                            pos += want;
                            if (progress != null) progress(pos, length);
                        }
                        fs.Flush(true);
                    }
                    sha.TransformFinalBlock(new byte[0], 0, 0);
                    if (File.Exists(path)) File.Delete(path);
                    File.Move(tmp, path);
                    return Fmt.Hex(sha.Hash);
                }
            }
            catch
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
                throw;
            }
        }

        /// <summary>Texto do arquivo .sha256 (formato do sha256sum, aceito por "sha256sum -c").</summary>
        public static string Sha256FileText(string sha, string imagePath)
        {
            return sha + " *" + Path.GetFileName(imagePath) + "\n";
        }

        private static bool LooksLikeBootSector(byte[] b)
        {
            if (b[3] == 'E' && b[4] == 'X' && b[5] == 'F' && b[6] == 'A' && b[7] == 'T') return true;
            int bps = b[11] | b[12] << 8, spc = b[13];
            return (b[0] == 0xEB || b[0] == 0xE9) && (bps == 512 || bps == 1024 || bps == 2048 || bps == 4096)
                   && spc != 0 && (spc & (spc - 1)) == 0 && (b[14] | b[15] << 8) > 0 && (b[16] == 1 || b[16] == 2);
        }

        private static long U32(byte[] b, int o) { return (uint)(b[o] | b[o + 1] << 8 | b[o + 2] << 16 | b[o + 3] << 24); }
        private static ulong U64(byte[] b, int o) { return (ulong)U32(b, o) | (ulong)U32(b, o + 4) << 32; }
    }
}

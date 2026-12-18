using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;

namespace GravadorSD.Core.Recovery
{
    /// <summary>Copia os arquivos encontrados para a pasta de destino (o cartão só é lido).</summary>
    public static class Exporter
    {
        public sealed class Outcome
        {
            /// <summary>Saved = completos; Partial = salvos com menos bytes que o tamanho declarado.</summary>
            public int Saved, Partial, Failed;
            /// <summary>Bytes realmente gravados na pasta de destino.</summary>
            public long Bytes;
            public string ReportPath;
        }

        /// <summary>Caminho de saída relativo: Apagados\pasta\nome, Existentes\pasta\nome ou Varredura\tipo\nome.</summary>
        public static string RelativePath(RecoveredItem it)
        {
            if (it.Origin == ItemOrigin.Varredura) return Path.Combine("Varredura", Bin.SafeName(it.Type), it.Name);
            string root = it.Origin == ItemOrigin.Apagado ? "Apagados" : "Existentes";
            string folder = it.Folder ?? "";
            var parts = new List<string> { root };
            foreach (var seg in folder.Split(new[] { '\\', '/' }, StringSplitOptions.RemoveEmptyEntries)) parts.Add(Bin.SafeName(seg));
            parts.Add(it.Name);
            return Path.Combine(parts.ToArray());
        }

        /// <param name="unreadable">Opcional: diz se um trecho do cartão não pôde ser lido (ficou com zeros); o arquivo que passa por ele é PARCIAL.</param>
        public static Outcome SaveAll(DeviceReader r, IList<RecoveredItem> items, string destRoot, Action<int, int, long> progress, CancellationToken ct,
            Func<long, long, bool> unreadable = null)
        {
            var o = new Outcome();
            Directory.CreateDirectory(destRoot);
            var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var report = new StringBuilder();
            report.AppendLine("arquivo_salvo;origem;nome_original;pasta_original;tipo;tamanho_bytes;modificado;situacao;observacao;setor_inicial;sha256");
            for (int i = 0; i < items.Count; i++)
            {
                ct.ThrowIfCancellationRequested();
                var it = items[i];
                string rel = RelativePath(it);
                string full = Unique(Path.Combine(destRoot, rel), used);
                string sha = "";
                string saved;
                string situation = it.Status;
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(full));
                    long written;
                    sha = SaveOne(r, it, full, ct, out written);
                    o.Bytes += written;
                    bool holes = false;
                    if (unreadable != null)
                        foreach (var ex in it.Extents) if (unreadable(ex.Offset, ex.Length)) { holes = true; break; }
                    if (written < it.Size || holes)
                    {
                        // Arquivo incompleto: fica salvo (pode ter partes úteis), mas com PARCIAL no nome e no relatório.
                        string partial = Unique(PartialName(full), used);
                        File.Move(full, partial);
                        full = partial;
                        o.Partial++;
                        situation = written < it.Size
                            ? "PARCIAL: " + written.ToString(CultureInfo.InvariantCulture) + " de " + it.Size.ToString(CultureInfo.InvariantCulture) + " bytes"
                            : "PARCIAL: trecho ilegível no cartão (com zeros no lugar)";
                        if (!string.IsNullOrEmpty(it.Status)) situation += " · " + it.Status;
                    }
                    else o.Saved++;
                    saved = full.Substring(destRoot.TrimEnd('\\', '/').Length).TrimStart('\\', '/');
                }
                catch (OperationCanceledException) { TryDelete(full); throw; }
                catch (Exception ex)
                {
                    TryDelete(full);
                    o.Failed++;
                    saved = "ERRO: " + ex.Message;
                }
                report.AppendLine(string.Join(";", new[]
                {
                    Csv(saved), Csv(it.OriginText), it.Origin == ItemOrigin.Varredura ? "" : Csv(it.Name), Csv(it.Folder), Csv(it.Type), it.Size.ToString(CultureInfo.InvariantCulture),
                    it.Modified.HasValue ? it.Modified.Value.ToString("yyyy-MM-dd HH:mm:ss") : "", Csv(situation), Csv(it.Note),
                    (it.FirstOffset / 512).ToString(CultureInfo.InvariantCulture), sha
                }));
                if (progress != null) progress(i + 1, items.Count, o.Bytes);
            }
            o.ReportPath = Unique(Path.Combine(destRoot, "relatorio.csv"), used);
            File.WriteAllText(o.ReportPath, report.ToString(), new UTF8Encoding(true));
            return o;
        }

        /// <summary>Grava um item e devolve o SHA-256 do que foi gravado; written = bytes realmente gravados.</summary>
        public static string SaveOne(DeviceReader r, RecoveredItem it, string path, CancellationToken ct, out long written)
        {
            written = 0;
            string hex;
            using (var sha = System.Security.Cryptography.SHA256.Create())
            using (var fs = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                var buf = new byte[1 << 20];
                long left = it.Size;
                foreach (var ex in it.Extents)
                {
                    long p = ex.Offset, rem = Math.Min(ex.Length, left);
                    while (rem > 0)
                    {
                        ct.ThrowIfCancellationRequested();
                        int n = r.Read(p, buf, 0, (int)Math.Min(buf.Length, rem));
                        if (n <= 0) { left = 0; break; }   // fim do cartão: o que faltou fica como PARCIAL
                        fs.Write(buf, 0, n);
                        sha.TransformBlock(buf, 0, n, null, 0);
                        written += n;
                        p += n; rem -= n; left -= n;
                    }
                    if (left <= 0) break;
                }
                sha.TransformFinalBlock(new byte[0], 0, 0);
                hex = Fmt.Hex(sha.Hash);
            }
            if (it.Modified.HasValue)
            {
                try { File.SetLastWriteTime(path, it.Modified.Value); } catch { }
            }
            return hex;
        }

        private static string Unique(string path, HashSet<string> used)
        {
            string dir = Path.GetDirectoryName(path), name = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
            if (name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) { ext = ".tar" + ext; name = name.Substring(0, name.Length - 4); }
            string p = path;
            for (int k = 2; used.Contains(p) || File.Exists(p) || Directory.Exists(p); k++) p = Path.Combine(dir, name + " (" + k + ")" + ext);
            used.Add(p);
            return p;
        }

        /// <summary>foto.jpg -> foto (PARCIAL).jpg ; backup.tar.gz -> backup (PARCIAL).tar.gz</summary>
        public static string PartialName(string path)
        {
            string dir = Path.GetDirectoryName(path), name = Path.GetFileNameWithoutExtension(path), ext = Path.GetExtension(path);
            if (name.EndsWith(".tar", StringComparison.OrdinalIgnoreCase)) { ext = ".tar" + ext; name = name.Substring(0, name.Length - 4); }
            return Path.Combine(dir, name + " (PARCIAL)" + ext);
        }

        private static void TryDelete(string p) { try { if (File.Exists(p)) File.Delete(p); } catch { } }

        private static string Csv(string s)
        {
            s = s ?? "";
            // Excel/LibreOffice executam como fórmula um campo que comece com = + - @ (ou TAB/CR antes deles);
            // o apóstrofo faz o texto aparecer como texto.
            if (s.Length > 0 && "=+-@\t\r".IndexOf(s[0]) >= 0) s = "'" + s;
            return s.IndexOfAny(new[] { ';', '"', '\n', '\r' }) >= 0 ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;
        }
    }
}

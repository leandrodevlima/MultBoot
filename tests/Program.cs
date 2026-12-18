using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using GravadorSD.Core;

static class T
{
    static int fails = 0;
    static void Check(bool ok, string msg) { Console.WriteLine((ok ? "  OK   " : "  FALHA ") + msg); if (!ok) fails++; }

    static string Run(string cmd, string args, out int code)
    {
        var p = Process.Start(new ProcessStartInfo(cmd, args) { RedirectStandardOutput = true, RedirectStandardError = true });
        string o = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit(); code = p.ExitCode; return o;
    }

    static int Main(string[] a)
    {
        string dir = a.Length > 0 ? a[0] : "/tmp/gsdtest";
        Directory.CreateDirectory(dir);
        if (a.Length > 1 && a[1] == "v113")
        {
            TestsV113(dir);
            Console.WriteLine(fails == 0 ? "\nTODOS OS TESTES PASSARAM" : $"\n{fails} FALHA(S)");
            return fails == 0 ? 0 : 1;
        }

        Console.WriteLine("== Exemplos da especificação SD Part 2, Apêndice C ==");
        var f = SdLayout.Compute(129792);
        Check(f.Kind == FsKind.Fat12 && f.FatSectors == 12 && f.PartitionStart == 39 && f.ClusterCount == 4053,
            $"63 MB FAT12: SF={f.FatSectors} NOM={f.PartitionStart} clusters={f.ClusterCount} (esperado 12/39/4053)");
        foreach (var r in new[] { new long[] { 8323072, 6162, 1015, 129792, 16384 }, new long[] { 16678912, 4122, 2035, 260352, 16384 },
                                  new long[] { 66945024, 44, 8170, 1045632, 24576 }, new long[] { 33423360, 34, 4079, 521984, 16384 } })
        {
            var l = SdLayout.Compute(r[0]);
            bool ok = l.Kind == FsKind.Fat32 && l.ReservedSectors == r[1] && l.FatSectors == r[2] && l.ClusterCount == r[3] && l.DataStartLba == r[4] && l.PartitionStart == 8192;
            Check(ok, $"FAT32 TS={r[0]}: RSC={l.ReservedSectors} SF={l.FatSectors} clusters={l.ClusterCount} dados={l.DataStartLba} (tabela A-8: {r[1]}/{r[2]}/{r[3]}/{r[4]})");
        }
        var x = SdLayout.Compute(133955584);
        Check(x.Kind == FsKind.ExFat && x.PartitionStart == 32768 && x.PartitionSectors == 133922816 && x.FatOffset == 16384 && x.FatSectors == 16384 && x.ClusterHeapOffset == 32768 && x.ClusterCount == 523008,
            $"exFAT 65408 MB: PO={x.PartitionStart} VL={x.PartitionSectors} FO={x.FatOffset} FL={x.FatSectors} CHO={x.ClusterHeapOffset} CC={x.ClusterCount}");

        Console.WriteLine("== Varredura de capacidades (consistência e alinhamento) ==");
        int bad = 0, n = 0;
        for (long ts = 4096; ts <= 4294000000L; ts = ts * 1013 / 1000 + 7)
        {
            n++;
            try
            {
                var l = SdLayout.Compute(ts);
                long dataStart = l.DataStartLba;
                bool ok = dataStart % l.BoundaryUnit == 0 && l.PartitionStart + l.PartitionSectors == ts;
                if (l.Kind == FsKind.Fat32 || l.Kind == FsKind.Fat16 || l.Kind == FsKind.Fat12)
                {
                    long clusters = (l.PartitionSectors - l.ReservedSectors - 2L * l.FatSectors - l.RootDirSectors) / l.SectorsPerCluster;
                    ok &= clusters == l.ClusterCount;
                    int bits = l.Kind == FsKind.Fat32 ? 32 : l.Kind == FsKind.Fat16 ? 16 : 12;
                    ok &= (clusters + 2) * bits <= (long)l.FatSectors * 512 * 8;
                    ok &= l.Kind == FsKind.Fat12 ? clusters < 4085 : l.Kind == FsKind.Fat16 ? clusters >= 4085 && clusters < 65525 : clusters >= 65525;
                }
                if (!ok) { bad++; if (bad < 5) Console.WriteLine("    inconsistente TS=" + ts); }
            }
            catch (Exception e) { bad++; if (bad < 5) Console.WriteLine("    erro TS=" + ts + ": " + e.Message); }
        }
        Check(bad == 0, $"{n} capacidades de 2 MB a 2 TB, {bad} inconsistentes");

        Console.WriteLine("== Formatação real + fsck ==");
        // tamanhos: 63MB, 256MB, 1GB, ~2GB, 29.72 GiB (cartão do usuário), 8GB, 64GB exFAT
        var sizes = new long[] { 129792L * 512, 256L << 20, 1L << 30, 1990L << 20, 31914983424L, 7948206080L, 63864569856L };
        foreach (var size in sizes)
        {
            string img = Path.Combine(dir, "card_" + size + ".img");
            File.Delete(img);
            using (var fs = File.Create(img)) { fs.SetLength(size); }
            FormatPlan plan;
            using (var dev = new FileBlockDevice(img))
            {
                plan = SdFormatter.Format(dev, "BOOT", null, CancellationToken.None);
                var v = SdFormatter.VerifyFormat(dev, plan, CancellationToken.None);
                Check(v == null, $"{Fmt.Bytes(size)} releitura da formatação");
            }
            // comparação consigo mesmo
            using (var dev = new FileBlockDevice(img))
            {
                var c = FormatCompare.Run(dev, "BOOT", CancellationToken.None);
                Check(c.Identical, "   comparador: cartão formatado por este programa = idêntico");
            }
            var l = plan.Layout;
            int code;
            string off = (l.PartitionStart * 512L).ToString();
            string part = Path.Combine(dir, "part.img");
            // extrai a partição via dd sparse-friendly (losetup não disponível): usa offset em fsck via arquivo copiado
            Run("bash", $"-c \"dd if={img} of={part} bs=512 skip={l.PartitionStart} conv=sparse status=none\"", out code);
            string fsck = l.Kind == FsKind.ExFat ? Run("fsck.exfat", "-n -v " + part, out code) : Run("fsck.fat", "-n -v " + part, out code);
            Check(code == 0, $"{Fmt.Bytes(size)} {l.Description}: fsck código {code}");
            if (code != 0) Console.WriteLine(fsck);
            if (l.Kind != FsKind.ExFat)
            {
                string mlabel = Run("mlabel", $"-s -i {img}@@{off} ::", out code);
                Check(mlabel.Contains("BOOT"), $"   rótulo lido pelo mtools: {mlabel.Trim()}");
                File.WriteAllBytes(Path.Combine(dir, "t.txt"), new byte[] { 65, 66, 67 });
                Run("mcopy", $"-i {img}@@{off} {Path.Combine(dir, "t.txt")} ::/TESTE.TXT", out code);
                string back = Run("mtype", $"-i {img}@@{off} ::/TESTE.TXT", out code);
                Check(back == "ABC", "   cópia e leitura de arquivo no volume");
                Run("bash", $"-c \"dd if={img} of={part} bs=512 skip={l.PartitionStart} conv=sparse status=none\"", out code);
                Run("fsck.fat", "-n " + part, out code);
                Check(code == 0, "   fsck após gravar arquivo");
            }
            else
            {
                string summary = fsck.Split('\n').FirstOrDefault(s => s.Contains("clean") || s.Contains("files")) ?? "";
                Check(summary.Contains(": clean.") && summary.Contains("directories 1"), "   (exFAT) fsck sem erros e diretório raiz presente: " + summary.Trim());
                string lab = Run("exfatlabel", part, out code);
                Check(lab.Trim().EndsWith("BOOT"), "   rótulo exFAT: " + lab.Trim());
            }
            string sf = Run("sfdisk", "-d " + img, out code);
            Check(sf.Contains("start=" + new string(' ', Math.Max(0, 8 - l.PartitionStart.ToString().Length)) + l.PartitionStart) || sf.Contains("start=        " + l.PartitionStart) || sf.Contains(l.PartitionStart.ToString()),
                "   MBR (sfdisk): " + sf.Split('\n').FirstOrDefault(s => s.Contains("start=")).Trim());
            File.Delete(part);
            File.Delete(img);
        }

        Console.WriteLine("== Comparador contra formatação diferente (mkfs.fat) ==");
        {
            string img = Path.Combine(dir, "mkfs.img");
            File.Delete(img);
            using (var fs = File.Create(img)) fs.SetLength(31914983424L);
            int code;
            Run("bash", "-c \"echo 'start=2048, type=c' | sfdisk -q " + img + " && dd if=/dev/zero of=" + dir + "/p.img bs=1 count=0 seek=31913934848 status=none && mkfs.fat -F 32 -n BOOT " + dir + "/p.img >/dev/null && dd if=" + dir + "/p.img of=" + img + " bs=1M seek=1 conv=sparse,notrunc status=none\"", out code);
            using (var dev = new FileBlockDevice(img))
            {
                var c = FormatCompare.Run(dev, "BOOT", CancellationToken.None);
                Check(!c.Identical && c.Report.Contains("2048") && c.Report.Contains("<-- diferente"), "layout diferente detectado e campos do cartão lidos na partição dele");
                Console.WriteLine(string.Join("\n", c.Report.Split('\n').Take(18).Select(z => "      " + z.TrimEnd())));
            }
            File.Delete(img); File.Delete(dir + "/p.img");
        }

        Console.WriteLine("== Gravação e verificação de imagem em 5 dispositivos simultâneos ==");
        string imgFile = Path.Combine(dir, "imagem.img");
        var rnd = new Random(42);
        var data = new byte[37 * 1024 * 1024 + 300]; // não múltiplo de 512
        rnd.NextBytes(data);
        File.WriteAllBytes(imgFile, data);
        string expectSha = Fmt.Hex(System.Security.Cryptography.SHA256.HashData(data));
        var devs = Enumerable.Range(1, 5).Select(i => Path.Combine(dir, "slot" + i + ".img")).ToArray();
        foreach (var d in devs) { File.Delete(d); using (var fs = File.Create(d)) fs.SetLength(2L << 30); }
        var sw = Stopwatch.StartNew();
        var tasks = devs.Select(d => Task.Run(() =>
        {
            using (var dev = new FileBlockDevice(d))
            {
                var plan = SdFormatter.Format(dev, "BOOT", null, CancellationToken.None);
                long wr;
                string w = ImageJob.Write(dev, imgFile, null, CancellationToken.None, out wr);
                string ds;
                string v = ImageJob.Verify(dev, imgFile, wr, null, CancellationToken.None, out ds);
                return (w, v, ds);
            }
        })).ToArray();
        Task.WaitAll(tasks);
        foreach (var t in tasks)
            Check(t.Result.w == expectSha && t.Result.v == null && t.Result.ds == expectSha, "slot: SHA gravação = SHA arquivo = SHA relido");
        Console.WriteLine($"    tempo: {sw.ElapsedMilliseconds} ms");
        // conteúdo após o fim da imagem deve ser zeros de preenchimento até o setor
        var raw = new byte[512];
        using (var fs = File.OpenRead(devs[0])) { fs.Position = data.Length / 512 * 512; fs.Read(raw, 0, 512); }
        Check(raw.Skip(data.Length % 512).All(b => b == 0), "último setor completado com zeros");
        // corrompe um byte no slot 3 e verifica que a verificação detecta
        using (var fs = new FileStream(devs[2], FileMode.Open)) { fs.Position = 12345678; int b = fs.ReadByte(); fs.Position = 12345678; fs.WriteByte((byte)(b ^ 1)); }
        using (var dev = new FileBlockDevice(devs[2]))
        {
            string ds; var v = ImageJob.Verify(dev, imgFile, data.Length, null, CancellationToken.None, out ds);
            Check(v != null && v.Contains("12345678"), "corrupção detectada: " + v);
        }
        // imagem maior que o cartão
        string small = Path.Combine(dir, "small.img");
        using (var fs = File.Create(small)) fs.SetLength(10L << 20);
        using (var dev = new FileBlockDevice(small))
        {
            long wr;
            try { ImageJob.Write(dev, imgFile, null, CancellationToken.None, out wr); Check(false, "imagem maior que cartão (com dados no excedente) deveria falhar"); }
            catch (IOException e) { Check(e.Message.Contains("maior"), "imagem maior que o cartão com dados no excedente é recusada: " + e.Message); }
        }
        // cancelamento
        var cts = new CancellationTokenSource(); cts.Cancel();
        using (var dev = new FileBlockDevice(devs[0]))
        {
            long wr;
            try { ImageJob.Write(dev, imgFile, null, cts.Token, out wr); Check(false, "cancelamento"); }
            catch (OperationCanceledException) { Check(true, "cancelamento interrompe a gravação"); }
        }
        // imagem maior que o cartão, mas excedente só com zeros: grava até o fim do cartão (como o Win32 Disk Imager)
        {
            string big = Path.Combine(dir, "big.img");
            var bd = new byte[12 * 1024 * 1024];
            new Random(7).NextBytes(bd);
            Array.Clear(bd, 10 * 1024 * 1024, 2 * 1024 * 1024);   // últimos 2 MB zerados
            File.WriteAllBytes(big, bd);
            string card = Path.Combine(dir, "card10.img");
            using (var fs = File.Create(card)) fs.SetLength(10L << 20);
            using (var dev = new FileBlockDevice(card))
            {
                long wr2;
                string sha = ImageJob.Write(dev, big, null, CancellationToken.None, out wr2);
                string ds2;
                string v2 = ImageJob.Verify(dev, big, wr2, null, CancellationToken.None, out ds2);
                var first = new byte[10 << 20]; Array.Copy(bd, first, first.Length);
                Check(wr2 == (10L << 20) && v2 == null && ds2 == sha && sha == Fmt.Hex(System.Security.Cryptography.SHA256.HashData(first)),
                    "imagem 12 MB com 2 MB finais zerados em cartão de 10 MB: gravados 10 MB e verificados");
            }
            File.Delete(big); File.Delete(card);
        }
        // conteúdo gravado idêntico ao do Win32 Disk Imager: setores 0..ceil(n/512)-1 = arquivo + zeros no último setor
        {
            string odd = Path.Combine(dir, "odd.img");
            var od = new byte[3 * 1024 * 1024 + 777]; new Random(9).NextBytes(od); File.WriteAllBytes(odd, od);
            string card = Path.Combine(dir, "card_odd.img");
            var pre = new byte[8 << 20]; for (int i = 0; i < pre.Length; i++) pre[i] = 0xEE; File.WriteAllBytes(card, pre);
            using (var dev = new FileBlockDevice(card)) { long w3; ImageJob.Write(dev, odd, null, CancellationToken.None, out w3); }
            var after = File.ReadAllBytes(card);
            long sectors = (od.Length + 511) / 512;
            bool same = true;
            for (long i = 0; i < sectors * 512; i++) { byte exp = i < od.Length ? od[i] : (byte)0; if (after[i] != exp) { same = false; break; } }
            bool rest = true;
            for (long i = sectors * 512; i < after.Length; i++) if (after[i] != 0xEE) { rest = false; break; }
            Check(same && rest, "setores 0.." + (sectors - 1) + " = imagem (último completado com zeros) e o resto do cartão intocado");
            File.Delete(odd); File.Delete(card);
        }
        // ===== Leitura do cartão para .img (como o "Read" do Win32 Disk Imager)
        Console.WriteLine("== Leitura do cartão para arquivo .img ==");
        {
            long Expected(string img)
            {
                int c;
                var js = System.Text.Json.JsonDocument.Parse(Run("sfdisk", "-J " + img, out c));
                var pt = js.RootElement.GetProperty("partitiontable");
                long ss = pt.TryGetProperty("sectorsize", out var se) ? se.GetInt64() : 512;
                long end = 0;
                foreach (var part in pt.GetProperty("partitions").EnumerateArray())
                    end = Math.Max(end, part.GetProperty("start").GetInt64() + part.GetProperty("size").GetInt64());
                return end * ss;
            }
            string MakeCard(string name, string script)
            {
                string f = Path.Combine(dir, name);
                var rnd = new byte[256 << 20]; new Random(name.Length * 7 + 1).NextBytes(rnd); File.WriteAllBytes(f, rnd);
                string sc = Path.Combine(dir, name + ".sfdisk"); File.WriteAllText(sc, script);
                int c; Run("sh", "-c \"sfdisk -q " + f + " < " + sc + "\"", out c);
                File.Delete(sc);
                return f;
            }
            var cases = new[]
            {
                Tuple.Create("mbr.img", "label: dos\nstart=2048, size=131072, type=c\nstart=133120, size=65536, type=83\n", "MBR com 2 partições"),
                Tuple.Create("ext.img", "label: dos\nstart=2048, size=65536, type=c\nstart=67584, size=327680, type=5\nstart=69632, size=81920, type=83\nstart=153600, size=40960, type=83\n", "MBR com partições lógicas (estendida)"),
                Tuple.Create("gpt.img", "label: gpt\nstart=2048, size=65536\nstart=67584, size=100000\n", "GPT com 2 partições"),
            };
            foreach (var cs in cases)
            {
                string card = MakeCard(cs.Item1, cs.Item2);
                long exp = Expected(card);
                string desc;
                long end;
                using (var dev = new FileBlockDevice(card)) end = ImageReader.PartitionsEnd(dev, out desc);
                bool partial = cs.Item1 == "gpt.img" ? end == exp : end == exp;
                Check(partial && end > 0 && end < (256L << 20), $"{cs.Item3}: fim das partições = {end} bytes (sfdisk: {exp}) · {desc}");
                string outImg = Path.Combine(dir, "lido_" + cs.Item1);
                string sha;
                using (var dev = new FileBlockDevice(card)) sha = ImageReader.Read(dev, end, outImg, null, CancellationToken.None);
                var ra = File.ReadAllBytes(outImg);
                var rb = File.ReadAllBytes(card);
                bool same = ra.Length == end && ra.AsSpan().SequenceEqual(rb.AsSpan(0, (int)end));
                Check(same && sha == Fmt.Hex(System.Security.Cryptography.SHA256.HashData(ra)) && !File.Exists(outImg + ".parcial"),
                      "   arquivo lido = primeiros " + Fmt.Bytes(end) + " do cartão, SHA-256 confere, sem sobra .parcial");
                using (var dev = new FileBlockDevice(card))
                {
                    string ds; string v = ImageJob.Verify(dev, outImg, end, null, CancellationToken.None, out ds);
                    Check(v == null && ds == sha, "   verificação (cartão relido = arquivo)");
                }
                File.Delete(outImg); File.Delete(card);
            }
            // cartão formatado por este programa: partição única até o fim -> leitura parcial = cartão inteiro
            {
                string card = Path.Combine(dir, "sdfmt.img");
                using (var fs = new FileStream(card, FileMode.Create)) fs.SetLength(1L << 30);
                using (var dev = new FileBlockDevice(card)) SdFormatter.Format(dev, "BOOT", null, CancellationToken.None);
                string desc; long end;
                using (var dev = new FileBlockDevice(card)) end = ImageReader.PartitionsEnd(dev, out desc);
                Check(end == (1L << 30), "cartão no padrão SD (1 GB): partição vai até o fim do cartão · " + desc);
                File.Delete(card);
            }
            // sem tabela de partições (sistema de arquivos no setor 0)
            {
                string card = Path.Combine(dir, "floppy.img");
                using (var fs = new FileStream(card, FileMode.Create)) fs.SetLength(64L << 20);
                int c; Run("mkfs.fat", "-F 16 " + card, out c);
                string desc; long end;
                using (var dev = new FileBlockDevice(card)) end = ImageReader.PartitionsEnd(dev, out desc);
                Check(end == 0, "sem tabela de partições: leitura só do cartão inteiro · " + desc);
                File.Delete(card);
            }
            // cancelamento: não deixa .img nem .parcial
            {
                string card = MakeCard("canc.img", "label: dos\nstart=2048, size=200000, type=c\n");
                string outImg = Path.Combine(dir, "canc_lido.img");
                var rcts = new CancellationTokenSource();
                try
                {
                    using (var dev = new FileBlockDevice(card))
                        ImageReader.Read(dev, 200L << 20, outImg, (d, t) => { if (d >= (16L << 20)) rcts.Cancel(); }, rcts.Token);
                    Check(false, "cancelamento da leitura");
                }
                catch (OperationCanceledException) { Check(!File.Exists(outImg) && !File.Exists(outImg + ".parcial"), "leitura cancelada não deixa arquivo .img nem .parcial"); }
                File.Delete(card);
            }
        }

        foreach (var d in devs) File.Delete(d);
        File.Delete(small); File.Delete(imgFile);

        TestsV113(dir);

        Console.WriteLine(fails == 0 ? "\nTODOS OS TESTES PASSARAM" : $"\n{fails} FALHA(S)");
        return fails == 0 ? 0 : 1;
    }

    // ======================================================================== v1.13
    sealed class FakeVolumes : VolumeLock.IOps<string>
    {
        public List<string> Vols = new List<string>();
        public int OpenFailures, LockFailures, DismountFailures, OpenError = 5;
        public bool VanishOnOpenFail;
        public List<string> Log = new List<string>();
        public IList<string> Volumes() { return new List<string>(Vols); }
        public bool TryOpen(string v, out string h, out int e)
        {
            h = v; e = 0;
            if (OpenFailures > 0) { OpenFailures--; e = OpenError; Log.Add("open-fail " + v); if (VanishOnOpenFail) Vols.Remove(v); return false; }
            Log.Add("open " + v); return true;
        }
        public bool Lock(string h) { if (LockFailures > 0) { LockFailures--; Log.Add("lock-fail"); return false; } Log.Add("lock " + h); return true; }
        public bool Dismount(string h) { if (DismountFailures > 0) { DismountFailures--; Log.Add("dismount-fail"); return false; } Log.Add("dismount " + h); return true; }
        public void Sleep(int ms) { }
    }

    static string Expect(Action a)
    {
        try { a(); return null; } catch (IOException ex) { return ex.Message; }
    }

    static void TestsV113(string dir)
    {
        TestsResilient(dir);
        TestsHealth(dir);
        TestsCapacity(dir);

        Console.WriteLine("== v1.17: classificação de erros pela causa ==");
        {
            var cases = new (string msg, ErrorKind kind)[]
            {
                ("Falha ao ler o setor 37298176: Foi especificado um dispositivo inexistente [código 433]", ErrorKind.ReaderLost),
                ("Falha ao gravar no setor 41607168: dispositivo desconectado [código 1167]", ErrorKind.ReaderLost),
                ("Falha ao ler o setor 7436288: O tempo limite do semáforo expirou [código 121]", ErrorKind.NoResponse),
                ("Falha ao ler o setor 7241728: erro de E/S no dispositivo (cartão ou leitor com defeito) [código 1117]", ErrorKind.IoError),
                ("Falha ao gravar no setor 2859008: Erro nos dados (verificação cíclica de redundância) [código 23]", ErrorKind.BadMemory),
                ("Verificação falhou: divergência no byte 4054281216 (setor 7918518)", ErrorKind.Mismatch),
                ("Cartão protegido contra gravação.", ErrorKind.ReadOnly),
                ("Falha ao gravar no setor 8192: acesso negado [código 5]", ErrorKind.WinBlocked),
                ("Falha ao abrir o disco 3: acesso negado [código 5]", ErrorKind.NoPermission),
                ("Não foi possível travar a unidade do cartão (em uso por outro programa). Nada foi gravado.", ErrorKind.InUse),
                ("Não foi possível desmontar a unidade do cartão. Nada foi gravado.", ErrorKind.InUse),
                ("cartão trocado após confirmar (o início do cartão mudou) · nada foi gravado", ErrorKind.Swapped),
                ("O cartão do disco 4 foi trocado ou removido.", ErrorKind.Swapped),
                ("Leitura incompleta do arquivo de imagem.", ErrorKind.ImageFile),
                ("a imagem (20,0 GB) é maior que o cartão (14,8 GB) e o excedente contém dados. Nada foi gravado.", ErrorKind.Capacity),
                ("Falha ao ler o setor 10: cartão não está pronto [código 21]", ErrorKind.NotReady),
                ("algo inesperado", ErrorKind.Unknown),
            };
            int okc = 0;
            foreach (var c in cases)
            {
                var e = ErrorClass.Classify(c.msg);
                if (e.Kind == c.kind && !string.IsNullOrEmpty(e.Title) && !string.IsNullOrEmpty(e.Action) && !e.Action.Contains("{pos}")) okc++;
                else Console.WriteLine("     falhou: " + c.msg + " -> " + e.Kind);
            }
            Check(okc == cases.Length, okc + " de " + cases.Length + " mensagens reais classificadas pela causa certa");
            var mm = ErrorClass.Classify("Verificação falhou: divergência no byte 4054281216 (setor 7918518)");
            Check(mm.Action.Contains("3,78 GB"), "divergência informa a posição em GB: " + mm.Action);
            Check(ErrorClass.Classify("x [código 433]").DeviceSide && ErrorClass.Classify("x [código 121]").DeviceSide && !ErrorClass.Classify("x [código 23]").DeviceSide,
                  "dispositivo sumiu/travou conta para queda geral do USB; memória com defeito não");
        }

        Console.WriteLine("== v1.13: travar e desmontar a unidade (falha segura) ==");
        {
            var f = new FakeVolumes { Vols = { "V1", "V2" } };
            var held = new List<string>();
            var err = Expect(() => VolumeLock.LockAll(f, held.Add));
            Check(err == null && held.Count == 2 && f.Log.Contains("dismount V1") && f.Log.Contains("dismount V2"), "dois volumes: ambos abertos, travados e desmontados");

            f = new FakeVolumes { Vols = { "V1" }, OpenFailures = 3 };
            err = Expect(() => VolumeLock.LockAll(f, null));
            Check(err == null && f.Log.Contains("dismount V1"), "volume que demora a abrir: tenta de novo e segue (3 falhas, depois abre)");

            f = new FakeVolumes { Vols = { "V1" }, OpenFailures = 100 };
            err = Expect(() => VolumeLock.LockAll(f, null));
            Check(err != null && err.Contains("Nada foi gravado") && err.Contains("erro 5"), "volume que existe e não abre: PARA antes de gravar · " + err);

            f = new FakeVolumes { Vols = { "V1", "V2" }, OpenFailures = 1, VanishOnOpenFail = true };
            held = new List<string>();
            err = Expect(() => VolumeLock.LockAll(f, held.Add));
            Check(err == null && held.Count == 1 && held[0] == "V2", "volume que deixou de existir (Windows remontou): é ignorado, o outro é travado");

            f = new FakeVolumes { Vols = { "V1" }, LockFailures = 1000 };
            err = Expect(() => VolumeLock.LockAll(f, null));
            Check(err != null && err.Contains("travar"), "volume que não trava: PARA antes de gravar");

            f = new FakeVolumes { Vols = { "V1" }, LockFailures = VolumeLock.LockAttempts };
            err = Expect(() => VolumeLock.LockAll(f, null));
            Check(err == null && f.Log.Contains("dismount V1"), "volume que só trava após forçar a desmontagem: segue");

            f = new FakeVolumes { Vols = { "V1" }, DismountFailures = 1000 };
            err = Expect(() => VolumeLock.LockAll(f, null));
            Check(err != null && err.Contains("desmontar"), "volume que não desmonta: PARA antes de gravar · " + err);

            f = new FakeVolumes { Vols = { "V1" }, DismountFailures = 2 };
            err = Expect(() => VolumeLock.LockAll(f, null));
            Check(err == null, "desmontagem que falha 2 vezes e depois funciona: segue");

            f = new FakeVolumes();
            err = Expect(() => VolumeLock.LockAll(f, null));
            Check(err == null, "cartão sem volume montado (sem partição reconhecida): segue");
        }

        Console.WriteLine("== v1.13: tabela (FAT/bitmap) lida sob demanda ==");
        {
            string f = Path.Combine(dir, "tab.bin");
            var rnd = new Random(7);
            var data = new byte[200 << 20];
            rnd.NextBytes(data);
            File.WriteAllBytes(f, data);
            using (var dev = new FileBlockDevice(f))
            {
                var r = new GravadorSD.Core.Recovery.DeviceReader(dev);
                var small = GravadorSD.Core.Recovery.TableData.Read(r, 4096, 10 << 20);
                var big = GravadorSD.Core.Recovery.TableData.Read(r, 4096, 100 << 20);
                bool ok = small.Length == (10 << 20) && big.Length == (100 << 20);
                for (int k = 0; k < 200000 && ok; k++)
                {
                    long o = (long)(rnd.NextDouble() * (big.Length - 4));
                    ok = big.U32(o) == BitConverter.ToUInt32(data, (int)(4096 + o)) && big.U16(o) == BitConverter.ToUInt16(data, (int)(4096 + o));
                }
                for (long o = (1 << 20) - 3; o < (1 << 20) + 3 && ok; o++) ok = big.U32(o) == BitConverter.ToUInt32(data, (int)(4096 + o));
                Check(ok, "FAT de 100 MB (acima do limite antigo de 64 MB): 200 mil leituras aleatórias e nas divisas de página conferem com o arquivo");
                var segs = new List<long[]> { new long[] { 1000, 30 << 20 }, new long[] { 120L << 20, 20 << 20 }, new long[] { 50L << 20, 30 << 20 } };
                var bm = GravadorSD.Core.Recovery.TableData.ReadSegments(r, segs, 75 << 20);
                ok = bm.Length == (75 << 20);
                for (int k = 0; k < 200000 && ok; k++)
                {
                    long o = (long)(rnd.NextDouble() * bm.Length);
                    long dev0 = o < (30 << 20) ? 1000 + o : o < (50 << 20) ? (120L << 20) + o - (30 << 20) : (50L << 20) + o - (50 << 20);
                    ok = bm[o] == data[dev0];
                }
                Check(ok, "bitmap de 75 MB em 3 trechos fora de ordem: 200 mil leituras conferem");
                var tail = GravadorSD.Core.Recovery.TableData.Read(r, (200L << 20) - (70L << 20), 100L << 20);
                Check(tail != null && tail.Length == (70L << 20), "tabela que passa do fim do cartão: limitada ao que existe (" + (tail == null ? 0 : tail.Length >> 20) + " MB)");
            }
            File.Delete(f);
        }

        Console.WriteLine("== v1.13: recuperação com FAT acima de 64 MB (FAT32, cluster de 512 bytes, 9 GB) ==");
        {
            string img = Path.Combine(dir, "bigfat.img");
            File.Delete(img);
            int code;
            Run("truncate", "-s 9G " + img, out code);
            string mk = Run("mkfs.fat", "-F 32 -s 1 -S 512 -n BIGFAT " + img, out code);
            Check(code == 0, "mkfs.fat 9 GB com cluster de 512 bytes");
            File.WriteAllText("/tmp/gsd_mtoolsrc", "mtools_skip_check=1\n");
            var psi = Environment.GetEnvironmentVariable("MTOOLSRC");
            Environment.SetEnvironmentVariable("MTOOLSRC", "/tmp/gsd_mtoolsrc");
            var rnd = new Random(11);
            var a1 = new byte[3 << 20]; rnd.NextBytes(a1);
            var a2 = new byte[1 << 20]; rnd.NextBytes(a2);
            var b1 = new byte[4 << 20]; rnd.NextBytes(b1);
            string fa1 = Path.Combine(dir, "a1.bin"), fa2 = Path.Combine(dir, "a2.bin"), fb1 = Path.Combine(dir, "b1.bin");
            File.WriteAllBytes(fa1, a1); File.WriteAllBytes(fa2, a2); File.WriteAllBytes(fb1, b1);
            // Tudo perto do fim do volume (entradas da FAT além dos primeiros 64 MB): a dica de "próximo cluster livre"
            // do FSInfo aponta para lá. a1 e a2 juntos, apaga a1 e grava b1 (maior): b1 fica fragmentado
            // (ocupa o buraco de a1 e continua depois de a2).
            const uint farCluster = 17500000;
            Action<uint> hint = c => { using (var w = new FileStream(img, FileMode.Open, FileAccess.ReadWrite)) { w.Position = 512 + 492; w.Write(BitConverter.GetBytes(c), 0, 4); } };
            hint(farCluster);
            Run("mcopy", $"-i {img} {fa1} ::/A1.BIN", out code);
            Run("mcopy", $"-i {img} {fa2} ::/A2.BIN", out code);
            Run("mdel", $"-i {img} ::/A1.BIN", out code);
            hint(farCluster);
            Run("mcopy", $"-i {img} {fb1} ::/FRAG.BIN", out code);
            Run("mdel", $"-i {img} ::/A2.BIN", out code);
            Environment.SetEnvironmentVariable("MTOOLSRC", psi);
            var bs = new byte[512];
            using (var fs = File.OpenRead(img)) fs.Read(bs, 0, 512);
            long fatBytes = (long)BitConverter.ToUInt32(bs, 36) * 512;
            Check(fatBytes > (64L << 20), "FAT do volume tem " + (fatBytes >> 20) + " MB (acima de 64 MB); arquivos com entradas da FAT a partir de " + (farCluster * 4L >> 20) + " MB");
            using (var dev = new FileBlockDevice(img))
            {
                var r = new GravadorSD.Core.Recovery.DeviceReader(dev);
                var res = GravadorSD.Core.Recovery.RecoveryEngine.FindInFileSystem(r, true, GravadorSD.Core.Recovery.CarveGroups.Todos, true, null, CancellationToken.None);
                var frag = res.Items.FirstOrDefault(x => x.Name.Equals("FRAG.BIN", StringComparison.OrdinalIgnoreCase) && x.Origin == GravadorSD.Core.Recovery.ItemOrigin.Existente);
                var del = res.Items.FirstOrDefault(x => x.Name.EndsWith("2.BIN", StringComparison.OrdinalIgnoreCase) && x.Origin == GravadorSD.Core.Recovery.ItemOrigin.Apagado);
                Check(frag != null && frag.Extents.Count == 2 && frag.Extents[0].Offset > (8L << 30), "arquivo existente fragmentado encontrado pela cadeia da FAT (" + (frag == null ? 0 : frag.Extents.Count) + " trechos, perto do fim do volume)");
                Check(del != null && del.Status.StartsWith("Bom"), "arquivo apagado encontrado e com situação conferida pela FAT: " + (del == null ? "-" : del.Status));
                string outDir = Path.Combine(dir, "bigfat_out");
                if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
                var outc = GravadorSD.Core.Recovery.Exporter.SaveAll(r, new[] { frag, del }.Where(x => x != null).ToList(), outDir, null, CancellationToken.None);
                Func<string, byte[], bool> same = (pth, exp) => File.Exists(pth) && File.ReadAllBytes(pth).AsSpan().SequenceEqual(exp);
                bool fragOk = frag != null && same(Path.Combine(outDir, "Existentes", frag.Name), b1);
                bool delOk = del != null && same(Path.Combine(outDir, "Apagados", del.Name), a2);
                Check(fragOk && delOk && outc.Saved == 2 && outc.Partial == 0, "arquivos salvos idênticos aos originais (fragmentado e apagado)");
                Directory.Delete(outDir, true);
            }
            File.Delete(img); File.Delete(fa1); File.Delete(fa2); File.Delete(fb1);
        }

        Console.WriteLine("== v1.13: exportação (arquivo incompleto e proteção do CSV) ==");
        {
            string f = Path.Combine(dir, "exp.bin");
            var data = new byte[8 << 20];
            new Random(3).NextBytes(data);
            File.WriteAllBytes(f, data);
            using (var dev = new FileBlockDevice(f))
            {
                var r = new GravadorSD.Core.Recovery.DeviceReader(dev);
                var ok = new GravadorSD.Core.Recovery.RecoveredItem { Origin = GravadorSD.Core.Recovery.ItemOrigin.Apagado, Name = "foto.jpg", Type = "jpg", Size = 1 << 20, Status = "Bom" };
                ok.Extents.Add(new GravadorSD.Core.Recovery.Extent(0, 1 << 20));
                var cut = new GravadorSD.Core.Recovery.RecoveredItem { Origin = GravadorSD.Core.Recovery.ItemOrigin.Apagado, Name = "=HYPERLINK(1).txt", Folder = "@pasta", Type = "txt", Size = 3 << 20, Status = "Parcial (fim do volume)" };
                cut.Extents.Add(new GravadorSD.Core.Recovery.Extent((7 << 20), 3 << 20));     // só 1 MB existe antes do fim
                var none = new GravadorSD.Core.Recovery.RecoveredItem { Origin = GravadorSD.Core.Recovery.ItemOrigin.Apagado, Name = "backup.tar.gz", Type = "gz", Size = 5000, Status = "Sem dados (início inválido)" };
                var tgz = new GravadorSD.Core.Recovery.RecoveredItem { Origin = GravadorSD.Core.Recovery.ItemOrigin.Existente, Name = "-cmd.log", Type = "log", Size = 100, Status = "+ok" };
                tgz.Extents.Add(new GravadorSD.Core.Recovery.Extent(500, 100));
                string outDir = Path.Combine(dir, "exp_out");
                if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
                var o = GravadorSD.Core.Recovery.Exporter.SaveAll(r, new List<GravadorSD.Core.Recovery.RecoveredItem> { ok, cut, none, tgz }, outDir, null, CancellationToken.None);
                Check(o.Saved == 2 && o.Partial == 2 && o.Failed == 0, $"contagem: {o.Saved} completos, {o.Partial} PARCIAL, {o.Failed} erro (esperado 2/2/0)");
                Check(o.Bytes == (1 << 20) + (1 << 20) + 100, "bytes contados = bytes realmente gravados (" + o.Bytes + ")");
                string pc = Path.Combine(outDir, "Apagados", "@pasta", "=HYPERLINK(1) (PARCIAL).txt");
                Check(File.Exists(pc) && new FileInfo(pc).Length == (1 << 20) && !File.Exists(Path.Combine(outDir, "Apagados", "@pasta", "=HYPERLINK(1).txt")),
                      "arquivo cortado salvo com (PARCIAL) no nome e só com os bytes que existem");
                Check(File.Exists(Path.Combine(outDir, "Apagados", "backup (PARCIAL).tar.gz")), "arquivo sem dados: backup.tar.gz -> backup (PARCIAL).tar.gz");
                Check(File.Exists(Path.Combine(outDir, "Apagados", "foto.jpg")) && File.ReadAllBytes(Path.Combine(outDir, "Apagados", "foto.jpg")).AsSpan().SequenceEqual(data.AsSpan(0, 1 << 20)), "arquivo completo salvo com o nome original e idêntico");
                var csv = File.ReadAllLines(Path.Combine(outDir, "relatorio.csv"), System.Text.Encoding.UTF8);
                string lc = csv.First(l => l.Contains("HYPERLINK"));
                Check(lc.Contains("PARCIAL: 1048576 de 3145728 bytes") && lc.Contains("Parcial (fim do volume)"), "relatório: situação PARCIAL com bytes gravados de bytes esperados");
                var cells = csv.Skip(1).SelectMany(l => l.Split(';')).ToList();
                Check(!cells.Any(c => c.Length > 0 && "=+-@".IndexOf(c.TrimStart('"')[0]) >= 0), "relatório: nenhum campo começa com = + - @ (não vira fórmula no Excel)");
                Check(lc.Contains("'=HYPERLINK(1).txt") && lc.Contains("'@pasta") && csv.Any(l => l.Contains("'-cmd.log") && l.Contains("'+ok")), "relatório: nomes perigosos aparecem como texto (com apóstrofo)");
                Directory.Delete(outDir, true);
            }
            File.Delete(f);
        }
    }

    // ======================================================================== v1.18: leitura tolerante a defeitos
    sealed class FaultyDevice : IBlockDevice, IDisposable
    {
        public readonly FileBlockDevice F;
        public List<(long from, long to)> Bad = new List<(long, long)>();
        public long HangFrom = -1;
        public int Lost433 = 0;
        public int Reads;
        public FaultyDevice(string p) { F = new FileBlockDevice(p); }
        public long Length => F.Length;
        public int SectorSize => F.SectorSize;
        public void Read(long o, byte[] b, int c)
        {
            Reads++;
            if (Lost433 > 0) { Lost433--; throw new IOException("Falha ao ler o setor " + o / 512 + ": Foi especificado um dispositivo inexistente [código 433]"); }
            if (HangFrom >= 0 && o + c > HangFrom) throw new IOException("Falha ao ler o setor " + o / 512 + ": O tempo limite do semáforo expirou [código 121]");
            foreach (var r in Bad) if (o < r.to && r.from < o + c)
                {
                    if (Transient > 0) { if (--Transient == 0) Bad.Clear(); }
                    throw new IOException("Falha ao ler o setor " + o / 512 + ": Erro nos dados (verificação cíclica de redundância) [código 23]");
                }
            F.Read(o, b, c);
        }
        public bool ClearOnWrite;        // trecho ruim "some" ao ser regravado (dado corrompido por gravação interrompida)
        public int Transient;            // próximas N leituras nos trechos ruins falham, depois leem normal
        public void Write(long o, byte[] b, int c)
        {
            if (ClearOnWrite) Bad.RemoveAll(r => o <= r.from && r.to <= o + c);
            F.Write(o, b, c);
        }
        public void Flush() { }
        public void Dispose() { F.Dispose(); }
    }

    static void TestsResilient(string dir)
    {
        Console.WriteLine("== v1.18: leitura tolerante a defeitos (recuperação) ==");
        string img = Path.Combine(dir, "faulty.img");
        long size = 96L << 20;
        var data = new byte[size];
        var rnd = new Random(5);
        // 12 textos de 40 KB espalhados (um a cada 8 MB), com zeros em volta: a varredura acha cada um como texto.
        var starts = new List<long>();
        for (int k = 0; k < 12; k++)
        {
            long at = (k * 8L << 20) + (1L << 20);
            starts.Add(at);
            var txt = System.Text.Encoding.ASCII.GetBytes(string.Concat(Enumerable.Range(0, 2000).Select(n => "linha " + k + "-" + n + " ok\n")));
            Array.Copy(txt, 0, data, at, Math.Min(txt.Length, 40000));
        }
        File.WriteAllBytes(img, data);
        // trecho ilegível no meio do 4º texto (8 MB*3 + 1 MB)
        long badFrom = starts[3] + 8192, badTo = badFrom + 4096;

        int baseline;
        using (var f = new FileBlockDevice(img))
        {
            var items = new List<GravadorSD.Core.Recovery.RecoveredItem>();
            new GravadorSD.Core.Recovery.Carver(new GravadorSD.Core.Recovery.DeviceReader(f), GravadorSD.Core.Recovery.CarveGroups.Todos, CancellationToken.None).Scan(items, null);
            baseline = items.Count;
        }
        using (var fd = new FaultyDevice(img))
        {
            fd.Bad.Add((badFrom, badTo));
            bool threw = false;
            try
            {
                var items = new List<GravadorSD.Core.Recovery.RecoveredItem>();
                new GravadorSD.Core.Recovery.Carver(new GravadorSD.Core.Recovery.DeviceReader(fd), GravadorSD.Core.Recovery.CarveGroups.Todos, CancellationToken.None).Scan(items, null);
            }
            catch (IOException) { threw = true; }
            Check(threw, "controle: sem a leitura tolerante, a varredura para no primeiro setor com erro (como no pendrive de 08/12)");
        }
        using (var fd = new FaultyDevice(img))
        {
            fd.Bad.Add((badFrom, badTo));
            var rd = new ResilientDevice(fd, null, CancellationToken.None);
            var items = new List<GravadorSD.Core.Recovery.RecoveredItem>();
            new GravadorSD.Core.Recovery.Carver(new GravadorSD.Core.Recovery.DeviceReader(rd), GravadorSD.Core.Recovery.CarveGroups.Todos, CancellationToken.None).Scan(items, null);
            Check(items.Count >= baseline - 1 && items.Count >= 11, $"varredura vai até o fim: {items.Count} achados (sem defeito: {baseline})");
            Check(rd.Regions.Count == 1 && rd.Regions[0].Length == ResilientDevice.SubPieceSize && rd.Regions[0].Offset == badFrom && rd.Overlaps(badFrom, 1) && !rd.Overlaps(starts[5], 4096),
                  "só os 4 KB com o setor ruim ficam com zeros: " + rd.Summary());
            string outDir = Path.Combine(dir, "faulty_out");
            if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
            // um arquivo (como os de tamanho declarado no cabeçalho) que atravessa o trecho ilegível
            var across = new GravadorSD.Core.Recovery.RecoveredItem { Origin = GravadorSD.Core.Recovery.ItemOrigin.Varredura, Name = "atravessa.bin", Type = "bin", Size = 256 << 10, Status = "Bom" };
            across.Extents.Add(new GravadorSD.Core.Recovery.Extent(badFrom - (64 << 10), 256 << 10));
            items.Add(across);
            var o = GravadorSD.Core.Recovery.Exporter.SaveAll(new GravadorSD.Core.Recovery.DeviceReader(rd), items, outDir, null, CancellationToken.None, rd.Overlaps);
            var parc = Directory.GetFiles(outDir, "*PARCIAL*", SearchOption.AllDirectories);
            Check(o.Partial >= 1 && parc.Length == o.Partial && o.Failed == 0, $"o arquivo que passa pelo trecho ilegível sai como PARCIAL ({o.Partial}), os outros completos ({o.Saved})");
            Directory.Delete(outDir, true);
        }
        using (var fd = new FaultyDevice(img))
        {
            // vários trechos ruins seguidos: os saltos crescem e a leitura não fica presa
            for (long a = 40L << 20; a < 72L << 20; a += 1L << 20) fd.Bad.Add((a, a + 512));
            var rd = new ResilientDevice(fd, null, CancellationToken.None);
            var r = new GravadorSD.Core.Recovery.DeviceReader(rd);
            var buf = new byte[1 << 20];
            for (long p = 0; p < size; p += buf.Length) r.Read(p, buf, 0, buf.Length);
            Check(rd.Bytes(ResilientDevice.RegionKind.Pulado) > 0 && fd.Reads < 400, $"32 MB com erro em sequência: pulou {rd.Bytes(ResilientDevice.RegionKind.Pulado) >> 20} MB em vez de tentar tudo ({fd.Reads} leituras) · {rd.Summary()}");
            Check(!rd.Overlaps(80L << 20, 1 << 20), "depois do trecho ruim, a leitura volta ao normal");
        }
        using (var fd = new FaultyDevice(img))
        {
            // pendrive que trava a partir de 50 MB (como o de 08/12, código 121)
            fd.HangFrom = 50L << 20;
            var rd = new ResilientDevice(fd, null, CancellationToken.None);
            var r = new GravadorSD.Core.Recovery.DeviceReader(rd);
            var buf = new byte[1 << 20];
            var sw = Stopwatch.StartNew();
            for (long p = 0; p < size; p += buf.Length) r.Read(p, buf, 0, buf.Length);
            Check(rd.GaveUpAt > 0 && rd.GaveUpAt <= 56L << 20 && sw.Elapsed.TotalSeconds < 30, $"dispositivo que trava: desiste em {rd.GaveUpAt >> 20} MB depois de {ResilientDevice.GiveUpAfterHangs} travamentos · {rd.Summary()}");
            Check(!rd.Overlaps(0, 49L << 20), "o que vem antes do travamento foi lido normalmente");
        }
        using (var fd = new FaultyDevice(img))
        {
            // leitor que desconecta uma vez (433) e volta: reabre e continua sem perder nada
            fd.Lost433 = 1;
            int reopened = 0;
            FaultyDevice again = null;
            var rd = new ResilientDevice(fd, () => { reopened++; again = new FaultyDevice(img); return again; }, CancellationToken.None);
            var r = new GravadorSD.Core.Recovery.DeviceReader(rd);
            var buf = new byte[1 << 20];
            bool same = true;
            for (long p = 0; p < size; p += buf.Length) { r.Read(p, buf, 0, buf.Length); if (!buf.AsSpan().SequenceEqual(data.AsSpan((int)p, buf.Length))) same = false; }
            Check(same && rd.Reconnects == 1 && reopened == 1 && rd.Regions.Count == 0, "leitor que desconecta e volta: reabre e lê tudo igual ao original (" + rd.Summary() + ")");
            rd.Dispose();
        }
        File.Delete(img);
        TestsDamagedCarve(dir);
    }

    /// <summary>JPEG mínimo (APP0, quadro, SOS, dados, FFD9) com dados comprimidos sem 0xFF.</summary>
    static byte[] FakeJpeg(int dataLen, int seed)
    {
        var ms = new MemoryStream();
        ms.Write(new byte[] { 0xFF, 0xD8, 0xFF, 0xE0, 0, 16, (byte)'J', (byte)'F', (byte)'I', (byte)'F', 0, 1, 1, 0, 0, 1, 0, 1, 0, 0 });
        ms.Write(new byte[] { 0xFF, 0xC0, 0, 17, 8, 1, 0, 1, 0, 3, 1, 0x22, 0, 2, 0x11, 1, 3, 0x11, 1 });
        ms.Write(new byte[] { 0xFF, 0xDA, 0, 12, 3, 1, 0, 2, 0x11, 3, 0x11, 0, 0x3F, 0 });
        var d = new byte[dataLen];
        new Random(seed).NextBytes(d);
        for (int i = 0; i < d.Length; i++) if (d[i] == 0xFF) d[i] = 0x7F;
        ms.Write(d);
        ms.Write(new byte[] { 0xFF, 0xD9 });
        return ms.ToArray();
    }

    static void TestsDamagedCarve(string dir)
    {
        Console.WriteLine("== v1.18: foto que passa por trecho ilegível ==");
        string img = Path.Combine(dir, "damaged.img");
        var data = new byte[32L << 20];
        var j1 = FakeJpeg(200 * 1024, 1); var j2 = FakeJpeg(150 * 1024, 2);
        long at1 = 2L << 20, at2 = 9L << 20;
        Array.Copy(j1, 0, data, at1, j1.Length);
        Array.Copy(j2, 0, data, at2, j2.Length);
        File.WriteAllBytes(img, data);
        long badFrom = at1 + (100 << 10) + 512, badTo = badFrom + 1024;   // 1 KB ruim no meio da 1ª foto
        using (var f = new FileBlockDevice(img))
        {
            var items = new List<GravadorSD.Core.Recovery.RecoveredItem>();
            new GravadorSD.Core.Recovery.Carver(new GravadorSD.Core.Recovery.DeviceReader(f), GravadorSD.Core.Recovery.CarveGroups.Todos, CancellationToken.None).Scan(items, null);
            Check(items.Count == 2 && items.All(i => i.Status.StartsWith("Bom")) && items[0].Size == j1.Length, "controle: sem defeito, as 2 fotos são achadas completas");
        }
        using (var fd = new FaultyDevice(img))
        {
            fd.Bad.Add((badFrom, badTo));
            var rd = new ResilientDevice(fd, null, CancellationToken.None);
            var r = new GravadorSD.Core.Recovery.DeviceReader(rd);
            var items = new List<GravadorSD.Core.Recovery.RecoveredItem>();
            new GravadorSD.Core.Recovery.Carver(r, GravadorSD.Core.Recovery.CarveGroups.Todos, CancellationToken.None).Scan(items, null);
            var d = items.FirstOrDefault(i => i.FirstOffset == at1);
            Check(d != null && d.Status == GravadorSD.Core.Recovery.Carver.DamagedStatus && d.Size == j1.Length,
                  "foto com setor ilegível no meio não some: sai como provável, com o tamanho certo (" + (d == null ? "não achada" : d.Size + " de " + j1.Length + " bytes") + ")");
            Check(items.Any(i => i.FirstOffset == at2 && i.Status.StartsWith("Bom")), "a foto seguinte continua boa");
            Check(new GravadorSD.Core.Recovery.Carver(r, GravadorSD.Core.Recovery.CarveGroups.Todos, CancellationToken.None).Check(d) == null,
                  "apagado que passa por trecho ilegível não é dado como \"conteúdo conferido\"");
            string outDir = Path.Combine(dir, "damaged_out");
            if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
            var o = GravadorSD.Core.Recovery.Exporter.SaveAll(r, items, outDir, null, CancellationToken.None, rd.Overlaps);
            var parc = Directory.GetFiles(outDir, "*PARCIAL*", SearchOption.AllDirectories);
            bool ok = parc.Length == 1;
            if (ok)
            {
                var got = File.ReadAllBytes(parc[0]);
                int diff = 0, nonZeroDiff = 0;
                for (int i = 0; i < got.Length; i++) if (got[i] != j1[i]) { diff++; if (got[i] != 0) nonZeroDiff++; }
                ok = got.Length == j1.Length && diff > 0 && diff <= 8192 && nonZeroDiff == 0;
                Check(ok, $"foto salva como PARCIAL: igual à original exceto {diff} bytes zerados (trecho ilegível, até 8 KB)");
            }
            else Check(false, "foto salva como PARCIAL");
            Directory.Delete(outDir, true);
        }
        File.Delete(img);
    }

    // ======================================================================== v1.18: verificar saúde
    /// <summary>Pendrive falsificado: informa "claimed" bytes mas só tem "real". wrap = endereços dão a volta; senão, o que passa do real some (lê zeros).</summary>
    sealed class FakeFlash : IBlockDevice
    {
        readonly byte[] mem; readonly long claimed; readonly bool wrap;
        public FakeFlash(long claimed, int real, bool wrap) { this.claimed = claimed; mem = new byte[real]; this.wrap = wrap; new Random(9).NextBytes(mem); }
        public long Length => claimed;
        public int SectorSize => 512;
        public void Read(long o, byte[] b, int c)
        {
            for (int i = 0; i < c; i += 512)
            {
                long p = o + i;
                if (wrap) Array.Copy(mem, p % mem.Length, b, i, 512);
                else if (p < mem.Length) Array.Copy(mem, p, b, i, 512);
                else Array.Clear(b, i, 512);
            }
        }
        public void Write(long o, byte[] b, int c)
        {
            for (int i = 0; i < c; i += 512)
            {
                long p = o + i;
                if (wrap) Array.Copy(b, i, mem, p % mem.Length, 512);
                else if (p < mem.Length) Array.Copy(b, i, mem, p, 512);
            }
        }
        public void Flush() { }
    }

    /// <summary>Falsificado "limbo" com cache: o que passa do tamanho real fica só no cache (os últimos N bytes gravados)
    /// até o dispositivo ser retirado (Replug esvazia o cache).</summary>
    sealed class CachedFake : IBlockDevice
    {
        readonly byte[] mem; readonly long claimed; readonly long cacheBytes;
        readonly LinkedList<long> lru = new LinkedList<long>();
        readonly Dictionary<long, (byte[] data, LinkedListNode<long> node)> cache = new Dictionary<long, (byte[], LinkedListNode<long>)>();
        public CachedFake(long claimed, int real, long cacheBytes) { this.claimed = claimed; mem = new byte[real]; this.cacheBytes = cacheBytes; new Random(5).NextBytes(mem); }
        public long Length => claimed;
        public int SectorSize => 512;
        public void Replug() { cache.Clear(); lru.Clear(); }
        public void Read(long o, byte[] b, int c)
        {
            for (int i = 0; i < c; i += 512)
            {
                long p = o + i;
                if (cache.TryGetValue(p, out var e)) Array.Copy(e.data, 0, b, i, 512);
                else if (p < mem.Length) Array.Copy(mem, p, b, i, 512);
                else Array.Clear(b, i, 512);
            }
        }
        public void Write(long o, byte[] b, int c)
        {
            for (int i = 0; i < c; i += 512)
            {
                long p = o + i;
                if (p < mem.Length) Array.Copy(b, i, mem, p, 512);
                if (cache.TryGetValue(p, out var old)) { lru.Remove(old.node); cache.Remove(p); }
                var d = new byte[512]; Array.Copy(b, i, d, 0, 512);
                cache[p] = (d, lru.AddLast(p));
                while (cache.Count * 512L > cacheBytes) { cache.Remove(lru.First.Value); lru.RemoveFirst(); }
            }
        }
        public void Flush() { }
    }

    static void TestsCapacity(string dir)
    {
        Console.WriteLine("== v1.20: teste de capacidade real ==");
        string bk = Path.Combine(dir, "saude", "cap.bin");
        // Saudável: capacidade real = informada e conteúdo idêntico depois.
        string img = Path.Combine(dir, "cap.img");
        var data = new byte[96 << 20];
        new Random(33).NextBytes(data);
        File.WriteAllBytes(img, data);
        int replugCalls = 0;
        var r = HealthCheck.Capacity(() => new FileBlockDevice(img), (n, ct) => { replugCalls++; return true; }, bk, null, CancellationToken.None);
        Check(r.Level == 0 && r.RealCapacity == -1 && r.Verdict.StartsWith("SAUDÁVEL") && replugCalls == 1, "dispositivo bom: " + r.Verdict + " (retirar/recolocar " + replugCalls + "x)");
        Check(File.ReadAllBytes(img).AsSpan().SequenceEqual(data) && !File.Exists(bk), "dispositivo bom: conteúdo idêntico ao original e cópia de segurança apagada");

        // Tamanho que não é múltiplo de 64 KB (comum em cartões): blocos não se sobrepõem e o último setor conta.
        var odd = new byte[(96 << 20) + 7 * 512];
        new Random(34).NextBytes(odd);
        File.WriteAllBytes(img, odd);
        r = HealthCheck.Capacity(() => new FileBlockDevice(img), (n, ct) => true, bk, null, CancellationToken.None);
        Check(r.Level == 0 && File.ReadAllBytes(img).AsSpan().SequenceEqual(odd), "tamanho fora de múltiplo de 64 KB: " + r.Verdict + "; conteúdo idêntico");
        File.WriteAllBytes(img, data);

        // Limbo: 512 MB informados, 150 MB reais (não é potência de 2): capacidade real com precisão de 64 KB.
        long real = 150L << 20;
        var limbo = new FakeFlash(512L << 20, (int)real, false);
        var keep = new byte[real]; limbo.Read(0, keep, (int)real);
        r = HealthCheck.Capacity(() => limbo, (n, ct) => true, bk, null, CancellationToken.None);
        Check(r.Verdict.StartsWith("FALSIFICADO") && r.RealCapacity <= real && real - r.RealCapacity <= HealthCheck.ProbeBlock,
              $"limbo 150 MB de 512 MB: {r.Verdict} · real medido {r.RealCapacity} bytes (diferença {real - r.RealCapacity})");
        var now = new byte[real]; limbo.Read(0, now, (int)real);
        Check(now.AsSpan().SequenceEqual(keep), "limbo: a parte real ficou idêntica à original");

        // Wraparound: 512 MB informados, 128 MB reais (dá a volta).
        var wrap = new FakeFlash(512L << 20, 128 << 20, true);
        keep = new byte[128 << 20]; wrap.Read(0, keep, keep.Length);
        r = HealthCheck.Capacity(() => wrap, (n, ct) => true, bk, null, CancellationToken.None);
        Check(r.Verdict.StartsWith("FALSIFICADO") && r.RealCapacity == 128L << 20 && r.Verdict.Contains("dá a volta"), "wraparound 128 MB de 512 MB: " + r.Verdict + " · real " + r.RealCapacity);
        now = new byte[128 << 20]; wrap.Read(0, now, now.Length);
        Check(now.AsSpan().SequenceEqual(keep), "wraparound: a parte real ficou idêntica à original");

        // Cache maior que a área de esvaziar: sem retirar, o falsificado passaria; retirando, é pego.
        var cf = new CachedFake(512L << 20, 100 << 20, 300L << 20);
        r = HealthCheck.Capacity(() => cf, (n, ct) => false, bk, null, CancellationToken.None);
        bool maskedWithoutReplug = !r.Verdict.StartsWith("FALSIFICADO");
        cf = new CachedFake(512L << 20, 100 << 20, 300L << 20);
        r = HealthCheck.Capacity(() => cf, (n, ct) => { cf.Replug(); return true; }, bk, null, CancellationToken.None);
        Check(maskedWithoutReplug && r.Verdict.StartsWith("FALSIFICADO") && Math.Abs(r.RealCapacity - (100L << 20)) <= HealthCheck.ProbeBlock
              && r.Details.Any(d => d.Contains("cache que esconde")),
              "cache de 300 MB: sem retirar não dá para ver; retirando e recolocando: " + r.Verdict + " · " + r.Details.FirstOrDefault(d => d.Contains("cache")));
        // Cache menor que a área de esvaziar: pego mesmo pulando a etapa de retirar.
        cf = new CachedFake(512L << 20, 100 << 20, 16L << 20);
        r = HealthCheck.Capacity(() => cf, (n, ct) => false, bk, null, CancellationToken.None);
        Check(r.Verdict.StartsWith("FALSIFICADO") && Math.Abs(r.RealCapacity - (100L << 20)) <= HealthCheck.ProbeBlock, "cache de 16 MB, sem retirar: " + r.Verdict);

        // Formatação completa: zeros do primeiro ao último setor.
        File.WriteAllBytes(img, odd);
        using (var f = new FileBlockDevice(img)) ImageJob.WipeZeros(f, null, CancellationToken.None);
        var wiped = File.ReadAllBytes(img);
        Check(wiped.Length == odd.Length && Array.TrueForAll(wiped, b => b == 0), "apagar tudo: dispositivo inteiro zerado (" + wiped.Length + " bytes, até o último setor)");
        File.WriteAllBytes(img, data);

        // Interrompido no meio: conteúdo devolvido.
        File.WriteAllBytes(img, data);
        var cts = new CancellationTokenSource();
        r = HealthCheck.Capacity(() => new FileBlockDevice(img), (n, ct) => { cts.Cancel(); ct.ThrowIfCancellationRequested(); return true; }, bk, null, cts.Token);
        Check(r.Cancelled && File.ReadAllBytes(img).AsSpan().SequenceEqual(data) && !File.Exists(bk), "interrompido ao pedir para retirar: " + r.Verdict + "; conteúdo idêntico");
        File.Delete(img);
    }

    static void TestsHealth(string dir)
    {
        Console.WriteLine("== v1.18: verificar saúde (teste rápido, varredura, teste completo) ==");
        string bk = Path.Combine(dir, "saude", "backup.bin");
        string img = Path.Combine(dir, "health.img");
        var data = new byte[128 << 20];
        new Random(21).NextBytes(data);
        File.WriteAllBytes(img, data);
        string before;
        using (var sha = System.Security.Cryptography.SHA256.Create()) before = Convert.ToHexString(sha.ComputeHash(data));

        using (var f = new FileBlockDevice(img))
        {
            var r = HealthCheck.Quick(f, bk, null, CancellationToken.None);
            Check(r.Level == 0 && r.Count(HealthCheck.CellState.Ok) + r.Count(HealthCheck.CellState.Lento) == HealthCheck.Cells, "cartão bom, teste rápido: " + r.Verdict);
        }
        string after;
        using (var sha = System.Security.Cryptography.SHA256.Create()) after = Convert.ToHexString(sha.ComputeHash(File.ReadAllBytes(img)));
        Check(before == after && !File.Exists(bk), "teste rápido preservou os dados (SHA-256 igual antes e depois) e apagou a cópia de segurança");

        using (var cts = new CancellationTokenSource())
        using (var f = new FileBlockDevice(img))
        {
            int calls = 0;
            var r = HealthCheck.Quick(f, bk, (m, p) => { if (p > 0.35 && calls++ == 0) cts.Cancel(); }, cts.Token);
            string mid;
            using (var sha = System.Security.Cryptography.SHA256.Create()) mid = Convert.ToHexString(sha.ComputeHash(File.ReadAllBytes(img)));
            Check(r.Cancelled && mid == before, "interrompido no meio da gravação de teste: o conteúdo original foi restaurado mesmo assim");
        }

        var wrap = new FakeFlash(512L << 20, 128 << 20, true);
        var rq = HealthCheck.Quick(wrap, bk, null, CancellationToken.None);
        Check(rq.Level == 2 && rq.Verdict.StartsWith("FALSIFICADO") && rq.RealCapacity == (128L << 20),
              $"falsificado (512 MB informados, 128 MB reais, endereços dão a volta): {rq.Verdict}");
        var limbo = new FakeFlash(512L << 20, 128 << 20, false);
        var rl = HealthCheck.Quick(limbo, bk, null, CancellationToken.None);
        Check(rl.Level == 2 && rl.Verdict.StartsWith("FALSIFICADO") && Math.Abs(rl.RealCapacity - (128L << 20)) < (2L << 20),
              $"falsificado (dados além de 128 MB somem): {rl.Verdict}");

        // v1.19: posição com dado antigo ilegível (gravação interrompida) que regrava certo: ATENÇÃO, não COM DEFEITO;
        // os setores legíveis da posição voltam iguais e só o setor que já estava ilegível fica com zeros.
        {
            var offs = HealthCheck.QuickOffsets(data.Length, 512);
            long cell = offs[400], badSec = cell + 3 * 512;
            using (var fd = new FaultyDevice(img))
            {
                fd.Bad.Add((badSec, badSec + 512));
                fd.ClearOnWrite = true;
                var r = HealthCheck.Quick(fd, bk, null, CancellationToken.None);
                Check(r.Level == 1 && r.Verdict.StartsWith("ATENÇÃO") && r.Count(HealthCheck.CellState.AntigoIlegivel) == 1 && r.Count(HealthCheck.CellState.ErroLeitura) == 0,
                      "dado antigo ilegível que regrava certo: " + r.Verdict);
            }
            var now = File.ReadAllBytes(img);
            int diff = 0, nz = 0;
            for (long i = 0; i < data.Length; i++) if (now[i] != data[i]) { diff++; if (i < badSec || i >= badSec + 512) nz++; }
            bool zeroed = true;
            for (long i = badSec; i < badSec + 512; i++) if (now[i] != 0) zeroed = false;
            Check(nz == 0 && zeroed && !File.Exists(bk), $"só o setor que já estava ilegível ficou com zeros ({diff} bytes); o resto da posição e do cartão ficou igual");
            File.WriteAllBytes(img, data);
            using (var fd = new FaultyDevice(img))
            {
                fd.Bad.Add((badSec, badSec + 512));   // memória ruim de verdade: continua ilegível depois de regravar
                var r = HealthCheck.Quick(fd, bk, null, CancellationToken.None);
                Check(r.Level == 2 && r.Verdict.StartsWith("COM DEFEITO") && r.Count(HealthCheck.CellState.ErroLeitura) == 1, "setor que continua ilegível depois de regravar: " + r.Verdict);
            }
            File.WriteAllBytes(img, data);
            if (File.Exists(bk)) File.Delete(bk);
            using (var fd = new FaultyDevice(img))
            {
                fd.Bad.Add((badSec, badSec + 512));
                fd.Transient = 1;                      // uma falha passageira: a nova tentativa lê
                var r = HealthCheck.Quick(fd, bk, null, CancellationToken.None);
                Check(r.Level == 0, "erro de leitura passageiro (lê na segunda tentativa) não reprova: " + r.Verdict);
            }
            string chk;
            using (var sha = System.Security.Cryptography.SHA256.Create()) chk = Convert.ToHexString(sha.ComputeHash(File.ReadAllBytes(img)));
            Check(chk == before, "depois do erro passageiro o cartão ficou idêntico ao original");
        }

        using (var fd = new FaultyDevice(img))
        {
            fd.Bad.Add((90L << 20, (90L << 20) + 512));
            var rs = HealthCheck.Surface(new ResilientDevice(fd, null, CancellationToken.None), null, CancellationToken.None);
            Check(rs.Level == 2 && rs.Count(HealthCheck.CellState.ErroLeitura) >= 1 && rs.Verdict.Contains("DEFEITO"), "varredura acha o trecho ilegível: " + rs.Verdict);
        }
        using (var fd = new FaultyDevice(img))
        {
            fd.HangFrom = 100L << 20;
            var rs = HealthCheck.Surface(new ResilientDevice(fd, null, CancellationToken.None), null, CancellationToken.None);
            Check(rs.Level == 2 && rs.RealCapacity > 0 && rs.RealCapacity <= (116L << 20), "varredura de pendrive que trava: " + rs.Verdict);
        }
        using (var f = new FileBlockDevice(img))
        {
            var rs = HealthCheck.Surface(new ResilientDevice(f, null, CancellationToken.None), null, CancellationToken.None);
            Check(rs.Level == 0, "varredura de cartão bom: " + rs.Verdict);
        }

        using (var f = new FileBlockDevice(img))
        {
            var rf = HealthCheck.Full(f, null, CancellationToken.None);
            Check(rf.Level == 0, "teste completo, cartão bom: " + rf.Verdict);
        }
        var rw = HealthCheck.Full(new FakeFlash(512L << 20, 128 << 20, true), null, CancellationToken.None);
        Check(rw.Level == 2 && rw.Verdict.StartsWith("FALSIFICADO") && rw.RealCapacity == (128L << 20) && rw.Verdict.Contains("repetidos"), "teste completo, falsificado que dá a volta: " + rw.Verdict);
        var rz = HealthCheck.Full(new FakeFlash(512L << 20, 128 << 20, false), null, CancellationToken.None);
        Check(rz.Level == 2 && rz.Verdict.StartsWith("FALSIFICADO") && rz.RealCapacity == (128L << 20), "teste completo, falsificado que perde dados: " + rz.Verdict);
        using (var fd = new FaultyDevice(img))
        {
            fd.Bad.Add((60L << 20, (60L << 20) + 4096));
            var rf = HealthCheck.Full(fd, null, CancellationToken.None);
            Check(rf.Level == 2 && rf.Verdict.StartsWith("COM DEFEITO") && rf.Verdict.Contains("KB"), "teste completo, cartão com bloco ruim: " + rf.Verdict);
        }
        File.Delete(img);
    }
}

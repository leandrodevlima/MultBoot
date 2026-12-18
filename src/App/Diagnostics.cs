using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using GravadorSD.Core;

namespace GravadorSD.App
{
    /// <summary>
    /// Relatório somente leitura dos discos e leitores vistos pelo programa (nada é gravado nos
    /// cartões). Usado para conferir a detecção dos leitores num computador real.
    /// </summary>
    internal static class Diagnostics
    {
        public static string Run()
        {
            var sb = new StringBuilder();
            sb.AppendLine(Program.AppName + " " + Program.Version + " — diagnóstico de leitores (somente leitura)");
            sb.AppendLine("Data: " + DateTime.Now.ToString("dd/MM/yyyy HH:mm:ss"));
            sb.AppendLine("Windows: " + Environment.OSVersion.VersionString + (Environment.Is64BitOperatingSystem ? " 64 bits" : " 32 bits") +
                          "; processo " + (Environment.Is64BitProcess ? "64" : "32") + " bits");
            sb.AppendLine();

            List<DiskInterface> itfs;
            try { itfs = Native.DiskInterfaces(); }
            catch (Exception ex) { itfs = new List<DiskInterface>(); sb.AppendLine("Falha na enumeração SetupAPI: " + ex.Message); }
            sb.AppendLine("Interfaces de disco encontradas: " + itfs.Count);
            var letters = Native.VolumeLettersByDisk();
            var prot = new WinDiskProvider().ProtectedDisks(new[] { Environment.GetEnvironmentVariable("SystemDrive") + "\\", System.Windows.Forms.Application.ExecutablePath });
            sb.AppendLine("Discos protegidos (Windows/programa): " + (prot.Count == 0 ? "nenhum" : string.Join(", ", prot.OrderBy(x => x))));
            sb.AppendLine();

            foreach (var itf in itfs)
            {
                int num;
                using (var h = Native.Open(itf.DevicePath, 0, 0)) num = h.IsInvalid ? -1 : Native.DeviceNumber(h);
                sb.AppendLine("Disco " + num + ": " + itf.FriendlyName);
                sb.AppendLine("  ID do leitor: " + itf.InstanceId);
                sb.AppendLine("  Localização:  " + (itf.Location.Length > 0 ? itf.Location : "(não informada)"));
                sb.AppendLine("  Caminho da porta: " + (itf.PortPath.Length > 0 ? itf.PortPath : "(não informado)"));
                sb.AppendLine("  Porta física (USB 2/3 unificadas): " + (itf.CanonicalPortPath.Length > 0 ? itf.CanonicalPortPath : "-") + (itf.CompanionInfo.Length > 0 ? "   [" + itf.CompanionInfo + "]" : ""));
                if (num < 0) { sb.AppendLine("  (sem número de disco)"); sb.AppendLine(); continue; }
                using (var h = Native.Open(@"\\.\PhysicalDrive" + num, Native.GENERIC_READ, 0))
                {
                    if (h.IsInvalid) { sb.AppendLine("  Não foi possível abrir (execute como administrador)."); sb.AppendLine(); continue; }
                    int bus; bool removable;
                    var d = Native.DescribeRaw(h, num, out bus, out removable);
                    if (d == null) { sb.AppendLine("  Descritor indisponível."); sb.AppendLine(); continue; }
                    bool eligible = Native.Describe(h, num) != null;
                    sb.AppendLine("  LUN (entrada): " + Native.ScsiLun(h));
                    string l; letters.TryGetValue(num, out l);
                    sb.AppendLine("  Modelo: " + d.Model + "   Série: " + (d.Serial.Length > 0 ? d.Serial : "-") + "   Barramento: " + d.Bus + "   Removível: " + (removable ? "sim" : "não"));
                    sb.AppendLine("  Cartão: " + (d.MediaPresent ? Fmt.Bytes(d.Size) + " (" + (d.Size / d.SectorSize) + " setores de " + d.SectorSize + " bytes)" : "ausente") +
                                  "   Unidades: " + (string.IsNullOrEmpty(l) ? "-" : l) +
                                  "   Contador de troca: " + (d.MediaChangeCount >= 0 ? d.MediaChangeCount.ToString() : "não informado"));
                    sb.AppendLine("  Aparece no programa: " + (prot.Contains(num) ? "NÃO (disco protegido)" : eligible ? "SIM" : "não (não é leitor de cartão/USB removível)"));
                    if (eligible && d.MediaPresent && !prot.Contains(num) && d.SectorSize == 512)
                    {
                        try
                        {
                            var info = new DiskInfo { Number = num, Model = d.Model, Serial = d.Serial, MediaPresent = true, Size = d.Size, SectorSize = d.SectorSize };
                            using (var s = new WinDiskProvider().OpenForRead(info))
                            {
                                var mbr = new byte[512];
                                s.Read(0, mbr, 512);
                                sb.AppendLine("  Tabela de partições (MBR" + (mbr[510] == 0x55 && mbr[511] == 0xAA ? "" : ", assinatura ausente") + "):");
                                for (int i = 0; i < 4; i++)
                                {
                                    int o = 446 + i * 16;
                                    byte type = mbr[o + 4];
                                    uint start = BitConverter.ToUInt32(mbr, o + 8), count = BitConverter.ToUInt32(mbr, o + 12);
                                    if (type == 0 && count == 0) continue;
                                    sb.AppendLine(string.Format("    p{0}: tipo {1:X2}h, início {2}, {3} setores ({4})", i + 1, type, start, count, Fmt.Bytes((long)count * 512)));
                                }
                                var lay = SdLayout.Compute(d.Size / 512);
                                sb.AppendLine("  Formatação SD esperada: " + lay.Description + ", partição no setor " + lay.PartitionStart);
                            }
                        }
                        catch (Exception ex) { sb.AppendLine("  Leitura do cartão falhou: " + ex.Message); }
                    }
                }
                sb.AppendLine();
            }

            sb.AppendLine("Leitores que o programa usa:");
            try
            {
                var list = new WinDiskProvider().Enumerate().Where(x => !prot.Contains(x.Number)).ToList();
                if (list.Count == 0) sb.AppendLine("  nenhum");
                foreach (var d in list) sb.AppendLine("  " + d + "   [" + d.ReaderId + "]");
            }
            catch (Exception ex) { sb.AppendLine("  erro: " + ex.Message); }
            return sb.ToString();
        }
    }
}

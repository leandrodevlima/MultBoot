using System;
using System.IO;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

namespace GravadorSD.App
{
    internal static class Program
    {
        public const string AppName = "MultBoot";
        public const string Version = "1.23";

        [STAThread]
        private static int Main(string[] args)
        {
            IDiskProvider provider;
            bool sim = args.Length >= 2 && args[0] == "--sim";
            if (sim)
            {
                provider = new SimDiskProvider(Path.GetFullPath(args[1]));
            }
            else
            {
                Native.SetErrorMode(0x0001 | 0x8000); // sem janelas de "insira um disco"
                if (!new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                {
                    MessageBox.Show("Execute o " + AppName + " como administrador: o Windows só libera gravação direta no cartão com essa permissão.",
                        AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    return 1;
                }
                provider = new WinDiskProvider();
                if (args.Length >= 1 && args[0] == "--diagnostico")
                {
                    string outPath = args.Length >= 2 ? args[1] : Path.Combine(Path.GetDirectoryName(Application.ExecutablePath), "diagnostico.txt");
                    try
                    {
                        File.WriteAllText(outPath, Diagnostics.Run(), System.Text.Encoding.UTF8);
                        MessageBox.Show("Diagnóstico salvo em:\n" + outPath, AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    }
                    catch (Exception ex)
                    {
                        MessageBox.Show("Falha no diagnóstico: " + ex.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                    }
                    return 0;
                }
            }

            bool created;
            using (var mutex = new Mutex(true, sim ? "GravadorSDMulti_Sim" : @"Global\GravadorSDMulti", out created))
            {
                if (!created)
                {
                    MessageBox.Show("O " + AppName + " já está aberto.", AppName, MessageBoxButtons.OK, MessageBoxIcon.Information);
                    return 1;
                }
                Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
                Application.ThreadException += (o, e) =>
                    MessageBox.Show("Erro inesperado: " + e.Exception.Message, AppName, MessageBoxButtons.OK, MessageBoxIcon.Error);
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                if (args.Length >= 1 && args[0] == "--comparar")
                {
                    // Ferramenta de conferência: compara a formatação de um cartão (ex.: feita pelo SD Card
                    // Formatter) com a deste programa. Somente leitura.
                    var prot = provider.ProtectedDisks(new[] { Environment.GetEnvironmentVariable("SystemDrive") + "\\", Application.ExecutablePath });
                    var disks = new System.Collections.Generic.List<DiskInfo>();
                    foreach (var d in provider.Enumerate()) if (d.MediaPresent && !prot.Contains(d.Number)) disks.Add(d);
                    string logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "GravadorSDMulti", "logs");
                    Application.Run(new CompareForm(provider, disks, "BOOT", logDir));
                }
                else Application.Run(new MainForm(provider, sim));
            }
            return 0;
        }
    }
}

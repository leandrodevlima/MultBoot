using System;
using System.Collections.Generic;
using System.Threading;

namespace GravadorSD.Core.Recovery
{
    /// <summary>Operações de alto nível usadas pela tela de recuperação.</summary>
    public static class RecoveryEngine
    {
        /// <summary>
        /// Procura apagados (e existentes, se pedido) no sistema de arquivos. Filtra pelos grupos escolhidos
        /// (<paramref name="others"/> inclui extensões fora dos grupos) e confere o conteúdo dos apagados que parecem bons.
        /// </summary>
        public static FsScanner.Result FindInFileSystem(DeviceReader r, bool includeExisting, CarveGroups groups, bool others,
            Action<string> status, CancellationToken ct)
        {
            var res = FsScanner.Scan(r, includeExisting, status, ct);
            var kept = new List<RecoveredItem>();
            foreach (var it in res.Items)
            {
                var g = Carver.GroupOf(it.Type);
                if (g == CarveGroups.None ? others : (groups & g) != 0) kept.Add(it);
            }
            var checker = new Carver(r, CarveGroups.Todos, ct);
            int i = 0;
            foreach (var it in kept)
            {
                i++;
                if (it.Origin != ItemOrigin.Apagado || !it.Good) continue;
                if (status != null && i % 20 == 0) status("Conferindo conteúdo dos apagados… " + i + " de " + kept.Count);
                bool? ok = checker.Check(it);
                var rd = r.Device as ResilientDevice;
                bool hit = false;
                if (rd != null) foreach (var x in it.Extents) if (rd.Overlaps(x.Offset, x.Length)) { hit = true; break; }
                if (hit)
                {
                    // A conferência leu o arquivo e esbarrou num trecho que o cartão não consegue ler.
                    it.Status = Carver.DamagedStatus;
                    it.Note = "Passa por trecho ilegível do cartão; sai com zeros no lugar.";
                }
                else if (ok == true) it.Status = "Bom (conteúdo conferido)";
                else if (ok == false)
                {
                    it.Good = false;
                    it.Status = "Duvidoso";
                    it.Note = "O conteúdo não confere com o formato: o arquivo pode estar fragmentado ou ter sido sobrescrito";
                }
            }
            res.Items.Clear();
            res.Items.AddRange(kept);
            r.Clear();
            return res;
        }

        public static List<RecoveredItem> Carve(DeviceReader r, CarveGroups groups, Action<long, long> progress, CancellationToken ct)
        {
            var items = new List<RecoveredItem>();
            new Carver(r, groups, ct).Scan(items, progress);
            return items;
        }
    }
}

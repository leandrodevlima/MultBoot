using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using GravadorSD.Core;
using GravadorSD.Core.Recovery;

static class P
{
    static int Main(string[] a)
    {
        var ct = CancellationToken.None;
        if (a[0] == "format")
        {
            using (var d = new FileBlockDevice(a[1])) SdFormatter.Format(d, a.Length > 2 ? a[2] : "BOOT", null, ct);
            return 0;
        }
        using (var d = new FileBlockDevice(a[1]))
        {
            var r = new DeviceReader(d);
            var items = new List<RecoveredItem>();
            var sw = System.Diagnostics.Stopwatch.StartNew();
            if (a[0] == "fs" || a[0] == "fsall")
            {
                var res = RecoveryEngine.FindInFileSystem(r, a[0] == "fsall", CarveGroups.Todos, true, null, ct);
                foreach (var v in res.Volumes) Console.WriteLine("# " + v);
                items = res.Items;
            }
            else if (a[0] == "carve")
            {
                new Carver(r, CarveGroups.Todos, ct).Scan(items, null);
            }
            Console.WriteLine("# itens: " + items.Count + " em " + sw.ElapsedMilliseconds + " ms");
            foreach (var it in items)
                Console.WriteLine(string.Format("{0}|{1}|{2}|{3}|{4}|{5}|{6}|{7}", it.OriginText, it.Folder, it.Name, it.Type, it.Size, it.Status, it.Modified, it.Note));
            if (a.Length > 2)
            {
                if (Directory.Exists(a[2])) Directory.Delete(a[2], true);
                var o = Exporter.SaveAll(r, items, a[2], null, ct);
                Console.WriteLine("# salvos " + o.Saved + " parciais " + o.Partial + " falhas " + o.Failed);
            }
        }
        return 0;
    }
}

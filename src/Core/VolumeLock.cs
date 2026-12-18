using System;
using System.Collections.Generic;
using System.IO;

namespace GravadorSD.Core
{
    /// <summary>
    /// Trava e desmonta todos os volumes de um disco antes da gravação. Falha segura: se um volume
    /// que ainda existe não abrir, não travar ou não desmontar, nada é gravado.
    /// As operações do Windows entram como funções para que a regra possa ser testada sem hardware.
    /// </summary>
    public static class VolumeLock
    {
        public interface IOps<THandle>
        {
            /// <summary>Volumes que existem neste momento no disco.</summary>
            IList<string> Volumes();
            /// <summary>Abre o volume para leitura e escrita; devolve false (e o código do erro) se não abrir.</summary>
            bool TryOpen(string volume, out THandle handle, out int error);
            bool Lock(THandle h);
            bool Dismount(THandle h);
            void Sleep(int ms);
        }

        public const int OpenAttempts = 8, LockAttempts = 20, LockAttemptsAfterDismount = 8, DismountAttempts = 4, WaitMs = 250;

        /// <summary>Devolve os handles travados (devem ficar abertos até o fim da gravação).</summary>
        public static List<THandle> LockAll<THandle>(IOps<THandle> ops, Action<THandle> keep)
        {
            var held = new List<THandle>();
            foreach (var vol in ops.Volumes())
            {
                THandle h = default(THandle);
                bool opened = false;
                int err = 0;
                for (int i = 0; i < OpenAttempts && !opened; i++)
                {
                    opened = ops.TryOpen(vol, out h, out err);
                    if (opened) break;
                    // Volume que deixou de existir (o Windows remontou as partições) não está montado: pode seguir.
                    if (!ops.Volumes().Contains(vol)) break;
                    ops.Sleep(WaitMs);
                }
                if (!opened)
                {
                    if (!ops.Volumes().Contains(vol)) continue;
                    throw new IOException("Não foi possível abrir a unidade do cartão para travá-la (erro " + err + "). Nada foi gravado. Feche janelas e programas que estejam usando o cartão e tente de novo.");
                }
                held.Add(h);
                if (keep != null) keep(h);

                bool locked = false;
                for (int i = 0; i < LockAttempts && !locked; i++)
                {
                    locked = ops.Lock(h);
                    if (!locked) ops.Sleep(WaitMs);
                }
                if (!locked)
                {
                    // Força a desmontagem (fecha arquivos abertos por outros programas) e tenta de novo.
                    ops.Dismount(h);
                    for (int i = 0; i < LockAttemptsAfterDismount && !locked; i++)
                    {
                        locked = ops.Lock(h);
                        if (!locked) ops.Sleep(WaitMs);
                    }
                }
                if (!locked) throw new IOException("Não foi possível travar a unidade do cartão (em uso por outro programa). Nada foi gravado. Feche janelas e programas que estejam usando o cartão.");

                bool dismounted = false;
                for (int i = 0; i < DismountAttempts && !dismounted; i++)
                {
                    dismounted = ops.Dismount(h);
                    if (!dismounted) ops.Sleep(WaitMs);
                }
                if (!dismounted) throw new IOException("Não foi possível desmontar a unidade do cartão. Nada foi gravado. Feche janelas e programas que estejam usando o cartão e tente de novo.");
            }
            return held;
        }
    }
}

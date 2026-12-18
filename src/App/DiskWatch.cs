using System;
using System.Collections.Generic;

namespace GravadorSD.App
{
    /// <summary>
    /// Avisa as janelas abertas (recuperação, verificação de saúde) a cada varredura de leitores do programa principal,
    /// para elas acompanharem a troca de cartão/pendrive sem o operador clicar em Atualizar. Sempre na thread da tela.
    /// </summary>
    internal static class DiskWatch
    {
        public static event Action<List<DiskInfo>> Changed;

        public static void Raise(List<DiskInfo> readers)
        {
            var h = Changed;
            if (h == null) return;
            foreach (Action<List<DiskInfo>> one in h.GetInvocationList())
            {
                try { one(readers); }
                catch (Exception) { }   // uma janela com problema não pode derrubar a varredura do programa principal
            }
        }
    }
}

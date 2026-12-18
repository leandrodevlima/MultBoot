using System;
using System.Globalization;
using System.Text.RegularExpressions;

namespace GravadorSD.Core
{
    /// <summary>Causa provável de uma falha, com o que o operador deve fazer.</summary>
    public enum ErrorKind
    {
        Unknown,
        UsbGeneral,     // vários leitores caíram juntos (hub/alimentação)
        ReaderLost,     // o leitor/pendrive sumiu do Windows durante o trabalho
        NoResponse,     // o dispositivo parou de responder (tempo esgotado)
        IoError,        // erro de comunicação (cartão ou leitor)
        BadMemory,      // bloco defeituoso (CRC, setor não encontrado, falha de leitura/gravação)
        Mismatch,       // o que foi lido de volta não confere com a imagem
        ReadOnly,       // protegido contra gravação
        WinBlocked,     // o Windows bloqueou a escrita direta (unidade remontada ou em uso)
        NoPermission,   // sem permissão para abrir o disco
        InUse,          // unidade em uso por outro programa (não travou/desmontou)
        NotReady,       // cartão não pronto / mal encaixado
        Swapped,        // cartão trocado ou removido
        ImageFile,      // problema com o arquivo de imagem
        Capacity        // cartão menor que a imagem
    }

    public sealed class ErrorInfo
    {
        public ErrorKind Kind;
        public int Code = -1;           // código do Windows, quando a mensagem traz "[código N]"
        public string Title;            // causa, curta (aparece no slot)
        public string Short;            // ação curta (aparece no slot)
        public string Action;           // ação completa (vai para o registro)

        /// <summary>Falhas em que o dispositivo some ou para de responder: candidatas a "queda geral do USB".</summary>
        public bool DeviceSide { get { return Kind == ErrorKind.ReaderLost || Kind == ErrorKind.NoResponse || Kind == ErrorKind.IoError || Kind == ErrorKind.UsbGeneral; } }
    }

    /// <summary>Classifica a mensagem de erro de um trabalho pela causa provável.</summary>
    public static class ErrorClass
    {
        private static readonly Regex CodeRx = new Regex(@"\[código (\d+)\]", RegexOptions.CultureInvariant);
        private static readonly Regex ByteRx = new Regex(@"divergência no byte (\d+)", RegexOptions.CultureInvariant);

        public static ErrorInfo Classify(string message)
        {
            string m = message ?? "";
            string low = m.ToLowerInvariant();
            int code = -1;
            var cm = CodeRx.Match(m);
            if (cm.Success) code = int.Parse(cm.Groups[1].Value, CultureInfo.InvariantCulture);
            bool opening = low.Contains("falha ao abrir");
            bool writing = low.Contains("falha ao gravar");

            ErrorKind k = ErrorKind.Unknown;
            switch (code)
            {
                case 433: case 1167: case 55: k = ErrorKind.ReaderLost; break;
                case 2: case 3: k = opening ? ErrorKind.ReaderLost : ErrorKind.Unknown; break;
                case 121: case 31: k = ErrorKind.NoResponse; break;
                case 1117: case 483: case 1110: k = ErrorKind.IoError; break;
                case 23: case 25: case 27: case 29: case 30: k = ErrorKind.BadMemory; break;
                case 19: k = ErrorKind.ReadOnly; break;
                case 5: k = opening ? ErrorKind.NoPermission : ErrorKind.WinBlocked; break;
                case 32: case 33: k = ErrorKind.InUse; break;
                case 21: k = ErrorKind.NotReady; break;
            }
            if (k == ErrorKind.Unknown)
            {
                if (low.Contains("verificação falhou") || low.Contains("não confere na releitura")) k = ErrorKind.Mismatch;
                else if (low.Contains("protegido contra gravação")) k = ErrorKind.ReadOnly;
                else if (low.Contains("travar a unidade") || low.Contains("desmontar a unidade") || low.Contains("abrir a unidade do cartão")) k = ErrorKind.InUse;
                else if (low.Contains("trocado") || low.Contains("removido") || low.Contains("não há cartão")) k = ErrorKind.Swapped;
                else if (low.Contains("maior que o cartão")) k = ErrorKind.Capacity;
                else if (low.Contains("arquivo de imagem") || low.Contains("imagem não encontrado")) k = ErrorKind.ImageFile;
                else if (low.Contains("além do fim do cartão")) k = ErrorKind.Capacity;
            }
            var e = Describe(k);
            e.Code = code;
            if (k == ErrorKind.Mismatch)
            {
                var bm = ByteRx.Match(m);
                if (bm.Success)
                {
                    double gb = long.Parse(bm.Groups[1].Value, CultureInfo.InvariantCulture) / 1073741824.0;
                    e.Action = e.Action.Replace("{pos}", " a partir de " + gb.ToString("0.00", CultureInfo.GetCultureInfo("pt-BR")) + " GB");
                }
            }
            e.Action = e.Action.Replace("{pos}", "");
            if (k == ErrorKind.WinBlocked && !writing) e.Action = e.Action.Replace("a escrita direta", "o acesso direto");
            return e;
        }

        public static ErrorInfo Describe(ErrorKind k)
        {
            var e = new ErrorInfo { Kind = k };
            switch (k)
            {
                case ErrorKind.UsbGeneral:
                    e.Title = "Queda geral do USB"; e.Short = "vários leitores caíram juntos";
                    e.Action = "Vários leitores sumiram do Windows ao mesmo tempo: o hub ou a alimentação USB não aguentou a carga. Grave menos slots de uma vez ou use hub com fonte própria. Grave este cartão de novo.";
                    break;
                case ErrorKind.ReaderLost:
                    e.Title = "Leitor desconectou"; e.Short = "mau contato ou leitor reiniciou";
                    e.Action = "O leitor/pendrive sumiu do Windows durante o trabalho (mau contato, porta ou o leitor reiniciou). Reinsira e grave de novo; se repetir na mesma porta, troque o leitor ou a porta.";
                    break;
                case ErrorKind.NoResponse:
                    e.Title = "Dispositivo travou"; e.Short = "não respondeu a tempo";
                    e.Action = "O cartão/pendrive parou de responder. Teste em outro leitor: se travar de novo, a memória está com defeito ou é falsificada; descarte.";
                    break;
                case ErrorKind.IoError:
                    e.Title = "Erro de comunicação"; e.Short = "cartão ou leitor com defeito";
                    e.Action = "Erro de comunicação com o cartão. Teste em outro leitor: se o erro acompanhar o cartão, descarte-o; se ficar na mesma porta, troque o leitor.";
                    break;
                case ErrorKind.BadMemory:
                    e.Title = "Memória com defeito"; e.Short = "descarte o cartão/pendrive";
                    e.Action = "O cartão/pendrive tem bloco defeituoso (a própria memória não conseguiu ler ou gravar). Descarte.";
                    break;
                case ErrorKind.Mismatch:
                    e.Title = "Dados não conferem"; e.Short = "memória com defeito ou falsa";
                    e.Action = "O que foi lido de volta é diferente da imagem{pos}. Memória com defeito ou capacidade falsa; descarte.";
                    break;
                case ErrorKind.ReadOnly:
                    e.Title = "Somente leitura"; e.Short = "trava do adaptador ou pendrive gasto";
                    e.Action = "O dispositivo recusa gravação: trava do adaptador SD ligada ou pendrive em modo somente leitura (a memória se desgastou e o próprio pendrive bloqueia a escrita; descarte).";
                    break;
                case ErrorKind.WinBlocked:
                    e.Title = "Windows bloqueou a gravação"; e.Short = "unidade remontada ou em uso";
                    e.Action = "O Windows bloqueou a escrita direta: a unidade foi remontada ou está em uso (Explorer, antivírus, outro programa). Feche o que estiver usando o cartão e grave de novo.";
                    break;
                case ErrorKind.NoPermission:
                    e.Title = "Sem permissão"; e.Short = "execute como administrador";
                    e.Action = "O Windows não deu acesso ao disco. Abra o programa como administrador.";
                    break;
                case ErrorKind.InUse:
                    e.Title = "Unidade em uso"; e.Short = "feche o que usa o cartão";
                    e.Action = "Outro programa ou janela está usando o cartão e o programa não conseguiu travá-lo. Nada foi gravado. Feche o que estiver usando o cartão e grave de novo.";
                    break;
                case ErrorKind.NotReady:
                    e.Title = "Cartão não pronto"; e.Short = "verifique o encaixe";
                    e.Action = "O leitor informou que não há cartão pronto. Verifique se o cartão está bem encaixado.";
                    break;
                case ErrorKind.Swapped:
                    e.Title = "Cartão trocado ou removido"; e.Short = "não remova durante o trabalho";
                    e.Action = "O cartão foi trocado ou removido durante o trabalho. Grave de novo sem remover o cartão até o fim.";
                    break;
                case ErrorKind.ImageFile:
                    e.Title = "Problema no arquivo de imagem"; e.Short = "confira a imagem";
                    e.Action = "Não foi possível ler o arquivo de imagem por inteiro. Confira se o arquivo está completo e disponível no computador (no OneDrive, deixe-o 'sempre disponível neste dispositivo').";
                    break;
                case ErrorKind.Capacity:
                    e.Title = "Cartão pequeno demais"; e.Short = "use um cartão maior";
                    e.Action = "A imagem não cabe neste cartão. Use um cartão de capacidade maior.";
                    break;
                default:
                    e.Title = "Erro"; e.Short = "veja o registro";
                    e.Action = "Causa não identificada; a mensagem completa está no registro.";
                    break;
            }
            return e;
        }
    }
}

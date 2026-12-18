using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;

namespace GravadorSD.Core
{
    /// <summary>
    /// Leitura tolerante a defeitos, para recuperação e varredura de saúde: um trecho ilegível não interrompe o trabalho.
    /// - Erro de memória (CRC, setor não encontrado…): o trecho vira zeros e é registrado; leituras seguidas com erro
    ///   pulam trechos cada vez maiores (1 MB, 2 MB… até 256 MB) para não gastar horas num cartão ruim.
    /// - Dispositivo que some ou trava: espera ele voltar (o Windows pode trocar o número do disco), reabre e repete.
    ///   Depois de 3 travamentos seguidos, o resto do dispositivo é dado como não lido.
    /// Gravação é repassada sem tratamento (quem grava decide o que fazer com o erro).
    /// </summary>
    public sealed class ResilientDevice : IBlockDevice, IDisposable
    {
        public enum RegionKind { Ilegivel, Pulado, NaoLido }

        public sealed class Region
        {
            public long Offset, Length;
            public RegionKind Kind;
            public string Reason = "";
        }

        public const int PieceSize = 64 * 1024;
        public const int SubPieceSize = 4 * 1024;   // dentro de uma peça ruim: perde só o trecho de 4 KB com defeito
        public const long MaxSkip = 256L << 20;
        public const int GiveUpAfterHangs = 3;
        public const int ReconnectSeconds = 45;

        private IBlockDevice _dev;
        private readonly Func<IBlockDevice> _reopen;
        private readonly CancellationToken _ct;
        private readonly Action<string> _status;
        private readonly List<Region> _regions = new List<Region>();
        private readonly long _length;
        private readonly int _sector;
        private int _streak, _hangs;
        private long _skipFrom = -1, _skipTo = -1;

        public ResilientDevice(IBlockDevice dev, Func<IBlockDevice> reopen, CancellationToken ct, Action<string> status = null)
        {
            _dev = dev;
            _reopen = reopen;
            _ct = ct;
            _status = status;
            _length = dev.Length;
            _sector = dev.SectorSize;
            GaveUpAt = -1;
        }

        public long Length { get { return _length; } }
        public int SectorSize { get { return _sector; } }
        public IReadOnlyList<Region> Regions { get { return _regions; } }
        public int Reconnects { get; private set; }
        /// <summary>Posição a partir da qual nada mais foi lido (o dispositivo parou de responder); -1 = não desistiu.</summary>
        public long GaveUpAt { get; private set; }
        public string LastError { get; private set; }

        public long Bytes(RegionKind k)
        {
            long n = 0;
            foreach (var r in _regions) if (r.Kind == k) n += r.Length;
            return n;
        }

        public bool HasProblems { get { return _regions.Count > 0; } }

        /// <summary>Primeiro trecho não lido de verdade dentro de [offset, offset+length): início e fim dele.</summary>
        public bool FirstProblem(long offset, long length, out long start, out long end)
        {
            start = end = -1;
            long stop = offset + length;
            foreach (var r in _regions)
            {
                if (r.Offset >= stop || r.Offset + r.Length <= offset) continue;
                if (start < 0 || r.Offset < start) { start = r.Offset; end = r.Offset + r.Length; }
            }
            if (start < 0) return false;
            // Trechos com defeito encostados contam como um só.
            bool grew = true;
            while (grew)
            {
                grew = false;
                foreach (var r in _regions)
                    if (r.Offset <= end && r.Offset + r.Length > end) { end = r.Offset + r.Length; grew = true; }
            }
            return true;
        }

        /// <summary>O intervalo [offset, offset+length) passa por algum trecho que não foi lido de verdade.</summary>
        public bool Overlaps(long offset, long length)
        {
            long end = offset + length;
            foreach (var r in _regions) if (r.Offset < end && offset < r.Offset + r.Length) return true;
            return false;
        }

        public void Read(long offset, byte[] buffer, int count)
        {
            _ct.ThrowIfCancellationRequested();
            if (GaveUpAt >= 0 && offset >= GaveUpAt) { Zero(buffer, 0, count); return; }
            if (_skipFrom >= 0 && offset >= _skipFrom && offset + count <= _skipTo)
            {
                // Dentro do salto: uma sondagem rápida no começo do pedido. Se ler, o defeito acabou (era passageiro
                // ou o trecho ruim terminou) e a leitura volta ao normal; se não, o pedido inteiro é pulado.
                Exception pe;
                int probe = Math.Min(PieceSize, count);
                var tmp = new byte[probe];
                if (TryRead(offset, tmp, 0, probe, out pe)) { _skipFrom = _skipTo = -1; _streak = 0; }
                else
                {
                    Zero(buffer, 0, count);
                    Add(offset, probe, RegionKind.Ilegivel, ErrorClass.Classify(pe.Message).Title);
                    Add(offset + probe, count - probe, RegionKind.Pulado, "pulado após erros seguidos");
                    var pk = ErrorClass.Classify(pe.Message).Kind;
                    if (pk == ErrorKind.ReaderLost || pk == ErrorKind.NoResponse)
                    {
                        _hangs++;
                        if (_hangs >= GiveUpAfterHangs)
                        {
                            GaveUpAt = offset + count;
                            if (GaveUpAt < _length) Add(GaveUpAt, _length - GaveUpAt, RegionKind.NaoLido, "o dispositivo parou de responder");
                        }
                    }
                    return;
                }
            }
            Exception first;
            if (TryRead(offset, buffer, 0, count, out first)) { _streak = 0; _hangs = 0; return; }
            var e = ErrorClass.Classify(first.Message);
            LastError = first.Message;

            if (e.DeviceSide && _reopen != null)
            {
                if (!Reconnect())
                {
                    // Sumiu e não voltou: não há mais o que ler.
                    Zero(buffer, 0, count);
                    GaveUpAt = offset;
                    Add(offset, _length - offset, RegionKind.NaoLido, "o dispositivo desconectou e não voltou");
                    if (_status != null) _status("O dispositivo desconectou e não voltou; o restante não será lido.");
                    return;
                }
                Exception again;
                if (TryRead(offset, buffer, 0, count, out again)) { _streak = 0; _hangs = 0; return; }
                first = again;
                e = ErrorClass.Classify(again.Message);
                LastError = again.Message;
            }

            if (e.Kind == ErrorKind.ReaderLost || e.Kind == ErrorKind.NoResponse)
            {
                // Dispositivo que trava: não insiste peça por peça (cada tentativa pode levar dezenas de segundos).
                _hangs++;
                Zero(buffer, 0, count);
                Add(offset, count, RegionKind.Ilegivel, e.Title);
                if (_hangs >= GiveUpAfterHangs)
                {
                    GaveUpAt = offset + count;
                    if (GaveUpAt < _length) Add(GaveUpAt, _length - GaveUpAt, RegionKind.NaoLido, "o dispositivo parou de responder");
                    if (_status != null) _status("O dispositivo parou de responder várias vezes; o restante não será lido.");
                }
                else SetSkip(offset + count);
                return;
            }

            // Erro de memória: tenta peças menores para salvar o que for legível.
            bool anyBad = false;
            for (int p = 0; p < count; p += PieceSize)
            {
                _ct.ThrowIfCancellationRequested();
                int n = Math.Min(PieceSize, count - p);
                Exception pe;
                if (TryRead(offset + p, buffer, p, n, out pe)) continue;
                anyBad = true;
                var pk = ErrorClass.Classify(pe.Message).Kind;
                if (pk != ErrorKind.ReaderLost && pk != ErrorKind.NoResponse && n > SubPieceSize && SubPieceSize % _sector == 0)
                {
                    // Erro de memória numa peça: tenta de 4 KB em 4 KB (poucas leituras a mais, só nas peças ruins).
                    for (int q = 0; q < n; q += SubPieceSize)
                    {
                        _ct.ThrowIfCancellationRequested();
                        int m = Math.Min(SubPieceSize, n - q);
                        Exception qe;
                        if (TryRead(offset + p + q, buffer, p + q, m, out qe)) continue;
                        Zero(buffer, p + q, m);
                        Add(offset + p + q, m, RegionKind.Ilegivel, ErrorClass.Classify(qe.Message).Title);
                    }
                    continue;
                }
                Zero(buffer, p, n);
                Add(offset + p, n, RegionKind.Ilegivel, ErrorClass.Classify(pe.Message).Title);
                if (pk == ErrorKind.ReaderLost || pk == ErrorKind.NoResponse)
                {
                    // Travou no meio: o resto deste pedido também fica como ilegível.
                    if (p + n < count) { Zero(buffer, p + n, count - p - n); Add(offset + p + n, count - p - n, RegionKind.Ilegivel, ErrorClass.Classify(pe.Message).Title); }
                    _hangs++;
                    break;
                }
            }
            if (anyBad) SetSkip(offset + count);
            else _streak = 0;
        }

        private bool TryRead(long offset, byte[] buffer, int index, int count, out Exception error)
        {
            error = null;
            try
            {
                if (index == 0) _dev.Read(offset, buffer, count);
                else
                {
                    var tmp = new byte[count];
                    _dev.Read(offset, tmp, count);
                    Buffer.BlockCopy(tmp, 0, buffer, index, count);
                }
                return true;
            }
            catch (OperationCanceledException) { throw; }
            catch (IOException ex) { error = ex; return false; }
            catch (UnauthorizedAccessException ex) { error = new IOException(ex.Message, ex); return false; }
        }

        private void SetSkip(long from)
        {
            _streak++;
            long len = Math.Min(MaxSkip, (1L << 20) << Math.Min(20, _streak - 1));
            if (_streak <= 1) { _skipFrom = -1; return; }   // primeiro erro: só o trecho com defeito
            _skipFrom = from;
            _skipTo = Math.Min(_length, from + len);
        }

        private bool Reconnect()
        {
            if (_status != null) _status("O cartão parou de responder; aguardando reconexão…");
            try { var d = _dev as IDisposable; if (d != null) d.Dispose(); } catch { }
            var until = DateTime.UtcNow.AddSeconds(ReconnectSeconds);
            while (DateTime.UtcNow < until)
            {
                _ct.ThrowIfCancellationRequested();
                Thread.Sleep(2000);
                try
                {
                    var nd = _reopen();
                    if (nd != null && nd.Length == _length)
                    {
                        _dev = nd;
                        Reconnects++;
                        if (_status != null) _status("Cartão reconectado; continuando…");
                        return true;
                    }
                    var dd = nd as IDisposable;
                    if (dd != null) dd.Dispose();
                }
                catch (OperationCanceledException) { throw; }
                catch { }
            }
            return false;
        }

        private void Add(long offset, long length, RegionKind kind, string reason)
        {
            if (length <= 0) return;
            // O mesmo trecho pode ser lido de novo (ex.: a busca do fim de um arquivo): não conta duas vezes.
            foreach (var r in _regions) if (r.Offset <= offset && offset + length <= r.Offset + r.Length) return;
            if (_regions.Count > 0)
            {
                var last = _regions[_regions.Count - 1];
                if (last.Kind == kind && last.Offset + last.Length == offset) { last.Length += length; return; }
            }
            _regions.Add(new Region { Offset = offset, Length = length, Kind = kind, Reason = reason });
        }

        private static void Zero(byte[] b, int index, int count) { Array.Clear(b, index, count); }

        /// <summary>Resumo para o operador; vazio quando tudo foi lido.</summary>
        public string Summary()
        {
            if (_regions.Count == 0) return Reconnects > 0 ? "O cartão reconectou " + Reconnects + " vez(es) durante a leitura; tudo foi lido." : "";
            var pt = CultureInfo.GetCultureInfo("pt-BR");
            int bad = 0;
            foreach (var r in _regions) if (r.Kind == RegionKind.Ilegivel) bad++;
            string s = bad + " trecho(s) ilegível(is) (" + Mb(Bytes(RegionKind.Ilegivel)) + ")";
            long sk = Bytes(RegionKind.Pulado);
            if (sk > 0) s += ", " + Mb(sk) + " pulados por erros seguidos";
            if (GaveUpAt >= 0) s += "; o dispositivo parou de responder em " + (GaveUpAt / 1073741824.0).ToString("0.00", pt) + " GB e o restante não foi lido";
            if (Reconnects > 0) s += "; reconectou " + Reconnects + " vez(es)";
            return s + ".";
        }

        private static string Mb(long b)
        {
            var pt = CultureInfo.GetCultureInfo("pt-BR");
            if (b < 1L << 20) return Math.Max(1, (b + 1023) / 1024).ToString(pt) + " KB";
            return (b / 1048576.0).ToString(b < 10L << 20 ? "0.0" : "0", pt) + " MB";
        }

        public void Write(long offset, byte[] buffer, int count) { _dev.Write(offset, buffer, count); }
        public void Flush() { _dev.Flush(); }
        public void Dispose() { var d = _dev as IDisposable; if (d != null) d.Dispose(); }
    }
}

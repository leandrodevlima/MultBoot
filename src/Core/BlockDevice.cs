using System;
using System.IO;

namespace GravadorSD.Core
{
    /// <summary>Dispositivo de blocos acessado por setores (cartão SD inteiro ou arquivo).</summary>
    public interface IBlockDevice
    {
        long Length { get; }
        int SectorSize { get; }
        /// <summary>Grava <paramref name="count"/> bytes em <paramref name="offset"/>. Offset e count devem ser múltiplos do setor.</summary>
        void Write(long offset, byte[] buffer, int count);
        /// <summary>Lê exatamente <paramref name="count"/> bytes de <paramref name="offset"/>. Offset e count devem ser múltiplos do setor.</summary>
        void Read(long offset, byte[] buffer, int count);
        void Flush();
    }

    /// <summary>Dispositivo de blocos sobre um arquivo comum (testes e modo de simulação).</summary>
    public sealed class FileBlockDevice : IBlockDevice, IDisposable
    {
        private readonly FileStream _fs;
        private readonly long _length;

        public FileBlockDevice(string path, int sectorSize = 512)
        {
            _fs = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite, 1, FileOptions.WriteThrough);
            _length = _fs.Length;
            SectorSize = sectorSize;
        }

        public long Length { get { return _length; } }
        public int SectorSize { get; private set; }

        private void Check(long offset, int count)
        {
            if (offset < 0 || count < 0 || offset % SectorSize != 0 || count % SectorSize != 0)
                throw new ArgumentException("Acesso desalinhado ao setor.");
            if (offset + count > _length)
                throw new IOException("Acesso além do fim do dispositivo.");
        }

        public void Write(long offset, byte[] buffer, int count)
        {
            Check(offset, count);
            _fs.Position = offset;
            _fs.Write(buffer, 0, count);
        }

        public void Read(long offset, byte[] buffer, int count)
        {
            Check(offset, count);
            _fs.Position = offset;
            int done = 0;
            while (done < count)
            {
                int n = _fs.Read(buffer, done, count - done);
                if (n <= 0) throw new IOException("Fim inesperado do dispositivo.");
                done += n;
            }
        }

        public void Flush() { _fs.Flush(true); }

        public void Dispose() { _fs.Dispose(); }
    }
}

using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using GravadorSD.Core;
using Microsoft.Win32.SafeHandles;

namespace GravadorSD.App
{
    /// <summary>Um leitor de cartão (com ou sem cartão inserido).</summary>
    public sealed class DiskInfo
    {
        public string ReaderId = "";      // identificador estável do slot físico: porta USB + unidade lógica (LUN)
        public string DeviceId = "";      // ID de instância do dispositivo no Windows (informativo)
        public int Lun = -1;
        public string ReaderName = "";    // nome amigável do Windows
        public string Location = "";      // porta USB / barramento, quando disponível
        public int Number = -1;           // número atual do disco físico (PhysicalDriveN)
        public string Model = "";
        public string Serial = "";
        public string Bus = "";
        public bool MediaPresent;
        public long Size;
        public int SectorSize = 512;
        public long MediaChangeCount = -1; // -1 = não informado pelo leitor
        public string Letters = "";
        public string SimPath;            // modo de simulação

        public string DisplayName { get { return ReaderName.Length > 0 ? ReaderName : Model.Length > 0 ? Model : "Leitor"; } }

        public string CardText
        {
            get
            {
                if (!MediaPresent) return "sem cartão";
                return "Disco " + Number + (Letters.Length > 0 ? " (" + Letters + ")" : "") + " · " + Fmt.Bytes(Size);
            }
        }

        public override string ToString()
        {
            return DisplayName + (Location.Length > 0 ? " · " + Location : "") + " · " + CardText;
        }
    }

    public interface IDiskSession : IBlockDevice, IDisposable { }

    public interface IDiskProvider
    {
        /// <summary>Leitores de cartão / USB removíveis, com ou sem cartão.</summary>
        List<DiskInfo> Enumerate();
        /// <summary>Abre o cartão para gravação: trava e desmonta os volumes e confere a identidade.</summary>
        IDiskSession OpenForWrite(DiskInfo d);
        /// <summary>Abre o cartão só para leitura (sem travar volumes).</summary>
        IDiskSession OpenForRead(DiskInfo d);
        /// <summary>Discos que nunca podem ser gravados (sistema, programa, imagens).</summary>
        HashSet<int> ProtectedDisks(IEnumerable<string> paths);
    }

    // ------------------------------------------------------------------ Windows
    public sealed class WinDiskProvider : IDiskProvider
    {
        public List<DiskInfo> Enumerate()
        {
            var list = new List<DiskInfo>();
            var letters = Native.VolumeLettersByDisk();
            var seen = new HashSet<int>();
            foreach (var itf in Native.DiskInterfaces())
            {
                int num;
                using (var h = Native.Open(itf.DevicePath, 0, 0))
                {
                    if (h.IsInvalid) continue;
                    num = Native.DeviceNumber(h);
                }
                if (num < 0 || !seen.Add(num)) continue;
                var d = DescribeNumber(num, letters);
                if (d == null) continue;
                d.DeviceId = itf.InstanceId;
                // O slot é a PORTA física (caminho de localização do dispositivo USB) + LUN, e não o
                // dispositivo: assim um pendrive ou leitor trocado na mesma porta continua no mesmo slot.
                d.ReaderId = itf.CanonicalPortPath.Length > 0 ? "PORTA3|" + itf.CanonicalPortPath + "|LUN" + Math.Max(0, d.Lun) : itf.InstanceId;
                d.ReaderName = itf.FriendlyName;
                d.Location = itf.Location;
                list.Add(d);
            }
            // Contingência: se a enumeração de dispositivos falhar, varre os discos físicos diretamente.
            if (list.Count == 0)
            {
                for (int n = 0; n < 64; n++)
                {
                    if (seen.Contains(n)) continue;
                    var d = DescribeNumber(n, letters);
                    if (d == null) continue;
                    d.ReaderId = "DISCO" + n + "|" + d.Model + "|" + d.Serial;
                    list.Add(d);
                }
            }
            // Leitores com várias entradas (SD, microSD...) aparecem como discos com o mesmo nome e porta;
            // o número da unidade lógica (LUN), no fim do ID, distingue cada entrada.
            foreach (var grp in list.GroupBy(d => d.ReaderName + "|" + d.Location).Where(g => g.Count() > 1))
                foreach (var d in grp)
                    if (d.Lun >= 0) d.Location = (d.Location.Length > 0 ? d.Location + ", " : "") + "entrada " + (d.Lun + 1);
            return list.OrderBy(d => d.Number).ToList();
        }

        private static DiskInfo DescribeNumber(int n, Dictionary<int, string> letters)
        {
            using (var h = Native.Open(@"\\.\PhysicalDrive" + n, Native.GENERIC_READ, 0))
            {
                if (h.IsInvalid) return null;
                var d = Native.Describe(h, n);
                if (d == null) return null;
                d.Lun = Native.ScsiLun(h);
                string l;
                if (letters.TryGetValue(n, out l)) d.Letters = l;
                return d;
            }
        }

        public HashSet<int> ProtectedDisks(IEnumerable<string> paths)
        {
            var set = new HashSet<int>();
            foreach (var p in paths)
            {
                if (string.IsNullOrEmpty(p)) continue;
                string root;
                try { root = Path.GetPathRoot(Path.GetFullPath(p)); } catch { continue; }
                if (string.IsNullOrEmpty(root) || root.Length < 2 || root[1] != ':') continue;
                foreach (int disk in Native.DisksOfVolume(@"\\.\" + root.Substring(0, 2))) set.Add(disk);
            }
            return set;
        }

        public IDiskSession OpenForWrite(DiskInfo d) { return new WinDiskSession(d, true); }
        public IDiskSession OpenForRead(DiskInfo d) { return new WinDiskSession(d, false); }
    }

    internal sealed class WinDiskSession : IDiskSession
    {
        private readonly List<SafeFileHandle> _volumes = new List<SafeFileHandle>();
        private SafeFileHandle _disk;
        private IntPtr _buf;
        private const int BufSize = ImageJob.ChunkBytes;
        private readonly long _length;
        private readonly int _sector;
        private readonly bool _write;

        public WinDiskSession(DiskInfo info, bool write)
        {
            _write = write;
            try
            {
                if (!info.MediaPresent) throw new IOException("Não há cartão no leitor.");
                if (write) LockVolumes(info.Number);
                uint access = write ? Native.GENERIC_READ | Native.GENERIC_WRITE : Native.GENERIC_READ;
                _disk = Native.Open(@"\\.\PhysicalDrive" + info.Number, access, Native.FILE_FLAG_NO_BUFFERING | Native.FILE_FLAG_WRITE_THROUGH);
                if (_disk.IsInvalid) throw Native.Error("abrir o disco " + info.Number);
                var now = Native.Describe(_disk, info.Number);
                if (now == null || !now.MediaPresent || now.Size != info.Size || now.Model != info.Model || now.Serial != info.Serial)
                    throw new IOException("O cartão do disco " + info.Number + " foi trocado ou removido.");
                // Contador de troca de mídia do leitor (quando ele informa): só é conferido antes de travar a unidade,
                // pois a gravação trava e desmonta os volumes antes deste ponto.
                if (!write && info.MediaChangeCount >= 0 && now.MediaChangeCount >= 0 && now.MediaChangeCount != info.MediaChangeCount)
                    throw new IOException("O cartão do disco " + info.Number + " foi trocado (contador de troca de mídia do leitor mudou).");
                if (write && !Native.IsWritable(_disk))
                    throw new IOException("Cartão protegido contra gravação.");
                _length = now.Size;
                _sector = now.SectorSize;
                _buf = Native.VirtualAlloc(IntPtr.Zero, (UIntPtr)BufSize, 0x3000, 0x04);
                if (_buf == IntPtr.Zero) throw new OutOfMemoryException();
            }
            catch
            {
                Dispose();
                throw;
            }
        }

        private void LockVolumes(int disk)
        {
            VolumeLock.LockAll(new WinVolumeOps(disk), h => _volumes.Add(h));
        }

        /// <summary>Operações reais do Windows usadas por VolumeLock.</summary>
        private sealed class WinVolumeOps : VolumeLock.IOps<SafeFileHandle>
        {
            private readonly int _disk;
            public WinVolumeOps(int disk) { _disk = disk; }
            public IList<string> Volumes() { return Native.VolumesOfDisk(_disk); }
            public bool TryOpen(string volume, out SafeFileHandle handle, out int error)
            {
                handle = Native.Open(volume, Native.GENERIC_READ | Native.GENERIC_WRITE, 0);
                error = handle.IsInvalid ? Marshal.GetLastWin32Error() : 0;
                if (!handle.IsInvalid) return true;
                handle.Dispose();
                return false;
            }
            public bool Lock(SafeFileHandle h) { return Native.Ioctl(h, Native.FSCTL_LOCK_VOLUME); }
            public bool Dismount(SafeFileHandle h) { return Native.Ioctl(h, Native.FSCTL_DISMOUNT_VOLUME); }
            public void Sleep(int ms) { Thread.Sleep(ms); }
        }

        public long Length { get { return _length; } }
        public int SectorSize { get { return _sector; } }

        public void Write(long offset, byte[] buffer, int count)
        {
            if (!_write) throw new InvalidOperationException("Sessão somente leitura.");
            Check(offset, count);
            int done = 0;
            while (done < count)
            {
                int n = Math.Min(BufSize, count - done);
                Marshal.Copy(buffer, done, _buf, n);
                long np;
                if (!Native.SetFilePointerEx(_disk, offset + done, out np, 0)) throw Native.Error("posicionar no disco");
                int w;
                if (!Native.WriteFile(_disk, _buf, n, out w, IntPtr.Zero) || w != n) throw Native.Error("gravar no setor " + ((offset + done) / _sector));
                done += n;
            }
        }

        public void Read(long offset, byte[] buffer, int count)
        {
            Check(offset, count);
            int done = 0;
            while (done < count)
            {
                int n = Math.Min(BufSize, count - done);
                long np;
                if (!Native.SetFilePointerEx(_disk, offset + done, out np, 0)) throw Native.Error("posicionar no disco");
                int r;
                if (!Native.ReadFile(_disk, _buf, n, out r, IntPtr.Zero) || r != n) throw Native.Error("ler o setor " + ((offset + done) / _sector));
                Marshal.Copy(_buf, buffer, done, n);
                done += n;
            }
        }

        private void Check(long offset, int count)
        {
            if (offset % _sector != 0 || count % _sector != 0) throw new ArgumentException("Acesso desalinhado ao setor.");
            if (offset < 0 || offset + count > _length) throw new IOException("Acesso além do fim do cartão.");
        }

        public void Flush()
        {
            if (_write && _disk != null && !_disk.IsInvalid && !Native.FlushFileBuffers(_disk)) throw Native.Error("descarregar dados no cartão");
        }

        public void Dispose()
        {
            if (_disk != null && !_disk.IsInvalid)
            {
                if (_write)
                {
                    Native.FlushFileBuffers(_disk);
                    Native.Ioctl(_disk, Native.IOCTL_DISK_UPDATE_PROPERTIES);   // Windows relê a nova tabela de partições
                }
                _disk.Dispose();
            }
            _disk = null;
            foreach (var v in _volumes)
            {
                Native.Ioctl(v, Native.FSCTL_UNLOCK_VOLUME);
                v.Dispose();
            }
            _volumes.Clear();
            if (_buf != IntPtr.Zero) { Native.VirtualFree(_buf, UIntPtr.Zero, 0x8000); _buf = IntPtr.Zero; }
        }
    }

    internal sealed class DiskInterface
    {
        public string DevicePath = "", InstanceId = "", FriendlyName = "", Location = "", PortPath = "";
        public string CanonicalPortPath = "", CompanionInfo = "";
    }

    internal static class Native
    {
        public const uint GENERIC_READ = 0x80000000, GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 1, FILE_SHARE_WRITE = 2, OPEN_EXISTING = 3;
        public const uint FILE_FLAG_NO_BUFFERING = 0x20000000, FILE_FLAG_WRITE_THROUGH = 0x80000000;

        public const uint IOCTL_STORAGE_QUERY_PROPERTY = 0x002D1400;
        public const uint IOCTL_STORAGE_GET_DEVICE_NUMBER = 0x002D1080;
        public const uint IOCTL_STORAGE_CHECK_VERIFY2 = 0x002D0800;
        public const uint IOCTL_DISK_GET_LENGTH_INFO = 0x0007405C;
        public const uint IOCTL_SCSI_GET_ADDRESS = 0x00041018;
        public const uint IOCTL_DISK_GET_DRIVE_GEOMETRY_EX = 0x000700A0;
        public const uint IOCTL_DISK_IS_WRITABLE = 0x00070024;
        public const uint IOCTL_DISK_UPDATE_PROPERTIES = 0x00070140;
        public const uint IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS = 0x00560000;
        public const uint FSCTL_LOCK_VOLUME = 0x00090018;
        public const uint FSCTL_UNLOCK_VOLUME = 0x0009001C;
        public const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;

        public const int BusTypeUsb = 7, BusTypeSd = 0x0C, BusTypeMmc = 0x0D;

        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "CreateFileW")]
        private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sa, uint disp, uint flags, IntPtr tmpl);
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, int inSize, byte[] outBuf, int outSize, out int returned, IntPtr ovl);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool SetFilePointerEx(SafeFileHandle h, long dist, out long newPos, uint method);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool WriteFile(SafeFileHandle h, IntPtr buf, int n, out int written, IntPtr ovl);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool ReadFile(SafeFileHandle h, IntPtr buf, int n, out int read, IntPtr ovl);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool FlushFileBuffers(SafeFileHandle h);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern IntPtr VirtualAlloc(IntPtr addr, UIntPtr size, uint type, uint protect);
        [DllImport("kernel32.dll", SetLastError = true)]
        public static extern bool VirtualFree(IntPtr addr, UIntPtr size, uint type);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "FindFirstVolumeW")]
        private static extern IntPtr FindFirstVolume(StringBuilder name, int len);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "FindNextVolumeW")]
        private static extern bool FindNextVolume(IntPtr h, StringBuilder name, int len);
        [DllImport("kernel32.dll")]
        private static extern bool FindVolumeClose(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "GetVolumePathNamesForVolumeNameW")]
        private static extern bool GetVolumePathNamesForVolumeName(string vol, char[] buf, int len, out int ret);
        [DllImport("kernel32.dll")]
        public static extern uint SetThreadExecutionState(uint flags);
        [DllImport("kernel32.dll")]
        public static extern uint SetErrorMode(uint mode);

        // SetupAPI / CfgMgr32 (identificação estável dos leitores)
        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVICE_INTERFACE_DATA { public int cbSize; public Guid InterfaceClassGuid; public int Flags; public IntPtr Reserved; }
        [StructLayout(LayoutKind.Sequential)]
        private struct SP_DEVINFO_DATA { public int cbSize; public Guid ClassGuid; public int DevInst; public IntPtr Reserved; }

        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetClassDevsW")]
        private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr hwnd, int flags);
        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo, ref Guid classGuid, int index, ref SP_DEVICE_INTERFACE_DATA data);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceInterfaceDetailW")]
        private static extern bool SetupDiGetDeviceInterfaceDetail(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data, IntPtr detail, int size, out int required, ref SP_DEVINFO_DATA info);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceInstanceIdW")]
        private static extern bool SetupDiGetDeviceInstanceId(IntPtr set, ref SP_DEVINFO_DATA info, StringBuilder id, int size, out int required);
        [DllImport("setupapi.dll", SetLastError = true, CharSet = CharSet.Unicode, EntryPoint = "SetupDiGetDeviceRegistryPropertyW")]
        private static extern bool SetupDiGetDeviceRegistryProperty(IntPtr set, ref SP_DEVINFO_DATA info, int prop, out int regType, byte[] buf, int size, out int required);
        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);
        [DllImport("cfgmgr32.dll")]
        private static extern int CM_Get_Parent(out int parent, int devInst, int flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_DevNode_Registry_PropertyW")]
        private static extern int CM_Get_DevNode_Registry_Property(int devInst, int prop, out int regType, byte[] buf, ref int len, int flags);

        [StructLayout(LayoutKind.Sequential)]
        private struct DEVPROPKEY { public Guid fmtid; public int pid; }
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_DevNode_PropertyW")]
        private static extern int CM_Get_DevNode_Property(int devInst, ref DEVPROPKEY key, out int propType, byte[] buf, ref int size, int flags);

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_IDW")]
        private static extern int CM_Get_Device_ID(int devInst, StringBuilder buf, int len, int flags);


        private static Guid GUID_DEVINTERFACE_DISK = new Guid("53f56307-b6bf-11d0-94f2-00a0c91efb8b");
        private const int DIGCF_PRESENT = 0x2, DIGCF_DEVICEINTERFACE = 0x10;
        private const int SPDRP_FRIENDLYNAME = 0x0C, SPDRP_DEVICEDESC = 0x00;
        private const int CM_DRP_LOCATION_INFORMATION = 0x0E;

        public static SafeFileHandle Open(string path, uint access, uint flags)
        {
            return CreateFile(path, access, FILE_SHARE_READ | FILE_SHARE_WRITE, IntPtr.Zero, OPEN_EXISTING, flags, IntPtr.Zero);
        }

        public static bool Ioctl(SafeFileHandle h, uint code)
        {
            int r;
            return DeviceIoControl(h, code, null, 0, null, 0, out r, IntPtr.Zero);
        }

        public static IOException Error(string what)
        {
            int code = Marshal.GetLastWin32Error();
            string msg;
            switch (code)
            {
                case 5: msg = "acesso negado"; break;
                case 19: msg = "cartão protegido contra gravação"; break;
                case 21: msg = "cartão não está pronto (sem cartão no leitor?)"; break;
                case 1117: case 483: msg = "erro de E/S no dispositivo (cartão ou leitor com defeito)"; break;
                case 1167: case 2: msg = "dispositivo desconectado"; break;
                default: msg = new Win32Exception(code).Message; break;
            }
            return new IOException("Falha ao " + what + ": " + msg + " [código " + code + "]");
        }

        public static bool IsWritable(SafeFileHandle h)
        {
            int r;
            if (DeviceIoControl(h, IOCTL_DISK_IS_WRITABLE, null, 0, null, 0, out r, IntPtr.Zero)) return true;
            return Marshal.GetLastWin32Error() != 19;
        }

        public static int DeviceNumber(SafeFileHandle h)
        {
            var o = new byte[12];   // STORAGE_DEVICE_NUMBER: DeviceType, DeviceNumber, PartitionNumber
            int r;
            if (!DeviceIoControl(h, IOCTL_STORAGE_GET_DEVICE_NUMBER, null, 0, o, o.Length, out r, IntPtr.Zero) || r < 8) return -1;
            return BitConverter.ToInt32(o, 4);
        }

        /// <summary>Lê o descritor do dispositivo (barramento, removível, modelo). Retorna null se não for leitor de cartão/USB removível.</summary>
        public static DiskInfo Describe(SafeFileHandle h, int number)
        {
            int bus; bool removable;
            var d = DescribeRaw(h, number, out bus, out removable);
            if (d == null) return null;
            bool okBus = bus == BusTypeSd || bus == BusTypeMmc || (bus == BusTypeUsb && removable);
            return okBus ? d : null;
        }

        /// <summary>Descritor e estado da mídia de qualquer disco (usado também no diagnóstico).</summary>
        public static DiskInfo DescribeRaw(SafeFileHandle h, int number, out int bus, out bool removable)
        {
            bus = -1; removable = false;
            var q = new byte[12];   // STORAGE_PROPERTY_QUERY: StorageDeviceProperty / PropertyStandardQuery
            var o = new byte[1024];
            int r;
            if (!DeviceIoControl(h, IOCTL_STORAGE_QUERY_PROPERTY, q, q.Length, o, o.Length, out r, IntPtr.Zero) || r < 36) return null;
            // STORAGE_DEVICE_DESCRIPTOR: RemovableMedia @10, VendorIdOffset @12, ProductIdOffset @16, SerialNumberOffset @24, BusType @28
            removable = o[10] != 0;
            bus = BitConverter.ToInt32(o, 28);
            string vendor = Str(o, BitConverter.ToInt32(o, 12), r), product = Str(o, BitConverter.ToInt32(o, 16), r);
            var d = new DiskInfo
            {
                Number = number,
                Model = (vendor + " " + product).Trim(),
                Serial = Str(o, BitConverter.ToInt32(o, 24), r),
                Bus = bus == BusTypeUsb ? "USB" : bus == BusTypeSd ? "SD" : bus == BusTypeMmc ? "MMC" : "barramento " + bus
            };

            var len = new byte[8];
            if (DeviceIoControl(h, IOCTL_DISK_GET_LENGTH_INFO, null, 0, len, 8, out r, IntPtr.Zero))
            {
                long size = BitConverter.ToInt64(len, 0);
                if (size > 0 && size <= SdLayout.MaxSectors * 512L) { d.MediaPresent = true; d.Size = size; }
            }
            if (d.MediaPresent)
            {
                var geo = new byte[256];
                if (DeviceIoControl(h, IOCTL_DISK_GET_DRIVE_GEOMETRY_EX, null, 0, geo, geo.Length, out r, IntPtr.Zero) && r >= 24)
                {
                    int bps = BitConverter.ToInt32(geo, 20);
                    if (bps > 0) d.SectorSize = bps;
                }
            }
            var cnt = new byte[4];
            if (DeviceIoControl(h, IOCTL_STORAGE_CHECK_VERIFY2, null, 0, cnt, 4, out r, IntPtr.Zero) && r >= 4)
                d.MediaChangeCount = BitConverter.ToUInt32(cnt, 0);
            return d;
        }

        private static string Str(byte[] b, int off, int max)
        {
            if (off <= 0 || off >= max) return "";
            int e = off;
            while (e < max && b[e] != 0) e++;
            return Encoding.ASCII.GetString(b, off, e - off).Trim();
        }

        /// <summary>Interfaces de disco presentes, com ID de instância, nome amigável e porta.</summary>
        public static List<DiskInterface> DiskInterfaces()
        {
            var res = new List<DiskInterface>();
            Guid g = GUID_DEVINTERFACE_DISK;
            IntPtr set = SetupDiGetClassDevs(ref g, IntPtr.Zero, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == new IntPtr(-1)) return res;
            try
            {
                for (int i = 0; ; i++)
                {
                    var itf = new SP_DEVICE_INTERFACE_DATA { cbSize = Marshal.SizeOf(typeof(SP_DEVICE_INTERFACE_DATA)) };
                    if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref g, i, ref itf)) break;
                    var info = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf(typeof(SP_DEVINFO_DATA)) };
                    int required;
                    SetupDiGetDeviceInterfaceDetail(set, ref itf, IntPtr.Zero, 0, out required, ref info);
                    if (required <= 0) continue;
                    IntPtr detail = Marshal.AllocHGlobal(required);
                    try
                    {
                        Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);   // cbSize de SP_DEVICE_INTERFACE_DETAIL_DATA_W
                        if (!SetupDiGetDeviceInterfaceDetail(set, ref itf, detail, required, out required, ref info)) continue;
                        var d = new DiskInterface { DevicePath = Marshal.PtrToStringUni(new IntPtr(detail.ToInt64() + 4)) };
                        var sb = new StringBuilder(512);
                        if (SetupDiGetDeviceInstanceId(set, ref info, sb, sb.Capacity, out required)) d.InstanceId = sb.ToString();
                        d.FriendlyName = RegString(set, ref info, SPDRP_FRIENDLYNAME);
                        if (d.FriendlyName.Length == 0) d.FriendlyName = RegString(set, ref info, SPDRP_DEVICEDESC);
                        d.Location = ParentLocation(info.DevInst);
                        d.PortPath = ParentLocationPath(info.DevInst);
                        string comp;
                        d.CanonicalPortPath = CanonicalPath(info.DevInst, d.PortPath, out comp);
                        d.CompanionInfo = comp;
                        if (d.InstanceId.Length > 0) res.Add(d);
                    }
                    finally { Marshal.FreeHGlobal(detail); }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(set); }
            return res;
        }

        private static string RegString(IntPtr set, ref SP_DEVINFO_DATA info, int prop)
        {
            var buf = new byte[1024];
            int type, req;
            if (!SetupDiGetDeviceRegistryProperty(set, ref info, prop, out type, buf, buf.Length, out req)) return "";
            return Encoding.Unicode.GetString(buf, 0, Math.Min(req, buf.Length)).TrimEnd('\0').Trim();
        }

        /// <summary>
        /// Caminho de localização físico do dispositivo-pai (DEVPKEY_Device_LocationPaths), ex.:
        /// "PCIROOT(0)#PCI(1400)#USBROOT(0)#USB(2)#USB(4)". Identifica a porta, não o aparelho.
        /// </summary>
        private static string ParentLocationPath(int devInst)
        {
            try
            {
                int parent;
                if (CM_Get_Parent(out parent, devInst, 0) != 0) return "";
                var key = new DEVPROPKEY { fmtid = new Guid("a45c254e-df1c-4efd-8020-67d146a850e0"), pid = 37 };
                var buf = new byte[2048];
                int size = buf.Length, type;
                if (CM_Get_DevNode_Property(parent, ref key, out type, buf, ref size, 0) != 0) return "";
                // Lista de strings (REG_MULTI_SZ): usa a primeira.
                string all = Encoding.Unicode.GetString(buf, 0, Math.Min(size, buf.Length));
                int z = all.IndexOf('\0');
                return (z >= 0 ? all.Substring(0, z) : all).Trim();
            }
            catch { return ""; }
        }

        /// <summary>
        /// Um hub USB 3 aparece no Windows como dois hubs (metade USB 3 e metade USB 2), com caminhos
        /// diferentes a partir da porta do PC. As duas metades, porém, pertencem ao mesmo contêiner
        /// (Container ID) e usam a mesma numeração de portas. A identidade da porta física passa a ser
        /// a sequência "contêiner do hub . porta" de cada hub entre o PC e o dispositivo, que é igual
        /// tanto em USB 3 quanto em USB 2. Se algum hub não tiver contêiner próprio (hub interno do
        /// PC), mantém o caminho original.
        /// </summary>
        public static string CanonicalPath(int diskDevInst, string path, out string info)
        {
            info = "";
            if (string.IsNullOrEmpty(path)) return "";
            int root = path.IndexOf("USBROOT(", StringComparison.OrdinalIgnoreCase);
            if (root < 0) { info = "sem porta USB raiz"; return path; }
            var ports = new List<int>();
            foreach (System.Text.RegularExpressions.Match m in System.Text.RegularExpressions.Regex.Matches(path.Substring(root), @"#USB\((\d+)\)"))
                ports.Add(int.Parse(m.Groups[1].Value));
            try
            {
                int usbDev;
                if (CM_Get_Parent(out usbDev, diskDevInst, 0) != 0) { info = "sem dispositivo USB"; return path; }
                // Hubs entre o hub raiz e o dispositivo, do mais próximo do PC ao mais próximo do dispositivo.
                var hubs = new List<int>();
                int cur = usbDev;
                bool foundRoot = false;
                for (int i = 0; i < 16; i++)
                {
                    int parent;
                    if (CM_Get_Parent(out parent, cur, 0) != 0) break;
                    var sb = new StringBuilder(512);
                    if (CM_Get_Device_ID(parent, sb, sb.Capacity, 0) != 0) break;
                    if (sb.ToString().StartsWith(@"USB\ROOT_HUB", StringComparison.OrdinalIgnoreCase)) { foundRoot = true; break; }
                    hubs.Insert(0, parent);
                    cur = parent;
                }
                if (!foundRoot) { info = "hub raiz não encontrado"; return path; }
                if (hubs.Count == 0) { info = "ligado direto na porta do PC"; return path; }
                if (ports.Count != hubs.Count + 1) { info = "caminho e hubs não conferem (" + ports.Count + "/" + hubs.Count + ")"; return path; }
                var parts = new List<string>();
                var dbg = new List<string>();
                for (int i = 0; i < hubs.Count; i++)
                {
                    Guid cid = ContainerId(hubs[i]);
                    dbg.Add("hub" + (i + 1) + " " + (cid == Guid.Empty ? "sem contêiner" : cid.ToString().Substring(0, 8)) + " porta " + ports[i + 1]);
                    if (cid == Guid.Empty || cid == LocalMachineContainer)
                    {
                        info = string.Join("; ", dbg) + " — hub sem contêiner próprio, caminho original mantido";
                        return path;
                    }
                    parts.Add(cid.ToString("N") + "." + ports[i + 1]);
                }
                info = string.Join("; ", dbg);
                return "HUBS:" + string.Join("/", parts);
            }
            catch (Exception ex) { info = "erro: " + ex.Message; return path; }
        }

        private static readonly Guid LocalMachineContainer = new Guid("00000000-0000-0000-ffff-ffffffffffff");

        private static Guid ContainerId(int devInst)
        {
            var key = new DEVPROPKEY { fmtid = new Guid("8c7ed206-3f8a-4827-b3ab-ae9e1faefc6c"), pid = 2 };
            var buf = new byte[16];
            int size = buf.Length, type;
            if (CM_Get_DevNode_Property(devInst, ref key, out type, buf, ref size, 0) != 0 || size != 16) return Guid.Empty;
            return new Guid(buf);
        }

        public static int ScsiLun(SafeFileHandle h)
        {
            var o = new byte[8];   // SCSI_ADDRESS: Length, PortNumber, PathId, TargetId, Lun
            int r;
            if (!DeviceIoControl(h, IOCTL_SCSI_GET_ADDRESS, null, 0, o, o.Length, out r, IntPtr.Zero) || r < 8) return -1;
            return o[7];
        }

        /// <summary>Localização do dispositivo-pai (ex.: "Port_#0003.Hub_#0001"), formatada.</summary>
        private static string ParentLocation(int devInst)
        {
            try
            {
                int parent;
                if (CM_Get_Parent(out parent, devInst, 0) != 0) return "";
                var buf = new byte[512];
                int len = buf.Length, type;
                if (CM_Get_DevNode_Registry_Property(parent, CM_DRP_LOCATION_INFORMATION, out type, buf, ref len, 0) != 0) return "";
                string s = Encoding.Unicode.GetString(buf, 0, Math.Min(len, buf.Length)).TrimEnd('\0').Trim();
                // "Port_#0003.Hub_#0001" -> "Porta 3, hub 1"
                var m = System.Text.RegularExpressions.Regex.Match(s, @"Port_#0*(\d+)\.Hub_#0*(\d+)");
                if (m.Success) return "porta " + m.Groups[1].Value + ", hub " + m.Groups[2].Value;
                return s;
            }
            catch { return ""; }
        }

        /// <summary>Números dos discos físicos em que um volume reside.</summary>
        public static List<int> DisksOfVolume(string volumePath)
        {
            var res = new List<int>();
            using (var h = Open(volumePath, 0, 0))
            {
                if (h.IsInvalid) return res;
                var o = new byte[8 + 24 * 32];
                int r;
                if (!DeviceIoControl(h, IOCTL_VOLUME_GET_VOLUME_DISK_EXTENTS, null, 0, o, o.Length, out r, IntPtr.Zero)) return res;
                int count = BitConverter.ToInt32(o, 0);
                for (int i = 0; i < count && 8 + i * 24 + 4 <= o.Length; i++) res.Add(BitConverter.ToInt32(o, 8 + i * 24));
            }
            return res;
        }

        /// <summary>Volumes (\\?\Volume{GUID}) que residem no disco.</summary>
        public static List<string> VolumesOfDisk(int disk)
        {
            var res = new List<string>();
            foreach (var v in AllVolumes())
                if (DisksOfVolume(v.TrimEnd('\\')).Contains(disk)) res.Add(v.TrimEnd('\\'));
            return res;
        }

        public static Dictionary<int, string> VolumeLettersByDisk()
        {
            var map = new Dictionary<int, string>();
            foreach (var v in AllVolumes())
            {
                var disks = DisksOfVolume(v.TrimEnd('\\'));
                if (disks.Count == 0) continue;
                var buf = new char[1024];
                int r;
                if (!GetVolumePathNamesForVolumeName(v, buf, buf.Length, out r)) continue;
                foreach (var p in new string(buf, 0, Math.Max(0, r)).Split('\0'))
                {
                    if (p.Length < 2 || p[1] != ':') continue;
                    foreach (int d in disks)
                    {
                        string cur;
                        map.TryGetValue(d, out cur);
                        map[d] = string.IsNullOrEmpty(cur) ? p.Substring(0, 2) : cur + " " + p.Substring(0, 2);
                    }
                }
            }
            return map;
        }

        private static List<string> AllVolumes()
        {
            var res = new List<string>();
            var sb = new StringBuilder(260);
            IntPtr h = FindFirstVolume(sb, sb.Capacity);
            if (h == new IntPtr(-1)) return res;
            try
            {
                do { res.Add(sb.ToString()); sb.Length = 0; } while (FindNextVolume(h, sb, sb.Capacity));
            }
            finally { FindVolumeClose(h); }
            return res;
        }
    }

    // ------------------------------------------------------------------ Simulação (arquivos)
    /// <summary>
    /// Leitores simulados por arquivos: "leitorN.img" = leitor N com cartão;
    /// "leitorN.vazio" = leitor N sem cartão; sem arquivo = leitor desconectado.
    /// </summary>
    public sealed class SimDiskProvider : IDiskProvider
    {
        private readonly string _dir;
        public SimDiskProvider(string dir) { _dir = dir; }

        public List<DiskInfo> Enumerate()
        {
            var list = new List<DiskInfo>();
            // Arquivo "semporta" na pasta: simula a listagem de contingência do Windows (discos sem a porta USB).
            bool noPort = File.Exists(Path.Combine(_dir, "semporta"));
            for (int i = 1; i <= 20; i++)
            {
                string img = Path.Combine(_dir, "leitor" + i + ".img"), empty = Path.Combine(_dir, "leitor" + i + ".vazio");
                bool media = File.Exists(img);
                if (!media && !File.Exists(empty)) continue;
                list.Add(new DiskInfo
                {
                    ReaderId = noPort ? "DISCO" + (10 + i) + "|SIMULADO|SIM" + i : @"SIM\LEITOR" + i, ReaderName = "Leitor simulado " + i, Location = "porta " + i,
                    Number = 10 + i, Model = "SIMULADO", Serial = "SIM" + i, Bus = "SIM",
                    MediaPresent = media, Size = media ? new FileInfo(img).Length : 0, SimPath = media ? img : null
                });
            }
            return list;
        }

        public IDiskSession OpenForWrite(DiskInfo d) { return new SimSession(d.SimPath); }
        public IDiskSession OpenForRead(DiskInfo d) { return new SimSession(d.SimPath); }
        public HashSet<int> ProtectedDisks(IEnumerable<string> paths) { return new HashSet<int>(); }

        private sealed class SimSession : IDiskSession
        {
            private readonly FileBlockDevice _f;
            private readonly string _fail;   // arquivo "<cartão>.falha": simula erro de E/S do cartão ou leitor
            public SimSession(string p)
            {
                if (p == null || !File.Exists(p)) throw new IOException("Não há cartão no leitor.");
                _f = new FileBlockDevice(p);
                _fail = p + ".falha";
            }
            public long Length { get { return _f.Length; } }
            public int SectorSize { get { return _f.SectorSize; } }
            // O conteúdo do arquivo .falha escolhe o código do Windows simulado (padrão 1117, erro de E/S).
            // Conteúdo do arquivo .falha: "código" (todo o cartão falha) ou "código setorInicial setorFinal" (só esse
            // trecho falha, como um setor com defeito de verdade).
            private void CheckFail(long o, int c)
            {
                if (!File.Exists(_fail)) return;
                int code;
                string[] parts = new string[0];
                try { parts = File.ReadAllText(_fail).Split(new[] { ' ', '\t', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries); } catch { }
                if (parts.Length == 0 || !int.TryParse(parts[0], out code)) code = 1117;
                long from, to;
                if (parts.Length >= 3 && long.TryParse(parts[1], out from) && long.TryParse(parts[2], out to))
                {
                    long a = o / 512, z = (o + c - 1) / 512;
                    if (z < from || a > to) return;
                    throw new IOException("Falha ao ler o setor " + Math.Max(a, from) + ": erro simulado [código " + code + "]");
                }
                throw new IOException("Falha ao ler o setor " + (o / 512) + ": erro simulado [código " + code + "]");
            }
            public void Write(long o, byte[] b, int c) { CheckFail(o, c); _f.Write(o, b, c); Thread.Sleep(40); }
            public void Read(long o, byte[] b, int c) { CheckFail(o, c); _f.Read(o, b, c); Thread.Sleep(15); }
            public void Flush() { _f.Flush(); }
            public void Dispose() { _f.Dispose(); }
        }
    }
}

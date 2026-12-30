using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace CcCanary.Core.Watch;

/// <summary>Win32 calls used by the lock on a decoy file (FSCTL_REQUEST_OPLOCK, overlapped).</summary>
internal static class WatchNative
{
    public const uint FILE_READ_DATA = 0x1;
    public const uint FILE_READ_ATTRIBUTES = 0x80;
    public const uint FILE_SHARE_READ = 0x1;
    public const uint OPEN_EXISTING = 3;
    public const uint FILE_FLAG_OVERLAPPED = 0x40000000;
    public const uint FSCTL_REQUEST_OPLOCK = 0x00090240;
    public const int ERROR_IO_PENDING = 997;
    public const int ERROR_OPLOCK_NOT_GRANTED = 300;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool DeviceIoControl(SafeFileHandle h, uint code, IntPtr inBuf, uint inSize, IntPtr outBuf, uint outSize, IntPtr bytes, IntPtr overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    public static extern bool GetOverlappedResult(SafeFileHandle h, IntPtr overlapped, out uint transferred, bool wait);
}

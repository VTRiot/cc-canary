using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using CcCanary.Core.Attribution;

namespace CcCanary.Service;

/// <summary>
/// The real reading of this PC's disk shares and of its own names (read-only calls; no DNS question). It does not throw for a part that cannot be read:
/// that part is null and Problem says why. NetShareEnum at level 2 (the one with the folder) needs SYSTEM or an administrator.
/// </summary>
internal static class ShareReader
{
    private const int Success = 0, ErrorMoreData = 234;

    public static ShareReading Read()
    {
        string? problem = null;
        IReadOnlyList<(string, string)>? shares = null;
        try { shares = Shares(out problem); }
        catch (Exception e) when (e is not OutOfMemoryException) { problem = e.GetType().Name + ": " + e.Message; }
        IReadOnlyList<string>? hosts = null;
        try { hosts = Hosts(); }
        catch (Exception e) when (e is not OutOfMemoryException) { problem = e.GetType().Name + ": " + e.Message; }
        return new ShareReading(shares, hosts, problem);
    }

    /// <summary>A share of a folder: the low byte of the type is the kind (0 = disk); the upper bits mark administrative (C$), temporary and cluster shares.</summary>
    internal static bool IsFolderShare(uint type, string? path) => (type & 0xFF) == 0 && !string.IsNullOrEmpty(path);

    private static List<(string, string)>? Shares(out string? problem)
    {
        problem = null;
        var shares = new List<(string, string)>();
        int resume = 0, result;
        do
        {
            IntPtr buffer = IntPtr.Zero;
            try
            {
                result = NetShareEnum(null, 2, out buffer, -1, out int read, out _, ref resume);
                if (result != Success && result != ErrorMoreData) { problem = "NetShareEnum: error " + result; return null; }
                if (result == ErrorMoreData && read == 0) { problem = "NetShareEnum: more data but nothing given"; return null; }
                for (int i = 0; i < read; i++)
                {
                    var info = Marshal.PtrToStructure<ShareInfo2>(buffer + i * Marshal.SizeOf<ShareInfo2>());
                    string? name = Marshal.PtrToStringUni(info.NetName), path = Marshal.PtrToStringUni(info.Path);
                    if (name is not null && IsFolderShare(info.Type, path)) shares.Add((name, path!));
                }
            }
            finally { if (buffer != IntPtr.Zero) NetApiBufferFree(buffer); }
        }
        while (result == ErrorMoreData);
        return shares;
    }

    private static List<string> Hosts()
    {
        var hosts = new List<string> { Environment.MachineName };
        var ip = IPGlobalProperties.GetIPGlobalProperties();
        hosts.Add(ip.HostName);
        if (ip.DomainName.Length > 0) hosts.Add(ip.HostName + "." + ip.DomainName);
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.OperationalStatus != OperationalStatus.Up) continue;   // an address of an adapter that is down is not one this PC answers to
            foreach (var a in adapter.GetIPProperties().UnicastAddresses) hosts.AddRange(SharePaths.AddressForms(a.Address));
        }
        return hosts;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ShareInfo2
    {
        public IntPtr NetName;
        public uint Type;
        public IntPtr Remark;
        public uint Permissions, MaxUses, CurrentUses;
        public IntPtr Path, Password;
    }

    [DllImport("netapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int NetShareEnum(string? server, int level, out IntPtr buffer, int preferredMax, out int read, out int total, ref int resume);

    [DllImport("netapi32.dll")]
    private static extern int NetApiBufferFree(IntPtr buffer);
}

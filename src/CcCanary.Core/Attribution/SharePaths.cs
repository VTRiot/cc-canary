using System.Net;

namespace CcCanary.Core.Attribution;

/// <summary>A name of a file on a share, taken apart. Rest = what follows the share, without its leading separator ("" = the root of the share).</summary>
public sealed record ShareName(string Host, string Share, string Rest)
{
    /// <summary>The name as a person writes it (\\host\share\rest).</summary>
    public string Unc => "\\\\" + Host + "\\" + Share + (Rest.Length == 0 ? "" : "\\" + Rest);
}

/// <summary>One reading of this PC's disk shares and of the names it answers to. A null list = that part could not be read this time. Problem = why.</summary>
public sealed record ShareReading(IReadOnlyList<(string Name, string Path)>? Shares, IReadOnlyList<string>? Hosts, string? Problem = null);

/// <summary>
/// B60 R1: the names the kernel gives a file request made through a share. Pure: nothing is asked of the machine or of DNS.
/// </summary>
public static class SharePaths
{
    private static readonly string[] DeviceHeads = { "\\Device\\Mup", "\\Device\\LanmanRedirector" };
    // "UNC\" alone is what \??\UNC\ is once the \??\ has been taken off (KernelNames.Plain does that before a name gets here).
    private static readonly string[] UncHeads = { "\\\\?\\UNC\\", "\\??\\UNC\\", "UNC\\" };
    private static readonly string[] NoShareHeads = { "\\\\?\\", "\\??\\", "\\\\.\\" };

    /// <summary>False = not the name of a file on a share (it goes the way of the volumes). True with a null name = a share name that is not converted: it is dropped.</summary>
    public static bool TryParse(string nt, out ShareName? name)
    {
        name = null;
        static bool Starts(string s, string head) => s.StartsWith(head, StringComparison.OrdinalIgnoreCase);
        foreach (var head in DeviceHeads)
            if (Starts(nt, head) && (nt.Length == head.Length || nt[head.Length] == '\\'))
            {
                name = Parts(nt.Length == head.Length ? "" : nt[(head.Length + 1)..]);
                return true;
            }
        foreach (var head in UncHeads)
            if (Starts(nt, head)) { name = Parts(nt[head.Length..]); return true; }
        foreach (var head in NoShareHeads)
            if (Starts(nt, head)) return false;
        if (!Starts(nt, "\\\\")) return false;
        name = Parts(nt[2..]);
        return true;
    }

    // host \ share [\ rest], after any number of the parts ;LanmanRedirector and ;Z:... in any order
    private static ShareName? Parts(string body)
    {
        if (body.Contains('/')) return null;   // never a separator in a kernel name; the book would read it as one
        var parts = body.Split('\\');
        bool trailing = parts.Length > 1 && parts[^1].Length == 0;   // one separator at the end; two in a row leave an empty part below
        int end = trailing ? parts.Length - 1 : parts.Length;
        int i = 0;
        while (i < end && IsRedirectorTag(parts[i])) i++;
        if (end - i < 2 || parts[i].StartsWith(';')) return null;   // any other ";..." is another kind of redirector
        for (int k = i; k < end; k++)
            if (parts[k] is "" or "." or "..") return null;
        string rest = string.Join('\\', parts, i + 2, end - i - 2);
        if (trailing && rest.Length > 0) rest += "\\";
        return new ShareName(parts[i], parts[i + 1], rest);
    }

    private static bool IsRedirectorTag(string part) =>
        part.Equals(";LanmanRedirector", StringComparison.OrdinalIgnoreCase)
        || (part.Length >= 3 && part[0] == ';' && char.IsAsciiLetter(part[1]) && part[2] == ':');

    /// <summary>The names that mean this PC on every PC.</summary>
    public static bool IsLoopback(string host)
    {
        foreach (var fixedName in new[] { "localhost", "::1", "[::1]", "0--1.ipv6-literal.net", "--1.ipv6-literal.net" })
            if (host.Equals(fixedName, StringComparison.OrdinalIgnoreCase)) return true;
        var quad = host.Split('.');
        return quad.Length == 4 && quad[0] == "127"
            && quad.All(q => q.Length is >= 1 and <= 3 && q.All(char.IsAsciiDigit) && int.Parse(q) <= 255);
    }

    /// <summary>The ways one of this PC's addresses can be written as a host: itself, and for IPv6 the ipv6-literal.net form (without its scope only when the address means one machine everywhere).</summary>
    public static IEnumerable<string> AddressForms(IPAddress address)
    {
        // A link-local address without its scope does not say which link: another PC may answer to it.
        bool oneLink = address.IsIPv6LinkLocal || address.IsIPv6SiteLocal;
        if (oneLink && address.ScopeId == 0) yield break;
        string s = address.ToString();
        if (!s.Contains(':')) { yield return s; yield break; }
        static string Literal(string v6) => v6.Replace(':', '-').Replace('%', 's') + ".ipv6-literal.net";
        yield return s;
        yield return Literal(s);
        if (oneLink) yield break;
        int scope = s.IndexOf('%');
        if (scope < 0) yield break;
        yield return s[..scope];
        yield return Literal(s[..scope]);
    }
}

/// <summary>
/// This PC's shares and names, as read last. Never changed after it is made: a new reading makes a new table. A part that could not be read keeps the one before
/// (at the first reading: empty, so every share name is dropped).
/// </summary>
public sealed class ShareTable
{
    private static readonly StringComparer Same = StringComparer.OrdinalIgnoreCase;
    private readonly Dictionary<string, string> _folders;   // share -> its folder, ending in exactly one separator
    private readonly HashSet<string> _hosts;

    public static readonly ShareTable Empty = new(new(Same), new(Same));

    private ShareTable(Dictionary<string, string> folders, HashSet<string> hosts) { _folders = folders; _hosts = hosts; }

    public static ShareTable From(ShareReading r, ShareTable previous)
    {
        var folders = previous._folders;
        if (r.Shares is not null)
        {
            folders = new Dictionary<string, string>(Same);
            foreach (var (name, path) in r.Shares)
                if (name.Length > 0 && path.Length > 0) folders[name] = path.TrimEnd('\\') + "\\";
        }
        var hosts = r.Hosts is null ? previous._hosts : new HashSet<string>(r.Hosts.Where(h => h.Length > 0), Same);
        return new ShareTable(folders, hosts);
    }

    /// <summary>The local path of a file on a share of this PC; null = not this PC, or no such share. unknownShare = this PC, but the share is not in the list (worth reading again).</summary>
    public string? Map(ShareName name, out bool unknownShare)
    {
        unknownShare = false;
        if (!SharePaths.IsLoopback(name.Host) && !_hosts.Contains(name.Host)) return null;
        if (_folders.TryGetValue(name.Share, out var folder)) return folder + name.Rest;
        // IPC$ is the channel for calls between programs, not a folder: it comes all the time and is never in the list.
        unknownShare = !name.Share.Equals("IPC$", StringComparison.OrdinalIgnoreCase);
        return null;
    }
}

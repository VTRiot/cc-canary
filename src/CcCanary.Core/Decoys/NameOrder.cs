using System.Text;

namespace CcCanary.Core.Decoys;

/// <summary>
/// Windows (NTFS) directory order: names are compared after upper-casing, by UTF-16 code unit.
/// NTFS uses its own upcase table; invariant upper-casing is the closest portable approximation (provisional: the real order of the
/// decoy family was measured in docs/research/a1_measure; other scripts are not covered).
/// </summary>
public sealed class NameOrder : IComparer<string>
{
    public static readonly NameOrder Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        int n = Math.Min(x.Length, y.Length);
        for (int i = 0; i < n; i++)
        {
            char a = char.ToUpperInvariant(x[i]);
            char b = char.ToUpperInvariant(y[i]);
            if (a != b) return a < b ? -1 : 1;
        }
        return x.Length.CompareTo(y.Length);
    }
}

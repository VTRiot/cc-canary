using CcCanary.Core.Decoys;

namespace CcCanary.Core.Watch;

/// <summary>
/// B95: which decoy an open file object of the kernel is (the permission-write record has no name, only the object). Only names of the decoys' shape are kept. Forgotten when the object is closed, used for another open,
/// renamed through, or the reading ends: an address is used again, and another file's permission write must not be read as a decoy's. Forgetting is the safe side (the break rings).
/// </summary>
public sealed class DecoyFileObjects
{
    /// <summary>PROVISIONAL (仮置き): how many are kept; beyond it the oldest is forgotten. Far above the 264 decoy files of a place.</summary>
    public const int Limit = 4096;

    private static readonly string HeadDir = DecoyPlan.HeadName(0), TailDir = DecoyPlan.TailName, TopFile = DecoyPlan.HeadTopFileName;

    private readonly object _gate = new();
    private readonly Dictionary<ulong, LinkedListNode<(ulong Object, string Name)>> _map = new();
    private readonly LinkedList<(ulong Object, string Name)> _order = new();

    /// <summary>A name a decoy FILE can have: in the head or the tail folder, or the head file at the top of the place (every kind a lock is put on).</summary>
    public static bool IsDecoyShaped(string? name)
    {
        if (string.IsNullOrEmpty(name)) return false;
        var s = name.AsSpan();
        int last = s.LastIndexOf('\\');
        if (last < 0) return false;
        if (s[(last + 1)..].Equals(TopFile, StringComparison.OrdinalIgnoreCase)) return true;
        var above = s[..last];
        var folder = above[(above.LastIndexOf('\\') + 1)..];
        return folder.Equals(HeadDir, StringComparison.OrdinalIgnoreCase) || folder.Equals(TailDir, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The object was opened (for this name): what it was before is forgotten in every case.</summary>
    public void Opened(ulong fileObject, string? name)
    {
        lock (_gate)
        {
            Remove(fileObject);
            if (!IsDecoyShaped(name)) return;
            _map[fileObject] = _order.AddLast((fileObject, name!));
            while (_map.Count > Limit) Remove(_order.First!.Value.Object);
        }
    }

    public void Forget(ulong fileObject) { lock (_gate) Remove(fileObject); }

    public void Clear() { lock (_gate) { _map.Clear(); _order.Clear(); } }

    public string? Find(ulong fileObject) { lock (_gate) return _map.TryGetValue(fileObject, out var n) ? n.Value.Name : null; }

    private void Remove(ulong fileObject) { if (_map.Remove(fileObject, out var n)) _order.Remove(n); }
}

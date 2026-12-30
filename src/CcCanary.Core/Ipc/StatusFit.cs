using System.Text.Json;

namespace CcCanary.Core.Ipc;

// The status answer has an upper bound (IpcProtocol.MaxMessageBytes) and the list of opponents has none: the copy that is sent is cut to fit.
// Only the answer is cut. The service's own list, which ending and unfreezing work on, is not touched.
public static class StatusFit
{
    private const int MaxNameChars = 80;
    private const int MaxNoteChars = 600;

    public static StatusResponse Fit(StatusResponse r, int maxBytes = IpcProtocol.MaxMessageBytes)
    {
        if (Size(r) <= maxBytes) return r;
        // one per process, chosen the way the screen chooses it (DetectionFactsReader): the totals count what the screen counts
        var parties = (r.Stopped ?? [])
            .GroupBy(p => (p.Pid, p.StartedAt))
            .Select(g => g.OrderBy(p => p.IsSettled).ThenByDescending(p => p.Frozen).First())
            .ToList();
        var open = parties.Where(p => !p.IsSettled).ToList();
        var totals = new StoppedTotals(parties.Count, open.Count, open.Count(p => p.Frozen), parties.Count);

        // Not settled first, and among them the ones that are not frozen (the person has to act on those). Before all of them one registered agent
        // and one other: the words about who was dealt with are read from the roles in the list.
        var ordered = parties.OrderBy(p => p.IsSettled).ThenBy(p => p.Frozen).ToList();
        var first = new[] { ordered.FirstOrDefault(p => p.Role == "登録のエージェント"), ordered.FirstOrDefault(p => p.Role != "登録のエージェント") }
            .OfType<StoppedParty>().ToList();

        int room = maxBytes - Size(r with { Stopped = [], StoppedTotals = totals });   // Omitted at its largest: the number only gets shorter
        var taken = new List<StoppedParty>();
        foreach (var p in first.Concat(ordered.Where(p => !first.Contains(p, ReferenceEqualityComparer.Instance))))
        {
            var row = Trim(p);
            int n = JsonSerializer.SerializeToUtf8Bytes(row, IpcProtocol.Json).Length + 1;   // the comma
            if (n > room) break;
            room -= n;
            taken.Add(row);
        }
        return r with { Stopped = taken, StoppedTotals = totals with { Omitted = parties.Count - taken.Count } };
    }

    private static int Size(StatusResponse r) => JsonSerializer.SerializeToUtf8Bytes(r, IpcProtocol.Json).Length;

    private static StoppedParty Trim(StoppedParty p)
    {
        if (p.Name.Length > MaxNameChars) p = p with { Name = p.Name[..(char.IsHighSurrogate(p.Name[MaxNameChars - 1]) ? MaxNameChars - 1 : MaxNameChars)] + "…" };
        if (p.Note is { Length: > MaxNoteChars } note)
        {
            int cut = note.LastIndexOf(" / ", MaxNoteChars, StringComparison.Ordinal);   // whole parts only: the screen reads each part by its exact words
            p = p with { Note = cut > 0 ? note[..cut] : null };
        }
        return p;
    }
}

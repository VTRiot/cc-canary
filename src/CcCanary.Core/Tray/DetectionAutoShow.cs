using CcCanary.Core.Attribution;
using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Core.Tray;

public enum AutoShow
{
    /// <summary>Nothing new to tell (a card that is up only has its words kept current).</summary>
    None,
    /// <summary>Tell the person now: a detection (also one still being judged), or one more opponent.</summary>
    Raise,
    /// <summary>Nothing is left to tell: the detection is over, or a person has answered about everybody.</summary>
    Close,
}

// "状態と画面": the person is told once for one detection, by a card at the lower right (B74; before that the detection window came forward, 1.3.4, U1).
// What counts as "the same detection" is remembered here: from the first answer that says 確認中 or 警戒中 until an answer says the alert is over and nobody is left to answer about.
//  - An answer that did not come and "片付け中" change nothing; "確認中" inside a detection does not tell it again.
//  - It is told once more when an opponent that was not there appears (another deletion was found). A descendant of a listed one is part of the same deletion and does not count.
//    Nor do the first opponents of a detection that was answered with nobody yet (the answer right after the ring).
//  - Nothing waits for a password window: the card takes no keys.
public sealed class DetectionAutoShow
{
    private readonly HashSet<(int Pid, DateTimeOffset StartedAt)> _seen = [];   // the opponents not settled that have been seen in this detection
    private bool _inDetection;
    private bool _hadOpen;    // somebody of this detection was waiting for an answer
    private bool _answered;   // and everybody has been answered since
    private bool _omitted;    // an answer of this detection could not hold every row
    private int _all;         // the largest number of opponents seen in this detection

    public AutoShow Next(StatusReadResult? r)
    {
        if (r is not { IsOk: true }) return AutoShow.None;
        var answer = r.Response!;
        var rows = answer.Stopped ?? [];
        bool unsettled = rows.Any(p => !p.IsSettled) || answer.StoppedTotals is { Open: > 0 };
        switch (answer.Condition)
        {
            case ServiceCondition.Alert:
                bool raise = Look(rows, answer.StoppedTotals);
                // everybody had been answered and somebody waits again (one that an empty list had left out too): told again
                raise |= _answered && unsettled;
                if (unsettled) { _hadOpen = true; _answered = false; }
                // an empty list while the places are put back is the same as a list of settled ones
                else if (_hadOpen) _answered = true;
                if (raise) return AutoShow.Raise;
                return _answered ? AutoShow.Close : AutoShow.None;
            case ServiceCondition.Confirming:
                // after everybody was answered, a ring being judged is a new one
                if (_answered) Forget();
                if (_inDetection) return AutoShow.None;
                _inDetection = true;
                return AutoShow.Raise;
            case ServiceCondition.Watching or ServiceCondition.Partial or ServiceCondition.Paused or ServiceCondition.Allowing when !unsettled:
                Forget();   // the detection is over: the next one is told again
                return AutoShow.Close;
            default:
                return AutoShow.None;
        }
    }

    // Whether this alert is something not told yet.
    private bool Look(IReadOnlyList<StoppedParty> rows, StoppedTotals? totals)
    {
        var open = rows.Where(p => !p.IsSettled).Select(Id).ToHashSet();
        int all = totals?.All ?? rows.Select(Id).Distinct().Count();
        bool raise = false;
        if (!_inDetection)
        {
            _inDetection = true;
            raise = true;
        }
        else if (_all > 0)
        {
            // with rows left out, which ones are listed can change: one not seen before is a new one only when the total has grown too (and more descendants alone are never one)
            bool unseen = rows.Any(p => !p.IsSettled && p.Role != StopResponder.DescendantRole && !_seen.Contains(Id(p)));
            if (unseen && ((totals is null && !_omitted) || all > _all)) raise = true;
        }
        // one that was settled and rings again is a new one
        foreach (var p in rows) if (p.IsSettled && !open.Contains(Id(p))) _seen.Remove(Id(p));
        _seen.UnionWith(open);
        _all = Math.Max(_all, all);
        _omitted |= totals is not null;
        return raise;
    }

    private void Forget()
    {
        _seen.Clear();
        _inDetection = _hadOpen = _answered = _omitted = false;
        _all = 0;
    }

    private static (int, DateTimeOffset) Id(StoppedParty p) => (p.Pid, p.StartedAt);
}

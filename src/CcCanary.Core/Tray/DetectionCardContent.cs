using CcCanary.Core.Ipc;
using CcCanary.Core.State;

namespace CcCanary.Core.Tray;

/// <summary>Which colours the edge of the card has (design/gui/v3, n05-n08).</summary>
public enum CardEdge
{
    /// <summary>n05: a decoy rang and it is being judged.</summary>
    Judging,
    /// <summary>n06: everybody was confirmed frozen.</summary>
    Frozen,
    /// <summary>n07 / n08: not everybody is stopped, or the culprit is not known.</summary>
    Caution,
}

/// <summary>What the card at the lower right says. The words are the detection window's (<see cref="DetectionViewModel"/>): only confirmed facts.</summary>
public sealed record DetectionCardContent(CardEdge Edge, string Words, string? PlaceLine = null, string? StaleLine = null)
{
    // "Words" is also a member of this record, so the translation class is written in full.
    public static string JudgingWords => CcCanary.Core.Language.Words.T("囮が鳴りました。検知かどうかを判定しています");
    public static string PlaceHead => PlaceLineFor("");
    private static string PlaceLineFor(string path) => CcCanary.Core.Language.Words.T("鳴った場所　{0}", path);

    /// <param name="answer">The latest answer of the service.</param>
    /// <param name="vm">What the detection window shows for it.</param>
    public static DetectionCardContent From(StatusResponse answer, DetectionViewModel vm)
    {
        if (answer.Condition == ServiceCondition.Confirming) return Judging(answer);
        // before the "nobody yet" rule: an unknown culprit with nobody listed is a final answer (B61)
        if (vm.CulpritUnknown)
        {
            return new(CardEdge.Caution, vm.UnknownOpened ? DetectionViewModel.UnknownOpener : DetectionViewModel.UnknownCulprit);
        }
        if (vm.Scene == DetectionScene.Investigating) return Judging(answer);
        return new(vm.Scene == DetectionScene.AllFrozen ? CardEdge.Frozen : CardEdge.Caution, vm.StopLine);
    }

    // The answer does not name the place that rang; a place in "rang, being cleaned up" is one that did, so only that is said.
    private static DetectionCardContent Judging(StatusResponse answer)
    {
        var rang = (answer.Places ?? []).Where(p => p.State == PlaceState.P6RangCleaning).ToList();
        var line = rang.Count == 0 ? null
            : rang.Count == 1 ? PlaceLineFor(SafeText.Clean(rang[0].Path))
            : CcCanary.Core.Language.Words.T("鳴った場所　{0}　ほか {1} 件", SafeText.Clean(rang[0].Path), rang.Count - 1);
        return new(CardEdge.Judging, JudgingWords, line);
    }
}

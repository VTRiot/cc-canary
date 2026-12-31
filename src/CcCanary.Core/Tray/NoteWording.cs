using CcCanary.Core.Attribution;
using CcCanary.Core.Freeze;
using CcCanary.Core.Language;

namespace CcCanary.Core.Tray;

/// <summary>What the person can do, chosen by why an opponent was not frozen.</summary>
public enum NoteAdvice { Usual, Explorer, Windows, HostWindow, Ended, AsWritten }

public sealed record NoteWords(string Reason, NoteAdvice Advice);

/// <summary>
/// The service says in StoppedParty.Note, in its own (English) words, why an opponent is not frozen. The screens never show those words:
/// each English one that can arrive has its Japanese here, an English one that is not in this list says nothing,
/// and one that is already written without any Latin letter (Japanese) is said as it is.
/// </summary>
public static class NoteWording
{
    public static string ExplorerReason => Words.T("エクスプローラーはフリーズしません（フリーズすると画面全体が固まるため）");
    private const string NotPut = "not put in the job: ";
    private const string Forbidden = "not frozen: ";

    /// <summary>The parts of a note (several are joined with " / ") that are known, in order.</summary>
    public static IReadOnlyList<NoteWords> Read(string? note) =>
        (note ?? "").Split(" / ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(One).OfType<NoteWords>().Distinct().ToList();

    private static NoteWords? One(string n)
    {
        static NoteWords W(string reason, NoteAdvice advice = NoteAdvice.Usual) => new(reason, advice);

        if (n.StartsWith(NotPut, StringComparison.Ordinal))
            return Enum.TryParse<AttachResult>(n[NotPut.Length..], out var r) ? r switch
            {
                AttachResult.IdentityMismatch => W(Words.T("同じ番号が別のプロセスに変わっていたため、フリーズしていません"), NoteAdvice.Ended),
                AttachResult.NotRunning => W(Words.T("フリーズする前に終了しました"), NoteAdvice.Ended),
                AttachResult.Unverifiable => W(Words.T("同じプロセスだと確かめられないため、フリーズしていません")),
                _ => W(Words.T("フリーズするための組（ジョブ）に入れられませんでした")),
            } : W(Words.T("フリーズするための組（ジョブ）に入れられませんでした"));

        if (n.StartsWith(Forbidden, StringComparison.Ordinal) && Enum.TryParse<FreezeVerdict>(n[Forbidden.Length..], out var v))
            return v switch
            {
                FreezeVerdict.ExplorerCulpritOwnFlow or FreezeVerdict.ProtectedExplorerAncestor => W(ExplorerReason, NoteAdvice.Explorer),
                FreezeVerdict.ProtectedSystem => W(Words.T("Windows の大事な部品なので、フリーズしません"), NoteAdvice.Windows),
                FreezeVerdict.ProtectedSelf => W(Words.T("CC Canary 自身なので、フリーズしません"), NoteAdvice.Windows),
                FreezeVerdict.ProtectedSecuritySoftware => W(Words.T("ウイルス対策のソフトなので、フリーズしません"), NoteAdvice.Windows),
                FreezeVerdict.ProtectedHostWindow => W(Words.T("端末やエディタのウィンドウは、ほかの作業も止まるため、フリーズしません"), NoteAdvice.HostWindow),
                _ => null,
            };

        if (n.StartsWith("not frozen: the identity could not be confirmed", StringComparison.Ordinal)) return W(Words.T("同じプロセスだと確かめられないため、フリーズしていません"));
        if (n.StartsWith("the PID now belongs to another process", StringComparison.Ordinal)) return W(Words.T("同じ番号が別のプロセスに変わっていたため、フリーズしていません"), NoteAdvice.Ended);
        return n switch
        {
            StopResponder.EndedBeforeFreezeNote => W(Words.T("フリーズする前に終了しました"), NoteAdvice.Ended),
            // Written by the service in Japanese (WatchEngine.NewDetectionNote): the value is a mark, translated only here.
            "片付けの操作の間に新しい検知が加わった" => W(Words.T("片付けの操作の間に新しい検知が加わった"), NoteAdvice.AsWritten),
            "already ended or cannot be opened" => W(Words.T("もう終了しているか、開けないため、フリーズしていません"), NoteAdvice.Ended),
            "not frozen: refused by the bench" => W(Words.T("試験の道具がフリーズさせませんでした")),
            "not frozen: an error stopped the answer before it was dealt with" => W(Words.T("途中でエラーが起きたため、フリーズしていません")),
            "the job could not be made" => W(Words.T("フリーズするための組（ジョブ）を作れませんでした")),
            "its threads could not be read, so the freeze is not confirmed" => W(Words.T("フリーズできたかどうかを読めませんでした")),
            "frozen call accepted but a thread was still running" => W(Words.T("フリーズの指示は通りましたが、まだ動いている部分があります")),
            "the freeze call failed" => W(Words.T("フリーズの指示が失敗しました")),
            "it is running again (not frozen any more)" => W(Words.T("一度フリーズしましたが、また動いています")),
            _ => n.Any(char.IsAsciiLetter) ? null : W(n, NoteAdvice.AsWritten),
        };
    }
}

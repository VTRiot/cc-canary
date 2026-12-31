namespace CcCanary.Core.Tests.Language;

/// <summary>Where Japanese may stand outside Words.T (the fourth watch check). Both lists only get shorter, except for a new mark.</summary>
internal static class JapaneseAllowList
{
    /// <summary>Files whose sentences are not moved to the dictionary yet. A stage that moves a file takes it off (and lists its marks below).</summary>
    public static readonly string[] NotMovedYet = [];

    /// <summary>Marks: sent, saved, typed as an argument or compared, and names of decoys. Never translated where they are; how many times each file writes them.</summary>
    public static readonly Mark[] Marks =
    [
        new("src/CcCanary.Core/Attribution/StopResponder.cs", "登録のエージェント"),
        new("src/CcCanary.Core/Attribution/StopResponder.cs", "子孫"),
        new("src/CcCanary.Core/Attribution/StopResponder.cs", "主", 3),
        new("src/CcCanary.Core/Attribution/StopResponder.cs", "候補"),
        new("src/CcCanary.Core/Attribution/StopResponder.cs", "元のエージェント"),
        new("src/CcCanary.Core/Attribution/StopResponder.cs", "元のエージェント（WSL を使用中）"),
        new("src/CcCanary.Core/Attribution/WslRelay.cs", "WSL の受け渡し役（DllHost.exe）"),
        new("src/CcCanary.Core/Confirm/AckWording.cs", "主が分からない"),
        new("src/CcCanary.Core/Confirm/AckWording.cs", "主が終わっていて元も分からない"),
        new("src/CcCanary.Core/Confirm/AckWording.cs", "見えていない通知"),
        new("src/CcCanary.Core/Confirm/AckWording.cs", "止めきれなかった相手が居る"),
        new("src/CcCanary.Core/Confirm/ConfirmFlow.cs", "終了"),
        new("src/CcCanary.Core/Confirm/ConfirmFlow.cs", "解凍"),
        new("src/CcCanary.Core/Confirm/ConfirmFlow.cs", "パスワード"),
        new("src/CcCanary.Core/Confirm/ConfirmFlow.cs", "場所を足す"),
        new("src/CcCanary.Core/Confirm/ConfirmFlow.cs", "場所を外す"),
        new("src/CcCanary.Core/Confirm/ConfirmFlow.cs", "照合の幅を変える", 2),
        new("src/CcCanary.Core/Confirm/ConfirmFlow.cs", "照合の幅を戻す", 2),
        new("src/CcCanary.Core/Confirm/ConfirmFlow.cs", "残る危険を承知で進める", 2),
        new("src/CcCanary.Core/Confirm/ConfirmFlow.cs", "状態"),
        new("src/CcCanary.Core/Confirm/ConfirmFlow.cs", "はい"),
        new("src/CcCanary.Core/Confirm/ConfirmArgs.cs", "終了"),
        new("src/CcCanary.Core/Confirm/ConfirmArgs.cs", "解凍"),
        new("src/CcCanary.Core/Confirm/ConfirmArgs.cs", "パスワード"),
        new("src/CcCanary.Core/Confirm/ConfirmArgs.cs", "場所を足す"),
        new("src/CcCanary.Core/Confirm/ConfirmArgs.cs", "場所を外す"),
        new("src/CcCanary.Core/Decoys/DecoyPlacer.cs", @"^(ｚ)?1000c[0-9]{3}(\.[A-Za-z0-9]+)?$"),
        new("src/CcCanary.Core/Decoys/DecoyPlan.cs", "ｚ"),
        new("src/CcCanary.Core/Ipc/IpcProtocol.cs", "終了した"),
        new("src/CcCanary.Core/Ipc/IpcProtocol.cs", "解凍した"),
        new("src/CcCanary.Core/Ipc/IpcProtocol.cs", "もう居ない"),
        new("src/CcCanary.Core/Ipc/IpcProtocol.cs", "止めないまま承知した"),
        new("src/CcCanary.Core/Ipc/StatusFit.cs", "登録のエージェント", 2),
        new("src/CcCanary.Core/Tray/DetectionViewModel.cs", "主"),
        new("src/CcCanary.Core/Tray/DetectionViewModel.cs", "候補"),
        new("src/CcCanary.Core/Tray/DetectionViewModel.cs", "元のエージェント"),
        new("src/CcCanary.Core/Tray/NoteWording.cs", "片付けの操作の間に新しい検知が加わった"),
        new("src/CcCanary.Service/AckLedger.cs", "主が分からない"),
        new("src/CcCanary.Service/AckLedger.cs", "見えていない通知がある"),
        new("src/CcCanary.Service/AckLedger.cs", "主が終わっていて元も分からない"),
        new("src/CcCanary.Service/AckLedger.cs", "止めきれなかった相手が居る"),
        new("src/CcCanary.Service/AckLedger.cs", "、"),   // the separator inside DetectionAckInfo.Reasons (sent as it is)
        new("src/CcCanary.Service/WatchEngine.cs", "片付けの操作の間に新しい検知が加わった"),
        new("src/CcCanary.Tray/ConfirmLauncher.cs", "案内"),
        new("src/CcCanary.Window/StartOptions.cs", "案内"),
        new("src/CcCanary.Tray/DetailSettingsWindow.cs", "日本語"),   // the name of the language, the same on every screen
    ];
}

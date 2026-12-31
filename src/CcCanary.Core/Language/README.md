# 画面の文の訳し方（1.6.0）

日本語の文がそのまま鍵。英語は `en.json`（鍵 → 英語。Core に埋め込み）。初めは日本語で、英語に無い鍵は日本語のまま出る（落ちない）。`using CcCanary.Core.Language;`

| したいこと | 書き方 |
|---|---|
| ふつうの文 | `Words.T("見張り中")` |
| 値を入れる | `Words.T("検知 {0} 件（{1:M/d}）", n, day)`。1 文は 1 つの型にし、切れ端をつながない |
| 単数・複数 | en.json を `{"one": "{0} detection", "other": "{0} detections"}` に。引数の中の最初の数で選ぶ（1 なら one） |
| 同じ日本語で英語を分ける | `Words.TC("文脈", "開く")`。鍵は `"文脈\|開く"` |
| const の替え方 | `public const string X = "…";` → `public static string X => Words.T("…");`。`static readonly` や項目の初めの値に訳した文を入れない（言語が決まる前に固まる）。switch の case や属性に使っていた所は if か `when` にする |
| 鍵の書き方 | `Words.T(` の直後に、ふつうの文字列を 1 つ。変数・`+`・`$"…"`・`using static` は見張りが落とす |
| 印（通信・記録・引数・比べる値） | 値も比較も日本語のまま（`T` を通さない）。見せる所だけ、値ごとに書く: `v switch { IpcProtocol.ResolvedGone => Words.T("もう居ない"), _ => v }`。知らない値（本物のプロセス名など）はそのまま |

- 名前の衝突: `Words` という名のメンバーを持つクラス（`StartOptions`・`SetupRunning`・`AckLedger`・`PlaceRules` など）の中では `CcCanary.Core.Language.Words.T(…)` と全部書く。`using` の別名（見張りが見落とす）と `Language.Words`（窓のクラスでは WPF の `Language` に当たる）は使わない
- 訳さない日本語（開発者だけが見る文）は `Marks` に入れる（入れないと、そのファイルが `NotMovedYet` から外れない）

## 開いたまま言語が替わる（トレイ）

- 作る時だけ文を取る所は `PageView.OnRelabel`（窓の上のボタンは `CanaryShell.Relabel`）で作り直す。画面は同じ物のまま、選んだ物・打った物は残し、できあがった文は持たずに種類で持つ

## 言語を決める

- exe: `var (arg, rest) = LanguageChoice.TakeArgument(args);` → `Words.Set(LanguageChoice.Decide(arg, LanguageChoice.ReadFile(LanguageChoice.DefaultFilePath()), CultureInfo.CurrentUICulture));`
- サービス（要求ごと）: `using (Words.Use(LanguageChoice.Parse(request.Lang) ?? UiLanguage.Japanese)) { … }`。`Set` は呼ばない。画面が要求に付ける値は `Words.Code(Words.Current)`
- `Use` は、この流れ（await と、中で始めた Task）だけに効き、外へは漏れない。閉じた後まで生きる仕事には残らない。呼んだ先の async メソッドで開いても呼び元には届かない
- 試験: `using var _ = Words.Use(UiLanguage.English);`。`Set` は使わない（並んで走る日本語の試験が壊れる）。仮の辞書は `Words.Use(言語, EnglishTable)`

## 見張りの試験（tests/CcCanary.Core.Tests/Language）

鍵が全部 en にある／{n} の組が同じ／英語に日本語が無い／鍵の外の日本語は `JapaneseAllowList` の分だけ。
ファイルを移したら: `NotMovedYet` から外す → 残る印を `Marks` に（ファイル・文字・出る回数）→ 英語を en.json に足す。

<#
CC Canary を外す台本（uninstall.ps1）

何をするか（流す前に読んでください）
  これは「管理者として開いた PowerShell」で流す台本です。管理者でなければ、何も変えずに止まります。
  1. トレイ（入れ先の CcCanary.Tray.exe）が動いていれば閉じ、常駐（サービス CcCanary）を止める。止まらなければ、ここで何も消さずに止まる。
  2. 守っていた場所の囮を片付ける。設定の置き場の「控え」（ledgers）に載っている囮のうち、
     今の中身が控えと一致した物（大きさと SHA-256）だけを消す。変わっていた物・知らない物・リンクは消さずに残し、最後に知らせる。
     囮のフォルダは、空のフォルダだけを消す操作で消す（中に知らない物があれば残る）。利用者のファイルには触らない。
     ほかのアプリが開いているなどで消せない囮があれば、ここで止まる（-KeepFailed をつけると、残したまま先へ進む）。
  3. サービスの登録を消し、ログオンでトレイを起こす登録（HKLM の Run の「CC Canary」）を消す。
     どちらも、入れ先の CC Canary を指している時だけ。ほかの物を指していれば触らない。
  4. 設定の置き場（既定 C:\ProgramData\CC Canary）は、既定では残す（パスワードの照合値・場所の一覧・検知の記録）。
     -RemoveData をつけると、CC Canary が作った既知の名前の物（password.json など。検知の記録の history フォルダは、常駐が付ける名前の形のファイル）だけを消す。
     囮が残っている間は、控えが要るので、-RemoveData をつけても置き場を消さない。
  入れたファイルは消しません（インストーラの仕事です。ふつうは「設定 → アプリ」から外すと、この台本も流れます）。
  ワイルドカードも再帰の削除も使いません。2 回流しても壊れません（もう無い物は飛ばす）。

使い方
  管理者の PowerShell で:  .\uninstall.ps1  [-RemoveData] [-KeepFailed] [-InstallDir <入れ先>] [-DataDir <設定の置き場>]
  戻り値: 0 = できた（残した物があれば、その旨を出す） / 1 = 管理者でない（何も変えていない） / 2 = 引数がおかしい（何も変えていない）
          3 = 途中で止めた（サービスが止まらない・失敗） / 4 = 消せない囮がある（登録と入れた物は残っている）
#>
[CmdletBinding()]
param(
  [string]$InstallDir = '',
  [string]$DataDir = '',
  [switch]$RemoveData,
  [switch]$KeepFailed
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2
Add-Type -AssemblyName System.ServiceProcess

$ServiceName = 'CcCanary'
$RunValueName = 'CC Canary'
$RunKey = 'HKLM:\Software\Microsoft\Windows\CurrentVersion\Run'

# ---- 1. 管理者か（違えば、ここで何も変えずに止まる） ----
$isAdmin = ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)
if (-not $isAdmin) {
  Write-Host '管理者として開いた PowerShell で流してください。何も変えていません。'
  exit 1
}

$pf = if ($env:ProgramW6432) { $env:ProgramW6432 } else { $env:ProgramFiles }
if ([string]::IsNullOrWhiteSpace($InstallDir)) { $InstallDir = Join-Path $pf 'CC Canary' }
if ([string]::IsNullOrWhiteSpace($DataDir)) { $DataDir = Join-Path $env:ProgramData 'CC Canary' }
$InstallDir = [IO.Path]::GetFullPath($InstallDir).TrimEnd('\')
$DataDir = [IO.Path]::GetFullPath($DataDir).TrimEnd('\')
foreach ($d in @($InstallDir, $DataDir)) {
  if ($d.Length -le [IO.Path]::GetPathRoot($d).Length) { Write-Host ('ドライブの根は指定できません: ' + $d); exit 2 }
}

function Get-Sha256Exclusive([string]$path) {
  # 排他で開いて、その間に中身を確かめる（開けなければ例外）
  $fs = New-Object IO.FileStream($path, [IO.FileMode]::Open, [IO.FileAccess]::Read, [IO.FileShare]::None)
  try {
    $h = [Security.Cryptography.SHA256]::Create()
    try { return @($fs.Length, ([BitConverter]::ToString($h.ComputeHash($fs))).Replace('-', '')) } finally { $h.Dispose() }
  } finally { $fs.Dispose() }
}

function Test-IsLink([string]$path) {
  return (([IO.File]::GetAttributes($path) -band [IO.FileAttributes]::ReparsePoint) -ne 0)
}

# ドライブの根（C:\ の形）か。根は、末尾の \ を付けたまま扱う（「C:」は OS にとって「C ドライブの今のフォルダ」の意味になる）
function Test-IsDriveRoot([string]$path) {
  return [string]::Equals($path, [IO.Path]::GetPathRoot($path), [StringComparison]::OrdinalIgnoreCase)
}

# 根で CC Canary の物なのは、囮のフォルダ 2 つ（1000c000 と 全角の z + 1000c000）と、そのすぐ中のファイルだけ
function Test-InDecoyFolder([string]$rel, [bool]$isDir) {
  $parts = $rel.Split('\')
  if ($parts.Count -ne $(if ($isDir) { 1 } else { 2 })) { return $false }   # フォルダは直下、ファイルはそのすぐ中。種類と深さが合わない行は使わない
  # -eq は見えない文字を読み飛ばすことがあるので、文字の番号どうしで比べる
  foreach ($name in @('1000c000', ([string][char]0xFF5A + '1000c000'))) { if ([string]::Equals($parts[0], $name, [StringComparison]::OrdinalIgnoreCase)) { return $true } }
  return $false
}

function Test-RelSafe([string]$rel) {
  if ([string]::IsNullOrEmpty($rel) -or [IO.Path]::IsPathRooted($rel) -or $rel.Contains(':') -or $rel.Contains('/')) { return $false }
  foreach ($seg in $rel.Split('\')) { if ($seg.Length -eq 0 -or $seg -eq '.' -or $seg -eq '..') { return $false } }
  return $true
}

# 検知の記録のフォルダ（history）を片付ける。消すのは、常駐が付ける名前の形のファイル（.json と書きかけの .json.tmp）と、
# 見張りの時間の記録（watched.json・watched.1.json・watched.json.tmp）だけ。
# フォルダがリンクなら中へ入らない。ほかの物があれば、フォルダは残して知らせる。
function Remove-History([string]$dir) {
  if (-not [IO.Directory]::Exists($dir)) { return }
  if (Test-IsLink $dir) { Write-Host '検知の記録のフォルダがリンクなので、中の物には触りません'; return }
  foreach ($f in @([IO.Directory]::GetFiles($dir))) {
    $n = [IO.Path]::GetFileName($f)
    if (($n -cmatch '\A[0-9]{8}T[0-9]{9}Z-[0-9a-f]{32}\.json(\.tmp)?\z' -or @('watched.json', 'watched.1.json', 'watched.json.tmp') -ccontains $n) -and -not (Test-IsLink $f)) { [IO.File]::Delete($f) }
  }
  try { [IO.Directory]::Delete($dir, $false) } catch { Write-Host '検知の記録のフォルダに知らない物があるので残しました' }
}

# 'none' / 'dir' / 'file'。見えない（権限など）時は例外にして、「無い」と取り違えない
function Get-ItemKind([string]$path) {
  try { $a = [IO.File]::GetAttributes($path) }
  catch [IO.FileNotFoundException], [IO.DirectoryNotFoundException] { return 'none' }
  if (($a -band [IO.FileAttributes]::Directory) -ne 0) { return 'dir' }
  return 'file'
}

# 控えのとおりに、一致した囮だけを消す。戻り値: 残した物の数。
# 残す理由は 2 つに分ける: 見て残すと決めた物（中身が違う・リンク・知らない物が入っている・場所が無い）と、
# 開けない・消せないためにまだ片付いていない物（$script:Failed に数える。もう一度流せば片付くことがある）。
$script:Failed = 0
$svcToAuto = $false
function Remove-LedgerDecoys([string]$ledgerPath) {
  $kept = 0
  $l = ConvertFrom-Json ([IO.File]::ReadAllText($ledgerPath))
  $root = [string]$l.Root
  if (-not ($root -match '^[A-Za-z]:\\')) { Write-Host ('  控えの場所が全部の書き方でないので飛ばします: ' + $ledgerPath); return 1 }
  $root = [IO.Path]::GetFullPath($root)
  $atRoot = Test-IsDriveRoot $root
  if (-not $atRoot) { $root = $root.TrimEnd('\') }
  if ((Get-ItemKind $root) -ne 'dir') { Write-Host ('  場所が見つかりません（囮は残っているかもしれません）: ' + $root); return 1 }
  if (Test-IsLink $root) { Write-Host ('  場所がリンクなので飛ばします: ' + $root); return 1 }
  $entries = @($l.Entries)
  [array]::Reverse($entries)   # 子が先、フォルダが後
  $removed = 0; $gone = 0
  foreach ($e in $entries) {
    $rel = [string]$e.Rel
    if (-not (Test-RelSafe $rel)) { Write-Host ('  控えの名前が使えません。残します: ' + $rel); $kept++; continue }
    $isDir = (([string]$e.Kind) -eq 'HeadDir' -or ([string]$e.Kind) -eq 'TailDir')
    if ($atRoot -and -not (Test-InDecoyFolder $rel $isDir)) { Write-Host ('  ドライブの直下の、囮のフォルダの外の名前です。残します: ' + $rel); $kept++; continue }
    $p = [IO.Path]::Combine($root, $rel)   # Join-Path は、無いドライブの名前で失敗する
    try {
      $parent = [IO.Path]::GetDirectoryName($p); $linked = $false
      while ($parent.Length -gt $root.Length) {   # 場所からここまでの、全部の親
        if ([IO.Directory]::Exists($parent) -and (Test-IsLink $parent)) { $linked = $true }
        $parent = [IO.Path]::GetDirectoryName($parent)
      }
      if ($linked) { Write-Host ('  フォルダがリンクです。残します: ' + $rel); $kept++; continue }
      if ($isDir) {
        $at = Get-ItemKind $p
        if ($at -eq 'file') { Write-Host ('  フォルダの場所にファイルがあります。残します: ' + $rel); $kept++; continue }
        if ($at -eq 'none') { $gone++; continue }
        if (Test-IsLink $p) { Write-Host ('  リンクです。残します: ' + $rel); $kept++; continue }
        [IO.Directory]::Delete($p, $false)   # 空のフォルダだけ消える
        $removed++
      } else {
        $at = Get-ItemKind $p
        if ($at -eq 'dir') { Write-Host ('  ファイルの場所にフォルダがあります。残します: ' + $rel); $kept++; continue }
        if ($at -eq 'none') { $gone++; continue }
        if (Test-IsLink $p) { Write-Host ('  リンクです。残します: ' + $rel); $kept++; continue }
        $got = Get-Sha256Exclusive $p
        if ([long]$got[0] -ne [long]$e.Size -or ([string]$got[1]) -ne ([string]$e.Sha256).ToUpperInvariant()) { Write-Host ('  控えと中身が違います。残します: ' + $rel); $kept++; continue }
        [IO.File]::Delete($p)
        $removed++
      }
    } catch {
      $kept++
      # 空でないフォルダは、知らない物が入っているか、上で中の囮を残したため。それ自体は失敗に数えない
      if ($isDir -and [IO.Directory]::Exists($p) -and @([IO.Directory]::GetFileSystemEntries($p)).Count -gt 0) { Write-Host ('  フォルダが空でないので残します: ' + $rel); continue }
      Write-Host ('  消せませんでした: ' + $rel + '（' + $_.Exception.Message + '）')
      $script:Failed++
    }
  }
  Write-Host ('  ' + $root + ': 消した ' + $removed + ' 個 / 前から無かった ' + $gone + ' 個 / 残した ' + $kept + ' 個')
  return $kept
}

try {
  # ---- 2. トレイを閉じ、常駐を止める ----
  $trayPath = Join-Path $InstallDir 'CcCanary.Tray.exe'
  foreach ($p in @(Get-Process -Name 'CcCanary.Tray' -ErrorAction SilentlyContinue)) {
    $pp = $null
    try { $pp = $p.Path } catch { }
    if ($null -ne $pp -and [string]::Equals($pp, $trayPath, [StringComparison]::OrdinalIgnoreCase)) {
      Write-Host ('トレイ（pid ' + $p.Id + '）を閉じます')
      $p.Kill()
      [void]$p.WaitForExit(10000)
    }
  }
  $svcExe = Join-Path $InstallDir 'CcCanary.Service.exe'
  $svcIsOurs = $false
  # 登録があるかは一覧から見る（聞けなければ例外で止まる。「無い」と取り違えない）
  if (@([ServiceProcess.ServiceController]::GetServices() | Where-Object { $_.ServiceName -eq $ServiceName }).Count -gt 0) {
    $svcRow = Get-CimInstance -ClassName Win32_Service -Filter "Name='CcCanary'"
    if ($null -eq $svcRow) { throw 'サービスの登録を読めませんでした' }
    $img = ([string]$svcRow.PathName).Trim('"')
    $svcIsOurs = [string]::Equals($img, $svcExe, [StringComparison]::OrdinalIgnoreCase)
    if (-not $svcIsOurs) { Write-Host ('サービス CcCanary は、入れ先の物ではない（' + $img + '）ので、触りません') }
  }
  if ($svcIsOurs) {
    # 自動の起動がもう切れていれば、更新が途中で切れた印。後で自動へ戻さない（新旧の混ざった物が起きないように）
    $svcToAuto = ([string](Get-Service -Name $ServiceName).StartType -eq 'Automatic')
    Set-Service -Name $ServiceName -StartupType Disabled   # 片付けている間に、落ちた時の自動の起こし直しで起きないように
    $svc = Get-Service -Name $ServiceName
    if ($svc.Status -ne 'Stopped') {
      Write-Host '常駐を止めます'
      Stop-Service -Name $ServiceName -Force
      $svc.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
    }
    # 止まったことを確かめる前に、何も消さない
    if ((Get-Service -Name $ServiceName).Status -ne 'Stopped') { throw '常駐が止まりませんでした。何も消していません' }
  }

  # ---- 3. 囮の片付け（控えと一致した物だけ） ----
  $keptDecoys = 0
  $ledgerDir = Join-Path $DataDir 'ledgers'
  if ((Get-ItemKind $DataDir) -ne 'none' -and (Test-IsLink $DataDir)) { throw ('設定の置き場がリンクです。中の物には触りません: ' + $DataDir) }
  if ((Get-ItemKind $ledgerDir) -eq 'dir' -and -not (Test-IsLink $ledgerDir)) {
    foreach ($lp in @([IO.Directory]::GetFiles($ledgerDir) | Sort-Object)) {
      # .left は、場所を外した時に残した囮の控え
      if ([IO.Path]::GetExtension($lp) -notin @('.json', '.left')) { continue }
      Write-Host ('控え: ' + $lp)
      if (Test-IsLink $lp) { Write-Host '  控えがリンクなので使いません'; $keptDecoys++; $script:Failed++; continue }
      $k = 0
      try { $k = Remove-LedgerDecoys $lp }
      catch { Write-Host ('  控えを読めません。囮は消していません: ' + $_.Exception.Message); $k = 1; $script:Failed++ }
      if ($k -eq 0) { [IO.File]::Delete($lp) } else { $keptDecoys += $k }
    }
  } else { Write-Host '囮の控えはありません（片付ける囮はありません）' }
  if ($keptDecoys -gt 0) { Write-Host ('残した囮: ' + $keptDecoys + ' 個（控えは残してあります。中身を確かめて、手で片付けてください）') }
  if ($script:Failed -gt 0 -and -not $KeepFailed) {
    # まだ片付いていない囮がある: 登録も入れた物も残して終わる。もう一度流せる
    Write-Host ('開けない・消せない囮が ' + $script:Failed + ' 個あります。常駐は止めたままです（登録は残っています）')
    if ($svcToAuto) { Set-Service -Name $ServiceName -StartupType Automatic -ErrorAction SilentlyContinue }
    exit 4
  }

  # ---- 4. サービスの登録と Run の値を消す ----
  if ($svcIsOurs) {
    & sc.exe delete $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) { throw ('サービスの登録を消せませんでした（sc.exe delete: ' + $LASTEXITCODE + '）') }
    # ほかの窓（サービスの管理画面など）が掴んでいると、登録は「消す予約」のまま残る。無くなるまで見る
    $gone = $false
    for ($i = 0; $i -lt 20 -and -not $gone; $i++) {
      $gone = @([ServiceProcess.ServiceController]::GetServices() | Where-Object { $_.ServiceName -eq $ServiceName }).Count -eq 0
      if (-not $gone) { Start-Sleep -Milliseconds 500 }
    }
    if (-not $gone) { throw 'サービスの登録がまだ残っています。サービスの管理画面などを閉じて（だめなら PC を再起動して）、もう一度流してください' }
    Write-Host 'サービスの登録を消しました'
  }
  $runItem = Get-ItemProperty -LiteralPath $RunKey -Name $RunValueName -ErrorAction SilentlyContinue
  if ($null -ne $runItem) {
    $cur = ([string]$runItem.$RunValueName).Trim('"')
    if ([string]::Equals($cur, $trayPath, [StringComparison]::OrdinalIgnoreCase)) {
      Remove-ItemProperty -LiteralPath $RunKey -Name $RunValueName
      Write-Host 'ログオンでトレイを起こす登録を消しました'
    } else { Write-Host ('Run の「' + $RunValueName + '」は入れ先の物ではないので、触りません') }
  }

  # ---- 5. 設定の置き場 ----
  if ($RemoveData) {
    if ($keptDecoys -gt 0) {
      Write-Host '囮が残っているので、設定の置き場（控え）は消しません'
    } elseif ([IO.Directory]::Exists($DataDir) -and -not (Test-IsLink $DataDir)) {
      foreach ($n in @('password.json', 'password.json.new', 'places.json', 'places.json.new', 'places.json.corrupt', 'rings.jsonl', 'rings.1.jsonl',
        'attribution.json', 'attribution.json.new', 'attribution.json.corrupt', 'stopped.json', 'stopped.json.tmp', 'stopped.json.corrupt')) {
        $p = Join-Path $DataDir $n
        if ([IO.File]::Exists($p) -and -not (Test-IsLink $p)) { [IO.File]::Delete($p); Write-Host ('消しました: ' + $p) }
      }
      if ([IO.Directory]::Exists($ledgerDir) -and -not (Test-IsLink $ledgerDir)) {
        foreach ($lp in @([IO.Directory]::GetFiles($ledgerDir))) {
          $ext = [IO.Path]::GetExtension($lp)
          if (($ext -ieq '.json' -or $ext -ieq '.new' -or $ext -ieq '.left') -and -not (Test-IsLink $lp)) { [IO.File]::Delete($lp) }
        }
        try { [IO.Directory]::Delete($ledgerDir, $false) } catch { Write-Host '控えのフォルダに知らない物があるので残しました' }
      }
      Remove-History (Join-Path $DataDir 'history')
      try { [IO.Directory]::Delete($DataDir, $false); Write-Host ('設定の置き場を消しました: ' + $DataDir) } catch { Write-Host '設定の置き場に知らない物があるので残しました' }
    }
  } else {
    Write-Host ('設定の置き場は残しました: ' + $DataDir + '（消すなら -RemoveData）')
  }
  Write-Host ''
  Write-Host '外す台本を終えました。'
  exit 0
} catch {
  Write-Host ('止めました: ' + $_.Exception.Message)
  if ($svcToAuto) { Set-Service -Name $ServiceName -StartupType Automatic -ErrorAction SilentlyContinue }   # 登録が残っていれば、次の再起動でまた見張る
  Write-Host 'ここまでに消した物は戻りません。もう一度流しても構いません（もう無い物は飛ばします）。'
  exit 3
}

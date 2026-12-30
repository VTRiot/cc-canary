<#
CC Canary のインストーラが呼ぶ台本（installer-steps.ps1）

何をするか（手で流す台本ではありません。CcCanary.iss が、管理者の権限で呼びます）
  -Step check     止めている相手と、開いている確認の窓・案内の窓が無いかを見るだけ。何も変えない。
  -Step stop      check の後、前の版の常駐を止めて、入れ先のトレイを閉じる。
  -Step register  設定の置き場を SYSTEM と管理者だけの形にして、常駐のサービスを登録・起動し、実行中を確かめる。
  -Step restart   入れる途中で止まった時に、止めた常駐を起こし直す。
  -Step uninstall check の後、隣の uninstall.ps1（囮の片付けとサービスの登録の削除）を流す。
  この台本は、ファイルもフォルダも消しません。

戻り値: 0 = できた / 3 = 失敗 / 4 = 消せない囮がある（登録と入れた物は残っている） / 5 = 止めている相手がいる / 6 = 確認の窓か案内の窓が開いている
        7 = 止めている相手がいるか確かめられない / 8 = 外せたが、残した囮がある
        9 = 止めた。ただし前の更新が途中で切れていたので、元へは戻さない（起こし直さない）
        5・6・7 の時は、何も変えていない。

-Rehearsal は、試験の版のインストーラだけが使う。これがある時は、サービス・プロセス・権限に一切触らず、
常駐の状態は渡された値（Running / Stopped / None / Unknown）だと見なす。
#>
[CmdletBinding()]
param(
  [Parameter(Mandatory = $true)][ValidateSet('check', 'stop', 'register', 'restart', 'uninstall')][string]$Step,
  [Parameter(Mandatory = $true)][string]$InstallDir,
  [Parameter(Mandatory = $true)][string]$DataDir,
  [switch]$RemoveData,
  [string]$FileList = '',          # register: 入れた物の一覧（files.txt）
  [switch]$KeepFailed,             # uninstall: 消せない囮を残したまま外す（画面で「はい」が選ばれた時）
  [switch]$IgnoreUnknown,          # 止めている相手がいるか確かめられなくても進む（画面で「はい」が選ばれた時）
  [ValidateSet('', 'Running', 'Stopped', 'None', 'Unknown')][string]$Rehearsal = '',
  [string]$ConfirmExe = '',        # rehearsal only
  [string]$UninstallScript = '',   # rehearsal only
  [switch]$FailRegister            # rehearsal only
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2
Add-Type -AssemblyName System.ServiceProcess
[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)

$ServiceName = 'CcCanary'
$InstallDir = $InstallDir.TrimEnd('\')
$DataDir = $DataDir.TrimEnd('\')
if ($Rehearsal -eq '' -or $ConfirmExe -eq '') { $ConfirmExe = Join-Path $InstallDir 'CcCanary.Confirm.exe' }
if ($Rehearsal -eq '' -or $UninstallScript -eq '') { $UninstallScript = Join-Path $InstallDir 'uninstall.ps1' }
$serviceExe = Join-Path $InstallDir 'CcCanary.Service.exe'
$trayExe = Join-Path $InstallDir 'CcCanary.Tray.exe'

# None = 登録なし / Stopped = 止まっている / Running = それ以外（動いている・切り替わりの途中）。
# 一覧から見る: 聞けない時は例外になり、「無い」「止まっている」と取り違えない。
function Get-ResidentState {
  if ($Rehearsal -eq 'Unknown') { throw '（試験の版）常駐の状態を聞けない身代わりです' }
  if ($Rehearsal -ne '') { return $Rehearsal }
  $s = @([ServiceProcess.ServiceController]::GetServices() | Where-Object { $_.ServiceName -eq $ServiceName })
  if ($s.Count -eq 0) { return 'None' }
  if ($s[0].Status -eq [ServiceProcess.ServiceControllerStatus]::Stopped) { return 'Stopped' }
  return 'Running'
}

# 自動で起きるかを替える（更新の間は切る: 途中で切れた時に、新旧の混ざった物が再起動で起きないように）
function Test-ResidentDisabled {
  if ((Get-ResidentState) -eq 'None') { return $false }
  return ([string](Get-Service -Name $ServiceName).StartType -eq 'Disabled')
}

function Set-ResidentStart([string]$mode) {
  if ((Get-ResidentState) -ne 'None') { Set-Service -Name $ServiceName -StartupType $mode }
}

function Test-ConfirmOpen {
  $open = @(Get-Process -Name 'CcCanary.Confirm', 'CcCanary.Window' -ErrorAction SilentlyContinue)
  if ($open.Count -eq 0) { return $false }
  Write-Host ('確認の窓か、はじめの案内の窓が開いています（' + (($open | ForEach-Object { $_.ProcessName + '.exe' } | Sort-Object -Unique) -join '、') + '）')
  return $true
}

# 0 = 進んでよい。常駐を止めると、止めている相手を動かす手段が無くなることがあるので、止める前に必ず聞く。
function Get-Blocker {
  if (Test-ConfirmOpen) { return 6 }
  $answer = 7
  try {
    $state = Get-ResidentState
    if ($state -ne 'Running') { Write-Host ('常駐は動いていません（' + $state + '）'); return 0 }
    if ([IO.File]::Exists($ConfirmExe)) {
      # この窓（コンソール）を共有して呼ぶので、確認の exe は Enter を待たずに終わる
      $global:LASTEXITCODE = 7
      & $ConfirmExe '状態' | ForEach-Object { Write-Host ([string]$_) }
      $answer = $global:LASTEXITCODE
    } else { Write-Host ('確認の exe がありません: ' + $ConfirmExe) }
  } catch { Write-Host ('確かめられませんでした: ' + $_.Exception.Message); $answer = 7 }
  Write-Host ('確かめの答え: ' + $answer)
  if ($answer -eq 5) { return 5 }
  if (Test-ConfirmOpen) { return 6 }   # 聞いている間に開いた窓
  if ($answer -eq 0) { return 0 }
  if ($IgnoreUnknown) { Write-Host '確かめられないまま進めます（画面で「はい」が選ばれた）'; return 0 }
  return 7
}

function Stop-Resident {
  if ($Rehearsal -ne '') { Write-Host '（試験の版）常駐とトレイは止めません'; return $true }
  # 自動の起動がもう切れている = 前の更新が写しの途中で切れた印。その時は、元へ戻す（起こし直す）対象にしない
  $restorable = -not (Test-ResidentDisabled)
  $script:Restorable = $restorable
  Set-ResidentStart 'Disabled'
  if ((Get-ResidentState) -eq 'Running') {
    Write-Host '動いている常駐を止めます'
    Stop-Service -Name $ServiceName -Force
    (Get-Service -Name $ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
  }
  foreach ($p in @(Get-Process -Name 'CcCanary.Tray' -ErrorAction SilentlyContinue)) {
    $pp = $null
    try { $pp = $p.Path } catch { }
    if ($null -ne $pp -and [string]::Equals($pp, $trayExe, [StringComparison]::OrdinalIgnoreCase)) {
      Write-Host ('動いているトレイ（pid ' + $p.Id + '）を閉じます')
      $p.Kill()
      [void]$p.WaitForExit(10000)
    }
  }
  return $restorable
}

# ファイルを変える前に止まった時: 前の版を、自動で起きる・動いている形に戻す
function Restore-Resident {
  if ((Get-ResidentState) -eq 'None') { return }
  Set-ResidentStart 'Automatic'
  $s = Get-Service -Name $ServiceName
  if ($s.Status -eq 'StopPending') { $s.WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60)) }
  if ($s.Status -eq 'Stopped') { Start-Service -Name $ServiceName }
  (Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
  Write-Host '止めた常駐を起こし直しました'
}

# 入れた物の全部を、作った時の一覧（files.txt: SHA-256 と相対パス）と照らす。写しを飛ばした・壊れた・新旧が混ざった物で常駐を起こさない
function Test-InstalledFiles {
  $n = 0
  foreach ($line in [IO.File]::ReadAllLines($FileList)) {
    if ($line.Length -lt 66) { continue }
    $p = Join-Path $InstallDir $line.Substring(65)
    if (-not [IO.File]::Exists($p)) { throw ('入れた物が足りません: ' + $p) }
    if ((Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash -ne $line.Substring(0, 64)) { throw ('入れた物の中身が違います: ' + $p) }
    $n++
  }
  if ($n -lt 3) { throw '入れた物の一覧が空です' }
  Write-Host ('入れた物を確かめました: ' + $n + ' 個')
}

# 権限を置き場の形に直す対象: 置き場の直下と、ledgers・history の中。リンクのフォルダの中は見ない
function Get-SettingsItems([string]$dataDir) {
  [IO.Directory]::GetFileSystemEntries($dataDir)
  foreach ($name in @('ledgers', 'history')) {
    $sub = Join-Path $dataDir $name
    if ([IO.Directory]::Exists($sub) -and ([IO.File]::GetAttributes($sub) -band [IO.FileAttributes]::ReparsePoint) -eq 0) { [IO.Directory]::GetFileSystemEntries($sub) }
  }
}

function Register-Resident {
  Test-InstalledFiles
  $bin = '"' + $serviceExe + '"'
  if ($Rehearsal -ne '') {
    Write-Host ('（試験の版）サービスは登録しません。登録する時の binPath: ' + $bin)
    if ($FailRegister) { throw '（試験の版）登録の失敗の身代わりです' }
    return
  }
  foreach ($f in @($serviceExe, $trayExe, $ConfirmExe, (Join-Path $InstallDir 'CcCanary.Window.exe'))) {
    if (-not [IO.File]::Exists($f)) { throw ('入れた物がありません: ' + $f) }
  }

  # 設定の置き場は、常駐が起きる前に、SYSTEM と管理者だけにする（継承を切る）
  if ([IO.Directory]::Exists($DataDir) -and (([IO.File]::GetAttributes($DataDir) -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
    throw ('設定の置き場がリンクです: ' + $DataDir)
  }
  [void][IO.Directory]::CreateDirectory($DataDir)
  $acl = New-Object Security.AccessControl.DirectorySecurity
  $acl.SetAccessRuleProtection($true, $false)
  foreach ($sid in @('S-1-5-18', 'S-1-5-32-544')) {
    $id = New-Object Security.Principal.SecurityIdentifier($sid)
    $acl.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule($id, 'FullControl', 'ContainerInherit,ObjectInherit', 'None', 'Allow')))
  }
  (New-Object IO.DirectoryInfo($DataDir)).SetAccessControl($acl)
  # 前からある中身（入れ直し・控えから戻した物）に残る個別の許可を外し、置き場の権限だけにする。1 段ずつ、リンクの先へは行かない
  foreach ($item in @(Get-SettingsItems $DataDir)) {
    if ($null -eq $item -or ([IO.File]::GetAttributes($item) -band [IO.FileAttributes]::ReparsePoint) -ne 0) { continue }
    if ([IO.Directory]::Exists($item)) { $plain = New-Object Security.AccessControl.DirectorySecurity; $at = New-Object IO.DirectoryInfo($item) }
    else { $plain = New-Object Security.AccessControl.FileSecurity; $at = New-Object IO.FileInfo($item) }
    $plain.SetAccessRuleProtection($false, $false)
    $at.SetAccessControl($plain)   # Set-Acl は監査の設定まで書こうとして特権を求めるので使わない
  }
  Write-Host ('設定の置き場を整えました: ' + $DataDir)

  if ((Get-ResidentState) -eq 'None') {
    New-Service -Name $ServiceName -BinaryPathName $bin -DisplayName 'CC Canary' -StartupType Automatic | Out-Null
    Write-Host 'サービスを登録しました'
  }
  # 前からあった登録も同じ形に直す（sc.exe config は、PowerShell 5.1 からだとパスの引用符が崩れるので使わない）
  $row = Get-CimInstance -ClassName Win32_Service -Filter ("Name='" + $ServiceName + "'")
  if ($null -eq $row) { throw 'サービスの登録を読めませんでした' }
  $changed = Invoke-CimMethod -InputObject $row -MethodName Change -Arguments @{ PathName = $bin; StartMode = 'Automatic'; StartName = 'LocalSystem' }
  if ($changed.ReturnValue -ne 0) { throw ('サービスの設定を直せませんでした（' + $changed.ReturnValue + '）') }
  $row = Get-CimInstance -ClassName Win32_Service -Filter ("Name='" + $ServiceName + "'")
  if (-not [string]::Equals([string]$row.PathName, $bin, [StringComparison]::OrdinalIgnoreCase) -or $row.StartMode -ne 'Auto') { throw 'サービスの登録が、入れた物を指していません' }
  & sc.exe description $ServiceName 'CC Canary: 大事なフォルダの囮を見張り、消している処理をフリーズします' | Out-Null
  & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/60000 | Out-Null
  if ($LASTEXITCODE -ne 0) { Write-Host '止まった時の自動の起こし直しを設定できませんでした（サービスは入っています）' }

  Start-Service -Name $ServiceName
  (Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
  Start-Sleep -Seconds 3   # 起きてすぐ落ちる形を見逃さない
  if ((Get-Service -Name $ServiceName).Status -ne 'Running') { throw '常駐は起きた後に止まりました' }
  Write-Host '常駐は実行中です'
}

try {
  if ($Step -eq 'check') { exit (Get-Blocker) }
  if ($Step -eq 'stop') {
    $b = Get-Blocker
    if ($b -ne 0) { exit $b }
    $script:Restorable = $false
    try { $canRestore = Stop-Resident }
    catch {
      # 止めかけで失敗: 前の版を動く形に戻してから終わる（ファイルはまだ変えていない）
      $why = $_
      try { if ($script:Restorable) { Restore-Resident } } catch { Write-Host ('常駐を起こし直せませんでした: ' + $_.Exception.Message) }
      throw $why
    }
    if (-not $canRestore) { exit 9 }
    exit 0
  }
  if ($Step -eq 'register') { Register-Resident; exit 0 }
  if ($Step -eq 'restart') {
    if ($Rehearsal -eq '') { Restore-Resident } else { Write-Host '（試験の版）常駐を起こし直します' }
    exit 0
  }
  # uninstall
  $b = Get-Blocker
  if ($b -ne 0) { exit $b }
  if (-not [IO.File]::Exists($UninstallScript)) { throw ('外す台本がありません: ' + $UninstallScript) }
  $a = @{ InstallDir = $InstallDir; DataDir = $DataDir }
  if ($RemoveData) { $a['RemoveData'] = $true }
  if ($KeepFailed) { $a['KeepFailed'] = $true }
  $global:LASTEXITCODE = 0
  & $UninstallScript @a
  if ($global:LASTEXITCODE -eq 4) { exit 4 }
  if ($global:LASTEXITCODE -ne 0) { Write-Host ('外す台本が失敗しました（戻り値 ' + $global:LASTEXITCODE + '）'); exit 3 }
  $ledgers = Join-Path $DataDir 'ledgers'
  if ([IO.Directory]::Exists($ledgers) -and @([IO.Directory]::GetFiles($ledgers) | Where-Object { $_.EndsWith('.json', [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0) { exit 8 }
  exit 0
} catch {
  Write-Host ('失敗しました: ' + $_.Exception.Message)
  exit 3
}

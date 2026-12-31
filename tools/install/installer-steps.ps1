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

-Lang ja|en は、出す文の言語だけを替える（無ければ ja）。戻り値・判定・「状態」の語は変えない。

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
  [switch]$FailRegister,           # rehearsal only
  [ValidateSet('ja', 'en')][string]$Lang = 'ja'
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2
Add-Type -AssemblyName System.ServiceProcess
[Console]::OutputEncoding = New-Object Text.UTF8Encoding($false)

# 人に見せる文: 1 つ目が日本語、2 つ目が英語。$Lang が無い時（関数だけを読む試験）は日本語
function T([string]$ja, [string]$en) {
  if ((Get-Variable -Name 'Lang' -ValueOnly -ErrorAction SilentlyContinue) -eq 'en') { return $en }
  return $ja
}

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
  if ($Rehearsal -eq 'Unknown') { throw (T '（試験の版）常駐の状態を聞けない身代わりです' '(rehearsal) stand-in: the service state cannot be read') }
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

# 更新が途中で切れると、この台本と古い uninstall.ps1 が混ざる。-Lang は、持っている台本にだけ渡す
function Test-TakesLang([string]$script) {
  return (Get-Command -Name $script).Parameters.ContainsKey('Lang')
}

function Test-ConfirmOpen {
  $open = @(Get-Process -Name 'CcCanary.Confirm', 'CcCanary.Window' -ErrorAction SilentlyContinue)
  if ($open.Count -eq 0) { return $false }
  $names = ($open | ForEach-Object { $_.ProcessName + '.exe' } | Sort-Object -Unique) -join (T '、' ', ')
  Write-Host ((T '確認の窓か、はじめの案内の窓が開いています（{0}）' 'A confirmation window or the tutorial is open ({0})') -f $names)
  return $true
}

# 0 = 進んでよい。常駐を止めると、止めている相手を動かす手段が無くなることがあるので、止める前に必ず聞く。
function Get-Blocker {
  if (Test-ConfirmOpen) { return 6 }
  $answer = 7
  try {
    $state = Get-ResidentState
    if ($state -ne 'Running') { Write-Host ((T '常駐は動いていません（{0}）' 'The service is not running ({0})') -f $state); return 0 }
    if ([IO.File]::Exists($ConfirmExe)) {
      # この窓（コンソール）を共有して呼ぶので、確認の exe は Enter を待たずに終わる
      # 更新では、入っている古い exe（1.5.x。--lang を知らず 3 を返す）を呼ぶことがある。3 の時だけ --lang なしで 1 回聞き直し、1 回目の出力は出さない
      $global:LASTEXITCODE = 7
      $said = @(& $ConfirmExe '状態' '--lang' $Lang)
      if ($global:LASTEXITCODE -eq 3) {
        $global:LASTEXITCODE = 7
        $said = @(& $ConfirmExe '状態')
      }
      $answer = $global:LASTEXITCODE
      $said | ForEach-Object { Write-Host ([string]$_) }
    } else { Write-Host ((T '確認の exe がありません: {0}' 'The confirmation program is missing: {0}') -f $ConfirmExe) }
  } catch { Write-Host ((T '確かめられませんでした: {0}' 'Could not check: {0}') -f $_.Exception.Message); $answer = 7 }
  Write-Host ((T '確かめの答え: {0}' 'Answer of the check: {0}') -f $answer)
  if ($answer -eq 5) { return 5 }
  if (Test-ConfirmOpen) { return 6 }   # 聞いている間に開いた窓
  if ($answer -eq 0) { return 0 }
  if ($IgnoreUnknown) { Write-Host (T '確かめられないまま進めます（画面で「はい」が選ばれた）' 'Continuing without the check ("Yes" was chosen on the screen)'); return 0 }
  return 7
}

function Stop-Resident {
  if ($Rehearsal -ne '') { Write-Host (T '（試験の版）常駐とトレイは止めません' '(rehearsal) the service and the tray are not stopped'); return $true }
  # 自動の起動がもう切れている = 前の更新が写しの途中で切れた印。その時は、元へ戻す（起こし直す）対象にしない
  $restorable = -not (Test-ResidentDisabled)
  $script:Restorable = $restorable
  Set-ResidentStart 'Disabled'
  if ((Get-ResidentState) -eq 'Running') {
    Write-Host (T '動いている常駐を止めます' 'Stopping the running service')
    Stop-Service -Name $ServiceName -Force
    (Get-Service -Name $ServiceName).WaitForStatus('Stopped', [TimeSpan]::FromSeconds(60))
  }
  foreach ($p in @(Get-Process -Name 'CcCanary.Tray' -ErrorAction SilentlyContinue)) {
    $pp = $null
    try { $pp = $p.Path } catch { }
    if ($null -ne $pp -and [string]::Equals($pp, $trayExe, [StringComparison]::OrdinalIgnoreCase)) {
      Write-Host ((T '動いているトレイ（pid {0}）を閉じます' 'Closing the running tray app (pid {0})') -f $p.Id)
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
  Write-Host (T '止めた常駐を起こし直しました' 'Started the stopped service again')
}

# 入れた物の全部を、作った時の一覧（files.txt: SHA-256 と相対パス）と照らす。写しを飛ばした・壊れた・新旧が混ざった物で常駐を起こさない
function Test-InstalledFiles {
  $n = 0
  foreach ($line in [IO.File]::ReadAllLines($FileList)) {
    if ($line.Length -lt 66) { continue }
    $p = Join-Path $InstallDir $line.Substring(65)
    if (-not [IO.File]::Exists($p)) { throw ((T '入れた物が足りません: {0}' 'An installed file is missing: {0}') -f $p) }
    if ((Get-FileHash -LiteralPath $p -Algorithm SHA256).Hash -ne $line.Substring(0, 64)) { throw ((T '入れた物の中身が違います: {0}' 'An installed file has different contents: {0}') -f $p) }
    $n++
  }
  if ($n -lt 3) { throw (T '入れた物の一覧が空です' 'The list of installed files is empty') }
  Write-Host ((T '入れた物を確かめました: {0} 個' 'Checked the installed files: {0}') -f $n)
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
    Write-Host ((T '（試験の版）サービスは登録しません。登録する時の binPath: {0}' '(rehearsal) the service is not registered. binPath it would use: {0}') -f $bin)
    if ($FailRegister) { throw (T '（試験の版）登録の失敗の身代わりです' '(rehearsal) stand-in for a failed registration') }
    return
  }
  foreach ($f in @($serviceExe, $trayExe, $ConfirmExe, (Join-Path $InstallDir 'CcCanary.Window.exe'))) {
    if (-not [IO.File]::Exists($f)) { throw ((T '入れた物がありません: {0}' 'An installed file is not there: {0}') -f $f) }
  }

  # 設定の置き場は、常駐が起きる前に、SYSTEM と管理者だけにする（継承を切る）
  if ([IO.Directory]::Exists($DataDir) -and (([IO.File]::GetAttributes($DataDir) -band [IO.FileAttributes]::ReparsePoint) -ne 0)) {
    throw ((T '設定の置き場がリンクです: {0}' 'The settings folder is a link: {0}') -f $DataDir)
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
  Write-Host ((T '設定の置き場を整えました: {0}' 'Prepared the settings folder: {0}') -f $DataDir)

  if ((Get-ResidentState) -eq 'None') {
    New-Service -Name $ServiceName -BinaryPathName $bin -DisplayName 'CC Canary' -StartupType Automatic | Out-Null
    Write-Host (T 'サービスを登録しました' 'Registered the service')
  }
  # 前からあった登録も同じ形に直す（sc.exe config は、PowerShell 5.1 からだとパスの引用符が崩れるので使わない）
  $row = Get-CimInstance -ClassName Win32_Service -Filter ("Name='" + $ServiceName + "'")
  if ($null -eq $row) { throw (T 'サービスの登録を読めませんでした' 'Could not read the service registration') }
  $changed = Invoke-CimMethod -InputObject $row -MethodName Change -Arguments @{ PathName = $bin; StartMode = 'Automatic'; StartName = 'LocalSystem' }
  if ($changed.ReturnValue -ne 0) { throw ((T 'サービスの設定を直せませんでした（{0}）' 'Could not correct the service settings ({0})') -f $changed.ReturnValue) }
  $row = Get-CimInstance -ClassName Win32_Service -Filter ("Name='" + $ServiceName + "'")
  if (-not [string]::Equals([string]$row.PathName, $bin, [StringComparison]::OrdinalIgnoreCase) -or $row.StartMode -ne 'Auto') { throw (T 'サービスの登録が、入れた物を指していません' 'The service registration does not point to the installed files') }
  & sc.exe description $ServiceName (T 'CC Canary: 大事なフォルダの囮を見張り、消している処理をフリーズします' 'CC Canary: watches the decoys in your important folders and freezes the process that is deleting') | Out-Null
  & sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/5000/restart/60000 | Out-Null
  if ($LASTEXITCODE -ne 0) { Write-Host (T '止まった時の自動の起こし直しを設定できませんでした（サービスは入っています）' 'Could not set up automatic restart after a stop (the service is installed)') }

  Start-Service -Name $ServiceName
  (Get-Service -Name $ServiceName).WaitForStatus('Running', [TimeSpan]::FromSeconds(30))
  Start-Sleep -Seconds 3   # 起きてすぐ落ちる形を見逃さない
  if ((Get-Service -Name $ServiceName).Status -ne 'Running') { throw (T '常駐は起きた後に止まりました' 'The service started and then stopped') }
  Write-Host (T '常駐は実行中です' 'The service is running')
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
      try { if ($script:Restorable) { Restore-Resident } } catch { Write-Host ((T '常駐を起こし直せませんでした: {0}' 'Could not start the service again: {0}') -f $_.Exception.Message) }
      throw $why
    }
    if (-not $canRestore) { exit 9 }
    exit 0
  }
  if ($Step -eq 'register') { Register-Resident; exit 0 }
  if ($Step -eq 'restart') {
    if ($Rehearsal -eq '') { Restore-Resident } else { Write-Host (T '（試験の版）常駐を起こし直します' '(rehearsal) starting the service again') }
    exit 0
  }
  # uninstall
  $b = Get-Blocker
  if ($b -ne 0) { exit $b }
  if (-not [IO.File]::Exists($UninstallScript)) { throw ((T '外す台本がありません: {0}' 'The uninstall script is missing: {0}') -f $UninstallScript) }
  $a = @{ InstallDir = $InstallDir; DataDir = $DataDir }
  if ($RemoveData) { $a['RemoveData'] = $true }
  if ($KeepFailed) { $a['KeepFailed'] = $true }
  if (Test-TakesLang $UninstallScript) { $a['Lang'] = $Lang }
  $global:LASTEXITCODE = 0
  & $UninstallScript @a
  if ($global:LASTEXITCODE -eq 4) { exit 4 }
  if ($global:LASTEXITCODE -ne 0) { Write-Host ((T '外す台本が失敗しました（戻り値 {0}）' 'The uninstall script failed (exit code {0})') -f $global:LASTEXITCODE); exit 3 }
  $ledgers = Join-Path $DataDir 'ledgers'
  if ([IO.Directory]::Exists($ledgers) -and @([IO.Directory]::GetFiles($ledgers) | Where-Object { $_.EndsWith('.json', [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0) { exit 8 }
  exit 0
} catch {
  Write-Host ((T '失敗しました: {0}' 'Failed: {0}') -f $_.Exception.Message)
  exit 3
}

<#
CC Canary のインストーラを作る台本（build-installer.ps1）。管理者は要りません。

何をするか
  1. publish.ps1 で入れる物を作る（出力先は毎回新しいフォルダ artifacts\installer\staging\日時）。
  2. Inno Setup 6 の ISCC.exe で固めて、artifacts\installer\CC-Canary-Setup-<版>.exe を作る。
  版は Directory.Build.props の Version（exe も同じ所から取る）。
  作るだけで、インストーラは起動しない。パソコンの設定は何も変えない。
使い方
  powershell -NoProfile -ExecutionPolicy Bypass -File "<このファイルのフルパス>"
  引数: -SourceDir <publish.ps1 の出力>（作ってある物を使う時）
  戻り値: 0 = できた / 2 = 足りない物がある / 3 = 作るのに失敗
#>
param([string]$SourceDir = '')
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version 2

$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$iscc = ''
foreach ($root in @([Environment]::GetEnvironmentVariable('ProgramFiles(x86)'), $env:ProgramFiles)) {
  if (-not [string]::IsNullOrWhiteSpace($root)) {
    $c = Join-Path $root 'Inno Setup 6\ISCC.exe'
    if ([IO.File]::Exists($c)) { $iscc = $c; break }
  }
}
if ($iscc -eq '') { Write-Host '足りない物: Inno Setup 6（ISCC.exe）。C:\Program Files (x86)\Inno Setup 6 に入れてから流してください。'; exit 2 }
$props = New-Object Xml.XmlDocument
$props.Load((Join-Path $repo 'Directory.Build.props'))
$node = $props.SelectSingleNode('/Project/PropertyGroup/Version')
if ($null -eq $node -or $node.InnerText -notmatch '^\d+\.\d+\.\d+$') { Write-Host '足りない物: Directory.Build.props の Version（1.0.0 の形）'; exit 2 }
$version = $node.InnerText

$out = Join-Path $repo 'artifacts\installer'
if ($SourceDir -eq '') {
  $SourceDir = Join-Path $out ('staging\' + (Get-Date).ToString('yyyyMMdd-HHmmss') + '-' + [guid]::NewGuid().ToString('N').Substring(0, 6))
  $global:LASTEXITCODE = 0
  & (Join-Path $PSScriptRoot 'publish.ps1') -OutDir $SourceDir
  if ($global:LASTEXITCODE -ne 0) { Write-Host '入れる物を作れませんでした。上の理由（作るには .NET 10 の SDK が要ります）を直してください。'; exit 3 }
}
$SourceDir = [IO.Path]::GetFullPath($SourceDir).TrimEnd('\')
foreach ($n in @('CcCanary.Service.exe', 'CcCanary.Tray.exe', 'CcCanary.Confirm.exe', 'CcCanary.Window.exe')) {
  if (-not [IO.File]::Exists((Join-Path $SourceDir $n))) { Write-Host ('足りない物: ' + $n + '（' + $SourceDir + '）'); exit 2 }
}

foreach ($n in @('CC-Canary-LICENSE.txt', 'THIRD_PARTY_NOTICES.md', 'dotnet-runtime-LICENSE.txt', 'dotnet-runtime-THIRD-PARTY-NOTICES.txt', 'wpf-winforms-LICENSE.txt', 'wpf-THIRD-PARTY-NOTICES.txt', 'winforms-THIRD-PARTY-NOTICES.txt', 'dotnet-library-LICENSE.txt', 'dotnet-sdk-ThirdPartyNotices.txt', 'InnoSetup-license.txt')) {
  if (-not [IO.File]::Exists((Join-Path $SourceDir ('licenses\' + $n)))) { Write-Host ('足りない物: licenses\' + $n + '（' + $SourceDir + '）'); exit 2 }
}

# 配らない物が混ざっていないか、版が合っているか（-SourceDir で古い出力を渡した時のため）
$bad = @(Get-ChildItem -LiteralPath $SourceDir -Recurse -File -Force | Where-Object { $_.Extension -eq '.pdb' -or @('msdia140.dll', 'KernelTraceControl.dll') -contains $_.Name })
if ($bad.Count -gt 0) { Write-Host ('配らない物が入っています: ' + $bad[0].FullName + '（全部で ' + $bad.Count + ' 個）'); exit 2 }
foreach ($n in @('CcCanary.Service.dll', 'CcCanary.Tray.dll', 'CcCanary.Confirm.dll', 'CcCanary.Window.dll', 'CcCanary.Core.dll', 'CcCanary.Ui.dll')) {
  $has = [Diagnostics.FileVersionInfo]::GetVersionInfo((Join-Path $SourceDir $n)).FileVersion
  if ($has -ne ($version + '.0')) { Write-Host ('版が違います: ' + $n + ' は ' + $has + '（作る版は ' + $version + '）'); exit 2 }
}

# 入れる物の合計の大きさ（インストーラが「インストール」を押す前の画面に出す）
$bytes = [long]0
foreach ($f in @(Get-ChildItem -LiteralPath $SourceDir -Recurse -File -Force)) { $bytes += $f.Length }

# 入れる物の全部の一覧（SHA-256 と相対パス）。インストーラが、入れた後にこれと照らす
$lines = New-Object 'System.Collections.Generic.List[string]'
foreach ($f in @(Get-ChildItem -LiteralPath $SourceDir -Recurse -File -Force)) { $lines.Add((Get-FileHash -LiteralPath $f.FullName -Algorithm SHA256).Hash + ' ' + $f.FullName.Substring($SourceDir.Length + 1)) }
foreach ($n in @('installer-steps.ps1', 'uninstall.ps1')) { $lines.Add((Get-FileHash -LiteralPath (Join-Path $PSScriptRoot $n) -Algorithm SHA256).Hash + ' ' + $n) }
[void][IO.Directory]::CreateDirectory($SourceDir + '-list')
[IO.File]::WriteAllLines(($SourceDir + '-list\files.txt'), $lines, (New-Object Text.UTF8Encoding($false)))

# インストーラの「使用許諾契約書の同意」に出す文: 前置き・CC Canary の条件・Microsoft の部品の条件。言語ごとに替わるのは前置きだけ（条件の本文は英語の原文のまま）
$bar = "`r`n`r`n" + ('=' * 60) + "`r`n"
$preface = "CC Canary を使うには、次の 2 つの条件への同意が要ります。`r`n`r`n1. CC Canary の条件（PolyForm Noncommercial 1.0.0）。個人の利用など、商用でない利用は自由です。`r`n2. 一緒に入る Microsoft の部品の条件（Microsoft .NET Library。D3DCompiler_47_cor3.dll は Windows SDK の条件: https://learn.microsoft.com/legal/windows-sdk/license ）。`r`n`r`nほかの部品の条件は、入れた後の licenses フォルダにあります。"
$prefaceEn = "To use CC Canary, you need to agree to the following two sets of terms.`r`n`r`n1. The terms of CC Canary (PolyForm Noncommercial 1.0.0). Noncommercial use, such as personal use, is free.`r`n2. The terms of the Microsoft components that come with it (Microsoft .NET Library. For D3DCompiler_47_cor3.dll, the Windows SDK terms: https://learn.microsoft.com/legal/windows-sdk/license ).`r`n`r`nThe terms of the other components are in the licenses folder after installation."
$body = $bar + "1. CC Canary`r`n`r`n" + [IO.File]::ReadAllText((Join-Path $SourceDir 'licenses\CC-Canary-LICENSE.txt')) +
  $bar + "2. Microsoft .NET Library`r`n`r`n" + [IO.File]::ReadAllText((Join-Path $SourceDir 'licenses\dotnet-library-LICENSE.txt'))
foreach ($t in @(@('terms.txt', $preface), @('terms-en.txt', $prefaceEn))) {
  [IO.File]::WriteAllText(($SourceDir + '-list\' + $t[0]), (($t[1] + $body) -replace "`r?`n", "`r`n"), (New-Object Text.UTF8Encoding($true)))
}

& $iscc /Qp ('/DAppVersion=' + $version) ('/DSourceDir=' + $SourceDir) ('/DInstalledBytes=' + $bytes) ('/DOutputDir=' + $out) (Join-Path $PSScriptRoot 'CcCanary.iss')
if ($LASTEXITCODE -ne 0) { Write-Host ('ISCC が失敗しました（戻り値 ' + $LASTEXITCODE + '）'); exit 3 }
$exe = Join-Path $out ('CC-Canary-Setup-' + $version + '.exe')
if (-not [IO.File]::Exists($exe)) { Write-Host ('出力がありません: ' + $exe); exit 3 }
Write-Host ('できました: ' + $exe + '（' + (New-Object IO.FileInfo($exe)).Length + ' バイト）')
exit 0

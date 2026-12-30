<#
CC Canary の入れる物を作る台本（publish.ps1）。管理者は要りません。

何をするか
  常駐・トレイ・確認・案内の窓の 4 つを Release で publish し、1 つのフォルダ（-OutDir）に集める。
  .NET の実行環境も一緒に入れる（self-contained）ので、SYSTEM で動く常駐が、利用者の dotnet に頼らない。
  出力先のフォルダだけを書く（既定: リポの artifacts\publish）。出力先が空でない時は、何も書かずに止まる。
使い方
  .\publish.ps1 [-OutDir <空の（または無い）フォルダ>]
  インストーラを作る build-installer.ps1 が、この台本を呼ぶ。
#>
param([string]$OutDir = '')
$ErrorActionPreference = 'Stop'
# .NET の場所: 利用者のフォルダの .dotnet10、次に DOTNET_ROOT、次に PATH の順
$dotnet = ''
foreach ($root in @((Join-Path $env:USERPROFILE '.dotnet10'), $env:DOTNET_ROOT)) {
  if (-not [string]::IsNullOrWhiteSpace($root) -and [IO.File]::Exists((Join-Path $root 'dotnet.exe'))) { $dotnet = Join-Path $root 'dotnet.exe'; $env:DOTNET_ROOT = $root; break }
}
if ($dotnet -eq '') {
  $cmd = @(Get-Command -Name 'dotnet.exe' -CommandType Application -ErrorAction SilentlyContinue)
  if ($cmd.Count -eq 0) { Write-Host '.NET 10 の SDK が見つかりません。何も書かずに止まります。'; exit 3 }
  $dotnet = $cmd[0].Source
}
$repo = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
if ([string]::IsNullOrWhiteSpace($OutDir)) { $OutDir = Join-Path $repo 'artifacts\publish' }
$OutDir = [IO.Path]::GetFullPath($OutDir)
if ([IO.Directory]::Exists($OutDir) -and @([IO.Directory]::GetFileSystemEntries($OutDir)).Count -gt 0) { Write-Host ('出力先が空ではありません。何も書かずに止まります: ' + $OutDir); exit 2 }
foreach ($p in @('CcCanary.Service', 'CcCanary.Tray', 'CcCanary.Confirm', 'CcCanary.Window')) {
  & $dotnet publish (Join-Path $repo ('src\' + $p + '\' + $p + '.csproj')) -c Release -r win-x64 --self-contained true -o $OutDir --nologo -v q
  if ($LASTEXITCODE -ne 0) { Write-Host ($p + ' の publish に失敗しました'); exit 3 }
}
# 4 つを 1 つのフォルダに集めるので、同じ名前の部品は後から重なる。画面の部品（WindowsBase.dll）が中身の無い小さい版に
# 置き換わるとトレイが起きないので、大きさで確かめる（本物は約 2 MB、中身の無い版は約 16 KB）
$wb = Join-Path $OutDir 'WindowsBase.dll'
if (-not [IO.File]::Exists($wb) -or (New-Object IO.FileInfo($wb)).Length -lt 500000) { Write-Host ('画面の部品がそろっていません: ' + $wb); exit 3 }
# 使用条件の文を licenses に入れる。自分では書き起こさず、リポの公開用の文と、今回の publish に使った部品の持ち物を写す（WPF と Windows Forms の追加の告知は部品に入っていないので、公式リポジトリの物を licenses に置いてある）。
# 版は publish の出力（deps.json）から取る。1 つでも無ければ止まる
$nuget = $env:NUGET_PACKAGES
if ([string]::IsNullOrWhiteSpace($nuget)) { $nuget = Join-Path $env:USERPROFILE '.nuget\packages' }
$deps = [IO.File]::ReadAllText((Join-Path $OutDir 'CcCanary.Service.deps.json')) + [IO.File]::ReadAllText((Join-Path $OutDir 'CcCanary.Tray.deps.json'))
function Get-PackageDir([string]$id) {
  $m = [regex]::Match($deps, '"(?:runtimepack\.)?' + [regex]::Escape($id) + '/([0-9][^"]*)"')
  if (-not $m.Success) { Write-Host ('使った版が分かりません: ' + $id); exit 3 }
  return (Join-Path $nuget ($id.ToLowerInvariant() + '\' + $m.Groups[1].Value))
}
$netcore = Get-PackageDir 'Microsoft.NETCore.App.Runtime.win-x64'
$desktop = Get-PackageDir 'Microsoft.WindowsDesktop.App.Runtime.win-x64'
$sdk = Split-Path -Parent $dotnet
$inno = ''
foreach ($root in @([Environment]::GetEnvironmentVariable('ProgramFiles(x86)'), $env:ProgramFiles)) {
  if (-not [string]::IsNullOrWhiteSpace($root) -and [IO.File]::Exists((Join-Path $root 'Inno Setup 6\license.txt'))) { $inno = Join-Path $root 'Inno Setup 6\license.txt'; break }
}
if ($inno -eq '') { Write-Host '足りない物: Inno Setup 6 の license.txt（C:\Program Files (x86)\Inno Setup 6）'; exit 3 }
$lic = Join-Path $OutDir 'licenses'
[void][IO.Directory]::CreateDirectory($lic)
$texts = [ordered]@{
  'CC-Canary-LICENSE.txt'                    = (Join-Path $repo 'LICENSE')
  'THIRD_PARTY_NOTICES.md'                   = (Join-Path $repo 'THIRD_PARTY_NOTICES.md')
  'dotnet-runtime-LICENSE.txt'               = (Join-Path $netcore 'LICENSE.TXT')
  'dotnet-runtime-THIRD-PARTY-NOTICES.txt'   = (Join-Path $netcore 'THIRD-PARTY-NOTICES.TXT')
  'wpf-winforms-LICENSE.txt'                 = (Join-Path $desktop 'LICENSE')
  'wpf-THIRD-PARTY-NOTICES.txt'              = (Join-Path $PSScriptRoot 'licenses\wpf-THIRD-PARTY-NOTICES.txt')
  'winforms-THIRD-PARTY-NOTICES.txt'         = (Join-Path $PSScriptRoot 'licenses\winforms-THIRD-PARTY-NOTICES.txt')
  'dotnet-library-LICENSE.txt'               = (Join-Path $sdk 'LICENSE.txt')
  'dotnet-sdk-ThirdPartyNotices.txt'         = (Join-Path $sdk 'ThirdPartyNotices.txt')
  'InnoSetup-license.txt'                    = $inno
}
foreach ($name in $texts.Keys) {
  if (-not [IO.File]::Exists($texts[$name])) { Write-Host ('使用条件の文がありません: ' + $texts[$name]); exit 3 }
  [IO.File]::Copy($texts[$name], (Join-Path $lic $name))
}
Write-Host ('できました: ' + $OutDir)

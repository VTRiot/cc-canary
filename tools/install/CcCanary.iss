; CC Canary のインストーラ（Inno Setup 6.7）。作るのは tools\install\build-installer.ps1。
; 分担: ファイルの出し入れ・アンインストールの登録・Run の値はこの台本。
;       常駐の確かめと登録は installer-steps.ps1、囮の片付けとサービスの登録の削除は uninstall.ps1。
; /DRehearsal は試験の版: 管理者でない形で、サービス・権限・HKLM・トレイに触らない。
; このファイルは BOM つきの UTF-8 にする（でないと日本語の引数が化ける）。

#ifndef AppVersion
  #error AppVersion が要ります（build-installer.ps1 が Directory.Build.props から渡します）
#endif
#ifndef SourceDir
  #error SourceDir が要ります（publish.ps1 の出力）
#endif
#ifndef OutputDir
  #error OutputDir が要ります
#endif
#ifndef InstalledBytes
  #error InstalledBytes が要ります（入れる物の合計の大きさ。build-installer.ps1 が数えて渡します）
#endif
#ifdef Rehearsal
  #ifndef RehearsalDir
    #error RehearsalDir が要ります
  #endif
#endif

[Setup]
#ifdef Rehearsal
AppId={{6F0B7A52-9C1E-4D8B-A3F4-5E2C91D7B0A8}
AppName=CC Canary Rehearsal
PrivilegesRequired=lowest
DefaultDirName={#RehearsalDir}\app dir
OutputBaseFilename=CC-Canary-Rehearsal-{#AppVersion}
#else
AppId={{B3D4C8E1-2A67-4F19-8C0D-7A95E6F14B32}
AppName=CC Canary
PrivilegesRequired=admin
DefaultDirName={autopf}\CC Canary
OutputBaseFilename=CC-Canary-Setup-{#AppVersion}
#endif
AppVersion={#AppVersion}
AppVerName=CC Canary {#AppVersion}
AppPublisher=CC Canary
VersionInfoVersion={#AppVersion}
OutputDir={#OutputDir}
UninstallDisplayName=CC Canary
UninstallDisplayIcon={app}\CcCanary.Tray.exe
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
DisableWelcomePage=no
; 使用条件の同意（build-installer.ps1 が作る文）
LicenseFile={#SourceDir}-list\terms.txt
; 入れる場所は選ばせない: 常駐はパソコンでいちばん強い権限（SYSTEM）で動くので、管理者だけが書き換えられる Program Files に置く。
; 誰でも書けるフォルダだと、AI などに exe を差し替えられる。代わりに、場所と大きさを「インストール」を押す前の画面に出す（UpdateReadyMemo）
DisableDirPage=yes
DisableProgramGroupPage=yes
; Restart Manager に常駐を止めさせない（止めている相手の確かめより先に止まると、相手を動かせなくなる）
CloseApplications=no
RestartApplications=no
RestartIfNeededByRun=no
; 写している途中では取り消させない（新旧のファイルが混ざるため。取り消せるのは「インストール」を押す前まで）
AllowCancelDuringInstall=no
SetupMutex=CcCanarySetupMutex
SetupLogging=yes
UninstallLogging=yes
WizardStyle=modern
; 絵は design/ の決まった絵から art\make_art.py で作る（画面の倍率ごとに 1 枚）
WizardImageFile=art\wizard_164.bmp,art\wizard_246.bmp,art\wizard_328.bmp,art\wizard_492.bmp,art\wizard_656.bmp
WizardSmallImageFile=art\small_58.bmp,art\small_87.bmp,art\small_116.bmp,art\small_174.bmp,art\small_232.bmp
SetupIconFile=art\cccanary.ico
Compression=lzma2
SolidCompression=yes

[Languages]
Name: "japanese"; MessagesFile: "compiler:Languages\Japanese.isl"

[Messages]
WelcomeLabel2=[name/ver] を入れます。%n%n大事なフォルダの先頭に囮（おとり）を置き、囮が消されたら、消している処理をフリーズして知らせます。%n%n続けるには「次へ」、やめるには「キャンセル」を押してください。

[InstallDelete]
; 1.5.2 までが入れていて、今は入れない物（上書きの更新で残さない）。名前を 1 つずつ書く
Type: files; Name: "{app}\CcCanary.Confirm.pdb"
Type: files; Name: "{app}\CcCanary.Core.pdb"
Type: files; Name: "{app}\CcCanary.Service.pdb"
Type: files; Name: "{app}\CcCanary.Tray.pdb"
Type: files; Name: "{app}\CcCanary.Ui.pdb"
Type: files; Name: "{app}\CcCanary.Window.pdb"
Type: files; Name: "{app}\amd64\msdia140.dll"
Type: files; Name: "{app}\amd64\KernelTraceControl.dll"

[Files]
; 先頭に置く: PrepareToInstall で、先に取り出す
Source: "installer-steps.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}-list\files.txt"; Flags: dontcopy
; 「入りました」の画面の絵（art\make_done_art.py で作る）。出せた時だけ替える
Source: "art\done_164.bmp"; Flags: dontcopy
Source: "art\done_246.bmp"; Flags: dontcopy
Source: "art\done_328.bmp"; Flags: dontcopy
Source: "art\done_492.bmp"; Flags: dontcopy
Source: "art\done_656.bmp"; Flags: dontcopy
Source: "uninstall.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

#ifndef Rehearsal
[Icons]
; 右下のアイコンを消した後に、もう一度出すための入口（もう動いていれば、その画面を前に出す）
Name: "{commonprograms}\CC Canary"; Filename: "{app}\CcCanary.Tray.exe"; Parameters: "--show-status"; WorkingDir: "{app}"
#endif

[Registry]
#ifdef Rehearsal
Root: HKCU; Subkey: "Software\CcCanaryRehearsal"; ValueType: string; ValueName: "CC Canary"; ValueData: """{app}\CcCanary.Tray.exe"""; Flags: uninsdeletevalue uninsdeletekeyifempty
#else
Root: HKLM; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "CC Canary"; ValueData: """{app}\CcCanary.Tray.exe"""; Flags: uninsdeletevalue
#endif

[Code]
var
  StoppedResident: Boolean;
  CopyStarted: Boolean;
  IgnoreUnknown: Boolean;
  ReachedRegister: Boolean;
  Registered: Boolean;

function DataDirPath(): String;
begin
#ifdef Rehearsal
  Result := '{#RehearsalDir}\data';
#else
  Result := ExpandConstant('{commonappdata}\CC Canary');
#endif
end;

// 大きさを MB で（切り上げ）
function InMegabytes(const Bytes: Int64): String;
begin
  Result := IntToStr((Bytes + 1048575) div 1048576) + ' MB';
end;

// 「インストール」を押す前の画面: どこに・どれだけ入るか
function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
var
  Free, Total: Int64;
  Drive: String;
begin
  Drive := ExtractFileDrive(ExpandConstant('{app}'));
  Result := '入れる場所:' + NewLine + Space + ExpandConstant('{app}') + NewLine +
    Space + '（変えられません。見張りを差し替えられないように、' + NewLine + Space + '管理者だけが書き換えられる場所に置きます）' + NewLine + NewLine +
    '使う大きさ:' + NewLine + Space + '約 ' + InMegabytes({#InstalledBytes});
  if GetSpaceOnDisk64(Drive, Free, Total) then
    Result := Result + '（' + Drive + ' の空き ' + IntToStr(Free div 1073741824) + ' GB）';
  Result := Result + NewLine + NewLine +
    'パスワード・守る場所の一覧・記録の置き場:' + NewLine + Space + DataDirPath();
  Log('入れる前の表示: ' + Result);
end;

// 「入りました」の絵に替える。画面の倍率に合う大きさを選ぶ。替えられなくても、入れた結果には関係ないので、そのまま続ける
procedure ShowDonePicture();
var
  Name: String;
  W: Integer;
begin
  W := WizardForm.WizardBitmapImage2.Width;
  if W <= 164 then Name := 'done_164.bmp'
  else if W <= 246 then Name := 'done_246.bmp'
  else if W <= 328 then Name := 'done_328.bmp'
  else if W <= 492 then Name := 'done_492.bmp'
  else Name := 'done_656.bmp';
  try
    ExtractTemporaryFile(Name);
    WizardForm.WizardBitmapImage2.Bitmap.LoadFromFile(ExpandConstant('{tmp}\') + Name);
    Log('入りましたの絵: ' + Name);
  except
    Log('入りましたの絵に替えられませんでした: ' + GetExceptionMessage);
  end;
end;

// はじめの案内が要る: パスワードがまだ、または守る場所の一覧がまだ無い
function NeedsGuide(): Boolean;
begin
  Result := (not FileExists(DataDirPath() + '\password.json')) or (not FileExists(DataDirPath() + '\places.json'));
end;

function RunStep(const Script, Step, Extra: String): Integer;
var
  Params: String;
  Code: Integer;
begin
  Params := '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + Script + '" -Step ' + Step +
    ' -InstallDir "' + ExpandConstant('{app}') + '" -DataDir "' + DataDirPath() + '"' + Extra;
  if IgnoreUnknown then
    Params := Params + ' -IgnoreUnknown';
#ifdef Rehearsal
  Params := Params + ' -Rehearsal ' + ExpandConstant('{param:CCCSTATE|Stopped}');
  if ExpandConstant('{param:CCCCONFIRM|}') <> '' then
    Params := Params + ' -ConfirmExe "' + ExpandConstant('{param:CCCCONFIRM|}') + '"';
  if ExpandConstant('{param:CCCUNINSTALL|}') <> '' then
    Params := Params + ' -UninstallScript "' + ExpandConstant('{param:CCCUNINSTALL|}') + '"';
  if ExpandConstant('{param:CCCFAILREGISTER|0}') = '1' then
    Params := Params + ' -FailRegister';
#endif
  Log('台本を流します: ' + Params);
  try
    if not ExecAndLogOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'), Params, '', SW_SHOWNORMAL, ewWaitUntilTerminated, Code, nil) then
    begin
      Log('PowerShell を起動できませんでした: ' + SysErrorMessage(Code));
      Code := 3;
    end;
  except
    Log('PowerShell を起動できませんでした: ' + GetExceptionMessage);
    Code := 3;
  end;
  Log('段 ' + Step + ' の戻り値: ' + IntToStr(Code));
  Result := Code;
end;

function BlockedText(const Code: Integer): String;
begin
  if Code = 5 then
    Result := 'CC Canary がフリーズの対象にした相手がいるか、いま調べている検知があります。何も変えていません。' + #13#10 +
      '右下のアイコン →「検知アラート」で「終了する」か「誤報なのでフリーズを解除する」を選んでから、もう一度実行してください（相手がまだ出ていなければ、少し待ってください）。'
  else if Code = 6 then
    Result := 'CC Canary の確認ウィンドウか、チュートリアルが開いています。何も変えていません。' + #13#10 +
      'ウィンドウを閉じてから、もう一度実行してください。'
  else if Code = 7 then
    Result := 'フリーズの対象にした相手がいるか、サービスから確かめられません。何も変えていません。' + #13#10 +
      'PC を再起動してから、もう一度実行してください。'
  else
    Result := 'サービスの確かめか停止に失敗しました。' + #13#10 +
      'PC を再起動してから、もう一度実行してください。';
end;

// 止めている相手がいるか分からない時（7）だけ聞く。既定は「いいえ」。画面なしの時も「いいえ」
function AskGoOnUnknown(): Boolean;
begin
  Result := SuppressibleMsgBox('フリーズの対象にした相手がいるか、サービスから確かめられません。' + #13#10 + #13#10 +
    'まず「いいえ」で閉じて、PC を再起動してから、もう一度実行してください。' + #13#10 +
    '再起動しても同じ画面が出る時だけ「はい」を選んで進めてください（フリーズの対象にした相手がいた場合は、固まったまま残ります）。' + #13#10 + #13#10 +
    '確かめられないまま進めますか？', mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES;
#ifdef Rehearsal
  Result := ExpandConstant('{param:CCCIGNORE|0}') = '1';
#endif
  if Result then
    Log('確かめられないまま進める、が選ばれました');
end;

// 入れる・更新すると、外すを、同時に進めない（入れる側の印は SetupMutex）
function OtherRunning(const Name: String): Boolean;
begin
  Result := CheckForMutexes(Name);
  if Result then
  begin
    Log('もう片方が動いています: ' + Name);
    SuppressibleMsgBox('CC Canary を入れる画面か、外す画面が、もう開いています。何も変えていません。' + #13#10 +
      'そちらを終えてから、もう一度実行してください。', mbError, MB_OK, IDOK);
  end;
end;

#ifndef Rehearsal
function InitializeSetup(): Boolean;
begin
  Result := not OtherRunning('CcCanaryUninstallMutex');
end;
#else
function InitializeSetup(): Boolean;
begin
  if IsAdmin then
  begin
    Log('試験の版: 管理者なので、何もせずに止めます');
    Result := False;
    Exit;
  end;
  Log('試験の版: 管理者でない');
  Result := (ExpandConstant('{param:CCCPROBE|0}') <> '1') and (not OtherRunning('CcCanaryUninstallMutex'));
end;
#endif

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
begin
  Result := '';
  ExtractTemporaryFile('installer-steps.ps1');
  ExtractTemporaryFile('files.txt');
  Code := RunStep(ExpandConstant('{tmp}\installer-steps.ps1'), 'stop', '');
  if (Code = 7) and AskGoOnUnknown() then
  begin
    IgnoreUnknown := True;
    Code := RunStep(ExpandConstant('{tmp}\installer-steps.ps1'), 'stop', '');
  end;
  if Code = 0 then
    StoppedResident := True
  else if Code = 9 then
    // 前の更新が途中で切れていた: 新旧が混ざっているかもしれないので、取り消されても起こし直さない
    Log('前の更新が途中で切れていました。入れ直します')
  else
  begin
    Result := BlockedText(Code) + #13#10 + 'ログ: ' + ExpandConstant('{log}');
    Log(Result);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
#ifndef Rehearsal
  TrayStarted: Boolean;
#endif
begin
  if CurStep = ssInstall then
    CopyStarted := True;
  if CurStep = ssPostInstall then
  begin
    ReachedRegister := True;
    // 台本も一覧も、いま持ってきた物を使う（入れ先の物は、写しを飛ばされると古いことがある）
    Registered := RunStep(ExpandConstant('{tmp}\installer-steps.ps1'), 'register', ' -FileList "' + ExpandConstant('{tmp}\files.txt') + '"') = 0;
    if not Registered then
      SuppressibleMsgBox('入れた物がそろっているか、サービスが起動したかを、確かめられませんでした。見張りは動いていないと思ってください。' + #13#10 +
        'PC を再起動してから、インストーラをもう一度実行してください（「設定 → アプリ」から外すこともできます）。' + #13#10 +
        'ログ: ' + ExpandConstant('{log}'), mbError, MB_OK, IDOK);
  end;
  if (CurStep = ssDone) and Registered then
  begin
#ifdef Rehearsal
    if NeedsGuide() then
      Log('試験の版: トレイは起こさない。本物ならチュートリアルを開く')
    else
      Log('試験の版: トレイは起こさない。パスワードと場所の一覧はあるので、ウィンドウは開かない');
#else
    // トレイは、管理者でない元の利用者の権限で起こす
    try
      TrayStarted := ExecAsOriginalUser(ExpandConstant('{app}\CcCanary.Tray.exe'), '', ExpandConstant('{app}'), SW_SHOWNORMAL, ewNoWait, Code);
    except
      Log(GetExceptionMessage);
      TrayStarted := False;
    end;
    if not TrayStarted then
    begin
      Log('トレイを起こせませんでした: ' + SysErrorMessage(Code));
      SuppressibleMsgBox('右下のアイコンを出せませんでした。' + #13#10 +
        '一度サインアウトして入り直すと、アイコンが出ます。', mbError, MB_OK, IDOK);
    end;
    if (not WizardSilent) and NeedsGuide() then
      if not Exec(ExpandConstant('{app}\CcCanary.Window.exe'), '案内 --after-setup', ExpandConstant('{app}'), SW_SHOWNORMAL, ewNoWait, Code) then
        SuppressibleMsgBox('チュートリアルを開けませんでした。右下のアイコンの「チュートリアル」から開いてください。', mbError, MB_OK, IDOK);
#endif
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if CurPageID <> wpFinished then
    Exit;
  if Registered then
  begin
    ShowDonePicture();
    WizardForm.FinishedHeadingLabel.Caption := '入りました';
    if NeedsGuide() then
      WizardForm.FinishedLabel.Caption := 'CC Canary のサービスの起動を確認しました。「完了」を押すと、右下にアイコンが出て、チュートリアルが開きます。' + #13#10 + #13#10 +
        '案内に沿って、パスワードと守るフォルダを確かめてください。'
    else
      WizardForm.FinishedLabel.Caption := 'CC Canary のサービスの起動を確認しました。右下のアイコンの「メインウィンドウ」で、守るフォルダを確かめてください。';
  end
  else
  begin
    WizardForm.FinishedHeadingLabel.Caption := '入れ終わっていません';
    WizardForm.FinishedLabel.Caption := '見張りが動いているか、確かめられませんでした。PC を再起動してから、インストーラをもう一度実行してください。' + #13#10 + #13#10 +
      'ログ: ' + ExpandConstant('{log}');
  end;
end;

function GetCustomSetupExitCode(): Integer;
begin
  if Registered then
    Result := 0
  else
    Result := 3;
end;

procedure DeinitializeSetup();
begin
  if ReachedRegister or ((not StoppedResident) and (not CopyStarted)) then
    Exit;
  if not CopyStarted then
    // まだ何も写していない: 止めた常駐を、元のとおりに起こし直す
    RunStep(ExpandConstant('{tmp}\installer-steps.ps1'), 'restart', '')
  else
    // 写している途中で失敗: 新旧が混ざっているかもしれないので、常駐は起こさない（自動でも起きない形にしてある）
    SuppressibleMsgBox('途中で止まりました。CC Canary は入り終わっておらず、見張りは動いていません。' + #13#10 +
      '出た理由（空き容量など）を直して、インストーラをもう一度実行してください。' + #13#10 +
      'ログ: ' + ExpandConstant('{log}'), mbError, MB_OK, IDOK);
end;

function InitializeUninstall(): Boolean;
var
  Code: Integer;
  Text: String;
begin
  Result := False;
  if OtherRunning('CcCanaryUninstallMutex') then
    Exit;
  // 自分の印を先に付けてから、入れる側の印を見る（入れる側も同じ順なので、両方が通ることは無い）
  CreateMutex('CcCanaryUninstallMutex');
  if OtherRunning('CcCanarySetupMutex') then
    Exit;
  Result := True;
  if not FileExists(ExpandConstant('{app}\installer-steps.ps1')) then
    Text := '外すのに要るファイルがありません。何も変えていません。' + #13#10 + 'インストーラをもう一度実行してから、外してください。'
  else
  begin
    Code := RunStep(ExpandConstant('{app}\installer-steps.ps1'), 'check', '');
    if (Code = 7) and AskGoOnUnknown() then
    begin
      IgnoreUnknown := True;
      Code := RunStep(ExpandConstant('{app}\installer-steps.ps1'), 'check', '');
    end;
    if Code = 0 then
      Exit;
    Text := BlockedText(Code);
  end;
  Log(Text);
  SuppressibleMsgBox(Text, mbError, MB_OK, IDOK);
  Result := False;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Code: Integer;
  Extra, Text: String;
  RemoveData, KeepFailed: Boolean;
begin
  if CurUninstallStep <> usUninstall then
    Exit;
  RemoveData := SuppressibleMsgBox('パスワードと、守る場所の一覧・記録も消しますか？' + #13#10 +
    '「いいえ」なら残ります（入れ直した時に、そのまま使えます）。', mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES;
#ifdef Rehearsal
  RemoveData := ExpandConstant('{param:CCCREMOVE|0}') = '1';
#endif
  KeepFailed := False;
  Extra := '';
  if RemoveData then
    Extra := ' -RemoveData';
  // ここで失敗したら Abort: ファイルは 1 つも消さず、アンインストールの入口を残す
  Code := RunStep(ExpandConstant('{app}\installer-steps.ps1'), 'uninstall', Extra);
  if Code = 4 then
  begin
    KeepFailed := SuppressibleMsgBox('ほかのアプリが開いているなどで、消せない囮がありました。見張りは止まっています。' + #13#10 + #13#10 +
      '「いいえ」で閉じて、囮を開いているアプリを閉じてから、もう一度アンインストールしてください。' + #13#10 +
      '何度やっても同じ時だけ「はい」を選ぶと、消せない囮を残したまま外します。' + #13#10 + #13#10 +
      '囮を残したまま外しますか？', mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES;
#ifdef Rehearsal
    KeepFailed := ExpandConstant('{param:CCCKEEP|0}') = '1';
#endif
    if not KeepFailed then
    begin
      Log('消せない囮があるので、外すのをやめました');
      Abort;
    end;
    Code := RunStep(ExpandConstant('{app}\installer-steps.ps1'), 'uninstall', Extra + ' -KeepFailed');
  end;
  if Code = 8 then
    SuppressibleMsgBox('消さずに残した囮があります（中身が変わっていた・守る場所が見つからない、など）。控え・パスワード・場所の一覧も ' + DataDirPath() + ' に残しました。' + #13#10 +
      'ログ: ' + ExpandConstant('{log}'), mbInformation, MB_OK, IDOK)
  else if Code <> 0 then
  begin
    if KeepFailed then
      Text := '続きを進められませんでした。CC Canary の本体は残っています。それまでに片付けた囮は戻りません。' + #13#10 +
        'PC を再起動してから、もう一度アンインストールしてください。' + #13#10 + 'ログ: ' + ExpandConstant('{log}')
    else if (Code = 5) or (Code = 6) or (Code = 7) then
      Text := BlockedText(Code)
    else
      Text := '外す途中で失敗しました。CC Canary の本体は残っています。それまでに片付けた囮や記録は戻りません。' + #13#10 +
        'PC を再起動してから、もう一度アンインストールしてください。' + #13#10 + 'ログ: ' + ExpandConstant('{log}');
    Log(Text);
    SuppressibleMsgBox(Text, mbError, MB_OK, IDOK);
    Abort;
  end;
#ifndef Rehearsal
  // 記録も消すと答えた時だけ: 画面の知らせに「承知しました」と答えた印（この利用者の分。名前を決めた 1 個だけ。空でないフォルダは残る）
  if RemoveData and (Code = 0) then
  begin
    DeleteFile(ExpandConstant('{localappdata}\CC Canary\uac_notice_agreed.txt'));
    RemoveDir(ExpandConstant('{localappdata}\CC Canary'));
  end;
#endif
end;

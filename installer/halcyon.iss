; Halcyon Windows Installer Script (Inno Setup 6)
; Compiled automatically by build.ps1 and GitHub Actions release workflow:
;   ISCC.exe /DMyAppVersion=3.0.0 /DStageDir=..\dist\Halcyon /DOutDir=..\dist installer\halcyon.iss

#ifndef MyAppVersion
  #define MyAppVersion "3.0.0"
#endif
#ifndef StageDir
  #define StageDir "..\dist\Halcyon"
#endif
#ifndef OutDir
  #define OutDir "..\dist"
#endif

[Setup]
AppId={{B4E7C1A2-8D9F-4E3B-A6C5-1F2E3D4C5B6A}
AppName=Halcyon
AppVersion={#MyAppVersion}
AppVerName=Halcyon {#MyAppVersion}
AppPublisher=likeisall
AppPublisherURL=https://github.com/likeisall/Halcyon
AppSupportURL=https://github.com/likeisall/Halcyon/issues
AppUpdatesURL=https://github.com/likeisall/Halcyon/releases
DefaultDirName={autopf}\Halcyon
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputDir={#OutDir}
OutputBaseFilename=Halcyon-{#MyAppVersion}-win-x64-setup
SetupIconFile=..\assets\icons\app.ico
UninstallDisplayIcon={app}\Halcyon.exe
UninstallDisplayName=Halcyon
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
#define MyAppCoreVersion Copy(MyAppVersion, 1, Pos("-", MyAppVersion + "-") - 1)
VersionInfoVersion={#MyAppCoreVersion}.0
VersionInfoProductName=Halcyon
VersionInfoDescription=Halcyon 校园网自动登录与断网守护客户端

[Languages]
Name: "chinesesimplified"; MessagesFile: "ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
chinesesimplified.TaskAutostart=开机自动启动 Halcyon（登录桌面后静默驻留托盘）
chinesesimplified.LaunchAfterInstall=立即启动 Halcyon
chinesesimplified.DeleteUserDataPrompt=是否同时删除本地配置文件与已保存的校园网账号？%n%n选择「否」将保留 config.json 与 accounts.txt，日后重装可直接复用。
english.TaskAutostart=Start Halcyon automatically when signing in (minimized to tray)
english.LaunchAfterInstall=Launch Halcyon
english.DeleteUserDataPrompt=Also remove saved configuration and campus-network accounts?%n%nChoose No to keep config.json and accounts.txt for future reinstalls.

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "{cm:TaskAutostart}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "{#StageDir}\Halcyon.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\Halcyon.com"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#StageDir}\WebView2Loader.dll"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\Halcyon"; Filename: "{app}\Halcyon.exe"
Name: "{autodesktop}\Halcyon"; Filename: "{app}\Halcyon.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "Halcyon"; ValueData: """{app}\Halcyon.exe"" -background"; Flags: uninsdeletevalue; Tasks: autostart
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "CampusNet"; Flags: deletevalue; Tasks: autostart

[Run]
Filename: "{app}\Halcyon.exe"; Description: "{cm:LaunchAfterInstall}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\Halcyon.com"; Parameters: "uninstall"; Flags: runhidden skipifdoesntexist; RunOnceId: "HalcyonCleanAutostart"

[Code]
function ServiceExists(): Boolean;
var
  ResultCode: Integer;
begin
  Result := Exec(ExpandConstant('{sys}\sc.exe'), 'query HalcyonService', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

procedure StopRunningHalcyon(UninstallSvc: Boolean);
var
  ResultCode: Integer;
begin
  if ServiceExists() then
  begin
    if UninstallSvc then
      Exec(ExpandConstant('{app}\Halcyon.com'), 'service uninstall', '', SW_HIDE, ewWaitUntilTerminated, ResultCode)
    else
      Exec(ExpandConstant('{sys}\sc.exe'), 'stop HalcyonService', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(500);
  end;
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM Halcyon.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(250);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningHalcyon(False);
  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  StopRunningHalcyon(True);
  Result := True;
end;

procedure DeleteMatchingDirs(const BaseDir, Pattern: String);
var
  FindRec: TFindRec;
begin
  if FindFirst(BaseDir + '\' + Pattern, FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
            DelTree(BaseDir + '\' + FindRec.Name, True, True, True)
          else
            DeleteFile(BaseDir + '\' + FindRec.Name);
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  AppDir: String;
begin
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
  begin
    AppDir := ExpandConstant('{app}');
    if FileExists(AppDir + '\config.json') or FileExists(AppDir + '\accounts.txt') or FileExists(AppDir + '\service-accounts.txt') then
    begin
      if MsgBox(CustomMessage('DeleteUserDataPrompt'), mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DeleteFile(AppDir + '\config.json');
        DeleteFile(AppDir + '\accounts.txt');
        DeleteFile(AppDir + '\service-accounts.txt');
        DeleteFile(AppDir + '\service-owner.sid');
        DeleteFile(AppDir + '\halcyon.log');
        DeleteFile(AppDir + '\.ipc.json');
        DeleteMatchingDirs(AppDir, 'backup-before-migrate-*');
        DeleteMatchingDirs(AppDir, 'diag-*.json');
        DelTree(AppDir + '\.webview2', True, True, True);
        RemoveDir(AppDir);
      end;
    end;
  end;
end;

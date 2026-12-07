#ifndef AppVersion
  #define AppVersion "1.1.0"
#endif

[Setup]
AppId={{64E94B87-DA7E-4CDD-94E5-19AA1003C659}
AppName=AgentAwake
AppVersion={#AppVersion}
AppPublisher=AgentAwake contributors
AppPublisherURL=https://github.com/Denis-RZ/agentawake-windows-mcp
DefaultDirName={localappdata}\Programs\AgentAwake
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
OutputDir=..\artifacts
OutputBaseFilename=AgentAwake-Setup-{#AppVersion}-x64
UninstallDisplayIcon={app}\AgentAwake.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
LanguageDetectionMethod=uilanguage
ShowLanguageDialog=no
UsePreviousLanguage=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "chinesesimplified"; MessagesFile: "..\artifacts\installer-languages\ChineseSimplified.isl"
Name: "chinesetraditional"; MessagesFile: "..\artifacts\installer-languages\ChineseTraditional.isl"

[CustomMessages]
english.CodexTask=Install hooks for Codex
english.ClaudeTask=Install hooks for Claude Code
english.AutoStartTask=Start AgentAwake when you sign in to Windows
english.ConfigError=AgentAwake could not update your settings. See:
english.StopError=Close the running AgentAwake from the tray and try again.
english.TrustNotice=If Codex asks you to review new hooks, open /hooks in the Codex CLI and trust the AgentAwake commands.

russian.CodexTask=Установить хуки для Codex
russian.ClaudeTask=Установить хуки для Claude Code
russian.AutoStartTask=Запускать AgentAwake при входе в Windows
russian.ConfigError=AgentAwake не удалось обновить настройки. Файл журнала
russian.StopError=Закройте AgentAwake через значок в трее и повторите попытку.
russian.TrustNotice=Если Codex запросит проверку новых хуков, откройте /hooks в Codex CLI и подтвердите команды AgentAwake.

chinesesimplified.CodexTask=安装 Codex 钩子
chinesesimplified.ClaudeTask=安装 Claude Code 钩子
chinesesimplified.AutoStartTask=登录 Windows 时启动 AgentAwake
chinesesimplified.ConfigError=AgentAwake 无法更新设置。日志文件
chinesesimplified.StopError=请通过系统托盘退出 AgentAwake，然后重试。
chinesesimplified.TrustNotice=如果 Codex 要求审核新钩子，请在 Codex CLI 中打开 /hooks 并信任 AgentAwake 的命令。

chinesetraditional.CodexTask=安裝 Codex 掛鉤
chinesetraditional.ClaudeTask=安裝 Claude Code 掛鉤
chinesetraditional.AutoStartTask=登入 Windows 時啟動 AgentAwake
chinesetraditional.ConfigError=AgentAwake 無法更新設定。記錄檔
chinesetraditional.StopError=請從系統匣結束 AgentAwake，然後再試一次。
chinesetraditional.TrustNotice=如果 Codex 要求檢閱新的掛鉤，請在 Codex CLI 中開啟 /hooks 並信任 AgentAwake 的命令。

[Tasks]
Name: "codex"; Description: "{cm:CodexTask}"
Name: "claude"; Description: "{cm:ClaudeTask}"
Name: "autostart"; Description: "{cm:AutoStartTask}"

[Files]
Source: "..\artifacts\publish\AgentAwake.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\Hook.ps1"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\BatteryHook.cmd"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\artifacts\publish\dotnet-*.txt"; DestDir: "{app}\licenses"; Flags: ignoreversion
Source: "..\settings.json"; DestDir: "{app}"; Flags: onlyifdoesntexist uninsneveruninstall

[UninstallDelete]
Type: files; Name: "{app}\battery-notice.json"
Type: files; Name: "{app}\battery-hook-codex.ok"
Type: files; Name: "{app}\AgentAwake.*.old.exe"

[Icons]
Name: "{userprograms}\AgentAwake"; Filename: "{app}\AgentAwake.exe"

[Run]
Filename: "{app}\AgentAwake.exe"; Description: "{cm:LaunchProgram,AgentAwake}"; Flags: nowait postinstall

[Code]
var
  MovedExe: String;

function AgentCommand(Args: String): Boolean;
var
  ExitCode: Integer;
begin
  Result := Exec(ExpandConstant('{app}\AgentAwake.exe'), Args, ExpandConstant('{app}'),
    SW_HIDE, ewWaitUntilTerminated, ExitCode) and (ExitCode = 0);
end;

procedure InitializeWizard();
begin
  Log('AgentAwake display language: ' + ActiveLanguage);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Exe, Moved: String;
begin
  Result := '';
  Exe := ExpandConstant('{app}\AgentAwake.exe');
  if not FileExists(Exe) then exit;

  { Desktop MCP servers of open agent sessions run from this file. Windows lets a running
    executable be renamed, so the servers keep working from the moved copy, and the new
    version only replaces the tray. The tray deletes the copy once its servers have ended. }
  Moved := ExpandConstant('{app}\AgentAwake.') + GetDateTimeString('yyyymmddhhnnss', #0, #0) + '.old.exe';
  if RenameFile(Exe, Moved) then
  begin
    MovedExe := Moved;
    exit;
  end;

  if not AgentCommand('--stop') then
    Result := CustomMessage('StopError');
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Args: String;
begin
  if CurStep <> ssPostInstall then exit;

  { The previous tray still runs from the moved copy. The new version stops it and is
    started again by the [Run] entry. }
  if (MovedExe <> '') and not AgentCommand('--stop-tray') then
    RaiseException(CustomMessage('StopError'));

  Args := '--configure';
  if WizardIsTaskSelected('codex') then Args := Args + ' --codex';
  if WizardIsTaskSelected('claude') then Args := Args + ' --claude';
  if WizardIsTaskSelected('autostart') then Args := Args + ' --autostart';

  if not AgentCommand(Args) then
    RaiseException(CustomMessage('ConfigError') + ' ' + ExpandConstant('{app}\setup-error.log'));
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and WizardIsTaskSelected('codex') then
    WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + #13#10#13#10 +
      CustomMessage('TrustNotice');
end;

procedure DeinitializeSetup();
var
  Exe: String;
begin
  { Put the previous version back if setup ended before installing the new one. }
  if MovedExe = '' then exit;
  Exe := ExpandConstant('{app}\AgentAwake.exe');
  if not FileExists(Exe) then
    RenameFile(MovedExe, Exe);
end;

function InitializeUninstall(): Boolean;
begin
  Result := True;
  if not FileExists(ExpandConstant('{app}\AgentAwake.exe')) then exit;
  Result := AgentCommand('--stop') and AgentCommand('--unconfigure');
  if not Result then
    MsgBox(CustomMessage('ConfigError') + ' ' + ExpandConstant('{app}\setup-error.log'), mbError, MB_OK);
end;

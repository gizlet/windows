; Gizlet Launcher for Windows: a per-user installer that needs no administrator rights.
;
; scripts/package.ps1 compiles it with Inno Setup 7:
;   ISCC.exe /DAppVersion=1.2.3 /DArch=x64 /DSource=<published app> /DOutput=<folder> GizletLauncher.iss
; A signed release adds /DSign=1 and /Ssign=<signtool command>, which signs the uninstaller too.
;
; The program defaults to %LOCALAPPDATA%\Programs\Gizlet Launcher and can be installed to any
; user-writable folder on any drive. Installed apps, profiles, saves, images and settings default
; to %LOCALAPPDATA%\Gizlet (configurable during setup or in Settings, stored in HKCU\Software\Gizlet\Launcher\DataDir)
; and installing, updating and uninstalling never touch that data.
; The Launcher updates itself by starting this installer with
;   /VERYSILENT /SUPPRESSMSGBOXES /NORESTART /RELAUNCH=1
; and exiting; the installer waits for it to close, replaces the files and opens it again. When a
; file cannot be replaced, Inno Setup rolls back what it changed, so the old version still runs.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef Arch
  #define Arch "x64"
#endif
#ifndef Source
  #define Source "..\artifacts\publish\win-x64"
#endif
#ifndef Output
  #define Output "..\artifacts\installer"
#endif

[Setup]
AppId={{5B0F2C3E-7A4D-4C8B-9E61-2F3A9D6C1E47}
AppName=Gizlet Launcher
AppVersion={#AppVersion}
AppVerName=Gizlet Launcher {#AppVersion}
AppPublisher=Gizlet
AppPublisherURL=https://gizlet.io
AppSupportURL=https://github.com/gizlet/windows
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName=Gizlet Launcher
VersionInfoCompany=Gizlet
DefaultDirName={localappdata}\Programs\Gizlet Launcher
DisableDirPage=no
DisableProgramGroupPage=yes
DisableReadyPage=no
PrivilegesRequired=lowest
#if Arch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
; Windows 10 version 1809 (build 17763): the minimum OS supported by the Windows App SDK / WinUI 3.
MinVersion=10.0.17763
OutputDir={#Output}
OutputBaseFilename=GizletSetup-{#AppVersion}-{#Arch}
SetupIconFile=..\src\Gizlet.Launcher\Assets\gizlet.ico
UninstallDisplayIcon={app}\Gizlet.Launcher.exe
UninstallDisplayName=Gizlet Launcher
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ShowLanguageDialog=auto
CloseApplications=yes
CloseApplicationsFilter=gizlet-game-host.exe
SetupMutex=GizletLauncherSetup
#ifdef Sign
SignTool=sign
SignedUninstaller=yes
#endif

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"
Name: "zh"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
Name: "zhtw"; MessagesFile: "compiler:Languages\ChineseTraditional.isl"

[CustomMessages]
en.LaunchNow=Open Gizlet Launcher
ja.LaunchNow=Gizletランチャーを開く
zh.LaunchNow=打开 Gizlet 启动器
zhtw.LaunchNow=開啟 Gizlet 啟動器
en.StillRunning=Gizlet Launcher is still running. Close it and try again.
ja.StillRunning=Gizletランチャーが実行中です。終了してからもう一度お試しください。
zh.StillRunning=Gizlet 启动器仍在运行，请关闭后重试。
zhtw.StillRunning=Gizlet 啟動器仍在執行，請關閉後再試一次。
en.DataDirTitle=Select Data Folder
ja.DataDirTitle=データフォルダーの選択
zh.DataDirTitle=选择数据文件夹
zhtw.DataDirTitle=選擇資料夾
en.DataDirSubtitle=Where should Gizlet Launcher store apps, OS images, saves and settings?
ja.DataDirSubtitle=アプリ、OSイメージ、セーブデータ、設定の保存先を選択してください。
zh.DataDirSubtitle=请选择应用、系统镜像、存档和设置的保存位置。
zhtw.DataDirSubtitle=請選擇應用程式、系統映像檔、存檔與設定的儲存位置。
en.DataDirPrompt=To save space on drive C:, you can choose a folder on another drive (for example, D:\Gizlet). You can also change or move it later in Settings.
ja.DataDirPrompt=Cドライブの空き容量を節約するため、他のドライブのフォルダー（例：D:\Gizlet）を選択できます。後から設定画面で変更・移動することもできます。
zh.DataDirPrompt=为节省 C 盘空间，可以选择其他磁盘上的文件夹（例如 D:\Gizlet）。安装后也可以随时在「设置」中更改或迁移。
zhtw.DataDirPrompt=為節省 C 槽空間，可選擇其他磁碟上的資料夾（例如 D:\Gizlet）。安裝後也可隨時在「設定」中變更或遷移。
en.DataDirLabel=Data folder:
ja.DataDirLabel=データフォルダー:
zh.DataDirLabel=数据文件夹：
zhtw.DataDirLabel=資料夾：
en.DataDirInvalid=Choose a subfolder on a local drive (for example, D:\Gizlet), not a drive root or network path.
ja.DataDirInvalid=ローカルドライブ上のサブフォルダー（例：D:\Gizlet）を指定してください。ドライブのルートやネットワークパスは指定できません。
zh.DataDirInvalid=请选择本地磁盘上的子文件夹（例如 D:\Gizlet），不能选择磁盘根目录或网络路径。
zhtw.DataDirInvalid=請選擇本機磁碟上的子資料夾（例如 D:\Gizlet），不可選擇磁碟根目錄或網路路徑。
en.DataDirOverlap=The data folder cannot be the same as, inside, or contain the program installation folder.
ja.DataDirOverlap=データフォルダーはプログラムのインストール先フォルダーと同じ場所、または親子関係にできません。
zh.DataDirOverlap=数据文件夹不能与程序安装目录相同，也不能互相包含。
zhtw.DataDirOverlap=資料夾不可與程式安裝目錄相同，也不可互相包含。
en.DataDirUnwritable=The selected data folder cannot be created or written to by your user account. Choose another folder (for example, D:\Gizlet).
ja.DataDirUnwritable=選択したデータフォルダーは現在のユーザーアカウントでは作成または書き込みできません。別のフォルダー（例：D:\Gizlet）を選択してください。
zh.DataDirUnwritable=当前用户账户无法在该数据文件夹中创建或写入文件，请选择其他有写入权限的文件夹（例如 D:\Gizlet）。
zhtw.DataDirUnwritable=目前使用者帳戶無法在該資料夾中建立或寫入檔案，請選擇其他有寫入權限的資料夾（例如 D:\Gizlet）。
en.ReadyDataDir=Data folder:
ja.ReadyDataDir=データフォルダー:
zh.ReadyDataDir=数据文件夹：
zhtw.ReadyDataDir=資料夾：

[Files]
Source: "{#Source}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\Gizlet Launcher"; Filename: "{app}\Gizlet.Launcher.exe"; AppUserModelID: "Gizlet.Launcher"

[Run]
Filename: "{app}\Gizlet.Launcher.exe"; Description: "{cm:LaunchNow}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\Gizlet.Launcher.exe"; Flags: nowait; Check: Relaunch

[UninstallRun]
Filename: "{sys}\reg.exe"; Parameters: "delete HKCU\Software\Microsoft\Windows\CurrentVersion\Run /v ""Gizlet Launcher"" /f"; Flags: runhidden; RunOnceId: "RemoveAutostart"

[Code]
var
  DataDirPage: TInputDirWizardPage;
  HadCustomDataDir: Boolean;

function Relaunch: Boolean;
begin
  Result := ExpandConstant('{param:RELAUNCH|0}') = '1';
end;

function NormalizeDir(S: String): String;
begin
  Result := Trim(S);
  StringChangeEx(Result, '/', '\', True);
  while (Length(Result) > 3) and (Result[Length(Result)] = '\') do
    Delete(Result, Length(Result), 1);
  Result := RemoveBackslashUnlessRoot(Result);
end;

function DefaultDataDir: String;
begin
  Result := NormalizeDir(ExpandConstant('{localappdata}\Gizlet'));
end;

function IsSameOrUnder(CandidateUpper, RootUpper: String): Boolean;
begin
  Result := (RootUpper <> '')
    and ((CandidateUpper = RootUpper) or (Pos(AddBackslash(RootUpper), CandidateUpper) = 1));
end;

function ContainsSegment(UpperPath, SegmentUpper: String): Boolean;
begin
  Result := Pos('\' + SegmentUpper + '\', UpperPath + '\') > 0;
end;

function IsValidDataDir(S: String): Boolean;
var
  Upper, WinDir, RoamingDir, ProfileDir, TopRest: String;
  SlashPos: Integer;
begin
  Result := False;
  S := NormalizeDir(S);
  if Length(S) < 4 then Exit;
  Upper := Uppercase(S);
  if (Upper[1] < 'A') or (Upper[1] > 'Z') or (Upper[2] <> ':') or (Upper[3] <> '\') then Exit;
  if ContainsSegment(Upper, '..') or ContainsSegment(Upper, '.') then Exit;
  { Match runtime PathSafety / DataLayout.IsUsableCustomRoot exclusions. }
  TopRest := Copy(Upper, 4, Length(Upper) - 3);
  SlashPos := Pos('\', TopRest);
  if SlashPos > 0 then TopRest := Copy(TopRest, 1, SlashPos - 1);
  if (TopRest = 'WINDOWS') or (TopRest = '$RECYCLE.BIN') or (TopRest = 'SYSTEM VOLUME INFORMATION') then Exit;
  if ContainsSegment(Upper, '.SSH')
    or ContainsSegment(Upper, '.GNUPG')
    or ContainsSegment(Upper, '.AWS')
    or ContainsSegment(Upper, '.KUBE')
    or ContainsSegment(Upper, 'KEYCHAINS')
    or ContainsSegment(Upper, 'NODE_MODULES')
    or ContainsSegment(Upper, '.GIT')
    or ContainsSegment(Upper, '$RECYCLE.BIN')
    or ContainsSegment(Upper, 'SYSTEM VOLUME INFORMATION') then Exit;
  if Pos('\APPDATA\ROAMING\', Upper + '\') > 0 then Exit;
  WinDir := Uppercase(NormalizeDir(ExpandConstant('{win}')));
  if IsSameOrUnder(Upper, WinDir) then Exit;
  RoamingDir := Uppercase(NormalizeDir(ExpandConstant('{userappdata}')));
  if IsSameOrUnder(Upper, RoamingDir) then Exit;
  ProfileDir := Uppercase(NormalizeDir(GetEnv('USERPROFILE')));
  if (ProfileDir <> '') and (Upper = ProfileDir) then Exit;
  Result := True;
end;

function PathsOverlap(A, B: String): Boolean;
var
  UA, UB: String;
begin
  UA := Uppercase(NormalizeDir(A));
  UB := Uppercase(NormalizeDir(B));
  Result := (UA = UB)
    or (Pos(AddBackslash(UA), UB) = 1)
    or (Pos(AddBackslash(UB), UA) = 1);
end;

function ProbeDirWritable(Dir: String): Boolean;
var
  I: Integer;
  Probe: String;
begin
  Result := False;
  if not DirExists(Dir) then Exit;
  for I := 1 to 16 do
  begin
    Probe := AddBackslash(Dir) + '.gizlet-setup-probe-' + GetDateTimeString('yyyymmddhhnnss', '', '') + '-' + IntToStr(I) + '.tmp';
    if FileExists(Probe) or DirExists(Probe) then Continue;
    if SaveStringToFile(Probe, '', False) then
    begin
      DeleteFile(Probe);
      Result := True;
      Exit;
    end;
    Exit;
  end;
end;

function CanWriteDataDir(Dir: String): Boolean;
var
  Cur, Parent: String;
begin
  Result := False;
  Cur := NormalizeDir(Dir);
  if FileExists(Cur) then Exit;
  while (Cur <> '') and (not DirExists(Cur)) do
  begin
    if FileExists(Cur) then Exit;
    Parent := NormalizeDir(ExtractFileDir(Cur));
    if (Parent = '') or (CompareText(Parent, Cur) = 0) then Exit;
    Cur := Parent;
  end;
  Result := ProbeDirWritable(Cur);
end;

function EnsureWritableDataDir(Dir: String): Boolean;
var
  Norm: String;
begin
  Result := False;
  Norm := NormalizeDir(Dir);
  if FileExists(Norm) then Exit;
  if (not DirExists(Norm)) and (not ForceDirectories(Norm)) then Exit;
  Result := ProbeDirWritable(Norm);
end;

procedure InitializeWizard;
var
  Saved, ParamDir: String;
begin
  DataDirPage := CreateInputDirPage(
    wpSelectDir,
    CustomMessage('DataDirTitle'),
    CustomMessage('DataDirSubtitle'),
    CustomMessage('DataDirPrompt'),
    True,
    'Gizlet');
  DataDirPage.Add(CustomMessage('DataDirLabel'));
  HadCustomDataDir := RegQueryStringValue(HKCU, 'Software\Gizlet\Launcher', 'DataDir', Saved) and (Trim(Saved) <> '');
  ParamDir := Trim(ExpandConstant('{param:DATADIR|}'));
  if ParamDir <> '' then
    DataDirPage.Values[0] := NormalizeDir(ParamDir)
  else if HadCustomDataDir then
    DataDirPage.Values[0] := NormalizeDir(Saved)
  else
    DataDirPage.Values[0] := DefaultDataDir;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  AppDir, DataDir: String;
begin
  Result := True;
  if CurPageID = DataDirPage.ID then
  begin
    DataDir := NormalizeDir(DataDirPage.Values[0]);
    AppDir := NormalizeDir(WizardDirValue);
    if not IsValidDataDir(DataDir) then
    begin
      SuppressibleMsgBox(CustomMessage('DataDirInvalid'), mbError, MB_OK, IDOK);
      Result := False;
    end
    else if PathsOverlap(AppDir, DataDir) then
    begin
      SuppressibleMsgBox(CustomMessage('DataDirOverlap'), mbError, MB_OK, IDOK);
      Result := False;
    end
    else if not CanWriteDataDir(DataDir) then
    begin
      SuppressibleMsgBox(CustomMessage('DataDirUnwritable'), mbError, MB_OK, IDOK);
      Result := False;
    end
    else
      DataDirPage.Values[0] := DataDir;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Chosen, Def, AppDir: String;
begin
  Result := '';
  Chosen := NormalizeDir(DataDirPage.Values[0]);
  Def := DefaultDataDir;
  AppDir := NormalizeDir(ExpandConstant('{app}'));
  if PathsOverlap(AppDir, Chosen) then
  begin
    Result := CustomMessage('DataDirOverlap');
    Exit;
  end;
  if CompareText(Chosen, Def) = 0 then Exit;
  if not IsValidDataDir(Chosen) then
    Result := CustomMessage('DataDirInvalid')
  else if not EnsureWritableDataDir(Chosen) then
    Result := CustomMessage('DataDirUnwritable');
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo,
  MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := '';
  if MemoDirInfo <> '' then
    Result := Result + MemoDirInfo + NewLine + NewLine;
  Result := Result + CustomMessage('ReadyDataDir') + NewLine + Space + NormalizeDir(DataDirPage.Values[0]);
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Chosen, Def, AppDir: String;
begin
  if CurStep = ssPostInstall then
  begin
    Chosen := NormalizeDir(DataDirPage.Values[0]);
    Def := DefaultDataDir;
    AppDir := NormalizeDir(ExpandConstant('{app}'));
    if CompareText(Chosen, Def) = 0 then
    begin
      if HadCustomDataDir then
        RegDeleteValue(HKCU, 'Software\Gizlet\Launcher', 'DataDir');
    end
    else if IsValidDataDir(Chosen) and (not PathsOverlap(AppDir, Chosen)) and EnsureWritableDataDir(Chosen) then
    begin
      RegWriteStringValue(HKCU, 'Software\Gizlet\Launcher', 'DataDir', Chosen);
    end;
  end;
end;

{ The Launcher holds this mutex while it runs. An update starts right before the Launcher exits,
  so the installer waits for it instead of asking. }
function WaitForLauncher(Seconds: Integer): Boolean;
var
  I: Integer;
begin
  for I := 1 to Seconds * 4 do
  begin
    if not CheckForMutexes('Local\GizletLauncher') then
    begin
      Result := True;
      Exit;
    end;
    Sleep(250);
  end;
  Result := not CheckForMutexes('Local\GizletLauncher');
end;

function InitializeSetup: Boolean;
begin
  Result := WaitForLauncher(30);
  if not Result then
    SuppressibleMsgBox(CustomMessage('StillRunning'), mbError, MB_OK, IDOK);
end;

function InitializeUninstall: Boolean;
begin
  Result := WaitForLauncher(5);
  if not Result then
    MsgBox(CustomMessage('StillRunning'), mbError, MB_OK);
end;

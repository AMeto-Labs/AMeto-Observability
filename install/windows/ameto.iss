; ─────────────────────────────────────────────────────────────────────────────
;  Ameto — Windows installer (Inno Setup)
;
;  Builds a native setup.exe that deploys the self-contained Ameto server as a
;  Windows Service. One script drives both architectures; the caller picks the
;  target via /DArch and points /DSourceDir at the matching `dotnet publish`
;  output, a folder of files that prepare-setup.ps1 has been over:
;
;    ISCC /DArch=x64 /DAppVersion=1.0.1 /DSourceDir=..\..\out\x64 ameto.iss
;    ISCC /DArch=x86 /DAppVersion=1.0.1 /DSourceDir=..\..\out\x86 ameto.iss
;
;  Or just run install\windows\build-installer.ps1 which publishes + compiles both.
;
;  WHERE THE PROGRAM IS. Some four hundred files cannot take the place of four hundred others in one
;  step, and a service that starts on a mixture of two versions may do anything. So
;
;    Ameto\Ameto.Server.exe   a launcher of 70 KB: it names the folder of the server it starts
;    Ameto\config.yml         the user's
;    Ameto\program-a\         the server, and ...
;    Ameto\program-b\         ... the one an upgrade has put beside it
;
;  An upgrade fills the folder that is not in use while the old server runs, and then one rename puts the
;  new launcher in the place of the old one. Cut short before it, by a full disk or a kill, the old
;  version is there whole; after it, the new one. The folder that is out of use is removed file by file,
;  by the list that came with it (program.txt): what else anyone keeps in the install stays.
; ─────────────────────────────────────────────────────────────────────────────

#ifndef AppVersion
  #define AppVersion "1.0.1"
#endif

#ifndef Arch
  #define Arch "x64"
#endif

; Publish output for {#Arch}; relative to this .iss file (install\windows).
#ifndef SourceDir
  #define SourceDir "..\..\out\" + Arch
#endif

; VersionInfoVersion must be a plain numeric x.x.x.x — strip a leading "v" so a
; git tag like v0.1.0 still compiles (AppVersion keeps the display form).
#if Copy(AppVersion, 1, 1) == "v"
  #define VersionInfo Copy(AppVersion, 2, Len(AppVersion) - 1)
#else
  #define VersionInfo AppVersion
#endif

#define AppName        "Ameto"
#define AppPublisher   "AMeto Observability"
#define AppURL         "https://github.com/AMeto-Observability/AMeto-Observability"
#define ServiceName    "Ameto"
#define ServiceDisplay "Ameto Server"
#define ExeName        "Ameto.Server.exe"
#define FolderA        "program-a"
#define FolderB        "program-b"
#define StartTries     4

[Setup]
; A stable AppId keeps upgrades/uninstall pointing at the same install across
; versions. Do NOT change it once shipped. Same product for x86/x64 (only one
; can be installed at a time on a given machine).
AppId={{7B2A5F4C-9E1D-4A6B-8C3E-2F0A1B7D4E90}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}
VersionInfoVersion={#VersionInfo}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; Always show the install-location page. On an upgrade Inno pre-fills it with
; the EXISTING install directory (UsePreviousAppDir default), so the user sees
; where Ameto lives instead of the page being silently skipped.
DisableDirPage=no
UninstallDisplayName={#ServiceDisplay} {#AppVersion} ({#Arch})
UninstallDisplayIcon={app}\ameto.ico
OutputDir=Output
OutputBaseFilename=ameto-{#AppVersion}-setup-{#Arch}
SetupIconFile=assets\ameto.ico
WizardStyle=modern
; Branding: logo on white (the modern wizard's page background) — top-right on
; every page, and the large image on the Welcome/Finished pages.
WizardSmallImageFile=assets\wizard-small.png
WizardImageFile=assets\wizard-large.png
Compression=lzma2/max
SolidCompression=yes
; Program Files + service registration both require elevation.
PrivilegesRequired=admin
; One setup at a time: two would fill the same folder, as where somebody runs setup.exe while an update from
; Settings is at work. Global: that one runs in the session of the services. A silent second one ends with code 1.
SetupMutex=AmetoSetup,Global\AmetoSetup
; .NET 11 supports Windows 10 1607+ / Server 2016+.
MinVersion=10.0.14393

#if Arch == "x64"
; 64-bit build: refuse to run on 32-bit Windows and install into the real
; Program Files (not the WOW64 x86 folder). "x64compatible" also covers ARM64
; Windows running the x64 binary under emulation.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
; The x86 build sets neither, so it installs into Program Files (x86) and runs
; on both 32- and 64-bit Windows.

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"

[Files]
; The list first: what an installation that was killed has left in the folder, the next one finds by it.
Source: "{#SourceDir}\program.txt"; DestDir: "{code:ProgramFolder}"; Flags: ignoreversion
; Everything from the publish output EXCEPT config.yml — the user's config is
; generated/preserved in code so an upgrade never clobbers a customised port.
Source: "{#SourceDir}\*"; DestDir: "{code:ProgramFolder}"; \
    Excludes: "\config.yml,\program.txt,\{#ExeName},\launcher-*.exe"; \
    Flags: recursesubdirs createallsubdirs ignoreversion
; Branding icon kept beside the app — referenced by UninstallDisplayIcon so the
; logo shows in Apps & features / Programs and Features.
Source: "assets\ameto.ico"; DestDir: "{app}"; Flags: ignoreversion
; The launcher last, when all it starts is there. SwitchProgram takes it to its place.
Source: "{#SourceDir}\launcher-{#FolderA}.exe"; DestDir: "{code:ProgramFolder}"; DestName: "launcher.exe"; \
    Flags: ignoreversion; Check: Fills('{#FolderA}'); AfterInstall: SwitchProgram
Source: "{#SourceDir}\launcher-{#FolderB}.exe"; DestDir: "{code:ProgramFolder}"; DestName: "launcher.exe"; \
    Flags: ignoreversion; Check: Fills('{#FolderB}'); AfterInstall: SwitchProgram
; And where it could not: Inno's own way with a file that is in use. It tells, or on a silent run gives up, and takes
; back all that is above. An exception in SwitchProgram would not do it: Inno goes on after one.
Source: "{#SourceDir}\launcher-{#FolderA}.exe"; DestDir: "{app}"; DestName: "{#ExeName}"; \
    Flags: ignoreversion; Check: SwitchFailed and Fills('{#FolderA}')
Source: "{#SourceDir}\launcher-{#FolderB}.exe"; DestDir: "{app}"; DestName: "{#ExeName}"; \
    Flags: ignoreversion; Check: SwitchFailed and Fills('{#FolderB}')

[UninstallDelete]
; SwitchProgram puts it there, so the uninstaller does not know it by itself.
Type: files; Name: "{app}\{#ExeName}"

[Icons]
; Internet shortcut to the local web UI (port is chosen on the wizard page).
Name: "{group}\Ameto Web UI"; Filename: "http://localhost:{code:GetPort}"
Name: "{group}\Ameto data folder"; Filename: "{code:GetDataDir}"
Name: "{group}\Uninstall Ameto"; Filename: "{uninstallexe}"

[Run]
; Offer to open the UI once the service is up.
Filename: "http://localhost:{code:GetPort}"; Description: "Open Ameto in your browser"; \
    Flags: postinstall shellexec skipifsilent nowait

[Code]
const
  DataSubDir = 'Ameto\data';   // relative to {commonappdata} = C:\ProgramData
  // Inno's own uninstall key for our AppId — used to detect an existing install
  // and locate its config.yml before the wizard shows.
  UninstKey  = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7B2A5F4C-9E1D-4A6B-8C3E-2F0A1B7D4E90}_is1';
  ServiceKey = 'SYSTEM\CurrentControlSet\Services\{#ServiceName}';
  MachineKey = 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment';
  // Newline for the generated config.yml. Kept global because Inno Pascal Script
  // has no local const sections; a leading #13#10 on a code line would also be
  // misread by the ISPP preprocessor as a directive, so we reference NL instead.
  NL = #13#10;
  NotStartedCode  = 10;        // Inno has 1 to 8 for itself
  MaxLauncherSize = 1048576;   // the server as one file, as setup installed it up to 1.1.1, has 100 times that

var
  PortPage:      TInputQueryWizardPage;
  DataDirPage:   TInputDirWizardPage;
  UninstDataDir: String;   // resolved in InitializeUninstall for the uninstall prompt
  UninstConfig:  String;   // the config.yml the server reads, resolved there too
  Stopped:       Boolean;  // the service ran, and setup has stopped it
  PrevConfig:     String;  // the config.yml the server goes on with ('' on a fresh install)
  DetectedFor:    String;  // the program folder that was looked up
  PrevPort:       String;  // port parsed from the existing config.yml ('' if unknown)
  PrevDataDir:    String;  // data dir of the existing install ('' if unknown)
  LoginNote:      String;  // what to sign in with, for the Finished page ('' on a silent run)
  NewFolder:      String;  // the one of the two that this setup fills
  NotSwitched:    Boolean; // the launcher could not take the place of the old one
  WasOneFile:     Boolean; // the server was one file, with its pages and two libraries beside it
  Ended:          Boolean; // setup has come to its last step
  NotStarted:     Boolean; // all is in its place, and the service does not run

function IsValidPort(const S: String): Boolean;
var
  N, I: Integer;
begin
  Result := False;
  if (Length(S) = 0) or (Length(S) > 5) then Exit;
  for I := 1 to Length(S) do
    if (S[I] < '0') or (S[I] > '9') then Exit;
  N := StrToIntDef(S, -1);
  Result := (N >= 1) and (N <= 65535);
end;

{ ── Existing-install detection (upgrade path) ─────────────────────────────── }

{ The folder the service runs Ameto.Server.exe from, and what its command line has after the program.
  Both empty where there is no service, or it runs something else. }
procedure ReadService(var Dir, Args: String);
var
  Line: String;
  P: Integer;
begin
  Dir  := '';
  Args := '';
  if not RegQueryStringValue(HKLM, ServiceKey, 'ImagePath', Line) then Exit;
  Line := Trim(Line);
  if Copy(Line, 1, 1) = '"' then Delete(Line, 1, 1);
  P := Pos(Lowercase('\{#ExeName}'), Lowercase(Line));
  if (P = 0) or (Pos('"', Copy(Line, 1, P)) > 0) then Exit;
  Dir  := Copy(Line, 1, P - 1);
  Args := Copy(Line, P + Length('\{#ExeName}'), Length(Line));
  if Copy(Args, 1, 1) = '"' then Delete(Args, 1, 1);
end;

{ It need not be a folder of this setup: install.ps1 takes any. }
function ServiceDir: String;
var
  Args: String;
begin
  ReadService(Result, Args);
end;

{ Ameto__<Key> of the service, else of the machine. }
function EnvironmentValue(const Key: String): String;
var
  Name, Rest, Line: String;
  P: Integer;
begin
  Result := '';
  Name   := 'Ameto__' + Key;
  if RegQueryMultiStringValue(HKLM, ServiceKey, 'Environment', Rest) then
    while Rest <> '' do
    begin
      P    := Pos(#0, Rest + #0);
      Line := Copy(Rest, 1, P - 1);
      Delete(Rest, 1, P);
      if CompareText(Copy(Line, 1, Length(Name) + 1), Name + '=') = 0 then
        Result := Copy(Line, Length(Name) + 2, Length(Line));
    end;
  if (Result = '') and RegQueryStringValue(HKLM, MachineKey, Name, Result) and (Pos('%', Result) > 0) then
    Result := GetEnv(Name);   { Windows has expanded it there. }
end;

{ The text between the quote a YAML value begins with and its closing one. }
function Unquoted(const S: String): String;
var
  I: Integer;
begin
  Result := '';
  I := 2;
  while I <= Length(S) do
  begin
    if S[I] = S[1] then
    begin
      { '' inside single quotes is one quote. }
      if (S[1] <> '''') or (I = Length(S)) or (S[I + 1] <> '''') then Exit;
      I := I + 1;
    end;
    Result := Result + S[I];
    I := I + 1;
  end;
end;

{ Reads `Key: value` from a YAML file (first match, comments and quotes stripped).
  Good enough for the flat scalars the installers themselves write. }
function TryReadYamlValue(const Path, Key: String; var Value: String): Boolean;
var
  Lines: TArrayOfString;
  I, P: Integer;
  L: String;
begin
  Result := False;
  if not LoadStringsFromFile(Path, Lines) then Exit;
  for I := 0 to GetArrayLength(Lines) - 1 do
  begin
    L := Trim(Lines[I]);
    if Pos(Key + ':', L) = 1 then
    begin
      L := Trim(Copy(L, Length(Key) + 2, Length(L)));
      if (L <> '') and ((L[1] = '"') or (L[1] = '''')) then
        L := Unquoted(L)
      else
      begin
        P := Pos(' #', ' ' + L);
        if P > 0 then L := Trim(Copy(L, 1, P - 1));
      end;
      Value  := L;
      Result := L <> '';
      Exit;
    end;
  end;
end;

{ Replaces the value of `Key:` in-place, preserving indentation and the rest of
  the file — an upgrade must never clobber a hand-edited config. A key that is not there comes first under `Ameto:`.
  The server reads the file as UTF-8. }
procedure UpdateYamlValue(const Path, Key, Value: String);
var
  Lines: TArrayOfString;
  I, J, P: Integer;
begin
  if not LoadStringsFromFile(Path, Lines) then Exit;
  for I := 0 to GetArrayLength(Lines) - 1 do
    if Pos(Key + ':', Trim(Lines[I])) = 1 then
    begin
      P := Pos(Key, Lines[I]);
      Lines[I] := Copy(Lines[I], 1, P - 1) + Key + ': ' + Value;
      SaveStringsToUTF8FileWithoutBOM(Path, Lines, False);
      Exit;
    end;
  for I := 0 to GetArrayLength(Lines) - 1 do
    if Pos('Ameto:', Lines[I]) = 1 then
    begin
      SetArrayLength(Lines, GetArrayLength(Lines) + 1);
      for J := GetArrayLength(Lines) - 1 downto I + 2 do Lines[J] := Lines[J - 1];
      Lines[I + 1] := '  ' + Key + ': ' + Value;
      SaveStringsToUTF8FileWithoutBOM(Path, Lines, False);
      Exit;
    end;
end;

{ A folder as it can stand in config.yml. Plain scalars keep backslashes literal, but forward slashes
  read cleaner and are what the Linux/PS installers write. }
function YamlPath(const Folder: String): String;
begin
  Result := Folder;
  StringChangeEx(Result, '\', '/', True);
  if (Pos(' #', Result) > 0) or (Pos('''', Result) > 0) then
  begin
    StringChangeEx(Result, '''', '''''', True);
    Result := '''' + Result + '''';
  end;
end;

{ What the server reads: config.yml, and over it the environment, as in Program.cs. }
function TryReadSetting(const ConfigPath, Key: String; var Value: String): Boolean;
begin
  Value  := EnvironmentValue(Key);
  Result := (Value <> '') or TryReadYamlValue(ConfigPath, Key, Value);
end;

{ The data folder as the server takes it. A relative one counts from the system folder, where Windows
  starts a service. Fallback where nothing names it. }
function ServerDataDir(const ConfigPath, Fallback: String): String;
begin
  if not TryReadSetting(ConfigPath, 'DataDirectory', Result) then
  begin
    Result := Fallback;
    Exit;
  end;
  StringChangeEx(Result, '/', '\', True);
  if ExtractFileDrive(Result) = '' then Result := AddBackslash(ExpandConstant('{sys}')) + Result;
  Result := RemoveBackslashUnlessRoot(ExpandFileName(Result));
end;

{ The config.yml of a folder, where there is one. }
function ConfigIn(const Folder: String): String;
begin
  Result := '';
  if Folder <> '' then Result := AddBackslash(Folder) + 'config.yml';
  if not FileExists(Result) then Result := '';
end;

{ What the environment of the service names goes with the service. config.yml says it from then on, for a later
  installation. }
procedure KeepSettings;
var
  Port: String;
begin
  if EnvironmentValue('DataDirectory') <> '' then UpdateYamlValue(UninstConfig, 'DataDirectory', YamlPath(UninstDataDir));
  Port := EnvironmentValue('HttpPort');
  if IsValidPort(Port) then UpdateYamlValue(UninstConfig, 'HttpPort', Port);
end;

procedure DetectPreviousInstall;
var
  S: String;
begin
  PrevPort    := '';
  PrevDataDir := '';

  { A config.yml in the chosen folder is the one the server will read. It can be there with nothing
    in the registry: from install.ps1, or left by an uninstall that kept the data. Where there is none,
    the server takes along the one it has now. }
  PrevConfig := ConfigIn(WizardDirValue);
  if PrevConfig = '' then PrevConfig := ConfigIn(ServiceDir);
  if (PrevConfig = '') and RegQueryStringValue(HKLM, UninstKey, 'InstallLocation', S) then PrevConfig := ConfigIn(S);

  if TryReadSetting(PrevConfig, 'HttpPort', S) and IsValidPort(S) then PrevPort := S;

  { Data dir marker written by every install (also covers custom locations). What the server reads goes
    before it: config.yml may have been edited since. }
  RegQueryStringValue(HKLM, 'Software\Ameto', 'DataDirectory', PrevDataDir);
  PrevDataDir := ServerDataDir(PrevConfig, PrevDataDir);
end;

{ ── Wizard: ask for the HTTP port + data directory ────────────────────────── }
procedure FillFromPreviousInstall;
begin
  DetectPreviousInstall;
  DetectedFor := WizardDirValue;

  if PrevPort <> '' then
    PortPage.Values[0] := PrevPort
  else
    PortPage.Values[0] := '5341';

  if PrevDataDir <> '' then
    DataDirPage.Values[0] := PrevDataDir
  else
    DataDirPage.Values[0] := ExpandConstant('{commonappdata}\' + DataSubDir);
end;

procedure InitializeWizard;
var
  PortHint, Dir: String;
begin
  { The service goes on where it is: an update from the Settings page runs silently, and its files have
    to land where the service takes them from. Before the folder of an earlier setup, which the service
    may have left since. }
  Dir := ServiceDir;
  if (ExpandConstant('{param:DIR|}') = '') and (Dir <> '') and FileExists(Dir + '\{#ExeName}') then
    WizardForm.DirEdit.Text := Dir;

  DetectPreviousInstall;

  PortHint := 'The web UI and the ingestion / OTLP API are served over this single HTTP port. ';
  if PrevPort <> '' then
    PortHint := PortHint + 'Pre-filled with the CURRENT setting of the installed server — ' +
                           'change it here and the upgrade updates config.yml for you.'
  else
    PortHint := PortHint + 'Leave the default unless it clashes with another service, then click Next.';

  PortPage := CreateInputQueryPage(wpSelectDir,
    'Server configuration',
    'On which port should Ameto listen?',
    PortHint);
  PortPage.Add('HTTP port:', False);

  { Where to store logs/metrics/traces + Ameto.db. Kept separate from the program
    files (Program Files) so upgrades never touch it. On an upgrade the page is
    pre-filled with the data folder the installed server already uses. }
  DataDirPage := CreateInputDirPage(PortPage.ID,
    'Data location',
    'Where should Ameto store its data?',
    'Logs, metrics, traces and the SQLite database (Ameto.db) are written to this ' +
    'folder. It is preserved across upgrades; the uninstaller asks before deleting it.',
    False, '');
  DataDirPage.Add('Data folder:');
  FillFromPreviousInstall;
end;

{ The server does not ask config.yml for what the environment names: another value here would change nothing. }
function EnvironmentAllows(const Key, Chosen, Current: String): Boolean;
begin
  Result := (EnvironmentValue(Key) = '') or (CompareText(Chosen, Current) = 0);
  if not Result then
    MsgBox('Ameto__' + Key + ' is set in the environment of the service or of Windows and goes before this page.' + NL + NL +
           'Change it there, or leave ' + Current + ' here.', mbError, MB_OK);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  { Another program folder can hold another config.yml. }
  if (CurPageID = wpSelectDir) and (CompareText(WizardDirValue, DetectedFor) <> 0) then
    FillFromPreviousInstall;
  if (CurPageID = PortPage.ID) and (not IsValidPort(Trim(PortPage.Values[0]))) then
  begin
    MsgBox('Please enter a valid TCP port (1-65535).', mbError, MB_OK);
    Result := False;
  end
  else if CurPageID = PortPage.ID then
    Result := EnvironmentAllows('HttpPort', Trim(PortPage.Values[0]), PrevPort)
  else if CurPageID = DataDirPage.ID then
    Result := EnvironmentAllows('DataDirectory', RemoveBackslashUnlessRoot(Trim(DataDirPage.Values[0])), PrevDataDir);
end;

// Exposed to [Icons]/[Run] as code:GetPort / code:GetDataDir.
function GetPort(Param: String): String;
begin
  Result := Trim(PortPage.Values[0]);
  if not IsValidPort(Result) then Result := '5341';
end;

function GetDataDir(Param: String): String;
begin
  { The page default is set in InitializeWizard, so this is valid even in a
    /SILENT install where the page never shows. }
  Result := Trim(DataDirPage.Values[0]);
  if Result = '' then
    Result := ExpandConstant('{commonappdata}\' + DataSubDir);
end;

{ ── sc.exe / net.exe helpers ──────────────────────────────────────────────── }
function RunHidden(const Exe, Params: String): Integer;
begin
  if not Exec(Exe, Params, '', SW_HIDE, ewWaitUntilTerminated, Result) then
    Result := -1;
end;

function ServiceExists: Boolean;
var
  Code: Integer;
begin
  { sc query returns 1060 (ERROR_SERVICE_DOES_NOT_EXIST) when absent, 0 when present. }
  Code := RunHidden(ExpandConstant('{sys}\sc.exe'), 'query {#ServiceName}');
  Result := (Code = 0);
end;

procedure StopService;
begin
  { net stop blocks until the service has actually stopped, so the .exe is
    unlocked before we overwrite it. Ignore failures (already stopped/absent). }
  Stopped := RunHidden(ExpandConstant('{sys}\net.exe'), 'stop {#ServiceName}') = 0;
  Sleep(1500);
end;

function ServiceRuns: Boolean;
begin
  { 0 from a service that runs, 1062 (ERROR_SERVICE_NOT_ACTIVE) or 1061 from one that does not, or not yet. }
  Result := RunHidden(ExpandConstant('{sys}\sc.exe'), 'interrogate {#ServiceName}') = 0;
end;

{ Whether the service runs then. Windows gives it 30 s to report, and a new version starts from some four hundred files
  that are new to the machine: where a scanner looks at each, that may be too short. The next start finds them read, and
  nobody but setup would try it: the failure actions of the service are for one that has run. }
function StartService: Boolean;
var
  Attempt, Code: Integer;
begin
  Stopped := False;
  for Attempt := 1 to {#StartTries} do
  begin
    if Attempt > 1 then Sleep(3000);
    Code   := RunHidden(ExpandConstant('{sys}\net.exe'), 'start {#ServiceName}');
    Result := ServiceRuns;
    if Result then Exit;
    Log(Format('The service {#ServiceName} did not start, try %d of %d: net start ended with %d', [Attempt, {#StartTries}, Code]));
  end;
end;

{ ── The two folders of the program (see the top of this file) ─────────────── }
function MoveFileEx(Existing, New: String; Flags: LongWord): Boolean;
  external 'MoveFileExW@kernel32.dll stdcall';

{ Whether Ameto.Server.exe is the server of 1.1.1 and earlier or of the zip, which is one file. The size is the one in
  the folder's own entry: a file that somebody holds cannot be opened to ask. }
function IsOneFile: Boolean;
var
  Found: TFindRec;
begin
  Result := False;
  if not FindFirst(ExpandConstant('{app}\{#ExeName}'), Found) then Exit;
  Result := (Found.SizeHigh > 0) or (Found.SizeLow > MaxLauncherSize);
  FindClose(Found);
end;

{ The one of the two folders that Ameto.Server.exe starts the server from, in the words of the launcher itself. Empty
  where there is no launcher, or the server is one file or beside it, as after install.ps1. False where a launcher is
  there and does not tell, because somebody holds it or it is damaged: the server may run from either folder then, and
  neither may be touched. }
function FolderInUse(var Folder: String): Boolean;
var
  Launcher: AnsiString;
  Attempt: Integer;
begin
  Result := True;
  Folder := '';
  if not FileExists(ExpandConstant('{app}\{#ExeName}')) or IsOneFile then Exit;
  { A scanner may hold it for a moment. }
  for Attempt := 1 to 10 do
  begin
    if LoadStringFromLockedFile(ExpandConstant('{app}\{#ExeName}'), Launcher) and (Pos('Ameto.Server.dll', Launcher) > 0) then
    begin
      if Pos('{#FolderA}\Ameto.Server.dll', Launcher) > 0 then Folder := '{#FolderA}';
      if Pos('{#FolderB}\Ameto.Server.dll', Launcher) > 0 then Folder := '{#FolderB}';
      Exit;
    end;
    Sleep(500);
  end;
  Result := False;
end;

function ProgramFolder(Param: String): String;
begin
  Result := ExpandConstant('{app}\') + NewFolder;
end;

function Fills(Folder: String): Boolean;
begin
  Result := Folder = NewFolder;
end;

{ Asked before the installation as well, when setup looks for programs that hold its files: it must not find the
  server then, and stop it for all the time of the copying. }
function SwitchFailed: Boolean;
begin
  Result := NotSwitched;
end;

{ Removes from Folder the files that List names, and the directories that are empty then. OneFile: only what the
  server as one file had beside it. }
procedure RemoveProgram(const List, Folder: String; OneFile: Boolean);
var
  Files: TArrayOfString;
  I: Integer;
  Path: String;
begin
  if not LoadStringsFromFile(List, Files) then Exit;
  for I := 0 to GetArrayLength(Files) - 1 do
  begin
    Path := Files[I];
    if (Path = '') or (Pos('..', Path) > 0) or (Pos(':', Path) > 0) then Continue;
    if OneFile and (Pos('wwwroot\', Path) <> 1) and (Path <> 'e_sqlite3.dll') and (Path <> 'aspnetcorev2_inprocess.dll') and
       (Path <> 'Ameto.Server.staticwebassets.endpoints.json') then Continue;
    Path := AddBackslash(Folder) + Path;
    DeleteFile(Path);
    Path := ExtractFileDir(Path);
    while (Length(Path) > Length(Folder)) and RemoveDir(Path) do Path := ExtractFileDir(Path);
  end;
end;

{ One of the two folders, which is not in use. }
procedure RemoveFolder(const Folder: String);
var
  Path: String;
begin
  Path := ExpandConstant('{app}\') + Folder;
  RemoveProgram(Path + '\program.txt', Path, False);
  { The names Inno gives a file while it unpacks it: of a setup that was killed. }
  DelTree(Path + '\is-*.tmp', False, True, False);
  DeleteFile(Path + '\launcher.exe');
  DeleteFile(Path + '\program.txt');
  RemoveDir(Path);
end;

{ The server runs on while the new one is put beside it. }
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  InUse: String;
begin
  Result := '';
  if not FolderInUse(InUse) then
  begin
    Result := 'Setup cannot read ' + ExpandConstant('{app}\{#ExeName}') + ', which names the folder the server runs from. ' +
      'Nothing was changed. Close the program that holds this file and run Setup again. If the file is damaged, stop ' +
      'the service {#ServiceName}, delete the file and run Setup again.';
    Exit;
  end;
  if InUse = '{#FolderA}' then NewFolder := '{#FolderB}' else NewFolder := '{#FolderA}';
  WasOneFile := IsOneFile;
  { Of an upgrade that was killed, or of one before the last that could not remove it. }
  RemoveFolder(NewFolder);
end;

{ The new version takes the place of the old one: all its files are there, and this is one rename. }
procedure SwitchProgram;
var
  Attempt: Integer;
begin
  if ServiceExists then StopService;
  { The process may outlive its service by a little, and a scanner may hold the file. }
  for Attempt := 1 to 20 do
  begin
    { 1 + 8: in the place of the file that is there, and on the disk when it returns. }
    if MoveFileEx(ProgramFolder('') + '\launcher.exe', ExpandConstant('{app}\{#ExeName}'), 1 + 8) then Exit;
    Sleep(500);
  end;
  Log('{#ExeName} could not be replaced: ' + SysErrorMessage(DLLGetLastError));
  NotSwitched := True;
end;

{ What is of the version before: its folder, or what the server as one file had beside it. Not where that version is
  still the one that runs: somebody has told setup to go on without the launcher. And its folder only once the new one
  runs; else the next setup removes it. }
procedure RemoveOldProgram;
var
  InUse: String;
begin
  if not FolderInUse(InUse) or (InUse <> NewFolder) then Exit;
  if WasOneFile then RemoveProgram(ProgramFolder('') + '\program.txt', ExpandConstant('{app}'), True);
  if NotStarted then
    Log('The new version does not run, so the folder of the one before stays.')
  else if NewFolder = '{#FolderA}' then RemoveFolder('{#FolderB}') else RemoveFolder('{#FolderA}');
end;

{ Setup that ends before its last step, as on a file it cannot replace, leaves no stopped server behind. And the server
  of 1.1.1 and earlier, where it has started this setup from Settings, waits to be stopped: until then it takes the
  update to be at work, and offers no other. Setup stopped it always then, so it is started anew here too. }
procedure DeinitializeSetup;
begin
  if WasOneFile and not Ended and not Stopped and WizardSilent and ServiceExists then StopService;
  if Stopped then StartService;
end;

{ ── Generate config.yml only when absent (preserve user edits on upgrade) ──── }
procedure WriteDefaultConfig(const Path, Port, DataDir: String);
var
  Yaml: String;
begin
  Yaml :=
    'Ameto:' + NL +
    '  NodeId: 0' + NL +
    '  DataDirectory: ' + YamlPath(DataDir) + NL +
    '  HttpPort: ' + Port + NL +
    NL +
    '  SslCertPath: ""' + NL +
    '  SslCertPassword: ""' + NL +
    NL +
    '  # How much of this machine the server may take. 0 = no limit; restart the service after a change.' + NL +
    '  Limits:' + NL +
    '    CpuCores: 0              # logical processors' + NL +
    '    MemoryMB: 0              # megabytes (2 GB = 2048), 512 or more' + NL +
    NL +
    '  RamTargetPercent: 75' + NL +
    NL +
    '  HotTier:' + NL +
    '    MaxSizeBytes: 67108864   # 64 MB' + NL +
    '    MaxAge: "00:05:00"' + NL +
    '    FlushConcurrency: 0      # 0 = auto (cores/2, 2-8). Lower = less RAM, higher = more throughput' + NL +
    NL +
    '  Indexing:' + NL +
    '    MaxPropertyFlattenDepth: 5' + NL +
    NL +
    '  Retention:' + NL +
    '    VerboseDays: 3' + NL +
    '    DebugDays: 3' + NL +
    '    InformationDays: 90' + NL +
    '    WarningDays: 90' + NL +
    '    ErrorDays: 90' + NL +
    '    FatalDays: 90' + NL +
    NL +
    '  Replication:' + NL +
    '    Enabled: false' + NL +
    '    SeedNodes: []' + NL;
  SaveStringToFile(Path, Utf8Encode(Yaml), False);
end;

{ ── What to sign in with ──────────────────────────────────────────────────── }

{ The server makes admin's password only where it has no accounts yet, and setup
  may run over an install that has them. Its log says which it was, before the
  line that it is listening. Since: when the service was started, as the log
  writes a time. }
function ReadLoginNote(const LogDir, Since: String): String;
var
  Lines: TArrayOfString;
  LogFile, L: String;
  I, Attempt: Integer;
  Made, Chosen, OldDefault, Listening: Boolean;
begin
  Made := False;  Chosen := False;  OldDefault := False;  Listening := False;
  for Attempt := 1 to 20 do
  begin
    LogFile := LogDir + 'ameto-' + GetDateTimeString('yyyymmdd', #0, #0) + '.log';
    { The server holds the file open. }
    if LoadStringsFromLockedFile(LogFile, Lines) then
      for I := 0 to GetArrayLength(Lines) - 1 do
      begin
        L := Lines[I];
        if CompareStr(Copy(L, 1, Length(Since)), Since) < 0 then Continue;
        if Pos('RANDOM password', L) > 0 then Made := True;
        if Pos('from Ameto:Auth:AdminPassword', L) > 0 then Chosen := True;
        if Pos('default password (123123)', L) > 0 then OldDefault := True;
        if Pos('Listening on:', L) > 0 then Listening := True;
      end;
    if Listening then Break;
    Sleep(1000);
  end;

  if Made then
    Result := 'Sign in as admin. The password was made for this installation and is in the log, ' +
              'in the last line with "RANDOM password":' + NL + LogFile
  else if Chosen then
    Result := 'Sign in as admin, with the password set in Ameto:Auth:AdminPassword.'
  else if OldDefault then
    Result := 'The admin account still has the old default password, 123123. Change it now, under Settings > Users.'
  else if Listening then
    Result := 'Sign in as before: the accounts and passwords are kept.'
  else
    Result := 'The log does not show the start of the server yet. A new installation makes a password for ' +
              'admin as it starts, and writes it to the log, in a line with "RANDOM password":' + NL + LogFile;
end;

{ For who runs setup without its windows: all is installed, and the server is down. }
function GetCustomSetupExitCode: Integer;
begin
  Result := 0;
  if NotStarted then Result := NotStartedCode;
end;

procedure CurPageChanged(CurPageID: Integer);
var
  Grown: Integer;
begin
  if (CurPageID <> wpFinished) or (LoginNote = '') then Exit;
  WizardForm.FinishedLabel.Caption := WizardForm.FinishedLabel.Caption + NL + LoginNote;
  Grown := WizardForm.FinishedLabel.AdjustHeight;
  WizardForm.RunList.Top    := WizardForm.RunList.Top + Grown;
  WizardForm.RunList.Height := WizardForm.RunList.Height - Grown;
end;

{ ── Register + start the service after files are in place ─────────────────── }
procedure CurStepChanged(CurStep: TSetupStep);
var
  DataDir, ConfigPath, ExePath, Port, BinPath, StartedAt, OldDir, Args: String;
begin
  if CurStep <> ssPostInstall then Exit;
  Ended      := True;

  Port       := GetPort('');
  DataDir    := GetDataDir('');
  ExePath    := ExpandConstant('{app}\{#ExeName}');
  ConfigPath := ExpandConstant('{app}\config.yml');

  { Create the chosen data directory (default or user-picked). }
  ForceDirectories(DataDir);

  { Remember it so the uninstaller can locate a non-default path. Written via code
    (not [Registry]) so InitializeUninstall reads it back from the same view. }
  RegWriteStringValue(HKLM, 'Software\Ameto', 'DataDirectory', DataDir);

  { Grant the NetworkService account (the service identity, SID S-1-5-20 — using
    the SID keeps this locale-independent) modify rights on the data tree. }
  RunHidden(ExpandConstant('{sys}\icacls.exe'),
    '"' + DataDir + '" /grant *S-1-5-20:(OI)(CI)M /T /C /Q');

  { config.yml: full defaults on a fresh install. On an upgrade the file is kept,
    or taken along from the folder the server had it in, and only the values the
    user actually changed on the wizard pages are patched in-place (indentation
    and every other hand-edited key survive). The guards against the DETECTED previous values also make a silent self-update
    (/VERYSILENT from Settings → Updates) a strict no-op for the config. }
  if not FileExists(ConfigPath) and (PrevConfig <> '') then
    FileCopy(PrevConfig, ConfigPath, True);
  if not FileExists(ConfigPath) then
    WriteDefaultConfig(ConfigPath, Port, DataDir)
  else
  begin
    if (PrevPort <> '') and (Port <> PrevPort) then
      UpdateYamlValue(ConfigPath, 'HttpPort', Port);
    if (PrevDataDir <> '') and (CompareText(DataDir, PrevDataDir) <> 0) then
      { Point the server at the new folder; the old data stays where it was. }
      UpdateYamlValue(ConfigPath, 'DataDirectory', YamlPath(DataDir));
  end;

  { Create the service if it doesn't exist yet. The binPath is quoted INSIDE the
    stored ImagePath (\" ... \") so a path with spaces isn't vulnerable to the
    unquoted-service-path hijack.
    The service runs as LocalSystem (sc default): the in-app self-update has the
    SERVICE launch the downloaded installer, and only LocalSystem can start an
    admin-manifested setup.exe silently — NetworkService gets ERROR_ELEVATION_
    REQUIRED and a service can never show a UAC prompt. }
  if not ServiceExists then
  begin
    BinPath := '"\"' + ExePath + '\""';
    RunHidden(ExpandConstant('{sys}\sc.exe'),
      'create {#ServiceName} binPath= ' + BinPath +
      ' start= auto DisplayName= "{#ServiceDisplay}"');
    RunHidden(ExpandConstant('{sys}\sc.exe'),
      'description {#ServiceName} "High-performance self-hosted structured log server (Ameto)"');
    { Auto-restart on crash: 5 s delay, reset the failure counter after a day. }
    RunHidden(ExpandConstant('{sys}\sc.exe'),
      'failure {#ServiceName} reset= 86400 actions= restart/5000/restart/5000/restart/5000');
  end
  else
  begin
    { Another folder was chosen than the service runs from: without this it would go on with the old
      program. What its command line has besides the program stays. }
    ReadService(OldDir, Args);
    if (OldDir <> '') and (CompareText(OldDir, ExpandConstant('{app}')) <> 0) then
    begin
      StringChangeEx(Args, '"', '\"', True);
      RunHidden(ExpandConstant('{sys}\sc.exe'), 'config {#ServiceName} binPath= "\"' + ExePath + '\"' + Args + '"');
    end;
    { Migrate older installs that ran as NetworkService (see comment above). }
    RunHidden(ExpandConstant('{sys}\sc.exe'), 'config {#ServiceName} obj= LocalSystem');
  end;

  { Trim RAM after ingest bursts: with ConserveMemory the GC compacts and returns
    the ballooned heap to the OS instead of keeping it committed until the next
    gen2. Same knob the Docker image sets via ENV; the SCM passes this
    multi-string value to the service process as environment variables. Written
    AFTER service creation (sc create must own the key) and on every upgrade so
    existing installs pick it up too. Not over an environment that is there: a
    data folder named in it (Ameto__DataDirectory) would be lost with it. }
  if not RegValueExists(HKLM, ServiceKey, 'Environment') then
    RegWriteMultiStringValue(HKLM, ServiceKey, 'Environment', 'DOTNET_GCConserveMemory=5');

  { Start (or restart, after an upgrade stop) the service. }
  StartedAt := GetDateTimeString('yyyy-mm-dd hh:nn:ss', '-', ':');
  NotStarted := not StartService;
  RemoveOldProgram;

  if NotStarted then
    LoginNote := 'But the service {#ServiceName} does not run: it was started {#StartTries} times and did not report to Windows in time, ' +
                 'or ended. Start it again under Services, or with "net start {#ServiceName}". Its log is in' + NL +
                 AddBackslash(ServerDataDir(ConfigPath, DataDir)) + 'logs'
  else if not WizardSilent then
    LoginNote := ReadLoginNote(AddBackslash(ServerDataDir(ConfigPath, DataDir)) + 'logs\', StartedAt);
end;

{ Resolve the (possibly custom) data dir up-front, before any uninstall step. }
function InitializeUninstall(): Boolean;
begin
  Result := True;
  if not RegQueryStringValue(HKLM, 'Software\Ameto', 'DataDirectory', UninstDataDir) then
    UninstDataDir := ExpandConstant('{commonappdata}\' + DataSubDir);
  { What the server reads goes before the marker: config.yml may have been edited since, and install.ps1
    may have moved the service to another folder. }
  UninstConfig := ConfigIn(ServiceDir);
  if UninstConfig = '' then UninstConfig := ExpandConstant('{app}\config.yml');
  UninstDataDir := ServerDataDir(UninstConfig, UninstDataDir);
end;

{ A folder that holds more than the data, whatever config.yml says: never deleted. }
function IsSharedFolder(const Folder: String): Boolean;
begin
  Result := (Length(RemoveBackslash(Folder)) <= 2) or
            (CompareText(Folder, ExpandConstant('{sys}')) = 0) or
            (CompareText(Folder, ExpandConstant('{win}')) = 0) or
            (CompareText(Folder, ExpandConstant('{autopf}')) = 0) or
            (CompareText(Folder, ExpandConstant('{commonappdata}')) = 0);
end;

{ ── Uninstall: stop + remove the service, optionally the data ─────────────── }
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    RunHidden(ExpandConstant('{sys}\net.exe'), 'stop {#ServiceName}');
    Sleep(1000);
    KeepSettings;
    RunHidden(ExpandConstant('{sys}\sc.exe'), 'delete {#ServiceName}');
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    DataDir := UninstDataDir;
    { A silent uninstall has nobody to ask, and keeps it. }
    if DirExists(DataDir) and not UninstallSilent and not IsSharedFolder(DataDir) then
      if MsgBox('Remove the Ameto data directory too?' + #13#10 + #13#10 +
                DataDir + #13#10 + #13#10 +
                'Yes permanently deletes all stored logs, metrics, traces and accounts. ' +
                'No keeps them there, and a later installation goes on with them.',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        DelTree(DataDir, True, True, True);
    { Our registry marker stays with the data: a later installation into another folder has no config.yml to
      find it by. }
    if DirExists(DataDir) then
      RegWriteStringValue(HKLM, 'Software\Ameto', 'DataDirectory', DataDir)
    else
      RegDeleteKeyIncludingSubkeys(HKLM, 'Software\Ameto');
  end;
end;

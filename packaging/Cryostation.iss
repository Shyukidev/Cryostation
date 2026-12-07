; Cryostation installer script for Inno Setup 6 (ADR 0009, milestone C8).
;
; Build only through packaging\Build-Setup.ps1 (repository root):
;   1. dotnet restore --locked-mode          (only if not restored yet)
;   2. powershell -NoProfile -ExecutionPolicy Bypass -File tools\packaging\Publish-Cryostation.ps1
;   3. powershell -NoProfile -ExecutionPolicy Bypass -File packaging\Build-Setup.ps1
;        -> artifacts\installer\Cryostation-Setup-<version>.exe
;           and Cryostation-Setup-<version>.record.json (SHA-256, size, version, manifest,
;           ISCC, .iss and icon SHA-256; an integrity note, not a signature)
; Build-Setup.ps1 reads <Version> from Directory.Build.props (SemVer MAJOR.MINOR.PATCH),
; verifies every file of the publish folder against the publish manifest's SHA-256
; values (no missing or extra files), copies the verified files, this script, the
; brand icon and the manifest into a fresh private staging folder, verifies the
; copies, compiles the staged copy of this script (/DPublishDir=<staged publish copy>
; /DIconFile=<staged icon> /DManifestFile=<staged manifest> /DAppVersion=<version>),
; verifies the copies again after compiling, deletes them and records the setup's hash. PublishDir has no
; default: compiling this script directly without /DPublishDir (or without
; /DAppVersion) stops with #error, so an unverified folder is never packaged by
; accident. The C8 check builds its downgrade probe through Build-Setup.ps1
; -CompileTestVersion as well. Build-Setup.ps1 also refuses a script that sets
; DisablePrecompiledFileVerifications (ISCC's own check of Setup.e32 and
; SetupLdr.e32).
;
; What it packages, and nothing else:
;   - the framework-dependent Release publish output of Launcher.App
;     (artifacts\publish\Launcher.App), Windows x64 native assets only, no .pdb files;
;   - THIRD-PARTY-NOTICES.txt from that publish output (MIT license and the full
;     Exo 2 SIL OFL 1.1 text);
;   - the brand icon (src\Launcher.App\Assets\Cryostation.ico) for the setup and
;     uninstaller; the executable embeds the same icon.
;
; Install scope: per-user, no elevation (PrivilegesRequired=lowest), into
; %LOCALAPPDATA%\Programs\Cryostation and nowhere else: [Code] refuses any other
; folder, including one given with /DIR= or /LOADINF=. Per-machine installation is
; an open owner decision; see docs/RELEASE_PROCESS.md.
;
; Upgrades: setup refuses to install over a newer installed version (same version =
; repair). An uninstall key whose uninstaller is gone (orphaned) counts as "not
; installed". Setup refuses a program folder that is, or contains, a junction or
; symbolic link. After the new files are in place it removes every other file from
; the program folder, which belongs to setup alone (Cryostation keeps no data there),
; but only when the folder held a registered Cryostation install before this run
; (unins000.dat, or the uninstall key's existing uninstaller in it) and every file
; entry finished installing. A first install into an existing, unregistered folder
; deletes nothing.
;
; No telemetry, no downloads, no services, no scheduled tasks, no file
; associations, no PATH or environment changes, no registry entries beyond
; Inno Setup's own per-user uninstall key.
;
; Uninstall removes only the files this setup installed (Inno Setup's uninstall
; log) and the shortcuts. It deliberately keeps %LOCALAPPDATA%\UniversalModLauncher
; (settings, game library, installations.db ownership records, logs, crash
; reports) and every game folder: deleting the ownership records would make
; installed mods impossible to remove safely. There is no [UninstallDelete]
; section on purpose.

#define AppName "Cryostation"
#define AppPublisher "Shyukidev"
#define AppExeName "Launcher.App.exe"
#define AppIdGuid "4DBC6380-D117-4FE3-8DF6-C822FC0E00E0"
; Build-Setup.ps1 passes its verified staging copy with /DPublishDir=<folder>.
; Deliberately no default (audit L4): the canonical artifacts\publish\Launcher.App
; is not verified when this script is compiled directly.
#ifndef PublishDir
  #error PublishDir is not defined. Build the setup with packaging\Build-Setup.ps1, which verifies the publish output against its manifest and passes a verified staging copy.
#endif
#if PublishDir == ""
  #error PublishDir is empty.
#endif
; Build-Setup.ps1 compiles a verified copy of this script from its private staging
; folder (fix-round review M2) and passes the staged icon and manifest with
; /DIconFile= and /DManifestFile=; the defaults below apply only to a direct compile
; (which stops at the PublishDir check above anyway).
#ifndef IconFile
  #define IconFile AddBackslash(SourcePath) + "..\src\Launcher.App\Assets\Cryostation.ico"
#endif
; Written by Publish-Cryostation.ps1 beside (not inside) the publish folder after
; its checks pass; the script deletes it before every publish.
#ifndef ManifestFile
  #define ManifestFile AddBackslash(SourcePath) + "..\artifacts\publish\Launcher.App.manifest.json"
#endif

#if !FileExists(PublishDir + "\" + AppExeName)
  #error The publish output is missing. Run tools\packaging\Publish-Cryostation.ps1 first.
#endif
#if !FileExists(ManifestFile)
  #error The publish manifest is missing. Run tools\packaging\Publish-Cryostation.ps1 instead of packaging a hand-assembled folder.
#endif
#if !FileExists(PublishDir + "\THIRD-PARTY-NOTICES.txt")
  #error THIRD-PARTY-NOTICES.txt is missing from the publish output.
#endif
#if !FileExists(IconFile)
  #error The brand icon is missing. Run tools\brand-icon\generate_brand_icon.py.
#endif

; The SemVer version (MAJOR.MINOR.PATCH) comes from Directory.Build.props through
; Build-Setup.ps1 (/DAppVersion=...), which also validates its format.
#ifndef AppVersion
  #error AppVersion is not defined. Build the setup with packaging\Build-Setup.ps1, which verifies the publish output and passes the version from Directory.Build.props.
#endif
#if AppVersion == ""
  #error AppVersion is empty.
#endif
#define AppFileVersion AppVersion + ".0"

[Setup]
; AppId identifies this application for upgrades and uninstall. Never change it
; after the first public release.
AppId={{{#AppIdGuid}}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppCopyright=Copyright (c) 2026 {#AppPublisher}
VersionInfoVersion={#AppFileVersion}
VersionInfoProductVersion={#AppFileVersion}
VersionInfoTextVersion={#AppVersion}
VersionInfoProductTextVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoCompany={#AppPublisher}

; Per-user install without elevation; {autopf} resolves to %LOCALAPPDATA%\Programs.
PrivilegesRequired=lowest
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
; No folder choice: an arbitrary existing folder could hold same-name files that
; uninstall would then delete. PrepareToInstall in [Code] also refuses any folder
; other than DefaultDirName (/DIR=, /LOADINF=, a previous install elsewhere).
DisableDirPage=yes
DisableProgramGroupPage=yes
AllowUNCPath=no
AllowRootDirectory=no

; The apphost and the bundled native assets are x64 only.
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0

SetupIconFile={#IconFile}
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
; Relative to the script folder: the git-ignored artifacts\installer folder.
; Build-Setup.ps1 may redirect it with /O<folder>.
OutputDir=..\artifacts\installer
OutputBaseFilename=Cryostation-Setup-{#AppVersion}

; Close a running Cryostation before files are replaced or removed; do not restart it.
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Managed assemblies, configuration and THIRD-PARTY-NOTICES.txt; no symbols, no
; native assets for other platforms. The other Excludes are a stopgap against stray
; local files (logs, secrets, editor state, backups) that dotnet publish never writes;
; Build-Setup.ps1 refuses a publish folder that differs from its manifest anyway.
; BeforeInstall counts every file entry Setup starts; AfterInstall records every file
; that finished installing, so the stale-file sweep keeps them and runs only when
; both counts agree.
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: "*.pdb,*.log,*.env,*.user,*.bak,appsettings.Development.json,\runtimes"; Flags: ignoreversion recursesubdirs; BeforeInstall: NoteFileEntryStarted; AfterInstall: RecordInstalledFile
; Windows x64 native assets (Skia, HarfBuzz, ANGLE, SQLite).
Source: "{#PublishDir}\runtimes\win-x64\*"; DestDir: "{app}\runtimes\win-x64"; Excludes: "*.pdb,*.log,*.env,*.user,*.bak,appsettings.Development.json"; Flags: ignoreversion recursesubdirs; BeforeInstall: NoteFileEntryStarted; AfterInstall: RecordInstalledFile

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"
Name: "{group}\{#AppName} license and notices"; Filename: "{app}\THIRD-PARTY-NOTICES.txt"; WorkingDir: "{app}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent; Check: not IsAdmin

[Code]
const
  // Inno Setup's per-user uninstall key for this AppId (HKCU in this non-admin install mode).
  UninstallKeyName = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{' + '{#AppIdGuid}' + '}_is1';
  ThisVersion = '{#AppVersion}';
  ReparsePointAttribute = $400;

type
  TVersionParts = array of Integer;

var
  // Full paths of the files this setup run installed (AfterInstall), as Setup names
  // them; looked up case-insensitively with CompareText.
  InstalledFiles: TStringList;
  // Files Setup started (BeforeInstall) and finished (AfterInstall). Inno Setup has no
  // per-file error hook: a file whose copy failed and was skipped ("Ignore", or the
  // silent default) gets BeforeInstall but no AfterInstall, so unequal counts mean
  // the install is incomplete and the stale-file sweep must not run.
  FilesStarted, FilesFinished: Integer;
  // Set in PrepareToInstall: {app} held a registered Cryostation install before this
  // run (its unins000.dat, or the uninstall key's existing uninstaller inside it).
  // Only then may the stale-file sweep delete anything.
  PreviousInstallInApp: Boolean;

// Cryostation is framework-dependent: it needs the x64 .NET 10 runtime
// (Microsoft.NETCore.App 10.x). Setup only checks for it and never downloads
// or installs anything.
function DotNet10RuntimePresent(): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.NETCore.App\10.*'), FindRec) then
  begin
    try
      repeat
        if FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0 then
        begin
          Result := True;
          Break;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

// Parses 1 to 4 dot-separated decimal parts (missing parts are 0). Anything else,
// including SemVer pre-release or build suffixes, is rejected.
function TryParseVersion(Text: String; var Parts: TVersionParts): Boolean;
var
  I, Count, Value, Digits: Integer;
  C: Char;
begin
  Result := False;
  SetArrayLength(Parts, 4);
  for I := 0 to 3 do
    Parts[I] := 0;
  Text := Trim(Text);
  Count := 0;
  Value := 0;
  Digits := 0;
  for I := 1 to Length(Text) do
  begin
    C := Text[I];
    if (C >= '0') and (C <= '9') then
    begin
      if Digits >= 5 then
        Exit;
      Value := Value * 10 + (Ord(C) - Ord('0'));
      Digits := Digits + 1;
    end
    else if C = '.' then
    begin
      if (Digits = 0) or (Count >= 3) then
        Exit;
      Parts[Count] := Value;
      Count := Count + 1;
      Value := 0;
      Digits := 0;
    end
    else
      Exit;
  end;
  if Digits = 0 then
    Exit;
  Parts[Count] := Value;
  Result := True;
end;

// -1, 0 or 1 as A is older than, equal to or newer than B.
function CompareVersionParts(const A, B: TVersionParts): Integer;
var
  I: Integer;
begin
  Result := 0;
  for I := 0 to 3 do
  begin
    if A[I] < B[I] then
    begin
      Result := -1;
      Exit;
    end;
    if A[I] > B[I] then
    begin
      Result := 1;
      Exit;
    end;
  end;
end;

// The uninstaller named by the uninstall key's UninstallString, or '' if unreadable.
function RegisteredUninstaller(): String;
var
  Value: String;
begin
  Result := '';
  if RegQueryStringValue(HKCU, UninstallKeyName, 'UninstallString', Value) then
    Result := RemoveQuotes(Trim(Value));
end;

// True when the uninstall key exists and an uninstaller belonging to it is present:
// the one its UninstallString names, or unins000.exe in the standard program folder
// ({app} is not known yet in InitializeSetup; PrepareToInstall allows no other
// folder). A key without either is orphaned (for example the program folder was
// deleted by hand): it is logged and treated as "not installed", so it cannot lock
// the user out of installing.
function RegisteredInstallPresent(): Boolean;
var
  Uninstaller: String;
begin
  Result := False;
  if not RegKeyExists(HKCU, UninstallKeyName) then
    Exit;
  Uninstaller := RegisteredUninstaller();
  if ((Uninstaller <> '') and FileExists(Uninstaller))
    or FileExists(ExpandConstant('{autopf}\{#AppName}\unins000.exe')) then
  begin
    Result := True;
    Exit;
  end;
  Log('Orphaned uninstall key: neither the uninstaller it names nor unins000.exe in the '
    + 'standard program folder exists; treating Cryostation as not installed.');
end;

// Returns '' when this setup may install over what is installed, otherwise the reason.
function DowngradeProblem(): String;
var
  Installed: String;
  InstalledParts, ThisParts: TVersionParts;
begin
  Result := '';
  if not RegisteredInstallPresent() then
    Exit;
  if not TryParseVersion(ThisVersion, ThisParts) then
  begin
    Result := 'This setup carries an unreadable version (' + ThisVersion + ').';
    Exit;
  end;
  if not RegQueryStringValue(HKCU, UninstallKeyName, 'DisplayVersion', Installed)
    or not TryParseVersion(Installed, InstalledParts) then
  begin
    Result := 'The version of the installed Cryostation cannot be read, so Setup cannot tell '
      + 'whether this would replace a newer version.' + #13#10#13#10
      + 'Uninstall Cryostation first (Windows Settings, Apps), then run Setup again. If '
      + 'Cryostation is not listed there, remove the registry key HKEY_CURRENT_USER\'
      + UninstallKeyName + ' and run Setup again.';
    Exit;
  end;
  if CompareVersionParts(InstalledParts, ThisParts) > 0 then
    Result := 'Cryostation ' + Installed + ' is installed, which is newer than this setup ('
      + ThisVersion + '). Setup does not replace a newer version with an older one.' + #13#10#13#10
      + 'If you really want this version, first uninstall Cryostation ' + Installed
      + ' (Windows Settings, Apps). Your settings, game library and mod records in '
      + '%LOCALAPPDATA%\UniversalModLauncher are kept.';
end;

// Shows the reason (suppressible; silent installs abort) and returns True when refused.
function DowngradeRefused(): Boolean;
var
  Problem: String;
begin
  Problem := DowngradeProblem();
  Result := Problem <> '';
  if Result then
  begin
    Log('Refused: ' + Problem);
    SuppressibleMsgBox(Problem, mbCriticalError, MB_OK, IDOK);
  end;
end;

function InitializeSetup(): Boolean;
begin
  Result := True;
  // Started elevated (for example "Run as administrator"): the per-user install
  // would land in the administrator's profile and the post-install launch would
  // run Cryostation elevated. Refuse; silent installs abort as well.
  if IsAdmin() and not IsAdminInstallMode() then
  begin
    SuppressibleMsgBox(
      'Setup is running with administrator rights. Cryostation installs for the '
      + 'current user only and must not run elevated.' + #13#10#13#10
      + 'Close Setup and start it again without "Run as administrator".',
      mbCriticalError, MB_OK, IDOK);
    Result := False;
    Exit;
  end;

  // Never install an older version over a newer one; the same version is a repair.
  if DowngradeRefused() then
  begin
    Result := False;
    Exit;
  end;

  if not DotNet10RuntimePresent() then
    Result := SuppressibleMsgBox(
      'Cryostation needs the Microsoft .NET 10 Runtime (x64), which was not found in '
      + ExpandConstant('{commonpf64}\dotnet') + '.' + #13#10#13#10
      + 'Install it from Microsoft (dotnet.microsoft.com) before starting Cryostation. '
      + 'Setup does not download it.' + #13#10#13#10
      + 'Continue installing anyway?',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES;
end;

// Full, lower-case path without a trailing backslash; resolves "." and ".." parts.
function NormalizeDirectory(Path: String): String;
begin
  Path := Trim(Path);
  StringChangeEx(Path, '/', '\', True);
  Result := Lowercase(RemoveBackslashUnlessRoot(ExpandFileName(Path)));
end;

// Attributes of the folder entry itself (not its contents), or -1 if it is absent.
function DirectoryAttributes(const Path: String): Integer;
var
  FindRec: TFindRec;
begin
  Result := -1;
  if FindFirst(RemoveBackslashUnlessRoot(Path), FindRec) then
  begin
    try
      Result := FindRec.Attributes;
    finally
      FindClose(FindRec);
    end;
  end;
end;

// True when Dir holds a junction, symbolic link or other reparse point at any depth.
// Links are reported, never entered.
function ContainsReparsePoint(const Dir: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(Dir + '\*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          if (FindRec.Attributes and ReparsePointAttribute) <> 0 then
            Result := True
          else if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
            Result := ContainsReparsePoint(Dir + '\' + FindRec.Name);
        end;
      until Result or not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

// True when the uninstall key names an existing uninstaller directly inside AppDir.
function RegisteredUninstallerInFolder(const AppDir: String): Boolean;
var
  Uninstaller: String;
begin
  Result := False;
  if not RegKeyExists(HKCU, UninstallKeyName) then
    Exit;
  Uninstaller := RegisteredUninstaller();
  Result := (Uninstaller <> '') and FileExists(Uninstaller)
    and (CompareStr(NormalizeDirectory(ExtractFileDir(Uninstaller)), NormalizeDirectory(AppDir)) = 0);
end;

// Runs for silent and interactive installs before anything is written. A non-empty
// result aborts setup (silent exit code 7).
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Attributes: Integer;
  AppDir: String;
begin
  Result := '';
  PreviousInstallInApp := False;
  AppDir := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  // {app} may come from /DIR=, /LOADINF= or a previous install; only the standard
  // per-user folder is allowed, because the stale-file sweep below empties it of
  // everything this setup does not install.
  if CompareStr(NormalizeDirectory(ExpandConstant('{app}')),
    NormalizeDirectory(ExpandConstant('{autopf}\{#AppName}'))) <> 0 then
  begin
    Result := 'Cryostation installs only into its standard per-user folder '
      + '(%LOCALAPPDATA%\Programs\Cryostation). Another folder, for example one given with '
      + '/DIR= or /LOADINF=, is not allowed.';
    Log('Refused: the install folder is not the standard per-user folder.');
    Exit;
  end;
  Attributes := DirectoryAttributes(AppDir);
  if Attributes = -1 then
  begin
    Log('The program folder does not exist yet: first install, the stale-file sweep will not run.');
    Exit;
  end;
  if (Attributes and ReparsePointAttribute) <> 0 then
  begin
    Result := 'The Cryostation program folder is a junction or symbolic link. '
      + 'Setup does not install through a link.';
    Log('Refused: the install folder is a reparse point.');
    Exit;
  end;
  if (Attributes and FILE_ATTRIBUTE_DIRECTORY) = 0 then
  begin
    Result := 'A file is in the way of the Cryostation program folder.';
    Log('Refused: the install folder path is a file.');
    Exit;
  end;
  // Setup would write through a link inside the folder, and uninstall would delete
  // through it. Cryostation never creates links there.
  if ContainsReparsePoint(AppDir) then
  begin
    Result := 'The Cryostation program folder (%LOCALAPPDATA%\Programs\Cryostation) contains '
      + 'a junction or symbolic link. Setup does not install through a link. Remove the link '
      + '(not the folder it points to), then run Setup again.';
    Log('Refused: the install folder contains a reparse point.');
    Exit;
  end;
  // L6: only a folder that already held a registered Cryostation install may be swept.
  PreviousInstallInApp := FileExists(AppDir + '\unins000.dat') or RegisteredUninstallerInFolder(AppDir);
  if PreviousInstallInApp then
    Log('The program folder holds a registered Cryostation install; files the new version does not install will be removed.')
  else
    Log('The program folder holds no registered Cryostation install; the stale-file sweep will not run.');
end;

procedure NoteFileEntryStarted();
begin
  FilesStarted := FilesStarted + 1;
end;

procedure RecordInstalledFile();
begin
  if InstalledFiles = nil then
    InstalledFiles := TStringList.Create;
  InstalledFiles.Add(ExpandConstant(CurrentFileName));
  FilesFinished := FilesFinished + 1;
end;

// Case-insensitive lookup (the file system ignores case) without relying on a
// sorted list's own comparison.
function WasInstalled(const Path: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  if InstalledFiles = nil then
    Exit;
  for I := 0 to InstalledFiles.Count - 1 do
    if CompareText(InstalledFiles[I], Path) = 0 then
    begin
      Result := True;
      Exit;
    end;
end;

// Win32 drops a trailing dot or space from a path, so such a name would address a
// different entry than the one listed. Never touch it.
function HasUnsafeTrailingChar(const Name: String): Boolean;
var
  Last: Char;
begin
  Result := False;
  if Name = '' then
    Exit;
  Last := Name[Length(Name)];
  Result := (Last = '.') or (Last = ' ');
end;

// unins000.exe / .dat / .msg (Inno Setup's uninstaller and its log) at the top level.
function IsUninstallerFile(const Name: String): Boolean;
var
  Lower, Extension: String;
  I: Integer;
begin
  Result := False;
  Lower := Lowercase(Name);
  if (Length(Lower) <> 12) or (Copy(Lower, 1, 5) <> 'unins') or (Lower[9] <> '.') then
    Exit;
  for I := 6 to 8 do
    if (Lower[I] < '0') or (Lower[I] > '9') then
      Exit;
  Extension := Copy(Lower, 10, 3);
  Result := (Extension = 'exe') or (Extension = 'dat') or (Extension = 'msg');
end;

// Collects files (and folders, deepest first) below Dir. Links are never entered,
// never collected and never deleted.
procedure CollectProgramFolder(const Dir: String; IsTop: Boolean; Files, Folders: TStringList);
var
  FindRec: TFindRec;
  Path: String;
begin
  if FindFirst(Dir + '\*', FindRec) then
  begin
    try
      repeat
        if (FindRec.Name <> '.') and (FindRec.Name <> '..') then
        begin
          Path := Dir + '\' + FindRec.Name;
          if (FindRec.Attributes and ReparsePointAttribute) <> 0 then
            Log('Stale-file sweep: left a link untouched.')
          else if HasUnsafeTrailingChar(FindRec.Name) then
            Log('Stale-file sweep: left an entry whose name ends in a dot or space untouched.')
          else if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
          begin
            CollectProgramFolder(Path, False, Files, Folders);
            Folders.Add(Path);
          end
          else if not (IsTop and IsUninstallerFile(FindRec.Name)) then
            Files.Add(Path);
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

// After a successful install: remove every file in {app} that this run did not
// install (files an older version left behind), then folders left empty. {app} is
// the verified standard folder (PrepareToInstall); Cryostation keeps its data in
// %LOCALAPPDATA%\UniversalModLauncher, never in the program folder. Runs only when
// {app} held a registered install before this run and every file entry finished.
procedure RemoveStaleProgramFiles();
var
  AppDir: String;
  Files, Folders: TStringList;
  I, Attributes, Removed: Integer;
begin
  AppDir := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  // Re-check the folder itself: it may have changed since PrepareToInstall.
  Attributes := DirectoryAttributes(AppDir);
  if (Attributes = -1) or ((Attributes and FILE_ATTRIBUTE_DIRECTORY) = 0)
    or ((Attributes and ReparsePointAttribute) <> 0) then
  begin
    Log('Stale-file sweep skipped: the program folder is missing, a file, or a link.');
    Exit;
  end;
  if not PreviousInstallInApp then
  begin
    Log('Stale-file sweep skipped: the folder held no registered Cryostation install before this run.');
    Exit;
  end;
  if (FilesStarted = 0) or (FilesFinished <> FilesStarted) then
  begin
    Log('Stale-file sweep skipped: ' + IntToStr(FilesFinished) + ' of ' + IntToStr(FilesStarted)
      + ' file(s) finished installing.');
    Exit;
  end;
  if not WasInstalled(AppDir + '\{#AppExeName}') then
  begin
    Log('Stale-file sweep skipped: the installed file list is incomplete.');
    Exit;
  end;
  Files := TStringList.Create;
  Folders := TStringList.Create;
  try
    CollectProgramFolder(AppDir, True, Files, Folders);
    Removed := 0;
    for I := 0 to Files.Count - 1 do
      if not WasInstalled(Files[I]) then
      begin
        if DeleteFile(Files[I]) then
          Removed := Removed + 1
        else
          Log('Stale-file sweep: could not delete ' + Copy(Files[I], Length(AppDir) + 2, Length(Files[I])));
      end;
    // Deepest first; RemoveDir only removes empty folders.
    for I := 0 to Folders.Count - 1 do
      RemoveDir(Folders[I]);
    Log('Stale-file sweep: removed ' + IntToStr(Removed) + ' file(s) not installed by this version.');
  finally
    Files.Free;
    Folders.Free;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    RemoveStaleProgramFiles();
end;

procedure DeinitializeSetup();
begin
  if InstalledFiles <> nil then
    InstalledFiles.Free;
end;

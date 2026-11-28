; Inno Setup 6 script for Dart Network Control (Windows x64)
; Build via: scripts/build-installer.ps1
; Or directly: ISCC.exe /DAppVersion=1.0.0 /DSourceDir=..\publish\Dart /DOutputDir=..\release build\Dart.iss

#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

#ifndef SourceDir
  #define SourceDir "..\publish\Dart"
#endif

#ifndef OutputDir
  #define OutputDir "..\release"
#endif

#define AppName "Dart Network Control"
#define AppShortName "Dart"
#define AppPublisher "blakebill"
#define AppURL "https://github.com/blakebill/dart"
#define AppExeName "Dart.exe"
#define AppIdGuid "{9B7C5E8E-64D2-4F8B-A19E-D4A7C3E0B102}"

[Setup]
AppId={{9B7C5E8E-64D2-4F8B-A19E-D4A7C3E0B102}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppURL}
AppSupportURL={#AppURL}/issues
AppUpdatesURL={#AppURL}/releases
DefaultDirName={autopf}\{#AppShortName}
DefaultGroupName={#AppShortName}
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
SetupIconFile=icon.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
OutputDir={#OutputDir}
OutputBaseFilename=Dart.Setup.{#AppVersion}
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
AppMutex=Local\DartNetworkControl_SingleInstance_Mutex
CloseApplications=force
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no

[Languages]
#if FileExists(AddBackslash(CompilerPath) + "Languages\ChineseSimplified.isl")
Name: "chinesesimplified"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"
#endif
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppShortName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#AppShortName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Description: "{cm:LaunchProgram,{#StringChange(AppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
const
  OurUninstallKeyName = '{#AppIdGuid}_is1';
  UninstallRegRoot = 'Software\Microsoft\Windows\CurrentVersion\Uninstall';

function IsProcessRunning(const ImageName: string): Boolean;
var
  ResultCode: Integer;
begin
  Result := Exec(ExpandConstant('{cmd}'), '/C tasklist /NH /FI "IMAGENAME eq ' + ImageName + '" | find /I "' + ImageName + '" >nul', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0);
end;

procedure StopRunningDartProcesses();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop DartTunService', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM Dart.exe /T /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM mihomo.exe /T /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(400);

  // If an older elevated Dart.exe / mihomo.exe is still running (e.g. from a legacy HighestAvailable
  // auto-start task), non-elevated taskkill receives Access Denied; elevate once so the old build
  // does not linger and hijack the single-instance mutex after installation.
  if (not IsAdmin) and (IsProcessRunning('Dart.exe') or IsProcessRunning('mihomo.exe')) then
  begin
    ShellExec('runas', ExpandConstant('{sys}\taskkill.exe'), '/IM Dart.exe /IM mihomo.exe /T /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    Sleep(400);
  end;
end;

procedure RemoveStaleAutoStartTask();
var
  ResultCode: Integer;
begin
  if Exec(ExpandConstant('{sys}\schtasks.exe'), '/Query /TN "Dart-AutoStart"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0) then
  begin
    Exec(ExpandConstant('{sys}\schtasks.exe'), '/Delete /TN "Dart-AutoStart" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    // Legacy tasks created with HighestAvailable require elevation to delete; if it still exists,
    // remove it once via UAC so the newly installed Dart.exe registers a clean LeastPrivilege task
    // pointing to {app}\Dart.exe instead of rebooting into an old portable/dev binary.
    if (not IsAdmin) and Exec(ExpandConstant('{sys}\schtasks.exe'), '/Query /TN "Dart-AutoStart"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0) then
    begin
      ShellExec('runas', ExpandConstant('{sys}\schtasks.exe'), '/Delete /TN "Dart-AutoStart" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    end;
  end;
end;

procedure SplitCommandLine(const RawCmd: string; var ExePath: string; var ExistingArgs: string);
var
  S, LowerS: string;
  EndQuote, ExePos, SpacePos: Integer;
begin
  ExePath := '';
  ExistingArgs := '';
  S := Trim(RawCmd);
  if S = '' then
    Exit;

  if S[1] = '"' then
  begin
    Delete(S, 1, 1);
    EndQuote := Pos('"', S);
    if EndQuote > 0 then
    begin
      ExePath := Copy(S, 1, EndQuote - 1);
      ExistingArgs := Trim(Copy(S, EndQuote + 1, Length(S)));
    end
    else
    begin
      ExePath := S;
    end;
  end
  else if FileExists(S) then
  begin
    ExePath := S;
  end
  else
  begin
    LowerS := Lowercase(S);
    ExePos := Pos('.exe', LowerS);
    if ExePos > 0 then
    begin
      ExePath := Trim(Copy(S, 1, ExePos + 3));
      ExistingArgs := Trim(Copy(S, ExePos + 4, Length(S)));
    end
    else
    begin
      SpacePos := Pos(' ', S);
      if SpacePos > 0 then
      begin
        ExePath := Copy(S, 1, SpacePos - 1);
        ExistingArgs := Trim(Copy(S, SpacePos + 1, Length(S)));
      end
      else
      begin
        ExePath := S;
      end;
    end;
  end;
end;

function IsInnoUninstallerFileName(const FileNameLower: string): Boolean;
begin
  // Inno Setup uninstallers are strictly named unins000.exe, unins001.exe, etc.
  // Do NOT match NSIS uninstallers such as "uninstall dart.exe" or "uninstall.exe".
  Result := (Length(FileNameLower) = 12) and
            (Copy(FileNameLower, 1, 5) = 'unins') and
            (Copy(FileNameLower, 9, 4) = '.exe') and
            (FileNameLower[6] >= '0') and (FileNameLower[6] <= '9') and
            (FileNameLower[7] >= '0') and (FileNameLower[7] <= '9') and
            (FileNameLower[8] >= '0') and (FileNameLower[8] <= '9');
end;

function IsLegacyDartUninstallEntry(const SubKeyName, DisplayName, Publisher, UninstallCmd: string): Boolean;
var
  NameLower, PubLower, CmdLower: string;
begin
  Result := False;
  if CompareText(SubKeyName, OurUninstallKeyName) = 0 then
    Exit;

  NameLower := Lowercase(Trim(DisplayName));
  PubLower := Lowercase(Trim(Publisher));
  CmdLower := Lowercase(Trim(UninstallCmd));

  if (NameLower = '') or (CmdLower = '') then
    Exit;

  // Never touch unrelated tools such as Google Dart SDK
  if Pos('sdk', NameLower) > 0 then
    Exit;

  if (NameLower = 'dart') or
     (Pos('dart ', NameLower) = 1) or
     (NameLower = 'dart network control') or
     (Pos('dart network control', NameLower) = 1) then
  begin
    if (Pos('blakebill', PubLower) > 0) or
       (Pos('dart', PubLower) > 0) or
       (Pos('uninstall dart', CmdLower) > 0) or
       (Pos('\dart\', CmdLower) > 0) or
       (Pos('\dart network control\', CmdLower) > 0) then
    begin
      Result := True;
    end;
  end;
end;

procedure RunLegacyUninstaller(const UninstallCmd: string; const NeedsElevation: Boolean);
var
  ExePath, ExistingArgs, Params, UninstallDir, ExeNameLower: string;
  ResultCode, Attempt, DirArgPos: Integer;
  IsNsis, IsInno: Boolean;
begin
  SplitCommandLine(UninstallCmd, ExePath, ExistingArgs);
  if (ExePath = '') or (not FileExists(ExePath)) then
    Exit;

  ExeNameLower := Lowercase(ExtractFileName(ExePath));
  if Pos('msiexec', ExeNameLower) > 0 then
    Exit;

  UninstallDir := RemoveBackslashUnlessRoot(ExtractFileDir(ExePath));
  IsInno := IsInnoUninstallerFileName(ExeNameLower);
  IsNsis := not IsInno;

  if IsInno then
  begin
    Params := '/VERYSILENT /SUPPRESSMSGBOXES /NORESTART';
  end
  else
  begin
    // Electron-builder NSIS uninstaller:
    // NSIS requires uppercase /S (silent) BEFORE _?=<dir>, and _?=<dir> MUST be the
    // final unquoted argument so NSIS runs synchronously in-place instead of copying
    // itself to %TEMP%\~nsu.tmp\Au_.exe and deleting new files mid-install.
    Params := Trim(ExistingArgs);
    DirArgPos := Pos('_?=', Params);
    if DirArgPos > 0 then
      Params := Trim(Copy(Params, 1, DirArgPos - 1));

    if Pos(' /S ', ' ' + Params + ' ') = 0 then
    begin
      if Params <> '' then
        Params := Params + ' /S'
      else
        Params := '/S';
    end;
    Params := Params + ' _?=' + UninstallDir;
  end;

  Log('Running legacy Dart uninstaller: "' + ExePath + '" ' + Params);
  if NeedsElevation and (not IsAdmin) then
    ShellExec('runas', ExePath, Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode)
  else
    Exec(ExePath, Params, '', SW_HIDE, ewWaitUntilTerminated, ResultCode);

  Sleep(300);

  // With NSIS _?=, the uninstaller exe cannot delete itself; retry briefly until Windows
  // releases the executable handle so we know cleanup has completely finished.
  if IsNsis then
  begin
    for Attempt := 1 to 10 do
    begin
      if not FileExists(ExePath) then
        Break;
      if DeleteFile(ExePath) then
        Break;
      Sleep(150);
    end;
    if DirExists(UninstallDir) then
      RemoveDir(UninstallDir);
  end;
end;

procedure UninstallLegacyVersionsInHive(const RootKey: Integer; const NeedsElevation: Boolean);
var
  SubKeys: TArrayOfString;
  I: Integer;
  FullKey, DisplayName, Publisher, UninstallCmd, QuietCmd: string;
begin
  if not RegGetSubkeyNames(RootKey, UninstallRegRoot, SubKeys) then
    Exit;

  for I := 0 to GetArrayLength(SubKeys) - 1 do
  begin
    FullKey := UninstallRegRoot + '\' + SubKeys[I];
    DisplayName := '';
    Publisher := '';
    QuietCmd := '';
    UninstallCmd := '';

    RegQueryStringValue(RootKey, FullKey, 'DisplayName', DisplayName);
    RegQueryStringValue(RootKey, FullKey, 'Publisher', Publisher);
    RegQueryStringValue(RootKey, FullKey, 'QuietUninstallString', QuietCmd);
    RegQueryStringValue(RootKey, FullKey, 'UninstallString', UninstallCmd);

    if QuietCmd <> '' then
      UninstallCmd := QuietCmd;

    if IsLegacyDartUninstallEntry(SubKeys[I], DisplayName, Publisher, UninstallCmd) then
    begin
      Log('Detected legacy Dart installation (' + DisplayName + ') in ' + FullKey);
      RunLegacyUninstaller(UninstallCmd, NeedsElevation);
    end;
  end;
end;

procedure DeleteMatchingFiles(const DirPath, Pattern: string);
var
  FindRec: TFindRec;
begin
  if FindFirst(AddBackslash(DirPath) + Pattern, FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) = 0 then
          DeleteFile(AddBackslash(DirPath) + FindRec.Name);
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;
end;

procedure CleanResidualElectronFiles(const TargetDir: string);
var
  HasElectronArtifacts: Boolean;
begin
  if not DirExists(TargetDir) then
    Exit;

  HasElectronArtifacts :=
    FileExists(AddBackslash(TargetDir) + 'resources\app.asar') or
    FileExists(AddBackslash(TargetDir) + 'icudtl.dat') or
    FileExists(AddBackslash(TargetDir) + 'v8_context_snapshot.bin') or
    FileExists(AddBackslash(TargetDir) + 'dxcompiler.dll') or
    FileExists(AddBackslash(TargetDir) + 'libGLESv2.dll') or
    FileExists(AddBackslash(TargetDir) + 'd3dcompiler_47.dll');

  if not HasElectronArtifacts then
    Exit;

  Log('Cleaning residual legacy Electron files from ' + TargetDir);
  DelTree(AddBackslash(TargetDir) + 'resources', True, True, True);
  DelTree(AddBackslash(TargetDir) + 'locales', True, True, True);
  DelTree(AddBackslash(TargetDir) + 'swiftshader', True, True, True);

  DeleteMatchingFiles(TargetDir, 'Uninstall Dart*.exe');
  DeleteMatchingFiles(TargetDir, '*.pak');
  DeleteFile(AddBackslash(TargetDir) + 'icudtl.dat');
  DeleteFile(AddBackslash(TargetDir) + 'ffmpeg.dll');
  DeleteFile(AddBackslash(TargetDir) + 'libEGL.dll');
  DeleteFile(AddBackslash(TargetDir) + 'libGLESv2.dll');
  DeleteFile(AddBackslash(TargetDir) + 'd3dcompiler_47.dll');
  DeleteFile(AddBackslash(TargetDir) + 'dxcompiler.dll');
  DeleteFile(AddBackslash(TargetDir) + 'dxil.dll');
  DeleteFile(AddBackslash(TargetDir) + 'vk_swiftshader.dll');
  DeleteFile(AddBackslash(TargetDir) + 'vk_swiftshader_icd.json');
  DeleteFile(AddBackslash(TargetDir) + 'vulkan-1.dll');
  DeleteFile(AddBackslash(TargetDir) + 'v8_context_snapshot.bin');
  DeleteFile(AddBackslash(TargetDir) + 'snapshot_blob.bin');
  DeleteFile(AddBackslash(TargetDir) + 'LICENSE.electron.txt');
  DeleteFile(AddBackslash(TargetDir) + 'LICENSES.chromium.html');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  TargetDir: string;
begin
  StopRunningDartProcesses();
  RemoveStaleAutoStartTask();

  // Automatically uninstall legacy Electron/NSIS Dart (e.g. 0.9.9) before installing 1.0+
  // while preserving user profiles/settings in %APPDATA%\Dart.
  UninstallLegacyVersionsInHive(HKCU, False);
  if IsWin64 then
    UninstallLegacyVersionsInHive(HKLM64, True);
  UninstallLegacyVersionsInHive(HKLM32, True);

  // Clean any leftover Chromium/Electron runtime files if upgrading in-place into the same Dart folder.
  TargetDir := ExpandConstant('{app}');
  CleanResidualElectronFiles(TargetDir);

  Result := '';
end;

function InitializeUninstall(): Boolean;
var
  ResultCode: Integer;
  AppExe: string;
begin
  StopRunningDartProcesses();
  // Remove optional LocalSystem Dart TUN helper service and its protected %ProgramFiles%\DartTunService folder
  if Exec(ExpandConstant('{sys}\sc.exe'), 'query DartTunService', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) and (ResultCode = 0) then
  begin
    AppExe := ExpandConstant('{app}\{#AppExeName}');
    if FileExists(AppExe) then
    begin
      if IsAdmin then
        Exec(AppExe, '--uninstall-tun-service', '', SW_HIDE, ewWaitUntilTerminated, ResultCode)
      else
        ShellExec('runas', AppExe, '--uninstall-tun-service', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    end
    else
    begin
      if IsAdmin then
        Exec(ExpandConstant('{sys}\sc.exe'), 'delete DartTunService', '', SW_HIDE, ewWaitUntilTerminated, ResultCode)
      else
        ShellExec('runas', ExpandConstant('{sys}\sc.exe'), 'delete DartTunService', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
    end;
  end;
  // Clean up optional Windows login auto-start scheduled task created by Dart
  RemoveStaleAutoStartTask();
  Result := True;
end;

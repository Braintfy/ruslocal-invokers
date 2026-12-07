#ifndef SourceDir
  #error SourceDir must be supplied by the verified build script.
#endif
#ifndef OutputDir
  #error OutputDir must be supplied by the verified build script.
#endif
#ifndef AppVersion
  #error AppVersion must be supplied by the verified build script.
#endif
#ifndef InstallerBaseName
  #error InstallerBaseName must be supplied by the verified build script.
#endif

[Setup]
AppId={{4A91DD92-3A74-4B5B-AC04-9417294887B3}
AppName=InvokersRu
AppVersion={#AppVersion}
AppVerName=InvokersRu {#AppVersion}
AppPublisher=InvokersRu Community
AppPublisherURL=https://github.com/Braintfy/ruslocal-invokers
AppSupportURL=https://github.com/Braintfy/ruslocal-invokers/issues
AppUpdatesURL=https://github.com/Braintfy/ruslocal-invokers/releases
DefaultDirName={localappdata}\Programs\InvokersRu
DefaultGroupName=InvokersRu
DisableProgramGroupPage=yes
DisableDirPage=yes
AlwaysShowDirOnReadyPage=yes
DisableWelcomePage=no
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.14393
WizardStyle=modern
Compression=lzma/normal
SolidCompression=no
OutputDir={#OutputDir}
OutputBaseFilename={#InstallerBaseName}
Uninstallable=yes
CreateUninstallRegKey=yes
UninstallDisplayName=InvokersRu {#AppVersion}
UninstallDisplayIcon={app}\InvokersRu.Gui.exe
SetupLogging=yes
CloseApplications=no
RestartApplications=no
RestartIfNeededByRun=no
ChangesAssociations=no
ChangesEnvironment=no
SetupMutex=Local\InvokersRu.Setup.Running
UsePreviousAppDir=no
LicenseFile={#SourceDir}\LICENSE.txt
VersionInfoDescription=InvokersRu {#AppVersion} installer
VersionInfoCompany=InvokersRu Community
VersionInfoProductName=InvokersRu {#AppVersion}
#ifdef InnoSignTool
SignTool={#InnoSignTool}
SignedUninstaller=yes
#else
SignedUninstaller=no
#endif

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[InstallDelete]
; Files installed into this fixed {app} by the 2.x preview installer (same AppId, script dc9c246)
; that are no longer part of the allowlisted payload (scripts\windows-payload-policy.ps1).
Type: files; Name: "{app}\ru_RU.mvp.jsonl"
Type: files; Name: "{app}\GUI-PUBLISH.json"
Type: files; Name: "{app}\TRUSTED-COMPATIBILITY.json"
Type: files; Name: "{app}\PREVIEW-BUILD-REPORT.json"
Type: files; Name: "{app}\TRANSLATION-AUDIT.json"
Type: files; Name: "{app}\SUPERVISED-PUBLISH.json"
Type: files; Name: "{app}\README.md"
Type: files; Name: "{app}\TEST-INSTRUCTIONS.md"
Type: files; Name: "{app}\glossary.ru.json"
Type: files; Name: "{app}\style-guide.ru.md"
; The .NET runtime names this debugger helper after its exact servicing version
; (mscordaccore_amd64_amd64_<runtime version>.dll). A runtime update would otherwise leave
; every previous copy behind; [Files] below installs the current one after this deletion.
Type: files; Name: "{app}\mscordaccore_amd64_amd64_*.dll"

[Files]
; The build script has already verified every relative path, length and SHA-256
; against PAYLOAD-SHA256.json, then copied the exact tree to SourceDir.
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs replacesameversion

[Icons]
Name: "{autoprograms}\InvokersRu"; Filename: "{app}\InvokersRu.Gui.exe"; WorkingDir: "{app}"; Comment: "Русификатор Invokers: Titan Legacy"

[Run]
; Only a user-confirmed self-update restarts the fixed GUI. No game or scripts.
Filename: "{app}\InvokersRu.Gui.exe"; WorkingDir: "{app}"; Flags: nowait runasoriginaluser; Check: IsSelfUpdate

; No [Registry], [Tasks], or service entries. The GUI itself may add one HKCU Run value ("InvokersRu")
; when the player turns on automatic updates; uninstall removes it.
; The small [Code] guard below only enforces the one fixed per-user directory,
; including for silent installs and a hostile /DIR command-line override.

[Code]
function IsSelfUpdate: Boolean;
begin
  Result := ExpandConstant('{param:INVOKERSRU_AUTOUPDATE|0}') = '1';
end;

function InitializeSetup: Boolean;
var
  Attempts: Integer;
begin
  { Wait only for the patcher to exit normally; never close the game or kill a process. }
  if IsSelfUpdate then
  begin
    Sleep(500);
    for Attempts := 1 to 300 do
    begin
      if not CheckForMutexes('Local\InvokersRu.Gui.Running') then
        Break;
      Sleep(100);
    end;
  end;
  Result := not CheckForMutexes('Local\InvokersRu.Gui.Running');
  if not Result then
    SuppressibleMsgBox('Close all InvokersRu patcher windows and run the installer again.', mbError, MB_OK, IDOK);
end;

function CanonicalDirectory(const Path: String): String;
begin
  Result := AddBackslash(ExpandFileName(Path));
end;

function IsSameOrBelow(const Candidate, Root: String): Boolean;
var
  CanonicalCandidate: String;
  CanonicalRoot: String;
begin
  CanonicalCandidate := Lowercase(CanonicalDirectory(Candidate));
  CanonicalRoot := Lowercase(CanonicalDirectory(Root));
  Result := Pos(CanonicalRoot, CanonicalCandidate) = 1;
end;

function IsProtectedGameOrCachePath(const Candidate: String): Boolean;
begin
  Result :=
    IsSameOrBelow(Candidate, ExpandConstant('{userappdata}\zone.hitzone.invokers.launcher\game')) or
    IsSameOrBelow(Candidate, ExpandConstant('{localappdata}\Programs\Invokers Titan Legacy')) or
    IsSameOrBelow(Candidate, ExpandConstant('{%USERPROFILE}\AppData\LocalLow\Hit_Zone\Invokers\i18n'));
end;

function IsExistingReparsePoint(const Path: String): Boolean;
var
  SearchPath: String;
  FindRec: TFindRec;
begin
  Result := False;
  SearchPath := RemoveBackslash(Path);

  { Do not query a drive-relative name such as C:. }
  if (Length(SearchPath) = 2) and (SearchPath[2] = ':') then
    Exit;

  if FindFirst(SearchPath, FindRec) then
  begin
    try
      Result := (FindRec.Attributes and FILE_ATTRIBUTE_REPARSE_POINT) <> 0;
    finally
      FindClose(FindRec);
    end;
  end;
end;

function PathTraversesReparsePoint(const Path: String): Boolean;
var
  CurrentPath: String;
  CurrentWithoutSlash: String;
  ParentPath: String;
  ParentWithoutSlash: String;
begin
  Result := False;
  CurrentPath := CanonicalDirectory(Path);

  while CurrentPath <> '' do
  begin
    if IsExistingReparsePoint(CurrentPath) then
    begin
      Result := True;
      Exit;
    end;

    CurrentWithoutSlash := RemoveBackslash(CurrentPath);
    ParentPath := ExtractFileDir(CurrentWithoutSlash);
    if ParentPath = '' then
      Exit;

    ParentWithoutSlash := RemoveBackslash(ParentPath);
    if CompareText(CurrentWithoutSlash, ParentWithoutSlash) = 0 then
      Exit;
    CurrentPath := ParentPath;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  RequestedDirectory: String;
  FixedDirectory: String;
begin
  Result := '';
  if CheckForMutexes('Local\InvokersRu.Gui.Running') then
  begin
    Result := 'Close all InvokersRu patcher windows before updating.';
    Exit;
  end;
  RequestedDirectory := CanonicalDirectory(WizardDirValue);
  FixedDirectory := CanonicalDirectory(ExpandConstant('{localappdata}\Programs\InvokersRu'));

  if IsProtectedGameOrCachePath(RequestedDirectory) then
  begin
    Result := 'Installation into an Invokers game or localization-cache directory is blocked.';
    Exit;
  end;

  if CompareText(RequestedDirectory, FixedDirectory) <> 0 then
  begin
    Result := 'InvokersRu uses one fixed per-user directory. Remove the /DIR override and run Setup again.';
    Exit;
  end;

  if PathTraversesReparsePoint(RequestedDirectory) then
  begin
    Result := 'Installation through a directory junction or symbolic link is blocked.';
    Exit;
  end;
end;

{ ---------------------------------------------------------------------------
  Uninstall: restore the original game language, then remove the data the
  patcher created under %LOCALAPPDATA%:
    InvokersRu\self-update  downloaded patcher installers (always removed)
    InvokersRu\updates      signed translation-data cache and its state
    InvokersRussian         patch state, transaction journals, history and the
                            immutable backups of the ORIGINAL game language files
  The backups are the only way to undo the translation. They are removed only
  after the patcher's own verified restore succeeded, when no translation is
  recorded as installed, or when the user explicitly chooses to delete them.
  Otherwise they are kept together with the update state the restore needs.
  --------------------------------------------------------------------------- }

const
  CliRiskAcknowledgement = 'I_ACCEPT_LOCAL_MODIFICATION';

var
  UninstallKeepRestoreData: Boolean;

function IsRussianUi: Boolean;
begin
  Result := ActiveLanguage = 'russian';
end;

function PatcherDataRoot: String;
begin
  Result := ExpandConstant('{localappdata}\InvokersRu');
end;

function PatchStateRoot: String;
begin
  Result := ExpandConstant('{localappdata}\InvokersRussian');
end;

function DirectoryHasJsonFiles(const Directory: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if FindFirst(AddBackslash(Directory) + '*.json', FindRec) then
  begin
    try
      Result := True;
    finally
      FindClose(FindRec);
    end;
  end;
end;

function RuntimePatchRecorded: Boolean;
begin
  Result :=
    FileExists(PatchStateRoot + '\runtime-cache\state.v1.json') or
    DirectoryHasJsonFiles(PatchStateRoot + '\runtime-cache\journals');
end;

function LegacyPatchRecorded: Boolean;
begin
  { Pre-runtime-cache (2.x) patch state; this uninstaller has no restore for it. }
  Result :=
    FileExists(PatchStateRoot + '\state.v1.json') or
    DirectoryHasJsonFiles(PatchStateRoot + '\journals');
end;

function RestoreOriginalGameLanguage: Boolean;
var
  CliPath: String;
  ResultCode: Integer;
begin
  Result := False;
  CliPath := ExpandConstant('{app}\InvokersRu.Cli.exe');
  if not FileExists(CliPath) then
    Exit;
  { The same verified, journaled, offline restore as the GUI button "Вернуть оригинал".
    It refuses while the game or launcher runs and never closes any process. }
  if Exec(CliPath, 'cache-restore --acknowledge-risk ' + CliRiskAcknowledgement,
    ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    Log(Format('cache-restore exit code: %d', [ResultCode]));
    Result := (ResultCode = 0) and not RuntimePatchRecorded;
  end
  else
    Log('cache-restore could not be started: ' + SysErrorMessage(ResultCode));
end;

procedure DeleteDataTree(const Path: String);
begin
  if not DirExists(Path) then
    Exit;
  if PathTraversesReparsePoint(Path) then
  begin
    Log('Data cleanup skipped (junction or symbolic link in path): ' + Path);
    Exit;
  end;
  if DelTree(Path, True, True, True) then
    Log('Deleted patcher data: ' + Path)
  else
    Log('Patcher data was not fully deleted: ' + Path);
end;

function InitializeUninstall: Boolean;
begin
  Result := not CheckForMutexes('Local\InvokersRu.Gui.Running');
  if not Result then
  begin
    if IsRussianUi then
      SuppressibleMsgBox('Закройте программу InvokersRu и запустите удаление снова. ' +
        'Если её значок есть рядом с часами Windows, нажмите на него правой кнопкой и выберите «Выйти».', mbError, MB_OK, IDOK)
    else
      SuppressibleMsgBox('Close InvokersRu and run the uninstaller again. If its icon is next to the Windows clock, ' +
        'right-click it and choose Exit.', mbError, MB_OK, IDOK);
  end;
end;

procedure DecideRestoreBeforeUninstall;
var
  Question: String;
  Failure: String;
  Kept: String;
begin
  UninstallKeepRestoreData := False;

  if RuntimePatchRecorded then
  begin
    if IsRussianUi then
      Question := 'Русский перевод сейчас установлен в игру.' + #13#10#13#10 +
        'Вернуть оригинальные языковые файлы игры перед удалением InvokersRu?' + #13#10#13#10 +
        'Да — вернуть оригинал и удалить все данные InvokersRu, включая резервные копии.' + #13#10 +
        'Нет — оставить перевод в игре; резервные копии оригинала будут сохранены.'
    else
      Question := 'The Russian translation is currently installed in the game.' + #13#10#13#10 +
        'Restore the original game language files before removing InvokersRu?' + #13#10#13#10 +
        'Yes - restore the original and delete all InvokersRu data, including backups.' + #13#10 +
        'No - keep the translation in the game; the original backups will be kept.';

    if SuppressibleMsgBox(Question, mbConfirmation, MB_YESNO, IDYES) = IDYES then
    begin
      if not RestoreOriginalGameLanguage then
      begin
        if IsRussianUi then
          Failure := 'Не удалось вернуть оригинальные языковые файлы игры ' +
            '(например, запущены игра или лаунчер, либо игра уже обновилась).' + #13#10#13#10 +
            'Удалить данные InvokersRu вместе с резервными копиями оригинала?' + #13#10#13#10 +
            'Рекомендуется «Нет»: резервные копии останутся в' + #13#10 + PatchStateRoot + #13#10 +
            'и оригинал можно будет вернуть позже, установив InvokersRu снова и нажав «Вернуть оригинал».'
        else
          Failure := 'The original game language files could not be restored ' +
            '(for example, the game or launcher is running, or the game was already updated).' + #13#10#13#10 +
            'Delete the InvokersRu data including the backups of the original?' + #13#10#13#10 +
            'Recommended: No. The backups stay in' + #13#10 + PatchStateRoot + #13#10 +
            'and the original can be restored later by installing InvokersRu again.';
        UninstallKeepRestoreData :=
          SuppressibleMsgBox(Failure, mbError, MB_YESNO or MB_DEFBUTTON2, IDNO) <> IDYES;
      end;
    end
    else
    begin
      UninstallKeepRestoreData := True;
      if IsRussianUi then
        Kept := 'Перевод останется в игре. Резервные копии оригинала сохранены в' + #13#10 + PatchStateRoot + #13#10#13#10 +
          'Чтобы вернуть оригинал позже, установите InvokersRu снова и нажмите «Вернуть оригинал».'
      else
        Kept := 'The translation stays in the game. The original backups are kept in' + #13#10 + PatchStateRoot + #13#10#13#10 +
          'To restore the original later, install InvokersRu again and use its restore button.';
      SuppressibleMsgBox(Kept, mbInformation, MB_OK, IDOK);
    end;
  end;

  if LegacyPatchRecorded then
  begin
    Log('Legacy patch state found; keeping ' + PatchStateRoot);
    UninstallKeepRestoreData := True;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  { usUninstall runs before any file of the application is removed, so the CLI is still present. }
  if CurUninstallStep = usUninstall then
    DecideRestoreBeforeUninstall
  else if CurUninstallStep = usPostUninstall then
  begin
    { Downloaded patcher installers are never needed once the patcher is removed. }
    DeleteDataTree(PatcherDataRoot + '\self-update');
    { The optional "update automatically" mode starts the patcher with Windows; the EXE is gone now. }
    RegDeleteValue(HKEY_CURRENT_USER, 'Software\Microsoft\Windows\CurrentVersion\Run', 'InvokersRu');
    if UninstallKeepRestoreData then
      Log('Keeping restore data: ' + PatchStateRoot + ' and ' + PatcherDataRoot + '\updates')
    else
    begin
      DeleteDataTree(PatcherDataRoot);
      DeleteDataTree(PatchStateRoot);
      { Only the optional cache-folder preference written by the GUI. }
      RegDeleteKeyIncludingSubkeys(HKEY_CURRENT_USER, 'Software\InvokersRu');
    end;
  end;
end;

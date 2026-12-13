; Siberia Connect — установщик для Windows (Inno Setup 6)
#define AppVer GetEnv("APP_VERSION")
#if AppVer == ""
  #define AppVer "1.0.0"
#endif

[Setup]
AppId={{6F1C2A4E-8B3D-4E7A-9C51-2D0B5E7F9A13}
AppName=Siberia Connect
AppVersion={#AppVer}
AppVerName=Siberia Connect {#AppVer}
AppPublisher=Siberia Connect
AppPublisherURL=https://t.me/SibirConnectBot
AppSupportURL=https://t.me/SibirHelpBot
DefaultDirName={localappdata}\Programs\Siberia Connect
DisableDirPage=yes
DisableProgramGroupPage=yes
DisableReadyPage=yes
PrivilegesRequired=lowest
OutputDir=..\out
OutputBaseFilename=SiberiaConnect-Setup-{#AppVer}
SetupIconFile=..\assets\app.ico
UninstallDisplayIcon={app}\SiberiaConnect.exe
UninstallDisplayName=Siberia Connect
WizardStyle=modern
WizardImageFile=w.bmp,w2.bmp
WizardSmallImageFile=s.bmp,s2.bmp
Compression=lzma2/max
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=force
RestartApplications=no
; журнал установки в %TEMP%\Setup Log *.txt — по нему видно, на каком файле сорвалось обновление
SetupLogging=yes
VersionInfoVersion={#AppVer}
VersionInfoProductName=Siberia Connect

[Languages]
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Ярлык на рабочем столе"

[Files]
Source: "..\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\deps\MicrosoftEdgeWebview2Setup.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall; Check: NeedsWebView2

[Icons]
Name: "{userprograms}\Siberia Connect"; Filename: "{app}\SiberiaConnect.exe"
Name: "{userdesktop}\Siberia Connect"; Filename: "{app}\SiberiaConnect.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Classes\siberiaconnect"; ValueType: string; ValueName: ""; ValueData: "URL:Siberia Connect"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Classes\siberiaconnect"; ValueType: string; ValueName: "URL Protocol"; ValueData: ""
Root: HKCU; Subkey: "Software\Classes\siberiaconnect\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\SiberiaConnect.exe,0"
Root: HKCU; Subkey: "Software\Classes\siberiaconnect\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\SiberiaConnect.exe"" ""%1"""

[Run]
Filename: "{tmp}\MicrosoftEdgeWebview2Setup.exe"; Parameters: "/silent /install"; StatusMsg: "Устанавливаю компонент Microsoft WebView2…"; Check: NeedsWebView2; Flags: waituntilterminated
Filename: "{app}\SiberiaConnect.exe"; Description: "Запустить Siberia Connect"; Flags: nowait postinstall skipifsilent
; обновление из приложения (тихая установка): сразу запускаем новую версию, при необходимости с подключением
Filename: "{app}\SiberiaConnect.exe"; Parameters: "{param:scargs|}"; Flags: nowait; Check: WizardSilent

[UninstallDelete]
; копия для отката неудачного обновления (обычно удаляется сразу после успешной установки)
Type: filesandordirs; Name: "{app}.rollback"

[UninstallRun]
Filename: "{app}\SiberiaConnect.exe"; Parameters: "--cleanup"; Flags: runhidden waituntilterminated; RunOnceId: "ScCleanup"

[Code]
function HasWebView2(Root: Integer; Key: String): Boolean;
var V: String;
begin
  Result := RegQueryStringValue(Root, Key, 'pv', V) and (V <> '') and (V <> '0.0.0.0');
end;

function NeedsWebView2(): Boolean;
begin
  Result := not (HasWebView2(HKLM, 'SOFTWARE\WOW6432Node\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}')
    or HasWebView2(HKLM, 'SOFTWARE\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}')
    or HasWebView2(HKCU, 'Software\Microsoft\EdgeUpdate\Clients\{F3017226-FE2A-4295-8BDF-00C3A9A7E4C5}'));
end;

// ── Целостный откат обновления (fix/update-rescue, 08.12.2026) ──
// Inno Setup не хранит копий заменяемых файлов: если установка сорвалась посередине, в папке остаётся СМЕСЬ новых и
// старых файлов (e2e run 119). Поэтому перед заменой (PrepareToInstall) делаем полную копию текущей версии в
// «<папка>.rollback». При неудаче (DeinitializeSetup) возвращаем каждый изменённый файл из копии и сверяем SHA-256 всех
// файлов. Сошлось — запускаем восстановленную версию из обычной папки. Не сошлось (файл не вернуть) — смешанную папку
// НЕ запускаем: запускаем целостную копию из «.rollback» (её не удаляем). Копия не сделалась — установка не начинается.
var
  InstallOk, BackupMade: Boolean;
  BackupDir: String;

function SkipName(const N: String): Boolean;
begin
  Result := (N = '.') or (N = '..') or (Pos('unins', Lowercase(N)) = 1);
end;

function CopyTree(const Src, Dst: String): Boolean;
var FR: TFindRec; S, D: String;
begin
  Result := ForceDirectories(Dst);
  if FindFirst(Src + '\*', FR) then
  try
    repeat
      if SkipName(FR.Name) then continue;
      S := Src + '\' + FR.Name; D := Dst + '\' + FR.Name;
      if (FR.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
      begin
        if not CopyTree(S, D) then Result := False;
      end
      else if not FileCopy(S, D, False) then
      begin
        Log('rollback: не скопирован ' + S);
        Result := False;
      end;
    until not FindNext(FR);
  finally
    FindClose(FR);
  end;
end;

function SameFile(const A, B: String): Boolean;
begin
  try
    Result := FileExists(A) and FileExists(B) and (GetSHA256OfFile(A) = GetSHA256OfFile(B));
  except
    Result := False;
  end;
end;

// Вернуть из копии всё, что отличается; Bad — сколько файлов после этого всё ещё не совпадают с копией.
procedure RestoreTree(const Src, Dst: String; var Bad, Fixed: Integer);
var FR: TFindRec; S, D: String;
begin
  ForceDirectories(Dst);
  if FindFirst(Src + '\*', FR) then
  try
    repeat
      if SkipName(FR.Name) then continue;
      S := Src + '\' + FR.Name; D := Dst + '\' + FR.Name;
      if (FR.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        RestoreTree(S, D, Bad, Fixed)
      else if not SameFile(S, D) then
      begin
        if FileExists(D) then DeleteFile(D);
        FileCopy(S, D, False);
        if SameFile(S, D) then Fixed := Fixed + 1
        else begin Bad := Bad + 1; Log('rollback: не удалось вернуть ' + D); end;
      end;
    until not FindNext(FR);
  finally
    FindClose(FR);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    InstallOk := True;
    if BackupMade then DelTree(BackupDir, True, True, True);
  end;
end;

procedure Launch(const Exe: String);
var Code: Integer;
begin
  if ShellExec('', Exe, '--update-failed', '', SW_SHOWNORMAL, ewNoWait, Code) then
    Log('rescue: приложение запущено: ' + Exe)
  else
    Log('rescue: запуск не удался, код ' + IntToStr(Code));
end;

// Установка не завершилась (сбой замены файла, антивирус, нет места, отмена): вернуть ЦЕЛОСТНУЮ прежнюю версию.
procedure DeinitializeSetup();
var Bad, Fixed: Integer; App: String;
begin
  if InstallOk then Exit;
  try
    App := ExpandConstant('{app}');
    if BackupMade then
    begin
      Bad := 0; Fixed := 0;
      if GetEnv('SC_E2E_RESTORE_FAIL') = '1' then
      begin
        Bad := 1;
        Log('rollback: e2e — имитация невозвращаемого файла');
      end
      else
        RestoreTree(BackupDir, App, Bad, Fixed);
      Log(Format('rollback: возвращено файлов %d, не совпадают %d', [Fixed, Bad]));
      if Bad = 0 then
      begin
        Log('rollback: прежняя версия восстановлена целиком (SHA-256 всех файлов совпали)');
        DelTree(BackupDir, True, True, True);
        if WizardSilent then Launch(App + '\SiberiaConnect.exe');
      end
      else
      begin
        Log('rollback: папка приложения неполная — её НЕ запускаем; запускаем целостную копию ' + BackupDir);
        if WizardSilent then Launch(BackupDir + '\SiberiaConnect.exe');
      end;
    end
    else if WizardSilent and FileExists(App + '\SiberiaConnect.exe') then
    begin
      Log('rescue: файлы не менялись — запускаю приложение');
      Launch(App + '\SiberiaConnect.exe');
    end;
  except
    Log('rescue: ошибка ' + GetExceptionMessage);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var Code, Bad, Fixed: Integer; App: String;
begin
  Result := '';
  App := ExpandConstant('{app}');
  BackupDir := App + '.rollback';
  // Перед обновлением: остановить VPN и вернуть настройки прокси
  if FileExists(App + '\SiberiaConnect.exe') then
    Exec(App + '\SiberiaConnect.exe', '--cleanup --update', '', SW_HIDE, ewWaitUntilTerminated, Code);
  // Осталась копия от прошлого сбоя (вернуть файлы тогда не удалось): папка приложения может быть неполной —
  // сначала восстанавливаем её из копии; не вышло — копию не трогаем и используем как резервную.
  if DirExists(BackupDir) then
  begin
    Bad := 0; Fixed := 0;
    RestoreTree(BackupDir, App, Bad, Fixed);
    Log(Format('rollback: копия прошлого сбоя — возвращено %d, не совпадают %d', [Fixed, Bad]));
    if Bad > 0 then
    begin
      BackupMade := True;
      Exit;
    end;
    DelTree(BackupDir, True, True, True);
  end;
  if FileExists(App + '\SiberiaConnect.exe') then
  begin
    if CopyTree(App, BackupDir) then
    begin
      BackupMade := True;
      Log('rollback: копия прежней версии готова: ' + BackupDir);
    end
    else
    begin
      DelTree(BackupDir, True, True, True);
      Result := 'Не удалось сохранить копию прежней версии (мало места на диске?). Обновление не начато, приложение не изменено.';
      Log('rollback: ' + Result);
    end;
  end;
end;

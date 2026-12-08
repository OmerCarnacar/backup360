; Backup360 kurulum paketi (Inno Setup). build.ps1 tarafından derlenir.
; Yönetici izni istemez: kullanıcı klasörüne kurulur, böylece data klasörü yazılabilir kalır.
#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

[Setup]
AppId={{C1F6B4A2-7D3E-4E36-9A51-360BAC4B3600}
AppName=Backup360
AppVersion={#AppVersion}
AppVerName=Backup360 {#AppVersion}
AppPublisher=Ömer ÇARNAÇAR
AppPublisherURL=https://www.linkedin.com/in/omercarnacar/
AppSupportURL=https://github.com/OmerCarnacar/backup360/issues
AppUpdatesURL=https://github.com/OmerCarnacar/backup360/releases/latest
AppCopyright=Copyright (c) 2026 Ömer ÇARNAÇAR - Ücretsiz sürüm, para ile satılamaz
VersionInfoCompany=Ömer ÇARNAÇAR
VersionInfoDescription=Backup360 kurulum sihirbazı
VersionInfoVersion={#AppVersion}
DefaultDirName={code:InstallDir}
UsePreviousAppDir=no
DisableDirPage=yes
DisableProgramGroupPage=yes
DefaultGroupName=Backup360
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutDir}
OutputBaseFilename=Backup360-Setup-{#AppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
SetupIconFile=..\assets\Backup360.ico
UninstallDisplayIcon={app}\Backup360.exe
UninstallDisplayName=Backup360
LicenseFile={#Stage}\LICENSE.txt
ShowLanguageDialog=no
CloseApplications=yes

[Languages]
Name: "turkish"; MessagesFile: "compiler:Languages\Turkish.isl"

[Tasks]
Name: "desktopicon"; Description: "Masaüstüne kısayol oluştur"; Flags: checkedonce

[Files]
Source: "{#Stage}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs
Source: "probe.ps1"; Flags: dontcopy

[Icons]
Name: "{autoprograms}\Backup360"; Filename: "{app}\Backup360.exe"
Name: "{autodesktop}\Backup360"; Filename: "{app}\Backup360.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Backup360.exe"; Description: "Backup360'ı başlat"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Zamanlanmış görevler kaldırılır. data klasörü (veritabanı) kullanıcının verisidir ve silinmez.
Filename: "powershell.exe"; Parameters: "-NoProfile -NonInteractive -Command ""Get-ScheduledTask -TaskName 'Backup360-*' -ErrorAction SilentlyContinue | Unregister-ScheduledTask -Confirm:$false"""; Flags: runhidden; RunOnceId: "RemoveTasks"

[Code]
// Güncelleme: eski kurulum bulunur ve yerinde güncellenir. Zamanlanmış görevlerin çalıştırdığı exe asıl kurulumdur;
// yoksa önceki kurulumun klasörü, o da yoksa varsayılan klasör kullanılır. data klasörü (işler, hedefler,
// geçmiş) exe'nin yanında durduğu için yerinde güncelleme tüm ayarları korur.
const
  UninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{C1F6B4A2-7D3E-4E36-9A51-360BAC4B3600}_is1';

var
  FoundDir, FoundVersion, FoundBy: String;
  BusyCount: Integer;

function DecodeHex(const Hex: String): String;
var
  I: Integer;
begin
  Result := '';
  I := 1;
  while I + 3 <= Length(Hex) do
  begin
    Result := Result + Chr(StrToInt('$' + Copy(Hex, I, 4)));
    I := I + 4;
  end;
end;

function ValueOf(const Lines: TArrayOfString; const Key: String): String;
var
  I: Integer;
begin
  Result := '';
  for I := 0 to GetArrayLength(Lines) - 1 do
    if Pos(Key + '=', Lines[I]) = 1 then
      Result := Trim(Copy(Lines[I], Length(Key) + 2, MaxInt));
end;

// Çalışan yedek/kural/denetim süreçlerini ve zamanlanmış görevlerin exe'sini probe.ps1 ile okur.
function Probe(): String;
var
  OutFile: String;
  Lines: TArrayOfString;
  Code: Integer;
begin
  Result := '';
  BusyCount := 0;
  ExtractTemporaryFile('probe.ps1');
  OutFile := ExpandConstant('{tmp}\b360-probe.txt');
  if Exec('powershell.exe', '-NoProfile -NonInteractive -ExecutionPolicy Bypass -File "' + ExpandConstant('{tmp}\probe.ps1') + '" -Out "' + OutFile + '"',
          '', SW_HIDE, ewWaitUntilTerminated, Code) and LoadStringsFromFile(OutFile, Lines) then
  begin
    BusyCount := StrToIntDef(ValueOf(Lines, 'busy'), 0);
    Result := DecodeHex(ValueOf(Lines, 'task'));
  end;
end;

function IsWritable(const Dir: String): Boolean;
var
  Test: String;
begin
  Test := AddBackslash(Dir) + '.backup360-yazma-testi';
  Result := SaveStringToFile(Test, 'x', False);
  if Result then DeleteFile(Test);
end;

function InitializeSetup(): Boolean;
var
  TaskExe, Previous: String;
begin
  Result := True;
  TaskExe := Probe();
  if BusyCount > 0 then
  begin
    SuppressibleMsgBox('Şu anda Backup360 ile bir yedekleme ya da denetim çalışıyor.' + #13#10#13#10 +
      'Yarıda kesmemek için kurulum durduruldu. İş bitince kurulumu yeniden çalıştırın.', mbError, MB_OK, IDOK);
    Result := False;
    Exit;
  end;

  if (TaskExe <> '') and FileExists(TaskExe) then
  begin
    FoundDir := ExtractFileDir(TaskExe);
    FoundBy := 'zamanlanmış görevlerin kullandığı kurulum';
  end
  else if RegQueryStringValue(HKCU, UninstallKey, 'Inno Setup: App Path', Previous) and FileExists(AddBackslash(Previous) + 'Backup360.exe') then
  begin
    FoundDir := Previous;
    FoundBy := 'önceki kurulum';
  end
  else if FileExists(ExpandConstant('{localappdata}\Programs\Backup360\Backup360.exe')) then
  begin
    FoundDir := ExpandConstant('{localappdata}\Programs\Backup360');
    FoundBy := 'önceki kurulum';
  end;

  if FoundDir <> '' then
  begin
    if not GetVersionNumbersString(AddBackslash(FoundDir) + 'Backup360.exe', FoundVersion) then FoundVersion := 'bilinmiyor';
    if not IsWritable(FoundDir) then
    begin
      SuppressibleMsgBox('Backup360 şu klasörde kurulu bulundu ama bu Windows hesabıyla yazılamıyor:' + #13#10 + FoundDir + #13#10#13#10 +
        'Kurulumu o klasöre yazma izni olan hesapla (gerekirse "Yönetici olarak çalıştır" ile) yeniden başlatın.', mbError, MB_OK, IDOK);
      Result := False;
    end;
  end;
end;

function InstallDir(Param: String): String;
begin
  if FoundDir <> '' then Result := FoundDir
  else Result := ExpandConstant('{localappdata}\Programs\Backup360');
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  if FoundDir <> '' then
    Result := 'Güncelleme:' + NewLine +
      Space + 'Bulunan: ' + FoundBy + ', sürüm ' + FoundVersion + NewLine +
      Space + 'Klasör: ' + FoundDir + NewLine +
      Space + 'Yeni sürüm: {#AppVersion}' + NewLine +
      Space + 'İşler, hedefler, zamanlamalar ve geçmiş korunur; eski exe ile ayar veritabanının birer kopyası alınır.' + NewLine + NewLine
  else
    Result := 'Yeni kurulum:' + NewLine + Space + InstallDir('') + NewLine + NewLine;
  if MemoTasksInfo <> '' then Result := Result + MemoTasksInfo;
end;

procedure DeleteMatching(const Dir, Pattern: String);
var
  F: TFindRec;
begin
  if FindFirst(AddBackslash(Dir) + Pattern, F) then
  try
    repeat
      DeleteFile(AddBackslash(Dir) + F.Name);
    until not FindNext(F);
  finally
    FindClose(F);
  end;
end;

// Dosyalar yazılmadan hemen önce: geri dönüş için eski exe ve ayar veritabanı saklanır (yalnızca son kopya).
procedure CurStepChanged(CurStep: TSetupStep);
var
  App: String;
begin
  if (CurStep <> ssInstall) or (FoundDir = '') then Exit;
  App := AddBackslash(FoundDir);
  if FileExists(App + 'Backup360.exe') then
  begin
    DeleteMatching(App, 'Backup360.eski-*.exe');
    FileCopy(App + 'Backup360.exe', App + 'Backup360.eski-' + FoundVersion + '.exe', False);
  end;
  if FileExists(App + 'data\backup360.db') then
  begin
    DeleteMatching(App + 'data', 'backup360.kurulum-oncesi-*.db');
    FileCopy(App + 'data\backup360.db', App + 'data\backup360.kurulum-oncesi-' + GetDateTimeString('yyyymmddhhnnss', #0, #0) + '.db', False);
  end;
end;

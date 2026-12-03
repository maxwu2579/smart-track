; Smart Track V2 - offline installer (Inno Setup 6). Built by packaging/installer/build_installer.py, which
; passes /DStaging=<staging folder> /DAppVersion=<version>. Saved as UTF-8 with BOM (Chinese texts).
;
; Installs the client, the frozen backend, the launcher and the bundled official PostgreSQL runtime into
; {app}; then (elevated) prepares the product-managed PostgreSQL: its own cluster in
; {commonappdata}\SmartTrackV2, a free loopback port, the Windows service SmartTrackV2-PostgreSQL (automatic
; start) and random secrets (machine-scope DPAPI, ACL-limited). No existing PostgreSQL is touched.
; The Factory and the station are entered by the DAILY USER on the first start of the desktop shortcut, so the
; database key and the station credential belong to that Windows account, never to the installing administrator.
; Upgrade keeps the database, configuration and credentials; uninstall keeps the database and every instance.

#ifndef Staging
  #error Staging is required
#endif
#ifndef AppVersion
  #error AppVersion is required
#endif

[Setup]
AppId={{6F3C2A1E-5B7D-4E8A-9C21-7A4D3E9B1F20}
AppName=Smart Track V2
AppVersion={#AppVersion}
AppVerName=Smart Track V2 {#AppVersion}
AppPublisher=Smart Track V2
DefaultDirName={autopf}\SmartTrackV2
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
OutputBaseFilename=SmartTrackV2-Setup
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
InfoBeforeFile={#Staging}\installer\安装前说明.txt
UninstallDisplayName=Smart Track V2
UninstallDisplayIcon={app}\client\SmartTrack.Client.exe
SetupIconFile={#Staging}\installer\SmartTrackV2.ico
CloseApplications=yes
RestartApplications=no
SetupLogging=yes

[Languages]
Name: "chs"; MessagesFile: "{#Staging}\installer\ChineseSimplified.isl"

[Files]
Source: "{#Staging}\app\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autodesktop}\Smart Track V2"; Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\Start-SmartTrack.ps1"" -Kind production -Gui"; \
  WorkingDir: "{app}"; IconFilename: "{app}\client\SmartTrack.Client.exe"; Comment: "启动 Smart Track V2"
Name: "{commonstartup}\Smart Track V2"; Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\Start-SmartTrack.ps1"" -Kind production -Gui -AutoStart"; \
  WorkingDir: "{app}"; IconFilename: "{app}\client\SmartTrack.Client.exe"
Name: "{autoprograms}\Smart Track V2\Smart Track V2"; Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File ""{app}\Start-SmartTrack.ps1"" -Kind production -Gui"; \
  WorkingDir: "{app}"; IconFilename: "{app}\client\SmartTrack.Client.exe"
Name: "{autoprograms}\Smart Track V2\相机图片接收设置"; Filename: "{app}\camera-ftp\Setup-CameraFtp.cmd"
Name: "{autoprograms}\Smart Track V2\使用说明"; Filename: "{app}\manual\Smart Track V2 使用说明.pdf"
Name: "{autoprograms}\Smart Track V2\User Manual (English)"; Filename: "{app}\manual\Smart Track V2 User Manual.pdf"
Name: "{autoprograms}\Smart Track V2\安装版说明"; Filename: "{app}\使用说明.txt"
Name: "{autoprograms}\Smart Track V2\卸载 Smart Track V2"; Filename: "{uninstallexe}"

[UninstallRun]
; Stops and removes the database service only; the database files and every user instance are kept.
Filename: "{app}\backend\SmartTrack.Backend\SmartTrack.Backend.exe"; \
  Parameters: "ops machine-uninstall --program-data ""{commonappdata}\SmartTrackV2"""; \
  Flags: runhidden waituntilterminated; RunOnceId: "SmartTrackV2MachineUninstall"

[Messages]
FinishedLabel=Smart Track V2 已安装。%n%n请使用日常操作的 Windows 账户双击桌面上的“Smart Track V2”，首次启动时按提示填写工厂和工位信息。

[Code]
var
  MachineSetupFailed: Boolean;

type
  TProductServiceStatus = record
    ServiceType, CurrentState, ControlsAccepted, Win32ExitCode,
      ServiceSpecificExitCode, CheckPoint, WaitHint: LongWord;
  end;

function ProductOpenSCManager(MachineName, DatabaseName: LongWord; Access: LongWord): LongWord;
  external 'OpenSCManagerW@advapi32.dll stdcall';
function ProductOpenService(Manager: LongWord; Name: string; Access: LongWord): LongWord;
  external 'OpenServiceW@advapi32.dll stdcall';
function ProductQueryService(Service: LongWord; var Status: TProductServiceStatus): Boolean;
  external 'QueryServiceStatus@advapi32.dll stdcall';
function ProductControlService(Service, Control: LongWord; var Status: TProductServiceStatus): Boolean;
  external 'ControlService@advapi32.dll stdcall';
function ProductCloseService(Handle: LongWord): Boolean;
  external 'CloseServiceHandle@advapi32.dll stdcall';
function ProductLastError: LongWord;
  external 'GetLastError@kernel32.dll stdcall';

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Manager, Service: LongWord;
  Status: TProductServiceStatus;
  Poll: Integer;
begin
  Result := '';
  { SCM state, not localised sc.exe output. This stops only our product service, never another PostgreSQL. }
  Manager := ProductOpenSCManager(0, 0, 1);
  if Manager = 0 then begin
    Result := '无法检查产品数据库服务，安装已中止。';
    Exit;
  end;
  try
    Service := ProductOpenService(Manager, 'SmartTrackV2-PostgreSQL', $0024);
    if Service = 0 then begin
      if ProductLastError <> 1060 then
        Result := '无法访问产品数据库服务，安装已中止。';
      Exit; { 1060 = no service: first installation. }
    end;
    try
      if not ProductQueryService(Service, Status) then begin
        Result := '无法读取产品数据库服务状态，安装已中止。';
        Exit;
      end;
      if Status.CurrentState = 1 then Exit; { STOPPED }
      if Status.CurrentState <> 3 then begin { STOP_PENDING }
        if not ProductControlService(Service, 1, Status) then begin
          { Service may have stopped between query and control. }
          if not ProductQueryService(Service, Status) then begin
            Result := '停止产品数据库服务失败，安装已中止。';
            Exit;
          end;
          if (Status.CurrentState <> 1) and (Status.CurrentState <> 3) then begin
            Result := '停止产品数据库服务失败，安装已中止。';
            Exit;
          end;
        end;
      end;
      WizardForm.StatusLabel.Caption := '等待产品数据库服务完全停止……';
      for Poll := 0 to 240 do begin
        if not ProductQueryService(Service, Status) then begin
          Result := '读取产品数据库服务状态失败，安装已中止。';
          Exit;
        end;
        if Status.CurrentState = 1 then Exit;
        if Poll < 240 then Sleep(250);
      end;
      Result := '产品数据库服务在 60 秒内未停止，未替换程序文件。请检查服务后重试安装。';
    finally
      ProductCloseService(Service);
    end;
  finally
    ProductCloseService(Manager);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  ResultCode: Integer;
  Params: String;
begin
  if CurStep = ssPostInstall then
  begin
    WizardForm.StatusLabel.Caption := '正在准备本产品专用数据库（首次安装约需 1 分钟）……';
    Params := 'ops machine-setup --program-data "' + ExpandConstant('{commonappdata}\SmartTrackV2') +
      '" --pg-root "' + ExpandConstant('{app}\pgsql') + '"';
    if (not Exec(ExpandConstant('{app}\backend\SmartTrack.Backend\SmartTrack.Backend.exe'), Params,
        ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, ResultCode)) or (ResultCode <> 0) then
    begin
      MachineSetupFailed := True;
      MsgBox('本产品专用数据库未能准备完成（代码 ' + IntToStr(ResultCode) + '）。' + #13#10 +
        '详情见：' + ExpandConstant('{commonappdata}\SmartTrackV2\logs\machine-setup.log') + #13#10 +
        '已有数据未被修改。可重新运行安装程序进行修复。', mbError, MB_OK);
    end;
  end;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpFinished) and MachineSetupFailed then
    WizardForm.FinishedLabel.Caption := '程序文件已安装，但本产品专用数据库未准备完成，暂时无法使用。' + #13#10 +
      '请查看 ' + ExpandConstant('{commonappdata}\SmartTrackV2\logs\machine-setup.log') + '，或重新运行安装程序。';
end;

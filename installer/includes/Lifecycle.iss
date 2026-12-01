const
  ErrorPrefix = 'FOCUSTIME_ERROR: ';
  TargetPrefix = 'FOCUSTIME_TARGET: ';
  UpgradeMarker = 'FOCUSTIME_UPGRADE';
  UserModeMarker = 'FOCUSTIME_USER_CLIENT';
  UserTransactionPrefix = 'FOCUSTIME_USER_TRANSACTION: ';
  UserVolumePrefix = 'FOCUSTIME_USER_VOLUME: ';

var
  PreparingStarted, Applied, Committed, InstallFailed, Applying, Upgrade, CancelRequested: Boolean;
  UserPrepared, UserApplied, MembershipTrustUpdateApproved: Boolean;
  LifecycleDetail, PreparedDirectory, PlannedDirectory, UserTransaction, UserVolumeIdentity: String;
  RecoveryTransaction, RecoveryClientRoot: String;
  UninstallLock: THandle;

function CreateInstallMutex(Security: NativeUInt; InitialOwner: Boolean; const Name: String): THandle;
  external 'CreateMutexW@kernel32.dll stdcall';

function IsUserClientMode: Boolean;
begin
  Result := UserClientMode;
end;

function IsProtectedClientMode: Boolean;
begin
  Result := not UserClientMode;
end;

function UserClientLocation(Param: String): String;
begin
  Result := PreparedDirectory;
end;

function UserClientVolume(Param: String): String;
begin
  Result := UserVolumeIdentity;
end;

function PreviousUserClientLocation: String;
begin
  Result := '';
  RegQueryStringValue(HKLM64, ExpandConstant('{#ProductDeploymentKey}'), 'ClientLocation', Result);
end;

function ErrorDetail(const Detail, Code, MessageText: String): String;
var
  Prefix: String;
begin
  Prefix := 'FOCUSTIME_' + Code + ': ';
  Result := '';
  if Pos(Prefix, Detail) = 1 then Result := MessageText + #13#10 +
    Copy(Detail, Length(Prefix) + 1, Length(Detail));
end;

procedure ReadLifecycleOutput(const Line: String; const IsError, FirstLine: Boolean);
var
  Detail, MessageText: String;
begin
  Log(Line);
  if Pos(TargetPrefix, Line) = 1 then
    PlannedDirectory := Copy(Line, Length(TargetPrefix) + 1, Length(Line))
  else if Line = UpgradeMarker then Upgrade := True
  else if Line = UserModeMarker then UserClientMode := True
  else if Pos(UserTransactionPrefix, Line) = 1 then UserTransaction := Copy(Line, Length(UserTransactionPrefix) + 1, Length(Line))
  else if Pos(UserVolumePrefix, Line) = 1 then UserVolumeIdentity := Copy(Line, Length(UserVolumePrefix) + 1, Length(Line))
  else if Pos('FOCUSTIME_RECOVERY_ID: ', Line) = 1 then RecoveryTransaction := Copy(Line, Length('FOCUSTIME_RECOVERY_ID: ') + 1, Length(Line))
  else if Pos('FOCUSTIME_RECOVERY_ROOT: ', Line) = 1 then RecoveryClientRoot := Copy(Line, Length('FOCUSTIME_RECOVERY_ROOT: ') + 1, Length(Line))
  else if (Line = 'FOCUSTIME_SERVICE_COPY') and not CancelRequested then ShowServiceCopyProgress
  else if (Line = 'FOCUSTIME_SERVICE_REGISTER') and not CancelRequested then ShowServiceRegistrationProgress
  else if (Line = 'FOCUSTIME_SERVICE_VERIFY') and not CancelRequested then SetInstallStatus('正在检查后台服务...')
  else if Pos(ErrorPrefix, Line) = 1 then
  begin
    Detail := Copy(Line, Length(ErrorPrefix) + 1, Length(Line));
    MessageText := ErrorDetail(Detail, 'UNINSTALL_SERVICE', 'Windows 服务清理失败。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'UNINSTALL_STARTUP', '注册表自启动项清理失败。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'UNINSTALL_FILES', '服务目录中的程序文件清理失败。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'USER_UNINSTALL', '无法以登录用户身份清理客户端文件。请在安装用户的桌面重试卸载。');
    if MessageText <> '' then
    begin
      if LifecycleDetail <> '' then LifecycleDetail := LifecycleDetail + #13#10#13#10;
      LifecycleDetail := LifecycleDetail + MessageText;
      Exit;
    end;
    MessageText := ErrorDetail(Detail, 'DATA_MAINTENANCE', '服务数据准备失败，原始数据和可用的恢复记录已保留。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'PATH', '请输入本地磁盘下的有效文件夹路径，目录名不能包含保留名称或非法字符。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'VOLUME', '磁盘未就绪，或这是网络映射盘、虚拟盘符。请选择已挂载的本地卷。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'FILESYSTEM', '此文件系统不支持本安装器需要的目录权限。请选择 NTFS 或 ReFS。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'REPARSE', '路径中有符号链接、目录联接点或卷挂载点。请选择实际目录。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'NOT_DIRECTORY', '此路径中的项目是文件。请选择文件夹。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'ACCESS', 'Windows 拒绝读取或写入目录。请检查目录访问权限。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'DISK_SPACE', '临时文件所在的磁盘空间不足，无法备份当前版本。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'UNSAFE_PATH', '目录或现有程序文件可由普通用户替换，无法安全地以管理员权限处理这些文件。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'PATH_OWNER', '此目录的所有者可控制安装路径。请选择由管理员管理的本地目录，可以尝试同一磁盘的其他位置。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'PATH_DACL', '无法确认此目录的访问控制。请选择权限明确的本地目录。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'PATH_DELETE_CHILD', '普通用户可删除或替换此目录的子项。请选择没有此权限的路径，可以尝试同一磁盘的其他位置。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'PATH_CHANGE_ACL', '普通用户可更改此目录的权限或接管目录。请选择由管理员管理的本地目录。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'PATH_DELETE', '普通用户可删除或移动此安装路径的一部分。请选择同盘或其他磁盘上受保护的目录。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'PATH_REDIRECT', '普通用户可修改此路径项或使路径重定向。请选择由管理员管理的实际目录。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'PATH_WRITE', '普通用户可修改此安装目录或程序文件。请选择权限受保护的目录。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'MISSING_PARENT', '系统服务目录的上级目录不存在。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'OCCUPIED_PATH', '实际安装目录已有其他文件。请选择其他目录，或指定一个新的子目录。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'RECOVERY_REQUIRED', '上次安装尚未恢复完成。原文件与恢复记录已保留，请检查以下原因后重试：');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'TOO_LONG', '安装路径过长。请选择层级更少或名称更短的目录。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'RESERVED', '该路径用于专注时光 Windows 服务。请为客户端选择其他目录。');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'RELOCATION', '覆盖升级需要使用当前安装目录。若要换位置，请先卸载旧版本。当前目录：');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'DOWNGRADE', '已安装更高版本，请使用同版本或更高版本的安装包。当前版本：');
    if MessageText = '' then MessageText := ErrorDetail(Detail, 'FOREIGN_SERVICE', '发现不属于本安装的专注时光服务。请先检查现有服务的程序路径：');
    if Pos('FOCUSTIME_CLIENTS_OTHER_SESSION: ', Detail) = 1 then
      MessageText := '其他 Windows 会话仍在运行此安装目录的客户端，请在对应会话中退出。' + #13#10 + Detail;
    if Pos('FOCUSTIME_CLIENTS_RUNNING', Detail) = 1 then
      MessageText := '客户端尚未完成退出。请确认强制专注已结束且保存成功，再重试。' + #13#10 + Detail;
    if (MessageText <> '') and (Pos('FOCUSTIME_PATH_', Detail) = 1) then
      MessageText := MessageText + #13#10 + '如果上方是盘符根目录，请由管理员检查该磁盘权限，或选择另一块本地 NTFS 磁盘。';
    if MessageText = '' then MessageText := Detail;
    LifecycleDetail := MessageText;
  end
  else if IsError and (LifecycleDetail = '') then LifecycleDetail := Line;
end;

function RunLifecycle(const Action, Script, InstallDirectory: String): Boolean;
var
  Parameters: String;
  ExitCode: Integer;
begin
  LifecycleDetail := '';
  ExitCode := 0;
  Parameters := '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File ' + AddQuotes(Script) +
    ' -Action ' + Action + ' -InstallDirectory ' + AddQuotes(InstallDirectory) +
    ' -TransactionDirectory ' + AddQuotes(ExpandConstant('{tmp}\FocusTimeTransaction')) +
    ' -ReleaseVersion {#AppReleaseVersion}';
  if Action = 'Plan' then
    Parameters := Parameters + ' -PayloadManifest ' + AddQuotes(ExpandConstant('{tmp}\FocusTime.ClientFiles.txt'));
  if Action = 'Prepare' then
    Parameters := Parameters + ' -TemporaryBytes ' + IntToStr(RequiredOnDrive(
      InstallDrive(ExpandConstant('{tmp}')), InstallDrive(InstallDirectory)));
  if UserClientMode and (Action <> 'Plan') and (Action <> 'Uninstall') then
    Parameters := Parameters + ' -UserDeployment';
  if Action = 'Install' then
    Parameters := Parameters + ' -ServiceScript ' + AddQuotes(ExpandConstant('{tmp}\Install-FocusAppService.ps1'));
  if (Action = 'Verify') and MembershipTrustUpdateApproved then
    Parameters := Parameters + ' -UpdateMembershipTrust';
  if Action = 'CompleteRecovery' then
    Parameters := Parameters + ' -RecoveryId ' + AddQuotes(RecoveryTransaction);
  Result := ExecAndLogOutput(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    Parameters, ExpandConstant('{sys}'), SW_HIDE, ewWaitUntilTerminated, ExitCode, @ReadLifecycleOutput);
  Result := Result and (ExitCode = 0);
  if not Result and (LifecycleDetail = '') then LifecycleDetail := '安装检查未能完成。错误代码 ' + IntToStr(ExitCode);
end;

function RunUserClientAt(const Action, ClientRoot, Transaction: String): Boolean;
var
  Worker, Arguments: String;
  Code: Integer;
begin
  Worker := ExpandConstant('{tmp}\FocusTimeTransaction\service-staging\FocusApp.Service.exe');
  Arguments := Action + ' ' + AddQuotes(ClientRoot) + ' ' +
    AddQuotes(ExpandConstant('{tmp}\FocusTimeTransaction\client-staging')) + ' ' + Transaction;
  Code := 50;
  try
    Result := ExecAsOriginalUser(Worker, '--user-client-deployment ' + Arguments,
      ExpandConstant('{sys}'), SW_HIDE, ewWaitUntilTerminated, Code);
  except
    Result := False;
    Log('Original user process failed: ' + GetExceptionMessage);
  end;
  Log('User client ' + Action + ' with the original token returned ' + IntToStr(Code));
  if not Result or (Code = 50) then
    Result := ExecAndLogOutput(Worker, '--interactive-client-deployment ' + Arguments,
      ExpandConstant('{sys}'), SW_HIDE, ewWaitUntilTerminated, Code, @ReadLifecycleOutput);
  Log('User client ' + Action + ' returned ' + IntToStr(Code));
  Result := Result and (Code = 0);
  if Result then Exit;
  case Code of
    50: LifecycleDetail := '无法取得登录用户的非管理员身份。请在登录后的桌面启动安装程序。';
    52: LifecycleDetail := '客户端目录已有其他文件，或上一次安装尚未完成。请选择空目录或修复原安装。';
    53: LifecycleDetail := '登录用户无法写入客户端目录。请选择此磁盘上可写的目录。';
    54: LifecycleDetail := '客户端磁盘空间不足，无法准备安装或保留当前版本。';
  else
    LifecycleDetail := '无法按登录用户权限完成客户端安装。请检查目录、文件占用和磁盘状态。';
  end;
  LifecycleDetail := LifecycleDetail + #13#10 + ClientRoot + '（错误代码 ' + IntToStr(Code) + '）';
end;

function RunUserClient(const Action: String): Boolean;
begin
  Result := RunUserClientAt(Action, PreparedDirectory, UserTransaction);
end;

function TemporaryLifecycle: String;
begin
  Result := ExpandConstant('{tmp}\InstallerLifecycle.ps1');
end;

function InstalledLifecycle: String;
begin
  Result := ExpandConstant('{#ServiceDirectory}\InstallerLifecycle.ps1');
end;

function RecoverUnfinishedInstallation: Boolean;
begin
  RecoveryTransaction := '';
  RecoveryClientRoot := '';
  Result := RunLifecycle('Recover', TemporaryLifecycle, PreparedDirectory);
  if not Result or (RecoveryTransaction = '') then Exit;
  if RecoveryClientRoot <> '' then
  begin
    Result := RunUserClientAt('Discard', RecoveryClientRoot, RecoveryTransaction);
    if not Result then Exit;
  end;
  Result := RunLifecycle('CompleteRecovery', TemporaryLifecycle, PreparedDirectory);
  if Result then RecoveryTransaction := '';
end;

function RollbackFailedInstallation: Boolean;
var
  OriginalError, CleanupErrors: String;
begin
  OriginalError := LifecycleDetail;
  CleanupErrors := '';
  Result := True;
  if Committed then Exit;
  if not UserApplied and not UserPrepared and not PreparingStarted and (RecoveryTransaction = '') then Exit;
  Log('FOCUSTIME_ROLLBACK_BEGIN');
  try
    if UserApplied then
    begin
      if RunUserClient('Rollback') then UserApplied := False
      else begin Result := False; CleanupErrors := CleanupErrors + #13#10 + LifecycleDetail; end;
    end;
    if UserPrepared and not UserApplied then
    begin
      if RunUserClient('Discard') then UserPrepared := False
      else begin Result := False; CleanupErrors := CleanupErrors + #13#10 + LifecycleDetail; end;
    end;
    if not Upgrade then ReleaseClient;
    if PreparingStarted then
    begin
      RecoveryTransaction := '';
      if RunLifecycle('Rollback', TemporaryLifecycle, PreparedDirectory) then PreparingStarted := False
      else begin Result := False; CleanupErrors := CleanupErrors + #13#10 + LifecycleDetail; end;
    end;
    if Result and (RecoveryTransaction <> '') then
    begin
      Result := RunLifecycle('CompleteRecovery', TemporaryLifecycle, PreparedDirectory);
      if Result then RecoveryTransaction := ''
      else CleanupErrors := CleanupErrors + #13#10 + LifecycleDetail;
    end;
  except
    Result := False;
    CleanupErrors := CleanupErrors + #13#10 + GetExceptionMessage;
  end;
  LifecycleDetail := OriginalError;
  if Result then Log('FOCUSTIME_ROLLBACK_COMPLETE')
  else
  begin
    LifecycleDetail := LifecycleDetail + #13#10 + '恢复未完成，恢复记录已保留：' + CleanupErrors;
    Log('FOCUSTIME_ROLLBACK_INCOMPLETE: ' + CleanupErrors);
  end;
end;

function SelectInstallDirectory(const Selected: String): Boolean;
var
  Candidate, ProposedMessage: String;
  DriveSelected: Boolean;
begin
  Candidate := Trim(Selected);
  while (Length(Candidate) > 3) and (Candidate[Length(Candidate)] = '\') do
    SetLength(Candidate, Length(Candidate) - 1);
  DriveSelected := (Length(Candidate) = 3) and (Candidate[2] = ':') and (Candidate[3] = '\');
  if DriveSelected then SetLength(Candidate, 2);
  PlannedDirectory := '';
  Upgrade := False;
  UserClientMode := False;
  Result := False;
  if ((Length(Candidate) < 4) and not DriveSelected) or (Pos('"', Candidate) <> 0) or (Pos(#13, Candidate) <> 0) or
      (Pos(#10, Candidate) <> 0) then
    LifecycleDetail := '请选择本地磁盘或输入完整的文件夹路径。'
  else if RunLifecycle('Plan', TemporaryLifecycle, Candidate) then
  begin
    if PlannedDirectory = '' then LifecycleDetail := '安装检查没有返回实际安装目录。'
    else
    begin
      LifecycleDetail := CheckInstallSpace(PlannedDirectory);
      if LifecycleDetail <> '' then
      begin
        SuppressibleMsgBox('无法开始安装。' + #13#10 + LifecycleDetail, mbError, MB_OK, IDOK);
        Exit;
      end;
      if (CompareText(Candidate, PlannedDirectory) <> 0) and not WizardSilent then
      begin
        if DriveSelected then ProposedMessage := '专注时光将安装到所选磁盘的专用目录：'
        else ProposedMessage := '所选目录已有文件。专注时光将安装到子目录：';
        if SuppressibleMsgBox(ProposedMessage + #13#10 + PlannedDirectory,
            mbConfirmation, MB_OKCANCEL, IDOK) <> IDOK then Exit;
      end;
      if UserClientMode then WizardForm.DirEdit.Text := ExpandConstant('{#ServiceDirectory}\ClientRuntime')
      else WizardForm.DirEdit.Text := PlannedDirectory;
      Result := True;
      Exit;
    end;
  end;
  SuppressibleMsgBox('无法开始安装。' + #13#10 + LifecycleDetail, mbError, MB_OK, IDOK);
end;

procedure ExtractLifecycle;
begin
  ExtractTemporaryFile('InstallerLifecycle.ps1');
  ExtractTemporaryFile('FocusAppInstallDirectory.ps1');
  ExtractTemporaryFile('Install-FocusAppService.ps1');
  ExtractTemporaryFile('FocusTime.ClientFiles.txt');
end;

function InitializeSetup: Boolean;
begin
  LifecycleDetail := PrepareDirectoryProtection;
  Result := LifecycleDetail = '';
  if not Result then SuppressibleMsgBox(LifecycleDetail, mbError, MB_OK, IDOK);
end;

procedure ExtractStagedFile(const Pattern: String; Bytes: Int64);
begin
  if ExtractTemporaryFiles(Pattern) <> 1 then RaiseException('安装文件解包失败：' + Pattern);
  { Paint real completed work after the native extractor returns. No timer or
    input-message pump is introduced, so extraction cannot be reentered. }
  StagedFileCompleted(Bytes);
end;

#include ExtractionPlan

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Verified: Boolean;
begin
  Result := '';
  try
    Result := PrepareDirectoryProtection;
    if Result <> '' then Exit;
    PreparedDirectory := PlannedDirectory;
    if (PreparedDirectory = '') or (not UserClientMode and (CompareText(ExpandConstant('{app}'), PreparedDirectory) <> 0)) then
    begin
      Result := '实际安装目录与已检查的路径不一致。请返回并重新选择目录。';
      Exit;
    end;
    Log('FocusTime client directory: ' + PreparedDirectory);
    Log('FocusTime service directory: ' + ExpandConstant('{#ServiceDirectory}'));

    LifecycleDetail := CheckInstallSpace(PreparedDirectory);
    if (LifecycleDetail = '') and not UserClientMode then LifecycleDetail := PinClientParents(PreparedDirectory, not Upgrade, False);
    if (LifecycleDetail = '') and Upgrade and not UserClientMode then LifecycleDetail := PinClient(PreparedDirectory);
    if LifecycleDetail = '' then
    begin
      PreparingStarted := True;
      StagingBytesDone := 0;
      StagingBytesTotal := ServiceBytes;
      if UserClientMode then StagingBytesTotal := StagingBytesTotal + ClientBytes;
      BeginStagingSection('后台服务文件', {#ServiceFileCount}, ServiceBytes);
      ExtractServiceStaging;
      EndStagingSection;
      if UserClientMode then
      begin
        BeginStagingSection('客户端文件', {#ClientFileCount}, ClientBytes);
        ExtractClientStaging;
        EndStagingSection;
      end;
      SetInstallStatus('解包完成，正在检查安装环境...');
      if (LifecycleDetail = '') and RecoverUnfinishedInstallation and
          RunLifecycle('Prepare', TemporaryLifecycle, PreparedDirectory) then
      begin
        if UserClientMode then UserPrepared := RunUserClient('Prepare')
        else if not Upgrade then LifecycleDetail := PinClient(PreparedDirectory);
        if LifecycleDetail = '' then
        begin
          MembershipTrustUpdateApproved := ExpandConstant('{param:UPDATEMEMBERSHIPTRUST|0}') = '1';
          Verified := RunLifecycle('Verify', TemporaryLifecycle, PreparedDirectory);
          if not Verified and (Pos('FOCUSTIME_MEMBERSHIP_TRUST_CONFLICT:', LifecycleDetail) > 0) and not WizardSilent then
          begin
            if MsgBox('本机管理员会员信任配置未包含本安装包的服务器公钥。' + #13#10 + LifecycleDetail + #13#10#13#10 +
                '是否备份原配置，并新增本安装包内的服务器公钥？其他信任记录保持不变。安装失败时自动回滚。' + #13#10 +
                '如果原配置用于主动禁用此服务器，请选择“否”。', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
            begin
              MembershipTrustUpdateApproved := True;
              RunLifecycle('Verify', TemporaryLifecycle, PreparedDirectory);
            end;
          end;
        end;
      end;
    end;
    if LifecycleDetail <> '' then Result := '无法开始安装。' + #13#10 + LifecycleDetail;
  finally
    if Result <> '' then
    begin
      RollbackFailedInstallation;
      Result := '无法开始安装。' + #13#10 + LifecycleDetail;
    end;
    if (Result <> '') and not WizardSilent then InstallingPanel.Hide;
  end;
end;

procedure InstallService;
begin
  if CancelRequested then begin RollbackFailedInstallation; Abort; end;
  Applying := True;
  try
    try
      SetInstallStatus('正在准备后台服务...');
      { The service payload was staged and preflighted before stopping the old service. }
      if not CancelRequested then Applied := RunLifecycle('Install', TemporaryLifecycle, PreparedDirectory);
      if Applied and UserClientMode and not CancelRequested then
      begin
        UserApplied := RunUserClient('Apply');
        Applied := UserApplied;
      end;
    except
      Applied := False;
      LifecycleDetail := GetExceptionMessage;
    end;
  finally
    Applying := False;
  end;
  if CancelRequested then begin RollbackFailedInstallation; Abort; end;
  if not Applied then
  begin
    InstallFailed := True;
    if RollbackFailedInstallation then
      SuppressibleMsgBox('专注时光安装失败，已完成安装回滚。' + #13#10 +
        LifecycleDetail + #13#10 + '安装日志：' + ExpandConstant('{log}'), mbError, MB_OK, IDOK)
    else
      SuppressibleMsgBox('专注时光安装失败，恢复尚未完成。' + #13#10 +
        LifecycleDetail + #13#10 + '安装日志：' + ExpandConstant('{log}'), mbError, MB_OK, IDOK);
    Abort;
  end;
  ShowClientProgress;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then InstallService;
  if (CurStep = ssPostInstall) and Applied then
  begin
    Committed := True;
    SetInstallStatus('正在完成安装...');
    if UserApplied and not RunUserClient('Commit') then Log(LifecycleDetail);
    if not RunLifecycle('Commit', TemporaryLifecycle, PreparedDirectory) then
      SuppressibleMsgBox('已安装。部分旧版文件清理失败。' + #13#10 + LifecycleDetail, mbInformation, MB_OK, IDOK);
    SetProgress(100);
  end;
end;

procedure RequestInstallCancel;
begin
  if CancelRequested then Exit;
  if MsgBox('要取消安装吗？当前步骤结束后，安装程序会恢复安装前的状态。',
    mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
  begin
    CancelRequested := True;
    SetInstallStatus('正在等待当前步骤结束，以取消安装...');
  end;
end;

procedure CancelButtonClick(CurPageID: Integer; var Cancel, Confirm: Boolean);
begin
  if CurPageID = wpWelcome then Confirm := False;
  if Applying then
  begin
    Cancel := False;
    Confirm := False;
    RequestInstallCancel;
  end;
end;

function GetCustomSetupExitCode: Integer;
begin
  if InstallFailed then Result := 10 else Result := 0;
end;

procedure DeinitializeSetup;
begin
  if not Committed then
    if not RollbackFailedInstallation then
      SuppressibleMsgBox('安装清理未完成。请保存安装日志。' + #13#10 +
        LifecycleDetail + #13#10 + ExpandConstant('{log}'), mbError, MB_OK, IDOK);
  ReleaseClient;
  ReleaseDirectoryProtection;
  ReleaseClientParents(not Committed);
  if not WizardSilent then
  begin
    ReleaseWizardFrame;
    ReleaseWizardControls;
  end;
end;

function InitializeUninstall: Boolean;
var
  Code: Cardinal;
begin
  LifecycleDetail := PrepareDirectoryProtection;
  if LifecycleDetail <> '' then
  begin
    Result := False;
    SuppressibleMsgBox(LifecycleDetail, mbError, MB_OK, IDOK);
    Exit;
  end;
  UninstallLock := CreateInstallMutex(0, False, 'Global\FocusApp.Setup');
  if (UninstallLock = 0) or (DirectoryErrorCode = 183) then
  begin
    Result := False;
    SuppressibleMsgBox('请先关闭正在运行的安装或卸载程序。', mbError, MB_OK, IDOK);
    Exit;
  end;
  PreparedDirectory := ExpandConstant('{app}');
  if CompareText(PreparedDirectory, ExpandConstant('{#ServiceDirectory}\ClientRuntime')) = 0 then
  begin
    Result := True;
    Exit;
  end;
  LifecycleDetail := PinClientParents(PreparedDirectory, False, True);
  if LifecycleDetail = '' then
  begin
    if DirectoryAttributes(PreparedDirectory) <> $FFFFFFFF then LifecycleDetail := PinClient(PreparedDirectory)
    else
    begin
      Code := DirectoryErrorCode;
      if (Code <> 2) and (Code <> 3) then LifecycleDetail := DirectoryError(PreparedDirectory, Code);
    end;
  end;
  Result := LifecycleDetail = '';
  if not Result then
    SuppressibleMsgBox('无法卸载专注时光。' + #13#10 + LifecycleDetail + #13#10 +
      '卸载日志：' + ExpandConstant('{log}'), mbError, MB_OK, IDOK);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    if not RunLifecycle('Uninstall', InstalledLifecycle, PreparedDirectory) then
    begin
      SuppressibleMsgBox('专注时光卸载未完成。' + #13#10 + LifecycleDetail + #13#10 +
        '卸载日志：' + ExpandConstant('{log}'), mbError, MB_OK, IDOK);
      Abort;
    end;
  if (CurUninstallStep = usPostUninstall) and ClientPinned then
  begin
    ReleaseClient;
    if not RemoveDir(PreparedDirectory) and DirExists(PreparedDirectory) then
      Log('卸载后安装目录仍存在（目录可能含有其他文件或无法移除）：' + PreparedDirectory);
  end;
end;

procedure DeinitializeUninstall;
begin
  ReleaseClient;
  ReleaseDirectoryProtection;
  ReleaseClientParents(False);
  if UninstallLock <> 0 then CloseDirectoryHandle(UninstallLock);
end;

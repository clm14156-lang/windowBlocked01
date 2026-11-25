const
  ClientBytes = {#ClientBytes};
  ServiceBytes = {#ServiceBytes};
  HelperBytes = {#HelperBytes};
  BytesPerMB = 1048576;
  BytesPerGB = 1073741824;

var
  UserClientMode: Boolean;

function InstallDrive(const Path: String): String;
begin
  Result := Uppercase(ExtractFileDrive(Trim(Path)));
  if (Length(Result) = 2) and (Result[2] = ':') then Result := Result + '\'
  else Result := '';
end;

function RequiredOnDrive(const Drive, ClientDrive: String): Int64;
begin
  Result := 0;
  if Drive = ClientDrive then Result := ClientBytes;
  if Drive = InstallDrive(ExpandConstant('{#ServiceDirectory}')) then Result := Result + ServiceBytes + HelperBytes;
  if Drive = InstallDrive(ExpandConstant('{tmp}')) then Result := Result + ServiceBytes;
  if UserClientMode then
  begin
    if Drive = InstallDrive(ExpandConstant('{#ServiceDirectory}')) then Result := Result + ClientBytes;
    if Drive = InstallDrive(ExpandConstant('{tmp}')) then Result := Result + ClientBytes;
  end;
end;

function FormatRequiredSpace(Bytes: Int64): String;
begin
  Result := '约 ' + IntToStr((Bytes + BytesPerMB - 1) div BytesPerMB) + ' MB';
end;

function FormatAvailableSpace(Bytes: Int64): String;
begin
  if Bytes < BytesPerGB then Result := IntToStr(Bytes div BytesPerMB) + ' MB'
  else Result := IntToStr(Bytes div BytesPerGB) + '.' + IntToStr((Bytes mod BytesPerGB) * 10 div BytesPerGB) + ' GB';
end;

function CheckDriveSpace(const Drive, ClientDrive: String): String;
var
  Available, Total, Required: Int64;
begin
  Result := '';
  Required := RequiredOnDrive(Drive, ClientDrive);
  if not GetSpaceOnDisk64(Drive, Available, Total) then Result := '无法读取磁盘 ' + Drive + ' 的可用空间。'
  else if Available < Required then Result := '磁盘 ' + Drive + ' 空间不足。需要' +
    FormatRequiredSpace(Required) + '，当前可用 ' + FormatAvailableSpace(Available) + '。';
end;

function CheckInstallSpace(const Directory: String): String;
var
  ClientDrive, ServiceDrive, TempDrive: String;
begin
  ClientDrive := InstallDrive(Directory);
  ServiceDrive := InstallDrive(ExpandConstant('{#ServiceDirectory}'));
  TempDrive := InstallDrive(ExpandConstant('{tmp}'));
  Result := CheckDriveSpace(ClientDrive, ClientDrive);
  if (Result = '') and (ServiceDrive <> ClientDrive) then Result := CheckDriveSpace(ServiceDrive, ClientDrive);
  if (Result = '') and (TempDrive <> ClientDrive) and (TempDrive <> ServiceDrive) then
    Result := CheckDriveSpace(TempDrive, ClientDrive);
end;
